using System.Formats.Tar;
using System.Text;

namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>tar 里一个条目的头信息(可带内容)。</summary>
/// <param name="Name">条目名。</param>
/// <param name="Kind">条目类型。</param>
/// <param name="LinkName">符号链接 / 硬链接的目标;其它类型为空串。</param>
/// <param name="Mode">权限位(含 setuid / setgid / sticky),如 <c>0755</c>。</param>
/// <param name="Uid">属主 uid。</param>
/// <param name="Gid">属组 gid。</param>
/// <param name="UserName">属主名(ustar / PAX 才有)。</param>
/// <param name="GroupName">属组名(ustar / PAX 才有)。</param>
/// <param name="Size">内容字节数。</param>
/// <param name="Content">内容;只读头时、或条目不是普通文件时为 <see langword="null" />。</param>
internal sealed record TarEntryInfo(
    string Name,
    TarEntryType Kind,
    string LinkName,
    int Mode,
    int Uid,
    int Gid,
    string? UserName,
    string? GroupName,
    long Size,
    byte[]? Content)
{
    /// <summary>普通文件。</summary>
    public bool IsRegularFile => Kind is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile;

    /// <summary>符号链接或硬链接 —— 要顺着 <see cref="LinkName" /> 再取一次。</summary>
    public bool IsLink => Kind is TarEntryType.SymbolicLink or TarEntryType.HardLink;
}

/// <summary>
/// 只够用的 tar 读写。
/// <para>
/// <b>写</b>仍然手写:面板只往容器里放**单个文件**,一个 ustar 头加内容就够,
/// 手写这一小段换来的是对 Docker 那几个怪癖(长度补齐到 512、两个全零块收尾)的完全掌控。
/// 名字、属主名超出 ustar 字段宽度或 id 超出八进制字段范围时,前面加一个 PAX 扩展头
/// (<c>path</c> / <c>uname</c> / <c>gname</c> / <c>uid</c> / <c>gid</c>)——
/// 以前是静默截断,超过 99 字节的名字会被写成另一个文件,还可能劈开一个 UTF-8 字符。
/// </para>
/// <para>
/// <b>读</b>交给 BCL 的 <see cref="TarReader" />(<c>System.Formats.Tar</c>,框架自带,不是额外依赖):
/// daemon 吐出来的 tar 由 Go 的 <c>archive/tar</c> 生成,长名字、非 ASCII 名字会带 PAX 头,
/// 老版本还有 GNU 的 <c>L</c> / <c>K</c> 长名条目 —— 这些手写解析要么漏要么错。
/// </para>
/// </summary>
internal static class TarUtil
{
    private const int BlockSize = 512;

    /// <summary>默认权限 0644(新建文件用)。</summary>
    public const int DefaultFileMode = 0b110_100_100;

    /// <summary>ustar 八进制 id 字段(7 位八进制)能放下的最大值。</summary>
    private const int MaxOctalId = 0x1FFFFF;

