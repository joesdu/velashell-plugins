using System.Net.Http.Headers;

namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>容器内的一个文件系统条目。</summary>
/// <param name="Name">名字(不含路径)。</param>
/// <param name="FullPath">绝对路径。</param>
/// <param name="IsDirectory">是否目录。</param>
/// <param name="IsSymlink">是否符号链接。</param>
/// <param name="Size">字节数;目录为 0。</param>
/// <param name="Mode">权限串,如 <c>-rw-r--r--</c>。</param>
/// <param name="Owner">属主与属组,如 <c>root root</c>。</param>
/// <param name="Modified">修改时间的原始文本。</param>
/// <param name="LinkTarget">符号链接的目标。</param>
public readonly record struct ContainerFileEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    bool IsSymlink,
    long Size,
    string Mode,
    string Owner,
    string Modified,
    string? LinkTarget);

/// <summary>容器内一个文件的属主与权限(取自 <c>/archive</c> 的 tar 头)。</summary>
/// <param name="Mode">权限位(含 setuid / setgid / sticky),如 <c>0755</c>。</param>
/// <param name="Uid">属主 uid。</param>
/// <param name="Gid">属组 gid。</param>
/// <param name="UserName">属主名(daemon 解包时只认数字 id,这里留着给界面看)。</param>
/// <param name="GroupName">属组名。</param>
public sealed record ContainerFileMetadata(int Mode, int Uid, int Gid, string? UserName = null, string? GroupName = null)
{
    /// <summary>新建文件的缺省值:0644、root:root。</summary>
    public static ContainerFileMetadata NewFile { get; } = new(TarUtil.DefaultFileMode, 0, 0);
}

/// <summary>从容器里读出来的一个文件。</summary>
/// <param name="Path">顺着符号链接解析之后的真实路径(写回时要写这里,而不是写链接本身)。</param>
/// <param name="Content">内容。</param>
/// <param name="Metadata">属主与权限。</param>
public sealed record ContainerFile(string Path, byte[] Content, ContainerFileMetadata Metadata);

public sealed partial class DockerClient
{
    /// <summary>读文件时最多顺着符号链接跳几次(防环)。</summary>
    public const int MaxSymlinkHops = 8;
    /// <summary>面板允许在线编辑的单文件上限。超过它的文件只给下载,不进编辑器。</summary>
    public const long MaxEditableFileBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 单文件上传上限。
    /// <para>
    /// 比编辑上限宽得多(配置文件之外还有证书、静态资源),但仍然有限:
    /// tar 打包是在内存里做的,而这条隧道跟事件流、日志流共用同一批 SSH 通道 ——
    /// 一个几百兆的上传会把它们一起饿死。真要搬大文件,scp 是对的工具。
    /// </para>
    /// </summary>
    public const long MaxUploadFileBytes = 64 * 1024 * 1024;

