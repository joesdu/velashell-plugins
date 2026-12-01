using System.Text;

namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>
/// 直接在一条隧道上说 HTTP/1.1,用于 Docker 那几个**劫持连接**的端点
/// (<c>/exec/{id}/start</c>、<c>/containers/{id}/attach</c>)。
/// <para>
/// 这些端点在响应头之后就把连接变成一条裸的双工管道,而 <see cref="HttpClient" />
/// 的模型是"请求发完才读响应" —— 它没有办法在同一条连接上边写 stdin 边读 stdout。
/// 既然我们本来就握着这条流,不如自己写这十几行,而不是去跟一个不为此设计的抽象较劲。
/// </para>
/// </summary>
internal static class DockerRawHttp
{
    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    /// <summary>
    /// 在 <paramref name="stream" /> 上发一条带 JSON 体的 POST,读完响应头后把流原样交回。
    /// </summary>
    /// <param name="stream">已连到 daemon 的双工流(调用后归本方法的调用方所有)。</param>
    /// <param name="path">请求路径。</param>
    /// <param name="jsonBody">请求体;为 null 表示没有体。</param>
    /// <param name="upgrade">是否带 <c>Upgrade: tcp</c>(exec/attach 要)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>状态码、响应头原文与"已经把头读完"的流(流正好停在响应体的第一个字节)。</returns>
    public static async Task<(int StatusCode, string ReasonPhrase, string Head, Stream Body)> PostAsync(
        Stream stream, string path, string? jsonBody, bool upgrade, CancellationToken cancellationToken)
    {
        byte[] body = jsonBody is null ? [] : Encoding.UTF8.GetBytes(jsonBody);
        StringBuilder request = new StringBuilder()
            .Append("POST ").Append(path).Append(" HTTP/1.1\r\n")
            .Append("Host: docker\r\n")
            .Append("User-Agent: VelaShell-DockerPanel\r\n")
            .Append("Content-Type: application/json\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n");
        if (upgrade)
        {
            _ = request.Append("Connection: Upgrade\r\nUpgrade: tcp\r\n");
        }
        _ = request.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return await ReadResponseHeadAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 一个字节一个字节地读到 <c>\r\n\r\n</c> 为止。
    /// </summary>
    /// <remarks>
    /// 刻意不做块读:响应头之后紧跟着的就是要交给调用方的裸数据,多读一个字节
    /// 就得自己补回去。头很短(几百字节),这点系统调用换来的是零缓冲复杂度。
    /// </remarks>
    private static async Task<(int, string, string, Stream)> ReadResponseHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var head = new List<byte>(512);
        byte[] one = new byte[1];
        int matched = 0;
        while (matched < HeaderTerminator.Length)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new DockerApiException(System.Net.HttpStatusCode.BadGateway,
                    "daemon 在返回响应头之前就把连接关掉了。");
            }
            head.Add(one[0]);
            matched = one[0] == HeaderTerminator[matched] ? matched + 1 : one[0] == HeaderTerminator[0] ? 1 : 0;
        }
        string text = Encoding.ASCII.GetString([.. head]);
        string statusLine = text[..text.IndexOf('\r')];
        string[] parts = statusLine.Split(' ', 3);
        int status = parts.Length > 1 && int.TryParse(parts[1], out int code) ? code : 0;
        string reason = parts.Length > 2 ? parts[2] : "";
        return (status, reason, text, stream);
    }

    /// <summary>错误响应体最多读这么多 —— 只为拿到 daemon 那句 message。</summary>
    private const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>
    /// 非 2xx 时把响应体读出来,翻成 daemon 的原话。
    /// <para>
    /// 只报 "HTTP 409 Conflict" 等于把最有用的那句 "container ... is not running" 扔了。
    /// 按 <c>Content-Length</c> / <c>chunked</c> 读,最多 64 KB;读不出来就退回状态行。
    /// </para>
    /// </summary>
    public static async Task<string> ReadErrorMessageAsync(int status, string reason, string head, Stream body,
        CancellationToken cancellationToken)
    {
        string text = "";
        // 错误体很短;给它几秒,读不完就算了。超时靠释放流来打断 —— 隧道流的 ReadAsync
        // 不一定理会取消令牌,而这条流在出错路径上本来就要被扔掉。
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        using (cts.Token.Register(body.Dispose))
        {
            try
            {
                byte[] bytes = await ReadBodyAsync(head, body, cts.Token).ConfigureAwait(false);
                text = Encoding.UTF8.GetString(bytes);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // 连错误体都读不回来时,至少还有状态行可报。
            }
        }
        return DockerJson.TryDeserialize<DockerErrorBody>(text)?.Message
               ?? (text.Trim() is { Length: > 0 } trimmed ? trimmed : $"HTTP {status} {reason}");
    }

    private static async Task<byte[]> ReadBodyAsync(string head, Stream body, CancellationToken cancellationToken)
    {
        string? contentLength = HeaderValue(head, "Content-Length");
        if (contentLength is not null && long.TryParse(contentLength, out long length))
        {
            byte[] buffer = new byte[(int)Math.Clamp(length, 0, MaxErrorBodyBytes)];
            int read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                                 .ConfigureAwait(false);
            return buffer[..read];
        }
        if (HeaderValue(head, "Transfer-Encoding") is { } encoding
            && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var output = new MemoryStream();
            while (output.Length < MaxErrorBodyBytes)
            {
                string? sizeLine = await ReadLineAsync(body, cancellationToken).ConfigureAwait(false);
                if (sizeLine is null)
                {
                    break;
                }
                int semicolon = sizeLine.IndexOf(';');
                string hex = (semicolon >= 0 ? sizeLine[..semicolon] : sizeLine).Trim();
                if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int size) || size <= 0)
                {
                    break;
                }
                byte[] chunk = new byte[Math.Min(size, MaxErrorBodyBytes)];
                int read = await body.ReadAtLeastAsync(chunk, chunk.Length, throwOnEndOfStream: false, cancellationToken)
                                     .ConfigureAwait(false);
                output.Write(chunk, 0, read);
                if (read < chunk.Length || size > chunk.Length)
                {
                    break;
                }
                _ = await ReadLineAsync(body, cancellationToken).ConfigureAwait(false);
            }
            return output.ToArray();
        }
        // 既无长度也非分块:按 HTTP/1.1 是读到连接关闭。错误响应很短,封顶读就行。
        byte[] rest = new byte[MaxErrorBodyBytes];
        int got = await body.ReadAtLeastAsync(rest, rest.Length, throwOnEndOfStream: false, cancellationToken)
                            .ConfigureAwait(false);
        return rest[..got];
    }

    /// <summary>从响应头原文里取一个头的值(不区分大小写);没有返回 null。</summary>
    internal static string? HeaderValue(string head, string name)
    {
        foreach (string line in head.Split("\r\n"))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line.AsSpan(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }
        return null;
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var line = new List<byte>(16);
        byte[] one = new byte[1];
        while (line.Count < 1024)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return line.Count == 0 ? null : Encoding.ASCII.GetString([.. line]);
            }
            if (one[0] == (byte)'\n')
            {
                break;
            }
            if (one[0] != (byte)'\r')
            {
                line.Add(one[0]);
            }
        }
        return Encoding.ASCII.GetString([.. line]);
    }
}
