using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>
/// Docker Engine API 客户端。一个实例对应一个端点(一台机器上的一个 daemon)。
/// <para>
/// 传输是可换的:<see cref="IDockerTransport" /> 给出一条双工流,
/// <see cref="SocketsHttpHandler.ConnectCallback" /> 把它接进 <see cref="HttpClient" /> ——
/// 于是"经 SSH 隧道连远端 socket"与"连本机命名管道"在这一层之上完全一样。
/// </para>
/// <para>
/// <b>不带 API 版本前缀。</b> Docker 对未带版本的路径按 daemon 当前版本处理,
/// 而钉一个版本号意味着每次 Docker 升级都要跟着改一次,还会在旧 daemon 上直接 400。
/// 面板改为把 daemon 报的 <c>ApiVersion</c> 显示在状态栏,让用户知道自己在跟谁说话。
/// </para>
/// </summary>
public sealed partial class DockerClient : IAsyncDisposable
{
    /// <summary>一次性请求的默认时限。流式请求不受它约束。</summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// "不设时限,只认取消令牌"。传给请求原语的 <c>timeout</c> 参数时,
    /// 请求同时改走长连接池(见下面的连接预算)—— 一条要跑几分钟的 prune
    /// 不该占着短请求池里的一个位子。
    /// </summary>
    internal static readonly TimeSpan NoTimeout = Timeout.InfiniteTimeSpan;

    // ─────────────────────────── 连接预算 ───────────────────────────
    //
    // 隧道配额是**每插件 16 条**(宿主强制,超了 ConnectAsync 直接失败)。分三块:
    //
    //   短请求池   RequestConnections    = 4   列表、inspect、启停、统计快照 ……
    //   长连接池   LongLivedConnections  = 10  事件流 1 + 详情统计流 1
    //                                          + 跟随日志 MaxFollowStreams(6)
    //                                          + 传输 2(拉取 / 推送 / 导入导出 / 整包下载、慢请求)
    //   直连       16 − 4 − 10           = 2   exec 劫持连接(控制台一条 + ls / which 之类一条)
    //
    // 以前两类共用一个 6 条的池:事件流 + 统计流 + 几条跟随日志一占满,
    // 多出来的日志源永远开不起来,普通请求排队排到 30 秒超时、被报成"daemon 连不上"。
    // 分池之后,长连接再多也只在自己那一池里排队,短请求永远有位子。

    /// <summary>
    /// 同时跟随(<c>follow=1</c>)的日志源上限。界面必须按它封顶 ——
    /// 超出的那几条会在长连接池里排队,表现为"加了日志源但一直没有输出"。
    /// </summary>
    public const int MaxFollowStreams = 6;

    /// <summary>短请求池的连接数。</summary>
    private const int RequestConnections = 4;

    /// <summary>长连接池的连接数:事件 1 + 统计 1 + 跟随日志 + 传输 2。</summary>
    private const int LongLivedConnections = 1 + 1 + MaxFollowStreams + 2;

    /// <summary>每插件的隧道配额(宿主规定)。</summary>
    internal const int TunnelQuota = 16;

    /// <summary>留给 exec 劫持连接(不经连接池)的条数。</summary>
    internal const int DirectConnections = TunnelQuota - RequestConnections - LongLivedConnections;

    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _http;
    private readonly SocketsHttpHandler _streamHandler;
    private readonly HttpClient _streamHttp;
    private bool _disposed;

    /// <summary>按端点建一个客户端。</summary>
    public DockerClient(DockerEndpoint endpoint, IDockerTransport transport)
    {
        Endpoint = endpoint;
        Transport = transport;
        // 两个池子各管各的连接数(见上面的连接预算)。
        _handler = CreateHandler(transport, RequestConnections);
        _http = CreateClient(_handler);
        _streamHandler = CreateHandler(transport, LongLivedConnections);
        _streamHttp = CreateClient(_streamHandler);
    }

    private static SocketsHttpHandler CreateHandler(IDockerTransport transport, int maxConnections) => new()
    {
        ConnectCallback = async (_, ct) => await transport.ConnectAsync(ct).ConfigureAwait(false),
        MaxConnectionsPerServer = maxConnections,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        // 隧道自己会随 SSH 会话一起断,不需要再叠一层生存期轮转。
        PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    };

    private static HttpClient CreateClient(SocketsHttpHandler handler)
    {
        var http = new HttpClient(handler, disposeHandler: false)
        {
            // 主机名是给 Host 头凑数的:对面是一个 socket,不看它。
            BaseAddress = new Uri("http://docker/"),
            // 总时限交给每次调用的取消令牌 —— HttpClient.Timeout 会把流式请求一并掐掉。
            Timeout = Timeout.InfiniteTimeSpan
        };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    /// <summary>这个客户端连的是哪个端点。</summary>
    public DockerEndpoint Endpoint { get; }

    /// <summary>底层传输(exec 之类要绕开 <see cref="HttpClient" /> 的地方直接用它)。</summary>
    public IDockerTransport Transport { get; }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;
        _http.Dispose();
        _handler.Dispose();
        _streamHttp.Dispose();
        _streamHandler.Dispose();
        return ValueTask.CompletedTask;
    }