    /// <summary>
    /// 列出容器内某个目录。
    /// <para>
    /// Engine API **没有**列目录这个端点 —— <c>/archive</c> 只能整包取走,
    /// 拿一个 <c>/var/log</c> 下来可能是几个 G。所以这里走 exec 跑一条 <c>ls</c>,
    /// 只传目录条目本身,不传文件内容。
    /// </para>
    /// </summary>
    public async Task<ContainerFileEntry[]> ListDirectoryAsync(string containerId, string path,
        CancellationToken cancellationToken = default)
    {
        string target = string.IsNullOrWhiteSpace(path) ? "/" : path;
        ExecCapture result = await ExecCaptureAsync(containerId, ["/bin/sh", "-c", ListCommand(target)],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess && result.StandardOutput.Length == 0)
        {
            throw new DockerApiException(System.Net.HttpStatusCode.NotFound,
                result.StandardError.Length > 0 ? result.FailureText : $"列不出目录 {target}。");
        }
        List<ContainerFileEntry> entries = [];
        foreach (string raw in result.StandardOutput.Split('\n'))
        {
            if (ParseLsLine(raw, target) is { } entry)
            {
                entries.Add(entry);
            }
        }
        return [.. entries.OrderByDescending(static e => e.IsDirectory).ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// 列目录用的 shell 命令。
    /// <para>
    /// <b>按能力选命令,不按失败回退。</b> GNU ls 用 <c>--time-style=long-iso</c> 把时间列压成固定的
    /// 两段(<c>2026-08-21 09:12</c>),省得为不同 locale 各写一套解析;BusyBox(alpine 系镜像)
    /// 没有这个选项,用它默认的三段(<c>Aug 21 09:12</c> / <c>Aug 21  2025</c>)。
    /// 以前写成 <c>A || B</c>:BusyBox 上 A 必败、B 必跑,而 GNU 上 <c>-L</c> 碰到一个悬空链接
    /// 就退出 1 —— 两份列表一起打出来,每个条目出现两次。
    /// </para>
    /// <para>-A 排掉 . 与 ..。</para>
    /// </summary>
    internal static string ListCommand(string target)
    {
        string quoted = ShellQuote(target);
        return $"if ls --time-style=long-iso -d / >/dev/null 2>&1; then ls -lAL --time-style=long-iso -- {quoted}; " +
               $"else ls -lA -- {quoted}; fi";
    }

    /// <summary>
    /// 解一行 <c>ls -lA</c>。解不动就返回 null —— 总量行("total 12")与空行都走这条路。
    /// <para>
    /// 时间列按形状认:<c>yyyy-mm-dd HH:MM</c>(GNU long-iso)是两段,
    /// <c>Mon dd HH:MM</c> / <c>Mon dd yyyy</c>(BusyBox 与 GNU 默认)是三段。
    /// 设备文件的大小列是 <c>主, 次</c> 两段,也要认出来,否则名字整体错位。
    /// </para>
    /// </summary>
    internal static ContainerFileEntry? ParseLsLine(string line, string directory)
    {
        string trimmed = line.TrimEnd('\r');
        if (trimmed.Length < 10 || trimmed.StartsWith("total ", StringComparison.Ordinal))
        {
            return null;
        }
        string mode = trimmed[..10];
        if (mode[0] is not ('-' or 'd' or 'l' or 'c' or 'b' or 'p' or 's'))
        {
            return null;
        }
        // 权限 链接数 属主 属组 大小 日期… 名字…
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 7)
        {
            return null;
        }
        string owner = $"{parts[2]} {parts[3]}";
        int sizeIndex = 4;
        // 字符 / 块设备:"1, 3" —— 主设备号后面带逗号,大小列占两段。
        if (parts[4].EndsWith(',') && parts.Length > 5)
        {
            sizeIndex = 5;
        }
        long size = 0;
        if (sizeIndex == 4)
        {
            _ = long.TryParse(parts[4], out size);
        }
        int dateIndex = sizeIndex + 1;
        int dateTokens = IsIsoDate(parts[dateIndex]) ? 2 : 3;
        int nameIndex = dateIndex + dateTokens;
        if (parts.Length <= nameIndex)
        {
            return null;
        }
        string modified = string.Join(' ', parts, dateIndex, dateTokens);
        // 名字里可能有空格,所以按"时间列之后的全部"取,而不是取下一段。
        int nameStart = IndexOfNthToken(trimmed, nameIndex);
        string name = nameStart >= 0 ? trimmed[nameStart..] : parts[^1];
        string? linkTarget = null;
        if (mode[0] == 'l')
        {
            int arrow = name.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrow > 0)
            {
                linkTarget = name[(arrow + 4)..];
                name = name[..arrow];
            }
        }
        if (name is "." or "..")
        {
            return null;
        }
        string full = directory.TrimEnd('/') + "/" + name;
        return new(name, full, mode[0] == 'd', mode[0] == 'l', size, mode, owner, modified, linkTarget);
    }

    /// <summary><c>yyyy-mm-dd</c> 形状(GNU long-iso 的日期段)。</summary>
    private static bool IsIsoDate(string token) =>
        token.Length == 10 && token[4] == '-' && token[7] == '-'
        && char.IsAsciiDigit(token[0]) && char.IsAsciiDigit(token[3])
        && char.IsAsciiDigit(token[5]) && char.IsAsciiDigit(token[9]);

    /// <summary>找出第 n 个空白分隔字段的起始下标(n 从 0 起)。</summary>
    private static int IndexOfNthToken(string text, int n)
    {
        int index = 0, token = 0;
        while (index < text.Length)
        {
            while (index < text.Length && text[index] == ' ')
            {
                index++;
            }
            if (index >= text.Length)
            {
                return -1;
            }
            if (token == n)
            {
                return index;
            }
            while (index < text.Length && text[index] != ' ')
            {
                index++;
            }
            token++;
        }
        return -1;
    }

    /// <summary>POSIX 单引号引用。列目录是这一层唯一一处把用户输入拼进 shell 的地方。</summary>
    internal static string ShellQuote(string value) => Sh.Quote(value);

