using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MongoDB.Driver;
using MongoDB.Driver.Core.Compression;
using VelaShell.Plugin.Mongo.Core;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.RemoteTunnel;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Testing;
using VelaShell.PluginSdk.Workspaces;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// 跳板与驱动设置:URI 形态经隧道、URI 选项不被表单默认值覆盖、跳板会话的竞态与断线重开、隧道下的证书主机名核对。不连服务器。
/// </summary>
[TestClass]
public sealed class TunnelSettingsTests
{
    private static WorkspaceConnectRequest Request(Dictionary<string, string> settings, string host, int port = 27017, string user = "", string password = "") =>
        new()
        {
            SessionId = "s",
            Host = host,
            Port = port,
            Username = user,
            Password = password,
            Settings = settings
        };

    [TestMethod]
    public void UriOverTunnel_KeepsTheUriAndDialsTheLocalEndpoint()
    {
        WorkspaceConnectRequest original = Request(new() { ["topology"] = "uri" },
            "mongodb://10.0.0.1:27017,10.0.0.2:27017/shop?replicaSet=rs0&authSource=ops", user: "ops", password: "secret");
        WorkspaceConnectRequest rewritten = SshTunnel.RewriteTo(original, 51872, new WorkspaceTunnelInfo("10.0.0.1", 27017, "bastion"));
        Assert.AreEqual(original.Host, rewritten.Host, "URI 形态的主机一栏是整条连接串,不能换成 127.0.0.1");
        Assert.AreEqual(51872, rewritten.Port);

        MongoClientSettings client = MongoConnection.BuildSettings(rewritten, MongoSettings.From(rewritten), null);
        Assert.HasCount(1, client.Servers);
        Assert.AreEqual("127.0.0.1", client.Servers.Single().Host);
        Assert.AreEqual(51872, client.Servers.Single().Port);
        Assert.IsTrue(client.DirectConnection);
        Assert.AreEqual("ops", client.Credential.Username);
        Assert.AreEqual("ops", client.Credential.Source, "URI 里的选项照用");
    }

    [TestMethod]
    public void HostListOverTunnel_RewritesTheHostToLoopback()
    {
        WorkspaceConnectRequest original = Request([], "10.20.3.21");
        WorkspaceConnectRequest rewritten = SshTunnel.RewriteTo(original, 40000, new WorkspaceTunnelInfo("10.20.3.21", 27017, "bastion"));
        Assert.AreEqual("127.0.0.1", rewritten.Host);
        MongoClientSettings client = MongoConnection.BuildSettings(rewritten, MongoSettings.From(rewritten), null);
        Assert.AreEqual("127.0.0.1:40000", $"{client.Servers.Single().Host}:{client.Servers.Single().Port}");
    }

    [TestMethod]
    public void SrvUriOverTunnel_IsRejectedNotSilentlyDirect()
    {
        WorkspaceConnectRequest original = Request(new() { ["topology"] = "uri" }, "mongodb+srv://cluster0.example.net/shop");
        Assert.IsTrue(MongoConnector.IsSrvUri(original.Host));
        WorkspaceConnectRequest rewritten = SshTunnel.RewriteTo(original, 40000, new WorkspaceTunnelInfo("cluster0.example.net", 27017, "bastion"));
        _ = Assert.Throws<NotSupportedException>(() => MongoConnection.BuildSettings(rewritten, MongoSettings.From(rewritten), null));
        _ = Assert.Throws<NotSupportedException>(() => SshTunnel.TargetOf(original, MongoSettings.From(original)));
    }

    [TestMethod]
    public void UriOptions_WinOverFormDefaults()
    {
        WorkspaceConnectRequest request = Request(new() { ["topology"] = "uri" },
            "mongodb://10.0.0.1:27017/?readPreference=secondary&appName=reporting&connectTimeoutMS=2500&serverSelectionTimeoutMS=4000&compressors=zlib");
        MongoClientSettings client = MongoConnection.BuildSettings(request, MongoSettings.From(request), null);
        Assert.AreEqual(ReadPreferenceMode.Secondary, client.ReadPreference.ReadPreferenceMode);
        Assert.AreEqual("reporting", client.ApplicationName);
        Assert.AreEqual(TimeSpan.FromMilliseconds(2500), client.ConnectTimeout);
        Assert.AreEqual(TimeSpan.FromMilliseconds(4000), client.ServerSelectionTimeout);
        Assert.HasCount(1, client.Compressors);
        Assert.AreEqual(CompressorType.Zlib, client.Compressors.Single().Type);
    }

    [TestMethod]
    public void UriOptions_ExplicitFormValuesStillOverride()
    {
        WorkspaceConnectRequest request = Request(new() { ["topology"] = "uri", ["readPreference"] = "nearest", ["appName"] = "mine", ["connectTimeout"] = "3000" },
            "mongodb://10.0.0.1:27017/?readPreference=secondary&appName=reporting&connectTimeoutMS=2500");
        MongoClientSettings client = MongoConnection.BuildSettings(request, MongoSettings.From(request), null);
        Assert.AreEqual(ReadPreferenceMode.Nearest, client.ReadPreference.ReadPreferenceMode);
        Assert.AreEqual("mine", client.ApplicationName);
        Assert.AreEqual(TimeSpan.FromMilliseconds(3000), client.ConnectTimeout);
    }

