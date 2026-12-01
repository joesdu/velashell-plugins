using System.Net.Sockets;
using System.Threading.Channels;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.Network;
using VelaShell.PluginSdk.Protocols;

namespace VelaShell.Plugin.Telnet;

/// <summary>
/// 一条 Telnet 会话:TCP 之上的 <see cref="IProtocolTerminalSession" />。
/// <para>
/// 结构是一条**单出口管道**:后台泵读套接字 → 交给 <see cref="TelnetNegotiator" /> 消化协议字节 →
/// 净数据写进通道;<see cref="ReadAsync" /> 只从通道取。本地回显也写同一个通道 ——
/// 这样"没有远端回显时用户仍看得见自己敲的字"不必等下一次网络数据到达
/// (若把回显攒在旁路缓冲里,阻塞在套接字读上的读取方根本不会醒)。
/// </para>
/// <para>
/// 通道**有上限**:对端可以按网速往外吐(<c>cat</c> 一个大文件),宿主的终端引擎未必跟得上。
/// 满了就让泵停下来不读套接字,压力经 TCP 窗口顶回对端;不设上限的话,这些数据只会全部堆在内存里。
/// </para>
/// <para>
/// 写侧串行化(<see cref="_writeGate" />):用户按键、NAWS 子协商、协商应答都是写,
/// 交织会把一个帧撕成两半 —— 对端看到的就是半个 IAC 序列。编码(跨写入记着 CR 状态)与
/// 本地回显(跨写入记着控制序列状态)也在这把锁里做,顺序才对得上。
/// </para>
/// </summary>
internal sealed class TelnetSession : IProtocolTerminalSession
{
    /// <summary>读泵一次最多读的字节数。</summary>
    private const int ReadChunkSize = 16384;

    /// <summary>输出通道最多积压的块数:最坏约 64 × 16KB = 1MB。</summary>
    private const int OutputCapacity = 64;