    // ─────────────────────────── 请求原语 ───────────────────────────

    /// <summary>拼一条查询串;值为 null 的项跳过。</summary>
    internal static string Query(params (string Key, string? Value)[] items)
    {
        var sb = new StringBuilder();
        foreach ((string? key, string? value) in items)
        {
            if (value is null)
            {
                continue;
            }
            _ = sb.Append(sb.Length == 0 ? '?' : '&')
              .Append(Uri.EscapeDataString(key))
              .Append('=')
              .Append(Uri.EscapeDataString(value));
        }
        return sb.ToString();
    }

    /// <summary>把一组 filters 编码成 Docker 要的那种 JSON 查询参数。</summary>
    internal static string? Filters(params (string Key, string Value)[] items)
    {
        if (items.Length == 0)
        {
            return null;
        }
        var map = new Dictionary<string, string[]>();
        foreach (IGrouping<string, (string Key, string Value)> group in items.GroupBy(static i => i.Key))
        {
            map[group.Key] = [.. group.Select(static g => g.Value)];
        }
        return JsonSerializer.Serialize(map, DockerJson.Options);
    }

    /// <summary>GET 一段 JSON 并反序列化。</summary>
    internal Task<T> GetJsonAsync<T>(string path, CancellationToken cancellationToken) =>
        GetJsonAsync<T>(path, DefaultTimeout, cancellationToken);

