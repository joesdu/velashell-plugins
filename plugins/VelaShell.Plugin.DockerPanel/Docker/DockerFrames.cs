using System.Buffers.Binary;
using System.Text;

namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>一段输出来自哪条流。</summary>
public enum DockerStreamKind
{
    /// <summary>标准输入回显(attach 时才可能出现)。</summary>
    StdIn = 0,

    /// <summary>标准输出。</summary>
    StdOut = 1,

    /// <summary>标准错误。</summary>
    StdErr = 2
}

/// <summary>解出来的一行日志。</summary>
/// <param name="Kind">来自哪条流。</param>
/// <param name="Text">一行文本(不含行尾换行)。</param>
/// <param name="Timestamp">带 <c>timestamps=1</c> 时解出的时间戳,否则 <see langword="null" />。</param>
public readonly record struct DockerLogLine(DockerStreamKind Kind, string Text, DateTimeOffset? Timestamp);

/// <summary>
/// Docker 输出流的解帧器。
/// <para>
/// 容器**没有** TTY 时,daemon 把 stdout/stderr 复用在一条连接上,每块前面加一个
/// 8 字节头:<c>[类型][0][0][0][长度(大端 4 字节)]</c>。有 TTY 时没有头,就是裸字节。
/// 这就是这条通道必须是二进制的原因之一 —— 长度字段里出现 <c>0x0A</c> 是常态,
/// 按行切分会把一帧劈成两半。
/// </para>
/// <para>
/// 解出来的字节再按 UTF-8 解码并切行。跨帧的半个字符与半行都被缓存住,
/// 不会吐出替换字符或半行 —— 半行开头的日志比少几行更难读。stdout 与 stderr
/// 各有一份解码器与行缓冲:两条流的帧是交错到达的,共用一个解码器会把一条流里
/// 劈开的多字节字符跟另一条流的字节拼在一起。
/// </para>
/// <para>
/// 行尾:<c>\n</c>、<c>\r\n</c> 与单独的 <c>\r</c> 都算一次换行(进度条靠 <c>\r</c> 原地重画,
/// 不把它当换行的话那一"行"永远不结束)。单行超过 <see cref="MaxLineChars" /> 强制切断。
/// </para>
/// <para>
/// 帧头校验:类型只能是 0–3、第 1–3 字节必须为 0、长度不超过 <see cref="MaxFrameBytes" />。
/// <b>第一个</b>帧头就不合法,几乎一定是"容器其实有 TTY"(调用方拿到的 tty 标志不对)——
/// 这时退回裸文本模式,把这 8 个字节连同后续当正文;流中途出现不合法的帧头则是
/// 协议错乱,抛 <see cref="InvalidDataException" />(调用方本来就把读流异常报成"流断开")。
/// 类型 3(systemerr,daemon 自己的错误)并进 stderr,不混进 stdout。
/// </para>
/// </summary>
public sealed class DockerFrameDecoder(bool tty, bool timestamps)
{
    /// <summary>单帧长度上限。daemon 实际的帧在 32 KB 上下,1 MB 已经宽得多。</summary>
    public const int MaxFrameBytes = 1024 * 1024;

    /// <summary>单行长度上限(字符)。超过就强制切成一行交出去,行缓冲不会无限长。</summary>
    public const int MaxLineChars = 64 * 1024;

    private readonly byte[] _header = new byte[8];
    private readonly LineState _stdout = new();
    private readonly LineState _stderr = new();
    private char[] _chars = new char[4096];

    /// <summary>一条流自己的解码器、行缓冲与"上一块以 \r 结尾"的状态。</summary>
    private sealed class LineState
    {
        public readonly Decoder Decoder = new UTF8Encoding(false).GetDecoder();
        public readonly StringBuilder Buffer = new();
        public bool PendingCr;
    }

    /// <summary>
    /// 从流里持续解出日志行,直到流结束或取消。
    /// </summary>
    /// <param name="stream">已经定位到帧起点的响应体流。</param>
    /// <param name="onLine">逐行回调(在读流的线程上同步调用,应快速返回)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="InvalidDataException">流中途出现不合法的帧头。</exception>
    public async Task ReadAsync(Stream stream, Action<DockerLogLine> onLine, CancellationToken cancellationToken)
    {
        byte[] payload = new byte[64 * 1024];
        bool raw = tty;
        bool sawFrame = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (raw)
            {
                // 有 TTY:没有帧头,读到多少算多少,全部归 stdout
                // ——(TTY 本来就把 stderr 并进了同一条流,这不是我们丢的)。
                int read = await stream.ReadAsync(payload, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }
                Emit(DockerStreamKind.StdOut, payload.AsSpan(0, read), onLine);
                continue;
            }
            if (!await ReadExactlyAsync(stream, _header, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
            byte type = _header[0];
            int length = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(4, 4));
            bool valid = type <= 3 && _header[1] == 0 && _header[2] == 0 && _header[3] == 0
                         && length is >= 0 and <= MaxFrameBytes;
            if (!valid)
            {
                if (!sawFrame)
                {
                    // 第一帧就不像帧头:按裸文本处理,这 8 个字节本身就是正文。
                    raw = true;
                    Emit(DockerStreamKind.StdOut, _header, onLine);
                    continue;
                }
                throw new InvalidDataException(
                    $"Docker 输出流的帧头不合法(类型 {type},长度 {length}),流已错位,停止解码。");
            }
            sawFrame = true;
            // 0 = stdin 回显,与 stdout 同列(moby 的 stdcopy 也这么处理);3 = daemon 的错误,归 stderr。
            DockerStreamKind kind = type is 2 or 3 ? DockerStreamKind.StdErr : DockerStreamKind.StdOut;
            if (length > payload.Length)
            {
                payload = new byte[length];
            }
            if (!await ReadExactlyAsync(stream, payload.AsMemory(0, length), cancellationToken).ConfigureAwait(false))
            {
                break;
            }
            Emit(kind, payload.AsSpan(0, length), onLine);
        }
        // 收尾:流结束时缓冲里可能还剩最后一行(没有行尾换行的那一行)。
        FlushRemainder(DockerStreamKind.StdOut, onLine);
        FlushRemainder(DockerStreamKind.StdErr, onLine);
    }