    /// <summary>
    /// 读容器里的一个文件。走 <c>GET /archive</c> 拿一段 tar 再取出唯一那个文件 ——
    /// 不经过 shell,因此不受登录 shell、引用规则与 locale 的影响。符号链接会被跟随
    /// (见 <see cref="ReadFileWithMetadataAsync" />)。
    /// </summary>
    public async Task<byte[]> ReadFileAsync(string containerId, string path, long maxBytes = MaxEditableFileBytes,
        CancellationToken cancellationToken = default)
    {
        ContainerFile file = await ReadFileWithMetadataAsync(containerId, path, maxBytes, cancellationToken)
                                 .ConfigureAwait(false);
        return file.Content;
    }

    /// <summary>
    /// 读容器里的一个文件,连同它的属主与权限一起返回。
    /// <para>
    /// <b>符号链接要自己跟。</b> <c>GET /archive</c> 只解析路径中间的链接,最后一段是链接时
    /// 交回来的是一个类型为 2(符号链接)的条目,里面没有内容 —— <c>/etc/localtime</c>、
    /// 各种 <c>*.conf -> ../available/*.conf</c> 因此一律"不是普通文件"。这里读出链接目标,
    /// 相对目标按链接所在目录解析,再请求一次,最多 <see cref="MaxSymlinkHops" /> 跳。
    /// </para>
    /// </summary>
    public async Task<ContainerFile> ReadFileWithMetadataAsync(string containerId, string path,
        long maxBytes = MaxEditableFileBytes, CancellationToken cancellationToken = default)
    {
        string current = path;
        for (int hop = 0; hop <= MaxSymlinkHops; hop++)
        {
            TarEntryInfo? entry = await ReadArchiveHeadAsync(containerId, current, maxBytes, readContent: true,
                cancellationToken).ConfigureAwait(false);
            if (entry is { IsLink: true })
            {
                current = ResolveLinkTarget(current, entry.LinkName);
                continue;
            }
            if (entry is not { IsRegularFile: true, Content: { } content })
            {
                throw new DockerApiException(System.Net.HttpStatusCode.NotFound, $"{path} 不是一个普通文件。");
            }
            return new(current, content, ToMetadata(entry));
        }
        throw new DockerApiException(System.Net.HttpStatusCode.BadRequest,
            $"{path} 的符号链接超过 {MaxSymlinkHops} 层,可能成环。");
    }

