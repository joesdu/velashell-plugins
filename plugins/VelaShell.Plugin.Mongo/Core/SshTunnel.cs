using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Logging;
using VelaShell.PluginSdk.RemoteTunnel;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Workspaces;

namespace VelaShell.Plugin.Mongo.Core;

/// <summary>
/// 经 SSH 跳板的一条转发:本机一个回环端口 ↔ 跳板机上开到目标的 TCP 流。
/// 驱动只认 TCP 端点,所以给它一个本地端口,每接进一条连接就在跳板机上开一条流对接。
/// </summary>
internal interface IMongoTunnel : IAsyncDisposable
{
    /// <summary>跳板的显示名(已保存的 SSH 连接名)。</summary>
    string JumpName { get; }

    /// <summary>本机回环上的转发端口。</summary>
    int LocalPort { get; }

    /// <summary>目标(跳板机看到的 host:port)。</summary>
    string Target { get; }

    /// <summary>在跳板机上敲一下目标端口(开一条流再关掉),返回耗时。不通就抛。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>毫秒。</returns>
    Task<int> CheckTargetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 把请求改写成连本地端点(<see cref="WorkspaceConnectRequest.Tunnel" /> 记下真实目标)。
    /// 本地端点 = 回环 + <see cref="WorkspaceConnectRequest.Port" />;主机列表形态的"主机"一栏改成回环,
    /// URI 形态的"主机"一栏是整条连接串,原样保留(见 <see cref="SshTunnel.RewriteTo" />)。
    /// </summary>
    /// <param name="request">原请求。</param>
    /// <returns>改写后的请求。</returns>
    WorkspaceConnectRequest Rewrite(WorkspaceConnectRequest request);
}

/// <summary>
/// 用宿主的 SSH 会话做跳板(<see cref="ISessionsApi.OpenAsync" /> + <see cref="IRemoteTunnelApi.OpenTcpAsync" />)。
/// 插件一行 SSH 代码都不写,也碰不到跳板机的凭据 —— 那条会话由宿主按用户已保存的配置去连。
/// </summary>
internal sealed class SshTunnel : IMongoTunnel
{
    private readonly IPluginContext _context;
    private readonly SshJumpLease _lease;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<int, (TcpClient Client, Stream? Remote)> _pumps = new();
    private readonly string _host;
    private readonly int _port;
    private int _nextPump;
    private int _disposed;