    private readonly Stream _stream;
    private readonly TelnetNegotiator _negotiator;
    private readonly TelnetConfig _config;
    private readonly IPluginLogger _log;
    private readonly LocalEchoRenderer _echo = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Channel<byte[]> _output = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(OutputCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    private ReadOnlyMemory<byte> _carry;
    private Task? _pump;
    private int _disposed;

    private TelnetSession(Stream stream, TelnetConfig config, IPluginLogger log)
    {
        _stream = stream;
        _config = config;
        _log = log;
        _negotiator = new(config);
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>建立连接并发出第一批协商;端点不可达时抛 <see cref="ProtocolConnectionException" />。</summary>
    /// <param name="host">主机名或 IP。</param>
    /// <param name="port">端口。</param>
    /// <param name="config">协商策略。</param>
    /// <param name="options">终端初始参数。</param>
    /// <param name="log">插件日志。</param>
    /// <param name="network">宿主的出站网络能力(按宿主代理设置拨号)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已就绪的会话。</returns>
    public static async Task<TelnetSession> ConnectAsync(
        string host,
        int port,
        TelnetConfig config,
        ProtocolTerminalOptions options,
        IPluginLogger log,
        INetworkApi network,
        CancellationToken cancellationToken)
    {
        // 由宿主按「设置 → 网络代理」拨号(直连或经 HTTP / SOCKS5 代理),插件不自己开 socket。
        // Nagle 会把单个按键攒到 40ms 后再发,交互式终端上是肉眼可见的迟滞:NoDelay 默认开着。
        HostTcpConnection connection;
        try
        {
            connection = await network.ConnectTcpAsync(host, port, new TcpConnectOptions { NoDelay = true }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NetworkProxyException ex)
        {
            // 宿主给的代理报错已是界面语言,并点名了代理与目标。
            throw new ProtocolConnectionException(ex.Message, ex);
        }
        catch (Exception ex)
        {
            throw new ProtocolConnectionException($"{host}:{port} — {ex.Message}", ex);
        }
        Stream stream = connection.Stream;
        var session = new TelnetSession(stream, config, log);
        byte[] hello = session._negotiator.BuildInitialRequests(options.Columns, options.Rows);
        try
        {
            await stream.WriteAsync(hello, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 取消也一样要关:连接已经建立,不关就是一条没人要的 TCP 连接一直挂着。
            await session.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                throw;
            }
            throw new ProtocolConnectionException($"{host}:{port} — {ex.Message}", ex);
        }
        session._pump = Task.Run(() => session.PumpAsync(), CancellationToken.None);
        return session;
    }

    /// <inheritdoc />
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }
        if (_carry.IsEmpty)
        {
            try
            {
                byte[] chunk = await _output.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                _carry = chunk;
            }
            catch (ChannelClosedException)
            {
                return 0; // 泵已收尾 = 会话结束。
            }
        }
        int copied = Math.Min(buffer.Length, _carry.Length);
        _carry[..copied].CopyTo(buffer);
        _carry = _carry[copied..];
        return copied;
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (IsDisposed || data.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }
        return new(UnderWriteGateAsync(async token =>
        {
            await WriteWireAsync(_negotiator.EncodeOutbound(data.Span), token).ConfigureAwait(false);

            // 本地回显:对端没接管回显时,用户敲的字得由我们显示出来,否则就是"打字看不见"。
            // 回显的是**用户原始字节**翻成的显示内容,不是编码后的线上字节(那里可能刚补过 LF、双写过 0xFF)。
            if (ShouldEchoLocally() && _echo.Render(data.Span) is { Length: > 0 } echo)
            {
                await DeliverAsync(echo, token).ConfigureAwait(false);
            }
        }, cancellationToken));
    }

    /// <inheritdoc />
    public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            return ValueTask.CompletedTask;
        }
        // 在写锁里取帧:两次并发的尺寸变化按取帧的顺序上线,对端最后看到的就是最后一次。
        return new(UnderWriteGateAsync(token =>
            _negotiator.BuildWindowSize(columns, rows) is { Length: > 0 } frame
                ? WriteWireAsync(frame, token)
                : Task.CompletedTask, cancellationToken));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            _stream.Dispose(); // 唤醒阻塞在读上的泵。
        }
        catch (Exception ex)
        {
            _log.Debug($"Closing telnet socket threw: {ex.Message}");
        }
        if (_pump is { } pump)
        {
            // 泵只做套接字读与通道写,取消后必然很快返回;仍加超时兜底,
            // 绝不让一次关标签卡在这里(关闭路径由宿主在后台调,但也不该无限等)。
            // 用 WaitAsync 而不是 WhenAny(Task.Delay):后者即便泵先返回,那个定时器
            // 也会一直跑到点(CA2027);终端会话可能开开关关很多次,定时器就攒起来了。
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 泵卡在某处收不回来:关闭路径不为它停留,后面的句柄照常释放。
                _log.Debug("Telnet read pump did not finish within the shutdown timeout.");
            }
        }
        _ = _output.Writer.TryComplete();
        _stream.Dispose();
        _writeGate.Dispose();
        _lifetime.Dispose();
    }

    /// <summary>本地回显策略:auto 时只在对端未启用 ECHO 的情况下回显。</summary>
    private bool ShouldEchoLocally() => _config.LocalEcho switch
    {
        TelnetLocalEcho.On => true,
        TelnetLocalEcho.Off => false,
        _ => !_negotiator.RemoteEcho
    };

    /// <summary>
    /// 在写锁里执行一次写侧动作。会话正在关或已关时静默放弃:关闭与写并发是常态
    /// (用户关标签的同时还有按键、尺寸变化在路上),那时抛出的 <see cref="ObjectDisposedException" />
    /// 或取消异常只会变成宿主日志里的噪声。调用方自己的令牌被取消时照常抛出。
    /// </summary>
    private async Task UnderWriteGateAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        CancellationTokenSource linked;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        }
        catch (ObjectDisposedException)
        {
            return; // 已关。
        }
        using (linked)
        {
            try
            {
                await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await action(linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or ChannelClosedException)
            {
                // 连接已断:读侧的 EOF 才是权威结论,这里只丢弃这一次写。
                _log.Debug($"Telnet write failed: {ex.Message}");
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // 会话正在关。
            }
            finally
            {
                // Dispose 与写并发时信号量可能已释放,吞掉这一次。
                try
                {
                    _ = _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task WriteWireAsync(byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length == 0)
        {
            return;
        }
        await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>把一块显示数据交给读取方;通道满时等(而不是丢)。</summary>
    private ValueTask DeliverAsync(byte[] chunk, CancellationToken cancellationToken) =>
        _output.Writer.TryWrite(chunk) ? ValueTask.CompletedTask : _output.Writer.WriteAsync(chunk, cancellationToken);

    /// <summary>
    /// 读泵:套接字 → 协商状态机 → 净数据进通道。任何异常都归一化成"结束"
    /// (完成通道即 EOF),掉线不该以异常形式冒到宿主的读循环里。
    /// </summary>
    private async Task PumpAsync()
    {
        byte[] buffer = new byte[ReadChunkSize];
        List<byte> data = [];
        List<byte> responses = [];
        try
        {
            CancellationToken token = _lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                int read = await _stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break; // 对端关闭。
                }
                data.Clear();
                responses.Clear();
                _negotiator.Process(buffer.AsSpan(0, read), data, responses);
                if (responses.Count > 0)
                {
                    byte[] reply = [.. responses];
                    await UnderWriteGateAsync(ct => WriteWireAsync(reply, ct), token).ConfigureAwait(false);
                }
                if (data.Count > 0)
                {
                    // 满了就在这里等:泵不再读套接字,TCP 窗口把压力顶回对端。
                    await DeliverAsync([.. data], token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                       or ObjectDisposedException or SocketException or ChannelClosedException)
        {
            // 正常收尾路径:关标签、对端 RST、进程退出。
        }
        catch (Exception ex)
        {
            _log.Warn($"Telnet read pump stopped: {ex.Message}");
        }
        finally
        {
            _ = _output.Writer.TryComplete();
        }
    }
}
