using System.Net;
using System.Net.Sockets;
using System.Text;
using VelaShell.PluginSdk.Protocols;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Telnet.Tests;

/// <summary>
/// 会话级测试:跑在真实的环回 TCP 之上(<see cref="TcpListener" />),
/// 不是把套接字替换成替身 —— Telnet 的问题多半出在"线上真实字节"这一层
/// (协商时序、IAC 边界、写侧交织),对着内存替身跑等于没测。
/// </summary>
[TestClass]
public sealed class TelnetSessionTests
{
    /// <summary>MSTest 注入。用它的 CancellationToken 串起会话写入 —— 用例超时(见 velashell.runsettings)时
    /// 挂起的写会被一并取消,而不是让测试主机吊在那儿等到整轮超时。</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>一台只说 Telnet 的迷你服务端:接一个连接,原样记录收到的字节,按需回写。</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly TaskCompletionSource<TcpClient> _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte> _received = [];
        private readonly Lock _gate = new();
        private TcpClient? _client;
        private NetworkStream? _stream;

        public LoopbackServer()
        {
            _listener = new(IPAddress.Loopback, 0);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                _client = client;
                _stream = client.GetStream();
                _ = _accepted.TrySetResult(client);
                byte[] buffer = new byte[4096];
                try
                {
                    while (true)
                    {
                        int read = await _stream.ReadAsync(buffer).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }
                        lock (_gate)
                        {
                            _received.AddRange(buffer.AsSpan(0, read).ToArray());
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
                {
                    // 客户端关闭:正常收尾。
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async Task WaitForClientAsync() => await _accepted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        public byte[] Received
        {
            get
            {
                lock (_gate)
                {
                    return [.. _received];
                }
            }
        }

        public async Task SendAsync(params byte[] bytes)
        {
            _ = await _accepted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await _stream!.WriteAsync(bytes).ConfigureAwait(false);
            await _stream.FlushAsync().ConfigureAwait(false);
        }

        /// <summary>等到服务端收到的字节里出现某个子序列(协商是异步的,不能靠 sleep 赌)。</summary>
        /// <param name="needle">要等的字节序列。</param>
        /// <param name="because">等不到时的失败说明。</param>
        /// <param name="occurrences">
        /// 要等到第几次出现,默认 1。
        /// **需要它的场合不是假想的**:客户端的初始握手里本来就带着 IAC DO ECHO
        /// (<c>BuildInitialRequests</c> 主动请求过对端回显)。"等对端 WILL ECHO 之后的
        /// DO ECHO"若只等第一次出现,会被握手里那一份**立刻**满足 —— 断言变成空的,
        /// 用例转而赌"读泵此刻已经处理完 WILL",在 CI 上偶发失败(2026-08-22 撞上)。
        /// 用次数而不是"从某个偏移之后找",是因为取偏移那一刻握手不一定已经到齐,
        /// 那样只是把同一个时序假设挪了个地方。
        /// </param>
        public async Task WaitForBytesAsync(byte[] needle, string because, int occurrences = 1)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (CountOf(Received, needle) >= occurrences)
                {
                    return;
                }
                await Task.Delay(15).ConfigureAwait(false);
            }
            Assert.Fail($"{because};实际收到:{BitConverter.ToString(Received)}");
        }

        /// <summary>子序列出现的次数(不重叠计数,协商字节里不会有自重叠的模式)。</summary>
        public static int CountOf(byte[] haystack, byte[] needle)
        {
            int count = 0;
            for (int index = 0; index + needle.Length <= haystack.Length;)
            {
                if (haystack.AsSpan(index, needle.Length).SequenceEqual(needle))
                {
                    count++;
                    index += needle.Length;
                    continue;
                }
                index++;
            }
            return count;
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            _listener.Stop();
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }

    private static async Task<IProtocolTerminalSession> ConnectAsync(
        LoopbackServer server,
        Dictionary<string, string>? settings = null,
        Func<string, int, Stream>? network = null)
    {
        var context = new TestPluginContext { PluginId = "velashell.telnet" };
        // 宿主的出站拨号在测试里就是一条真实的环回连接:会话行为照旧跑在真实 TCP 上。
        context.FakeNetwork.Handler = network ?? (static (host, port) => new TcpClient(host, port) { NoDelay = true }.GetStream());
        var terminal = new TelnetTerminal(context);
        var request = new ProtocolConnectRequest
        {
            Host = "127.0.0.1",
            Port = server.Port,
            Settings = settings ?? [with(StringComparer.Ordinal)]
        };
        return await terminal.ConnectAsync(request, new("xterm-256color", 120, 32), CancellationToken.None);
    }

    private static async Task<string> ReadTextAsync(IProtocolTerminalSession session, int expectedLength)
    {
        var text = new StringBuilder();
        byte[] buffer = new byte[256];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (text.Length < expectedLength)
        {
            int read = await session.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                break;
            }
            _ = text.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        return text.ToString();
    }

    [TestMethod]
    public async Task Connect_SendsInitialNegotiation_AndAnswersTerminalTypeAndNaws()
    {
        await using var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();

        // 连上就该主动发出第一批协商(而不是等对端先开口 —— 有的设备一直不开口)。
        await server.WaitForBytesAsync([255, 251, 24], "连接后应主动 WILL TERMINAL-TYPE");
        await server.WaitForBytesAsync([255, 251, 31], "连接后应主动 WILL NAWS");

        // 对端 DO NAWS → 立刻回 WILL + 当前尺寸(120x32)。
        await server.SendAsync(255, 253, 31);
        await server.WaitForBytesAsync([255, 250, 31, 0, 120, 0, 32, 255, 240], "DO NAWS 后应立即上报当前窗口尺寸");

        // 对端 DO TERMINAL-TYPE 然后 SEND → 回 IS xterm-256color。
        await server.SendAsync(255, 253, 24);
        await server.SendAsync(255, 250, 24, 1, 255, 240);
        byte[] expected = [255, 250, 24, 0, .. Encoding.ASCII.GetBytes("xterm-256color"), 255, 240];
        await server.WaitForBytesAsync(expected, "TERMINAL-TYPE SEND 应回 IS <term>");
    }

    [TestMethod]
    public async Task Read_StripsProtocolBytes_AndRestoresDoubledIac()
    {
        await using var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();

        // 协商字节夹在数据中间:必须被吃掉,而 IAC IAC 还原成一个 0xFF。
        await server.SendAsync((byte)'h', 255, 251, 3, (byte)'i', 255, 255, (byte)'!');
        byte[] buffer = new byte[16];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new List<byte>();
        while (received.Count < 4)
        {
            int read = await session.ReadAsync(buffer, timeout.Token);
            Assert.IsGreaterThan(0, read);
            received.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        Assert.AreSequenceEqual(new byte[] { (byte)'h', (byte)'i', 0xFF, (byte)'!' }, [.. received]);
    }

    [TestMethod]
    public async Task Write_WithoutRemoteEcho_EchoesLocally_SoTypingIsNeverInvisible()
    {
        await using var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();

        await session.WriteAsync(Encoding.ASCII.GetBytes("ls"), TestContext.CancellationToken);
        Assert.AreEqual("ls", await ReadTextAsync(session, 2), "对端未接管回显时,输入必须由本地回显出来。");
        await server.WaitForBytesAsync(Encoding.ASCII.GetBytes("ls"), "输入仍要真的发到线上");
    }

    [TestMethod]
    public async Task Write_AfterServerTakesOverEcho_DoesNotEchoLocally()
    {
        await using var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();

        // 对端 WILL ECHO 之后本地不能再回显,否则用户看到的是双份字符("llss")。
        //
        // 这个 WILL 是对握手里 DO ECHO 的确认(RFC 1143),客户端不会再应答,没有线上字节可等。
        // 改用紧跟在它后面的一个数据字节同步:泵对同一块数据先做协商、再把净数据交出去,
        // 读到 'Z' 即意味着 RemoteEcho 已翻转、本地回显已关,下面的写入不会再被本地回显。
        await server.SendAsync(255, 251, 1, (byte)'Z');
        string marker = await ReadTextAsync(session, 1);
        Assert.AreEqual("Z", marker);
        await session.WriteAsync(Encoding.ASCII.GetBytes("ls"), TestContext.CancellationToken);

        await server.SendAsync("X"u8.ToArray());
        Assert.AreEqual("X", await ReadTextAsync(session, 1), "读到的第一个字符应是对端的回显,而不是本地回显的 'l'。");
    }

    [TestMethod]
    public async Task Read_ReturnsZero_WhenTheServerClosesTheConnection()
    {
        // 掉线必须归一化成 EOF:宿主据此把标签置为"已断开、可重连",
        // 抛异常只会让读循环带着异常收尾。
        var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();
        await server.DisposeAsync();

        byte[] buffer = new byte[16];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int read = await session.ReadAsync(buffer, timeout.Token);
        Assert.AreEqual(0, read);
    }

    [TestMethod]
    public async Task EnterKey_IsRewrittenPerSettings_WhenBinaryIsRefused()
    {
        await using var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server, new(StringComparer.Ordinal)
        {
            [TelnetFields.Binary] = "false",
            [TelnetFields.EnterMode] = "crnul"
        });
        await server.WaitForClientAsync();
        await session.WriteAsync("\r"u8.ToArray(), TestContext.CancellationToken);
        await server.WaitForBytesAsync([0x0D, 0x00], "非 BINARY + CR NUL 模式下回车应发 CR NUL");
    }

    [TestMethod]
    public async Task LocalEcho_ShowsEnterAsANewLine_AndBackspaceAsAnErase()
    {
        // 原样回显的话:回车只回行首(对端的应答随即盖掉这一行),退格(DEL)屏幕上什么都不发生。
        await using var server = new LoopbackServer();
        await using IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();

        await session.WriteAsync("ab\x7f\r"u8.ToArray(), TestContext.CancellationToken);

        string echoed = await ReadTextAsync(session, 7);
        Assert.AreEqual("ab\b \b\r\n", echoed);
        await server.WaitForBytesAsync("ab\x7f\r"u8.ToArray(), "线上照发用户的原始按键");
    }

    [TestMethod]
    public async Task Output_AppliesBackpressure_InsteadOfBufferingWithoutLimit()
    {
        // 对端按网速吐数据、宿主暂时不读:泵必须停下来,让 TCP 窗口把压力顶回对端,
        // 而不是把几十 MB 全部收进内存。
        //
        // 量的是**会话从套接字读走了多少**,不是"对端的写完成没有":Windows 环回上一次大块 send
        // 在接收方停读之后照样会完成(实测 64MB),拿它当信号在 Windows 上永远是假阴性。
        const int total = 32 * 1024 * 1024;
        await using var server = new LoopbackServer();
        CountingStream? counted = null;
        await using IProtocolTerminalSession session = await ConnectAsync(server, network: (host, port) =>
            counted = new CountingStream(new TcpClient(host, port) { NoDelay = true }.GetStream()));
        await server.WaitForClientAsync();

        Task sending = server.SendAsync([.. Enumerable.Repeat((byte)'a', total)]);
        await Task.Delay(1000, TestContext.CancellationToken);
        long readBeforeDraining = counted!.BytesRead;
        // 输出通道上限约 1MB,再加上泵手里的一块:远小于 32MB。
        Assert.IsLessThan(4L * 1024 * 1024, readBeforeDraining, "宿主不读时,会话不该继续从套接字往内存里收");

        byte[] buffer = new byte[64 * 1024];
        long received = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (received < total)
        {
            int read = await session.ReadAsync(buffer, timeout.Token);
            Assert.IsGreaterThan(0, read);
            received += read;
        }
        await sending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Assert.AreEqual(total, received);
    }

    [TestMethod]
    public async Task Connect_CancelledWhileSendingTheHandshake_ClosesTheConnection()
    {
        // 连接已经建立、握手写到一半被取消:不关的话就是一条没人要的 TCP 连接一直挂着。
        var stream = new HangingStream();
        var context = new TestPluginContext { PluginId = "velashell.telnet" };
        context.FakeNetwork.Handler = (_, _) => stream;
        var terminal = new TelnetTerminal(context);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => terminal.ConnectAsync(
            new ProtocolConnectRequest { Host = "127.0.0.1", Port = 23 },
            new("xterm-256color", 80, 24),
            cancel.Token));

        Assert.IsTrue(stream.Disposed);
    }

    [TestMethod]
    public async Task WriteAndResize_AfterDispose_AreSilent()
    {
        await using var server = new LoopbackServer();
        IProtocolTerminalSession session = await ConnectAsync(server);
        await server.WaitForClientAsync();
        await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask());

        await session.WriteAsync("x"u8.ToArray(), TestContext.CancellationToken);
        await session.ResizeAsync(100, 40, TestContext.CancellationToken);
    }

    /// <summary>数一数被测会话从套接字读走了多少字节的透传流。</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        private long _read;

        public long BytesRead => Interlocked.Read(ref _read);

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _ = Interlocked.Add(ref _read, read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            _ = Interlocked.Add(ref _read, read);
            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>写入永远不完成(直到被取消)的流:模拟握手发到一半网络卡住。</summary>
    private sealed class HangingStream : Stream
    {
        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