    /// <summary>把一个文件打成一个最小的 tar(ustar 格式,必要时带 PAX 扩展头)。</summary>
    /// <param name="name">tar 内的文件名(不带路径分隔前缀)。</param>
    /// <param name="content">文件内容。</param>
    /// <param name="mode">权限位,默认 0644。</param>
    /// <param name="modified">修改时间;默认取当前时间。</param>
    /// <param name="uid">属主 uid,默认 0。</param>
    /// <param name="gid">属组 gid,默认 0。</param>
    /// <param name="userName">属主名;可空。</param>
    /// <param name="groupName">属组名;可空。</param>
    public static byte[] CreateSingleFile(string name, ReadOnlySpan<byte> content, int mode = DefaultFileMode,
        DateTimeOffset? modified = null, int uid = 0, int gid = 0, string? userName = null, string? groupName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        long mtime = (modified ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        // 字段放不下的值走 PAX 扩展头;ustar 头里留一个截短的、不劈字符的近似值。
        List<(string Key, string Value)> pax = [];
        if (Encoding.UTF8.GetByteCount(name) > 99)
        {
            pax.Add(("path", name));
        }
        if (userName is not null && Encoding.UTF8.GetByteCount(userName) > 31)
        {
            pax.Add(("uname", userName));
        }
        if (groupName is not null && Encoding.UTF8.GetByteCount(groupName) > 31)
        {
            pax.Add(("gname", groupName));
        }
        if (uid is < 0 or > MaxOctalId)
        {
            pax.Add(("uid", uid.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        if (gid is < 0 or > MaxOctalId)
        {
            pax.Add(("gid", gid.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        byte[]? paxBlock = null;
        if (pax.Count > 0)
        {
            byte[] records = BuildPaxRecords(pax);
            int paxPadded = (records.Length + BlockSize - 1) / BlockSize * BlockSize;
            paxBlock = new byte[BlockSize + paxPadded];
            byte[] paxHeader = BuildHeader(TruncateUtf8("PaxHeaders/" + name, 99), records.Length, 0b110_100_100,
                mtime, 0, 0, null, null, (byte)'x');
            paxHeader.CopyTo(paxBlock, 0);
            records.CopyTo(paxBlock, BlockSize);
        }

        byte[] header = BuildHeader(TruncateUtf8(name, 99), content.Length, mode, mtime,
            uid is < 0 or > MaxOctalId ? 0 : uid, gid is < 0 or > MaxOctalId ? 0 : gid,
            userName is null ? null : TruncateUtf8(userName, 31), groupName is null ? null : TruncateUtf8(groupName, 31),
            (byte)'0');

        int padded = (content.Length + BlockSize - 1) / BlockSize * BlockSize;
        int prefix = paxBlock?.Length ?? 0;
        byte[] result = new byte[prefix + BlockSize + padded + BlockSize * 2];
        paxBlock?.CopyTo(result, 0);
        header.CopyTo(result, prefix);
        content.CopyTo(result.AsSpan(prefix + BlockSize));
        return result;
    }

    private static byte[] BuildHeader(string name, long size, int mode, long mtime, int uid, int gid,
        string? userName, string? groupName, byte typeflag)
    {
        byte[] header = new byte[BlockSize];
        WriteString(header, 0, 100, name);
        WriteOctal(header, 100, 8, (ulong)(mode & 0xFFF));
        WriteOctal(header, 108, 8, (ulong)uid);
        WriteOctal(header, 116, 8, (ulong)gid);
        WriteOctal(header, 124, 12, (ulong)size);
        WriteOctal(header, 136, 12, (ulong)Math.Max(0, mtime));
        header[156] = typeflag;
        WriteString(header, 257, 6, "ustar");
        header[263] = (byte)'0';
        header[264] = (byte)'0';
        if (userName is not null)
        {
            WriteString(header, 265, 32, userName);
        }
        if (groupName is not null)
        {
            WriteString(header, 297, 32, groupName);
        }
        // 校验和的算法要求先把校验和字段当成 8 个空格再求和 —— 顺序反了 tar 会说文件损坏。
        for (int i = 148; i < 156; i++)
        {
            header[i] = (byte)' ';
        }
        uint checksum = 0;
        foreach (byte b in header)
        {
            checksum += b;
        }
        WriteOctal(header, 148, 7, checksum);
        header[155] = (byte)' ';
        return header;
    }

    /// <summary>PAX 记录:<c>"%d %s=%s\n"</c>,开头的长度包含它自己的位数。</summary>
    private static byte[] BuildPaxRecords(List<(string Key, string Value)> records)
    {
        using var output = new MemoryStream();
        foreach ((string key, string value) in records)
        {
            int body = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value) + 3; // ' ' '=' '\n'
            int length = body + 1;
            while (length != body + length.ToString(System.Globalization.CultureInfo.InvariantCulture).Length)
            {
                length = body + length.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
            }
            byte[] record = Encoding.UTF8.GetBytes($"{length} {key}={value}\n");
            output.Write(record);
        }
        return output.ToArray();
    }

    /// <summary>截到不超过 <paramref name="maxBytes" /> 个 UTF-8 字节,且不劈开任何字符。</summary>
    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }
        int bytes = 0;
        int index = 0;
        while (index < value.Length)
        {
            int step = char.IsSurrogatePair(value, index) ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(value.AsSpan(index, step));
            if (bytes + size > maxBytes)
            {
                break;
            }
            bytes += size;
            index += step;
        }
        return value[..index];
    }

    /// <summary>
    /// 读 tar 流里的<b>第一个</b>条目(PAX / GNU 扩展头由 <see cref="TarReader" /> 合进条目)。
    /// 空归档或流在头部就断了返回 <see langword="null" />。
    /// </summary>
    /// <param name="tar">tar 流。</param>
    /// <param name="maxBytes">普通文件内容的上限;超过抛 <see cref="InvalidOperationException" />。</param>
    /// <param name="readContent">是否把普通文件的内容读出来;为假时只读头。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task<TarEntryInfo?> ReadFirstEntryAsync(Stream tar, long maxBytes, bool readContent,
        CancellationToken cancellationToken)
    {
        TarReader reader = new(tar, leaveOpen: true);
        await using (reader.ConfigureAwait(false))
        {
            TarEntry? entry;
            try
            {
                entry = await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return null;
            }
            if (entry is null)
            {
                return null;
            }
            var posix = entry as PosixTarEntry;
            byte[]? content = null;
            bool regular = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                or TarEntryType.ContiguousFile;
            if (regular && readContent)
            {
                if (entry.Length > maxBytes)
                {
                    throw new InvalidOperationException(
                        $"文件 {entry.Name} 有 {entry.Length:N0} 字节,超过了面板允许在线编辑的上限 {maxBytes:N0} 字节。");
                }
                content = new byte[entry.Length];
                if (entry.DataStream is { } data)
                {
                    int read = await data.ReadAtLeastAsync(content, content.Length, throwOnEndOfStream: false,
                        cancellationToken).ConfigureAwait(false);
                    if (read < content.Length)
                    {
                        // 内容不完整:不把半个文件交给编辑器,一保存就是数据损坏。
                        return null;
                    }
                }
                else if (content.Length > 0)
                {
                    return null;
                }
            }
            return new(entry.Name, entry.EntryType, entry.LinkName ?? "", (int)entry.Mode, entry.Uid, entry.Gid,
                posix?.UserName, posix?.GroupName, entry.Length, content);
        }
    }

    /// <summary>
    /// 从一条 tar 流里取出第一个条目的内容 —— 它得是普通文件,否则返回
    /// <see langword="null" />(比如路径指的是目录或符号链接)。
    /// </summary>
    public static async Task<(string Name, byte[] Content)?> ReadFirstFileAsync(Stream tar, long maxBytes,
        CancellationToken cancellationToken)
    {
        TarEntryInfo? entry = await ReadFirstEntryAsync(tar, maxBytes, readContent: true, cancellationToken)
                                  .ConfigureAwait(false);
        return entry is { IsRegularFile: true, Content: { } content } ? (entry.Name, content) : null;
    }

    /// <summary>
    /// 把 tar 流里第一个普通文件<b>边读边写</b>到目标流,返回写出的字节数;
    /// 没有普通文件返回 <c>0</c>。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="ReadFirstFileAsync" /> 的分工:那一个是给在线编辑用的,要整份内容
    /// 在手上,所以有 2 MB 上限;这一个是给"另存为"用的,只是把字节搬过去 ——
    /// 给它同样的上限就等于宣布几百兆的日志不许下载,而那是这个功能最常见的用途。
    /// </remarks>
    public static async Task<long> ExtractFirstFileAsync(Stream tar, Stream destination,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64 * 1024];
        TarReader reader = new(tar, leaveOpen: true);
        await using (reader.ConfigureAwait(false))
        {
            while (true)
            {
                TarEntry? entry;
                try
                {
                    entry = await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    return 0;
                }
                if (entry is null)
                {
                    return 0;
                }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile
                    or TarEntryType.ContiguousFile))
                {
                    continue;
                }
                long size = entry.Length;
                long remaining = size;
                Stream? data = entry.DataStream;
                while (remaining > 0)
                {
                    int want = (int)Math.Min(buffer.Length, remaining);
                    int read = data is null
                        ? 0
                        : await data.ReadAsync(buffer.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        // 流在中途断了。已经写出去的那部分是残缺的,必须说出来 ——
                        // 一个静默截断的文件比一个下载失败的提示危险得多。
                        throw new EndOfStreamException(
                            $"tar 流在读到 {size - remaining:N0} / {size:N0} 字节时结束了,文件不完整。");
                    }
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    remaining -= read;
                }
                return size;
            }
        }
    }

    private static void WriteString(byte[] buffer, int offset, int length, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int n = Math.Min(bytes.Length, length - 1);
        Array.Copy(bytes, 0, buffer, offset, n);
    }

    private static void WriteOctal(byte[] buffer, int offset, int length, ulong value)
    {
        string text = Convert.ToString((long)value, 8).PadLeft(length - 1, '0');
        WriteString(buffer, offset, length, text);
    }
}