    private LineState StateOf(DockerStreamKind kind) => kind == DockerStreamKind.StdErr ? _stderr : _stdout;

    private void Emit(DockerStreamKind kind, ReadOnlySpan<byte> bytes, Action<DockerLogLine> onLine)
    {
        LineState state = StateOf(kind);
        int needed = state.Decoder.GetCharCount(bytes, flush: false);
        if (needed > _chars.Length)
        {
            _chars = new char[needed];
        }
        int produced = state.Decoder.GetChars(bytes, _chars, flush: false);
        ReadOnlySpan<char> chars = _chars.AsSpan(0, produced);
        while (!chars.IsEmpty)
        {
            if (state.PendingCr)
            {
                // 上一块以 \r 结尾、这一块以 \n 开头:\r\n 是一次换行,不是两次。
                state.PendingCr = false;
                if (chars[0] == '\n')
                {
                    chars = chars[1..];
                    continue;
                }
            }
            int stop = chars.IndexOfAny('\n', '\r');
            Append(kind, state, stop < 0 ? chars : chars[..stop], onLine);
            if (stop < 0)
            {
                break;
            }
            if (chars[stop] == '\r')
            {
                if (stop + 1 < chars.Length)
                {
                    if (chars[stop + 1] == '\n')
                    {
                        stop++;
                    }
                }
                else
                {
                    state.PendingCr = true;
                }
            }
            PublishLine(kind, state.Buffer, onLine);
            chars = chars[(stop + 1)..];
        }
    }

    /// <summary>往行缓冲里追加一段;攒满 <see cref="MaxLineChars" /> 就先交出去一行。</summary>
    private void Append(DockerStreamKind kind, LineState state, ReadOnlySpan<char> segment, Action<DockerLogLine> onLine)
    {
        StringBuilder buffer = state.Buffer;
        while (buffer.Length + segment.Length > MaxLineChars)
        {
            int take = MaxLineChars - buffer.Length;
            // 不把代理对劈开。
            if (take > 0 && char.IsHighSurrogate(segment[take - 1]))
            {
                take--;
            }
            if (take > 0)
            {
                _ = buffer.Append(segment[..take]);
                segment = segment[take..];
            }
            PublishLine(kind, buffer, onLine);
        }
        _ = buffer.Append(segment);
    }

    private void FlushRemainder(DockerStreamKind kind, Action<DockerLogLine> onLine)
    {
        StringBuilder buffer = StateOf(kind).Buffer;
        if (buffer.Length > 0)
        {
            PublishLine(kind, buffer, onLine);
        }
    }

    private void PublishLine(DockerStreamKind kind, StringBuilder buffer, Action<DockerLogLine> onLine)
    {
        string text = buffer.ToString();
        _ = buffer.Clear();
        DateTimeOffset? stamp = null;
        if (timestamps && TrySplitTimestamp(text, out DateTimeOffset parsed, out string? rest))
        {
            stamp = parsed;
            text = rest;
        }
        onLine(new(kind, text, stamp));
    }
    /// <summary>
    /// 带 <c>timestamps=1</c> 时,daemon 会在每行前面拼一个 RFC3339 时间戳加一个空格。
    /// 把它拆出来交给界面,而不是让时间戳混在正文里被搜索命中。
    /// </summary>
    internal static bool TrySplitTimestamp(string line, out DateTimeOffset timestamp, out string rest)
    {
        timestamp = default;
        rest = line;
        int space = line.IndexOf(' ');
        // RFC3339 至少是 "2026-08-21T09:41:22Z" 这么长。
        if (space is < 20 or > 40)
        {
            return false;
        }
        if (!DateTimeOffset.TryParse(line.AsSpan(0, space), null,
                System.Globalization.DateTimeStyles.RoundtripKind, out timestamp))
        {
            return false;
        }
        rest = line[(space + 1)..];
        return true;
    }

    private static async ValueTask<bool> ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }
            read += n;
        }
        return true;
    }
}