    private SshTunnel(IPluginContext context, SshJumpLease lease, string host, int port)
    {
        _context = context;
        _lease = lease;
        _host = host;
        _port = port;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    /// <inheritdoc />
    public string JumpName => _lease.Name;

    /// <inheritdoc />
    public int LocalPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <inheritdoc />
    public string Target => $"{_host}:{_port}";

    /// <summary>
    /// 开一条转发:先让宿主连上那条已保存的 SSH 会话(第一次会弹宿主的确认框,理由原样给用户看),
    /// 再在本机回环上起一个监听端口。
    /// </summary>
    /// <param name="context">插件上下文。</param>
    /// <param name="savedSessionId">已保存的 SSH 连接 id。</param>
    /// <param name="host">目标主机(跳板机看到的)。</param>
    /// <param name="port">目标端口。</param>
    /// <param name="reason">给用户看的理由。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>转发。</returns>
    public static async Task<SshTunnel> OpenAsync(
        IPluginContext context,
        string savedSessionId,
        string host,
        int port,
        string reason,
        CancellationToken cancellationToken)
    {
        SshJumpLease lease = await SshJumpLease.AcquireAsync(context.Sessions, context.RemoteTunnel, context.Log, savedSessionId, reason, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return new SshTunnel(context, lease, host, port);
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>请求要连的那台(跳板机看到的地址):主机列表是主机行;连接串是它的第一台。</summary>
    /// <param name="request">请求。</param>
    /// <param name="settings">设置。</param>
    /// <returns>主机与端口。</returns>
    public static (string Host, int Port) TargetOf(WorkspaceConnectRequest request, MongoSettings settings)
    {
        if (settings.Topology == MongoTopology.Uri)
        {
            var url = new MongoUrlBuilder(request.Host.Trim());
            if (url.Scheme == ConnectionStringScheme.MongoDBPlusSrv)
            {
                // SRV 连接串经 DNS 解析出一组成员,一条转发只通得到其中一台;SRV 记录里的名字本身也不是 mongod。
                throw new NotSupportedException("mongodb+srv:// cannot be forwarded through an SSH jump host.");
            }
            MongoServerAddress first = url.Servers.First();
            return (first.Host, first.Port);
        }
        return (request.Host.Trim(), request.Port);
    }

    /// <summary>"主机"一栏写的是整条连接串(URI 形态)。</summary>
    /// <param name="host">"主机"一栏。</param>
    /// <returns>是不是连接串。</returns>
    internal static bool IsUriHost(string host)
    {
        string trimmed = host.TrimStart();
        return trimmed.StartsWith("mongodb://", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("mongodb+srv://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 改写成连本地端点。URI 形态下"主机"一栏是整条连接串(库名、选项、凭据都在里面),**不能**换成 127.0.0.1 ——
    /// 那样 <see cref="MongoConnection.BuildSettings" /> 拿到的就不是连接串了;本地端点只记在 Port 上,
    /// 拼设置时解析原串再把服务器换成回环 + Port。
    /// </summary>
    /// <param name="request">原请求。</param>
    /// <param name="localPort">本机回环上的转发端口。</param>
    /// <param name="tunnel">真实目标与跳板名。</param>
    /// <returns>改写后的请求。</returns>
    internal static WorkspaceConnectRequest RewriteTo(WorkspaceConnectRequest request, int localPort, WorkspaceTunnelInfo tunnel) => request with
    {
        Host = IsUriHost(request.Host) ? request.Host : IPAddress.Loopback.ToString(),
        Port = localPort,
        Tunnel = tunnel
    };

    /// <inheritdoc />
    public async Task<int> CheckTargetAsync(CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        Stream stream = await _lease.OpenTcpAsync(_host, _port, cancellationToken).ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
        return (int)watch.ElapsedMilliseconds;
    }

    /// <inheritdoc />
    public WorkspaceConnectRequest Rewrite(WorkspaceConnectRequest request) =>
        RewriteTo(request, LocalPort, new WorkspaceTunnelInfo(_host, _port, JumpName));

    private async Task AcceptLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            client.NoDelay = true;
            int id = Interlocked.Increment(ref _nextPump);
            _pumps[id] = (client, null);
            _ = PumpAsync(id, client);
        }
    }

    /// <summary>一条本地连接 ↔ 一条跳板机上的流,两个方向各拷各的,任一边断了两边一起收。</summary>
    private async Task PumpAsync(int id, TcpClient client)
    {
        Stream? remote = null;
        try
        {
            remote = await _lease.OpenTcpAsync(_host, _port, _lifetime.Token).ConfigureAwait(false);
            _pumps[id] = (client, remote);
            NetworkStream local = client.GetStream();
            Task up = local.CopyToAsync(remote, _lifetime.Token);
            Task down = remote.CopyToAsync(local, _lifetime.Token);
            _ = await Task.WhenAny(up, down).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 跳板上开不出流(目标拒连、会话断了且重开失败):关掉本地这一头,驱动会当成一次普通的连接失败处理。
            if (!_lifetime.IsCancellationRequested)
            {
                _context.Log.Warn($"SSH forward to {Target} via {JumpName} failed: {ex.Message}");
            }
        }
        finally
        {
            _ = _pumps.TryRemove(id, out _);
            client.Dispose();
            if (remote is not null)
            {
                await remote.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        foreach ((TcpClient client, Stream? remote) in _pumps.Values)
        {
            client.Dispose();
            if (remote is not null)
            {
                await remote.DisposeAsync().ConfigureAwait(false);
            }
        }
        _pumps.Clear();
        _lifetime.Dispose();
        await _lease.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// 一条跳板会话的引用计数。几个 MongoDB 连接走同一台跳板时共用一条 SSH 会话,最后一个走了才关;
/// 而且只关**本插件开的**那条 —— 用户自己开着的终端会话宿主不让关(<see cref="ISessionsApi.CloseAsync" />),那就留着。
/// <para>
/// 跳板会话会自己断(网络抖、用户在宿主里关了它):共用表里记着的那个 SessionId 就成了死的。
/// <see cref="OpenTcpAsync" /> 开流失败且查实会话已不在时,就地重开一条、换掉共用表里的会话,再试一次 ——
/// 否则这条跳板上之后的每一次连接都会永远失败。
/// </para>
/// </summary>
internal sealed class SshJumpLease : IAsyncDisposable
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Shared> Open = [with(StringComparer.Ordinal)];

    private readonly ISessionsApi _sessions;
    private readonly IRemoteTunnelApi _tunnel;
    private readonly IPluginLogger _log;
    private readonly string _savedSessionId;
    private readonly Shared _shared;
    private int _disposed;

    private SshJumpLease(ISessionsApi sessions, IRemoteTunnelApi tunnel, IPluginLogger log, string savedSessionId, Shared shared)
    {
        _sessions = sessions;
        _tunnel = tunnel;
        _log = log;
        _savedSessionId = savedSessionId;
        _shared = shared;
    }

    /// <summary>当前用的会话 id(断线重开后会换)。</summary>
    public string SessionId => _shared.Session.SessionId;

    /// <summary>跳板的显示名。</summary>
    public string Name => _shared.Name;

    /// <summary>共用表里这条已保存连接的引用数;不在表里为 0(单测用)。</summary>
    /// <param name="savedSessionId">已保存的 SSH 连接 id。</param>
    /// <returns>引用数。</returns>
    internal static int SharedCount(string savedSessionId)
    {
        lock (Gate)
        {
            return Open.TryGetValue(savedSessionId, out Shared? shared) ? shared.Count : 0;
        }
    }

    /// <summary>取一份租约:表里已有就加计数,没有就请宿主开一条。</summary>
    /// <param name="sessions">会话能力。</param>
    /// <param name="tunnel">隧道能力。</param>
    /// <param name="log">日志。</param>
    /// <param name="savedSessionId">已保存的 SSH 连接 id。</param>
    /// <param name="reason">给用户看的理由。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>租约。</returns>
    public static async Task<SshJumpLease> AcquireAsync(
        ISessionsApi sessions,
        IRemoteTunnelApi tunnel,
        IPluginLogger log,
        string savedSessionId,
        string reason,
        CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (Open.TryGetValue(savedSessionId, out Shared? shared))
            {
                shared.Count++;
                return new SshJumpLease(sessions, tunnel, log, savedSessionId, shared);
            }
        }
        IReadOnlyList<SavedSessionInfo> saved = await sessions.ListSavedAsync(cancellationToken).ConfigureAwait(false);
        string name = saved.FirstOrDefault(s => s.SavedSessionId == savedSessionId)?.Name ?? savedSessionId;
        SessionInfo session = await sessions.OpenAsync(savedSessionId, new SessionOpenOptions(reason), cancellationToken).ConfigureAwait(false);
        Shared? winner = null;
        lock (Gate)
        {
            if (Open.TryGetValue(savedSessionId, out Shared? raced))
            {
                raced.Count++;
                winner = raced;
            }
            else
            {
                var fresh = new Shared(session, name, reason) { Count = 1 };
                Open[savedSessionId] = fresh;
                return new SshJumpLease(sessions, tunnel, log, savedSessionId, fresh);
            }
        }
        // 等宿主连的这段时间里已经有别的连接开好了同一条:用先到的那条,自己刚开的这条关掉 ——
        // 不关就是宿主里一条没人管的 SSH 会话。宿主复用了同一条会话(id 相同)时不能关,那是先到者在用的。
        if (!string.Equals(session.SessionId, winner.Session.SessionId, StringComparison.Ordinal))
        {
            await CloseQuietlyAsync(sessions, log, session.SessionId, name).ConfigureAwait(false);
        }
        return new SshJumpLease(sessions, tunnel, log, savedSessionId, winner);
    }

    /// <summary>
    /// 在跳板机上开一条到目标的流。失败且查实跳板会话已经不在(宿主说找不到、或状态是断开 / 出错)时,
    /// 重开一条会话换进共用表,再试一次;只重试这一次,第二次失败原样抛。
    /// </summary>
    /// <param name="host">目标主机(跳板机看到的)。</param>
    /// <param name="port">目标端口。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>双工流。</returns>
    public async Task<Stream> OpenTcpAsync(string host, int port, CancellationToken cancellationToken)
    {
        SessionInfo session = _shared.Session;
        try
        {
            return await _tunnel.OpenTcpAsync(session.SessionId, host, port, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            if (!await IsGoneAsync(session.SessionId, ex, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
            _log.Info($"SSH jump session '{Name}' is gone ({ex.Message}); reopening it.");
        }
        SessionInfo fresh = await ReopenAsync(session, cancellationToken).ConfigureAwait(false);
        return await _tunnel.OpenTcpAsync(fresh.SessionId, host, port, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsGoneAsync(string sessionId, Exception failure, CancellationToken cancellationToken)
    {
        if (failure is PluginSessionNotFoundException)
        {
            return true;
        }
        try
        {
            SessionInfo? now = await _sessions.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return now is null || now.State is SessionState.Disconnected or SessionState.Error;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // 连查都查不了:不猜,按原来的失败报。
            return false;
        }
    }

    /// <summary>重开跳板会话(同一时刻只开一条:几条泵同时发现会话断了,只有第一条去开,其余用它开好的)。</summary>
    private async Task<SessionInfo> ReopenAsync(SessionInfo stale, CancellationToken cancellationToken)
    {
        await _shared.ReopenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_shared.Closed, this);
            if (!string.Equals(_shared.Session.SessionId, stale.SessionId, StringComparison.Ordinal))
            {
                return _shared.Session;
            }
            SessionInfo fresh = await _sessions.OpenAsync(_savedSessionId, new SessionOpenOptions(_shared.Reason), cancellationToken).ConfigureAwait(false);
            bool closed;
            lock (Gate)
            {
                closed = _shared.Closed;
                if (!closed)
                {
                    _shared.Session = fresh;
                }
            }
            if (closed)
            {
                // 重开的这段时间里最后一个租约走了:新开的这条没人用,关掉。
                await CloseQuietlyAsync(_sessions, _log, fresh.SessionId, Name).ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(SshJumpLease));
            }
            return fresh;
        }
        finally
        {
            _ = _shared.ReopenGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        string sessionId;
        lock (Gate)
        {
            if (--_shared.Count > 0)
            {
                return;
            }
            _shared.Closed = true;
            sessionId = _shared.Session.SessionId;
            if (Open.TryGetValue(_savedSessionId, out Shared? current) && ReferenceEquals(current, _shared))
            {
                _ = Open.Remove(_savedSessionId);
            }
        }
        await CloseQuietlyAsync(_sessions, _log, sessionId, _shared.Name).ConfigureAwait(false);
    }

    private static async Task CloseQuietlyAsync(ISessionsApi sessions, IPluginLogger log, string sessionId, string name)
    {
        try
        {
            await sessions.CloseAsync(sessionId).ConfigureAwait(false);
        }
        catch (PluginPermissionDeniedException)
        {
            // 宿主复用了用户自己开着的那条会话:不归插件关。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.Warn($"Closing the SSH jump session '{name}' failed: {ex.Message}");
        }
    }

    private sealed class Shared(SessionInfo session, string name, string reason)
    {
        private volatile SessionInfo _session = session;

        public SessionInfo Session
        {
            get => _session;
            set => _session = value;
        }

        public string Name { get; } = name;

        public string Reason { get; } = reason;

        public int Count { get; set; }

        public bool Closed { get; set; }

        public SemaphoreSlim ReopenGate { get; } = new(1, 1);
    }
}