    [TestMethod]
    public void UriWithoutOptions_GetsTheFormDefaults()
    {
        WorkspaceConnectRequest request = Request(new() { ["topology"] = "uri" }, "mongodb://10.0.0.1:27017/");
        MongoClientSettings client = MongoConnection.BuildSettings(request, MongoSettings.From(request), null);
        Assert.AreEqual("velashell", client.ApplicationName);
        Assert.AreEqual(TimeSpan.FromMilliseconds(10_000), client.ServerSelectionTimeout);
        Assert.HasCount(3, client.Compressors);
    }

    [TestMethod]
    public void HostList_KeepsFormValues()
    {
        WorkspaceConnectRequest request = Request(new() { ["readPreference"] = "secondaryPreferred" }, "10.0.0.1");
        MongoClientSettings client = MongoConnection.BuildSettings(request, MongoSettings.From(request), null);
        Assert.AreEqual(ReadPreferenceMode.SecondaryPreferred, client.ReadPreference.ReadPreferenceMode);
        Assert.AreEqual("velashell", client.ApplicationName);
    }

    // ── 证书:隧道下的主机名 ──────────────────────────────────────────────

    private static X509Certificate2 Certificate(string dnsName)
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=" + dnsName, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        request.CertificateExtensions.Add(san.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    [TestMethod]
    public void TlsTrust_TunnelAcceptsTheNameMismatchOnlyWhenTheRealHostMatches()
    {
        using X509Certificate2 cert = Certificate("db.internal");
        Assert.IsTrue(new TlsTrust(null, "db.internal").Validate(cert, null, SslPolicyErrors.RemoteCertificateNameMismatch, null));
        var wrong = new TlsTrust(null, "evil.internal");
        Assert.IsFalse(wrong.Validate(cert, null, SslPolicyErrors.RemoteCertificateNameMismatch, null));
        Assert.AreEqual(SslPolicyErrors.RemoteCertificateNameMismatch, wrong.PolicyErrors);
        Assert.IsFalse(new TlsTrust(null).Validate(cert, null, SslPolicyErrors.RemoteCertificateNameMismatch, null), "不走隧道:名字不匹配照旧是错");
    }

    [TestMethod]
    public void TlsTrust_TunnelStillReportsChainErrorsAfterTheNameIsCleared()
    {
        using X509Certificate2 cert = Certificate("db.internal");
        var trust = new TlsTrust(null, "db.internal");
        Assert.IsFalse(trust.Validate(cert, null, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, null));
        Assert.AreEqual(SslPolicyErrors.RemoteCertificateChainErrors, trust.PolicyErrors, "名字那一条抹掉了,链的错误照报");
    }

    // ── 跳板会话:竞态与断线重开 ─────────────────────────────────────────

    /// <summary>可控的会话替身:OpenAsync 可以卡在一道闸门上,会话可以被"断掉"。</summary>
    private sealed class Sessions : ISessionsApi
    {
        private int _next;

        public Dictionary<string, SessionInfo> Live { get; } = [];

        public List<string> Closed { get; } = [];

        public int Opens { get; private set; }

        public TaskCompletionSource? Gate { get; set; }

        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SessionInfo>>([.. Live.Values]);

        public Task<SessionInfo?> GetAsync(string sessionId, CancellationToken cancellationToken) =>
            Task.FromResult(Live.TryGetValue(sessionId, out SessionInfo? s) ? s : null);

        public Task<IReadOnlyList<SavedSessionInfo>> ListSavedAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SavedSessionInfo>>([]);

        public async Task<SessionInfo> OpenAsync(string savedSessionId, SessionOpenOptions options, CancellationToken cancellationToken)
        {
            Opens++;
            string id = $"{savedSessionId}#{Interlocked.Increment(ref _next)}";
            if (Gate is { } gate)
            {
                await gate.Task.ConfigureAwait(false);
            }
            var session = new SessionInfo(id, "jump", 22, "u", SessionState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            lock (Live)
            {
                Live[id] = session;
            }
            return session;
        }

        public Task CloseAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            lock (Live)
            {
                Closed.Add(sessionId);
                _ = Live.Remove(sessionId);
            }
            return Task.CompletedTask;
        }
    }

    /// <summary>隧道替身:只有活着的会话开得出流。</summary>
    private sealed class Tunnels(Sessions sessions) : IRemoteTunnelApi
    {
        public List<string> Attempts { get; } = [];

        public int ActiveTunnels => 0;

        public Task<Stream> OpenUnixSocketAsync(string sessionId, string path, TunnelOptions? options, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Stream> OpenTcpAsync(string sessionId, string host, int port, TunnelOptions? options, CancellationToken cancellationToken)
        {
            Attempts.Add(sessionId);
            return sessions.Live.ContainsKey(sessionId)
                ? Task.FromResult<Stream>(new MemoryStream())
                : Task.FromException<Stream>(new InvalidOperationException("channel open failed: session closed"));
        }
    }