    /// <summary>GET 一段 JSON 并反序列化,自定时限(<see cref="NoTimeout" /> = 只认取消令牌)。</summary>
    internal async Task<T> GetJsonAsync<T>(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, path, null, cancellationToken, timeout).ConfigureAwait(false);
        return await ReadJsonAsync<T>(response, path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>GET 一段原始文本(inspect 的完整 JSON 直接给界面看)。</summary>
    /// <remarks>
    /// 非 2xx 一样翻成异常 —— 否则 <c>{"message":"No such container"}</c> 会被当成
    /// inspect 结果摆进详情页,统计快照会把错误体解成一份全零的统计。
    /// </remarks>
    internal async Task<string> GetStringAsync(string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>POST,不关心响应体。</summary>
    internal async Task PostAsync(string path, object? body = null, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Post, path, JsonBody(body), cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>POST 并反序列化响应。</summary>
    internal Task<T> PostJsonAsync<T>(string path, object? body = null, CancellationToken cancellationToken = default) =>
        PostJsonAsync<T>(path, body, DefaultTimeout, cancellationToken);

    /// <summary>POST 并反序列化响应,自定时限(<see cref="NoTimeout" /> = 只认取消令牌)。</summary>
    internal async Task<T> PostJsonAsync<T>(string path, object? body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Post, path, JsonBody(body), cancellationToken, timeout).ConfigureAwait(false);
        return await ReadJsonAsync<T>(response, path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>DELETE,不关心响应体。</summary>
    internal async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Delete, path, null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>DELETE 并反序列化响应。</summary>
    internal async Task<T> DeleteJsonAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await SendAsync(HttpMethod.Delete, path, null, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<T>(response, path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 发一条**流式**请求:响应头一到就返回,响应体留着慢慢读。
    /// 调用方负责释放返回的 <see cref="HttpResponseMessage" />。
    /// </summary>
    /// <param name="method">方法。</param>
    /// <param name="path">路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="longLived">
    /// 是否长连接(事件、跟随日志、统计流、大传输)。长连接走自己的池子,
    /// 不占短请求的位子;读一个 2 MB 以内的文件这种"流式但很快"的请求传 false。
    /// </param>
    internal async Task<HttpResponseMessage> OpenStreamAsync(HttpMethod method, string path,
        CancellationToken cancellationToken, bool longLived = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var request = new HttpRequestMessage(method, path);
        HttpResponseMessage response;
        try
        {
            response = await (longLived ? _streamHttp : _http)
                             .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Unreachable(ex);
        }
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response.Dispose();
            }
        }
        return response;
    }

    private static JsonContent? JsonBody(object? body) => body is null ? null : JsonContent.Create(body, options: DockerJson.Options);

    /// <param name="method">方法。</param>
    /// <param name="path">路径。</param>
    /// <param name="content">请求体。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="timeout">
    /// 时限;null 用 <see cref="DefaultTimeout" />。<see cref="NoTimeout" /> 表示只认取消令牌,
    /// 并改走长连接池 —— <c>system df</c>、各种 prune、commit、wait 在大机器上要跑几分钟,
    /// 30 秒一到就报"daemon 没有响应",而 daemon 其实还在干活。
    /// </param>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TimeSpan limit = timeout ?? DefaultTimeout;
        bool unbounded = limit == NoTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!unbounded)
        {
            cts.CancelAfter(limit);
        }
        using var request = new HttpRequestMessage(method, path) { Content = content };
        try
        {
            return await (unbounded ? _streamHttp : _http)
                         .SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DockerUnreachableException(
                $"请求 {path} 超过 {limit.TotalSeconds:0} 秒没有响应。", DockerUnreachableReason.Unknown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Unreachable(ex);
        }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
        T? value = await response.Content.ReadFromJsonAsync<T>(DockerJson.Options, cancellationToken).ConfigureAwait(false);
        return value ?? throw new DockerApiException(response.StatusCode, "daemon 返回了空响应体。", path);
    }

    /// <summary>
    /// 把非 2xx 翻成带 daemon 原话的异常。
    /// <para>
    /// 状态码只给粗分类,真正能指导用户下一步的是响应体里的 <c>message</c> ——
    /// "port is already allocated" 有可操作性,"HTTP 409" 没有。
    /// </para>
    /// </summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        string body = "";
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 连错误响应体都读不回来时,至少还有状态码可报。
        }
        string message = DockerJson.TryDeserialize<DockerErrorBody>(body)?.Message
                         ?? (body.Length > 0 ? body.Trim() : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        throw new DockerApiException(response.StatusCode, message, path);
    }

    /// <summary>
    /// 把"连不上"翻成一句能指导下一步的话。
    /// <para>
    /// 这里刻意按**出路**分类而不是按异常类型:socket 不存在要去装 Docker,
    /// 权限不足要去加 docker 组 —— 给一个统一的"连接失败"等于把用户扔在原地。
    /// </para>
    /// </summary>
    private DockerUnreachableException Unreachable(Exception ex)
    {
        string text = Flatten(ex);
        // 权限先判:它是明说的,而下面那组"通道开不起来"是笼统的 ——
        // 一条同时带着两者的消息,按"没权限"处理才对得上用户要做的事。
        DockerUnreachableReason reason =
            text.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("EACCES", StringComparison.OrdinalIgnoreCase)
                ? DockerUnreachableReason.PermissionDenied
                // sshd 开不起到 socket 的通道时只回一句笼统的失败,不区分"不存在"与"没权限"。
                // 归到"找不到 socket"这一档:它给的出路(去终端 ls 一下、换条路径)对两种情形都成立。
                // 注意 SDK 报的是 ConnectFailed —— 中间没有空格,只匹配 "connect failed" 会漏掉。
                : text.Contains("no such file", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("connect failed", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("connectfailed", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("open failed", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("ENOENT", StringComparison.OrdinalIgnoreCase)
                    ? DockerUnreachableReason.SocketMissing
                    : ex is NotSupportedException
                        ? DockerUnreachableReason.TunnelUnsupported
                        : text.Contains("session", StringComparison.OrdinalIgnoreCase) &&
                          text.Contains("not found", StringComparison.OrdinalIgnoreCase)
                            ? DockerUnreachableReason.SessionUnavailable
                            : DockerUnreachableReason.Unknown;
        string message = reason switch
        {
            DockerUnreachableReason.SocketMissing =>
                $"连不上 {Transport.Description}:打不开到它的通道。远端可能没装 Docker、daemon 没在跑,或者这条路径不对。",
            DockerUnreachableReason.PermissionDenied =>
                $"没有 {Transport.Description} 的读写权限。把账号加进 docker 组,或改用一个有权限的账号。",
            DockerUnreachableReason.TunnelUnsupported =>
                "当前宿主不支持远程隧道(插件被装载为隔离进程)。Docker 面板需要 hostMode = inProcess。",
            DockerUnreachableReason.SessionUnavailable =>
                "这条 SSH 会话已经断开了。重新连上之后再打开面板。",
            _ => $"连不上 {Transport.Description}:{text}"
        };
        return new(message, reason, ex);
    }

    private static string Flatten(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (sb.Length > 0)
            {
                _ = sb.Append(" → ");
            }
            _ = sb.Append(current.Message);
        }
        return sb.ToString();
    }

    // ─────────────────────────── 探测 ───────────────────────────

    /// <summary>
    /// 探一下这个端点通不通。通了返回 daemon 的版本信息;不通抛
    /// <see cref="DockerUnreachableException" />(带分类与出路)。
    /// </summary>
    public async Task<SystemVersion> PingAsync(CancellationToken cancellationToken = default)
    {
        SystemVersion version = await GetJsonAsync<SystemVersion>("/version", cancellationToken).ConfigureAwait(false);
        return version;
    }
}