    /// <summary>
    /// 查一个路径(跟随符号链接)真正指向的文件与它的属主、权限;不存在返回 null。
    /// 只读 tar 头,不读内容。
    /// </summary>
    internal async Task<(string Path, ContainerFileMetadata? Metadata)> ProbeFileAsync(string containerId, string path,
        CancellationToken cancellationToken)
    {
        string current = path;
        for (int hop = 0; hop <= MaxSymlinkHops; hop++)
        {
            TarEntryInfo? entry;
            try
            {
                entry = await ReadArchiveHeadAsync(containerId, current, long.MaxValue, readContent: false,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (DockerApiException ex) when (ex.IsNotFound)
            {
                // 不存在:新建文件(或者悬空链接的目标 —— 写到目标上,链接本身留着)。
                return (current, null);
            }
            if (entry is { IsLink: true })
            {
                current = ResolveLinkTarget(current, entry.LinkName);
                continue;
            }
            return (current, entry is { IsRegularFile: true } ? ToMetadata(entry) : null);
        }
        throw new DockerApiException(System.Net.HttpStatusCode.BadRequest,
            $"{path} 的符号链接超过 {MaxSymlinkHops} 层,可能成环。");
    }

    /// <summary><c>GET /archive</c> 一个路径,只看第一个条目。</summary>
    private async Task<TarEntryInfo?> ReadArchiveHeadAsync(string containerId, string path, long maxBytes,
        bool readContent, CancellationToken cancellationToken)
    {
        string url = $"/containers/{Uri.EscapeDataString(containerId)}/archive" + Query(("path", path));
        // 单个可编辑文件(≤ 2 MB)很快就读完,走短请求池,不占长连接的位子。
        using HttpResponseMessage response = await OpenStreamAsync(HttpMethod.Get, url, cancellationToken, longLived: false)
                                                 .ConfigureAwait(false);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await TarUtil.ReadFirstEntryAsync(body, maxBytes, readContent, cancellationToken).ConfigureAwait(false);
    }

    private static ContainerFileMetadata ToMetadata(TarEntryInfo entry) =>
        new(entry.Mode, entry.Uid, entry.Gid,
            string.IsNullOrEmpty(entry.UserName) ? null : entry.UserName,
            string.IsNullOrEmpty(entry.GroupName) ? null : entry.GroupName);

    /// <summary>
    /// 把符号链接目标解析成绝对路径:绝对目标原样(daemon 会把它限定在容器根内),
    /// 相对目标按链接所在目录拼,再规整掉 <c>.</c> 与 <c>..</c>。
    /// </summary>
    internal static string ResolveLinkTarget(string linkPath, string target)
    {
        string combined = target.StartsWith('/') ? target : GetDirectory(linkPath).TrimEnd('/') + "/" + target;
        List<string> parts = [];
        foreach (string segment in combined.Split('/'))
        {
            if (segment is "" or ".")
            {
                continue;
            }
            if (segment == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
                continue;
            }
            parts.Add(segment);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>
    /// 把内容写回容器里的一个文件。
    /// <para>
    /// 整个文件以 tar 流 <c>PUT</c> 回容器的可写层。<b>这是会丢数据的操作</b> ——
    /// 原文件被整体覆盖,Docker 不做备份 —— 界面必须走"手打确认串"那一档闸门。
    /// </para>
    /// <para>
    /// <b>属主与权限沿用原文件。</b> daemon 解包时按 tar 头里的 uid/gid 与 mode 落盘 ——
    /// 写死 0644 root:root 的话,<c>entrypoint.sh</c> 存一次就丢了执行位、0600 的密钥被放宽、
    /// 应用自己的配置变成 root 的,容器下次启动才炸。所以先读一次原文件的 tar 头
    /// (只读头,不读内容;顺着符号链接写到真正的文件上,链接本身不被替换成普通文件),
    /// 文件不存在才用 0644 root:root。
    /// </para>
    /// </summary>
    public async Task WriteFileAsync(string containerId, string path, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        (string target, ContainerFileMetadata? metadata) = await ProbeFileAsync(containerId, path, cancellationToken)
                                                                .ConfigureAwait(false);
        await WriteFileAsync(containerId, target, content, metadata, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 按给定的属主与权限把内容写到 <paramref name="path" />(不再跟随符号链接,也不再探测原文件)。
    /// 一般配合 <see cref="ReadFileWithMetadataAsync" /> 用:把读到的 <see cref="ContainerFile.Path" />
    /// 与 <see cref="ContainerFile.Metadata" /> 原样传回来,省掉一次探测。
    /// </summary>
    /// <param name="containerId">容器 id 或名字。</param>
    /// <param name="path">目标路径。</param>
    /// <param name="content">内容。</param>
    /// <param name="metadata">属主与权限;null 用 <see cref="ContainerFileMetadata.NewFile" />。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task WriteFileAsync(string containerId, string path, ReadOnlyMemory<byte> content,
        ContainerFileMetadata? metadata, CancellationToken cancellationToken = default)
    {
        ContainerFileMetadata meta = metadata ?? ContainerFileMetadata.NewFile;
        string directory = GetDirectory(path);
        string name = path[(path.LastIndexOf('/') + 1)..];
        byte[] tar = TarUtil.CreateSingleFile(name, content.Span, meta.Mode, null, meta.Uid, meta.Gid,
            meta.UserName, meta.GroupName);
        string url = $"/containers/{Uri.EscapeDataString(containerId)}/archive" +
                     Query(("path", directory), ("noOverwriteDirNonDir", "1"));
        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new ByteArrayContent(tar)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        using HttpResponseMessage response = await SendRawAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, url, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>把容器里的一个路径整包取下来(目录也行),交给调用方落盘。</summary>
    public async Task<Stream> DownloadArchiveAsync(string containerId, string path, CancellationToken cancellationToken = default)
    {
        string url = $"/containers/{Uri.EscapeDataString(containerId)}/archive" + Query(("path", path));
        HttpResponseMessage response = await OpenStreamAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false);
        return new ResponseOwningStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
    }

    private static string GetDirectory(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Unreachable(ex);
        }
    }

    /// <summary>把 <see cref="HttpResponseMessage" /> 的生命周期钉在它的响应体流上。</summary>
    private sealed class ResponseOwningStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        // 基类的数组版 ReadAsync 会退回 BeginRead/EndRead(线程池上的同步读),
        // 也绕过了 inner 自己的异步实现 —— CopyToAsync 之类的调用方走的正是这一版。
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }

        // 调用方都是 await using:基类的 DisposeAsync 只会同步调 Dispose,
        // 而 inner 的异步释放(排空 / 关闭连接)应该真的异步走。
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