    private static string NewSavedId() => "jump-" + Guid.NewGuid().ToString("N");

    [TestMethod]
    public async Task JumpLease_RacedOpenClosesTheExtraSession()
    {
        var sessions = new Sessions { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var tunnels = new Tunnels(sessions);
        var log = new TestPluginContext().Log;
        string saved = NewSavedId();

        Task<SshJumpLease> first = SshJumpLease.AcquireAsync(sessions, tunnels, log, saved, "r", CancellationToken.None);
        Task<SshJumpLease> second = SshJumpLease.AcquireAsync(sessions, tunnels, log, saved, "r", CancellationToken.None);
        sessions.Gate.SetResult();
        SshJumpLease a = await first;
        SshJumpLease b = await second;

        Assert.AreEqual(2, sessions.Opens);
        Assert.AreEqual(a.SessionId, b.SessionId, "两份租约共用先到的那条");
        Assert.HasCount(1, sessions.Closed, "后到的那条要关掉,不能留在宿主里没人管");
        Assert.HasCount(1, sessions.Live);
        Assert.AreEqual(2, SshJumpLease.SharedCount(saved));

        await a.DisposeAsync();
        Assert.HasCount(1, sessions.Live, "还有一份租约,会话留着");
        await b.DisposeAsync();
        Assert.IsEmpty(sessions.Live);
        Assert.AreEqual(0, SshJumpLease.SharedCount(saved));
    }

    [TestMethod]
    public async Task JumpLease_DeadSessionIsReopenedAndTheStreamRetriedOnce()
    {
        var sessions = new Sessions();
        var tunnels = new Tunnels(sessions);
        string saved = NewSavedId();
        SshJumpLease lease = await SshJumpLease.AcquireAsync(sessions, tunnels, new TestPluginContext().Log, saved, "r", CancellationToken.None);
        string dead = lease.SessionId;
        _ = sessions.Live.Remove(dead);   // 跳板会话自己断了

        await using (Stream stream = await lease.OpenTcpAsync("10.0.0.1", 27017, CancellationToken.None))
        {
            Assert.IsNotNull(stream);
        }
        Assert.AreNotEqual(dead, lease.SessionId, "共用表里换成了新会话");
        Assert.AreEqual(2, sessions.Opens);
        Assert.HasCount(2, tunnels.Attempts);

        // 同一条跳板上新来的租约直接用新会话。
        SshJumpLease another = await SshJumpLease.AcquireAsync(sessions, tunnels, new TestPluginContext().Log, saved, "r", CancellationToken.None);
        Assert.AreEqual(lease.SessionId, another.SessionId);
        await another.DisposeAsync();
        await lease.DisposeAsync();
        Assert.IsEmpty(sessions.Live);
    }

    [TestMethod]
    public async Task JumpLease_TargetFailureOnALiveSessionDoesNotReopen()
    {
        var sessions = new Sessions();
        var tunnels = new FailingTunnels();
        string saved = NewSavedId();
        SshJumpLease lease = await SshJumpLease.AcquireAsync(sessions, tunnels, new TestPluginContext().Log, saved, "r", CancellationToken.None);
        _ = await Assert.ThrowsAsync<IOException>(() => lease.OpenTcpAsync("10.0.0.1", 27017, CancellationToken.None));
        Assert.AreEqual(1, sessions.Opens, "会话还活着:目标拒连不是重开的理由");
        await lease.DisposeAsync();
    }

    private sealed class FailingTunnels : IRemoteTunnelApi
    {
        public int ActiveTunnels => 0;

        public Task<Stream> OpenUnixSocketAsync(string sessionId, string path, TunnelOptions? options, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Stream> OpenTcpAsync(string sessionId, string host, int port, TunnelOptions? options, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new IOException("connection refused"));
    }

    [TestMethod]
    public async Task JumpLease_SessionNotFoundCountsAsGone()
    {
        var sessions = new Sessions();
        var tunnels = new NotFoundOnceTunnels();
        string saved = NewSavedId();
        SshJumpLease lease = await SshJumpLease.AcquireAsync(sessions, tunnels, new TestPluginContext().Log, saved, "r", CancellationToken.None);
        await using (Stream stream = await lease.OpenTcpAsync("h", 1, CancellationToken.None))
        {
            Assert.IsNotNull(stream);
        }
        Assert.AreEqual(2, sessions.Opens);
        await lease.DisposeAsync();
    }

    private sealed class NotFoundOnceTunnels : IRemoteTunnelApi
    {
        private int _calls;

        public int ActiveTunnels => 0;

        public Task<Stream> OpenUnixSocketAsync(string sessionId, string path, TunnelOptions? options, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Stream> OpenTcpAsync(string sessionId, string host, int port, TunnelOptions? options, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromException<Stream>(new PluginSessionNotFoundException(sessionId))
                : Task.FromResult<Stream>(new MemoryStream());
    }
}
