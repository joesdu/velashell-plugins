namespace VelaShell.Plugin.Serial;

/// <summary>
/// 本地回显:把用户敲的键翻成"屏幕上该出现什么",而不是把原始按键字节原样喂回终端引擎。
/// <para>
/// 原样喂回的三个症状,都是"能用但看着不对":
/// </para>
/// <list type="bullet">
///   <item>回车只是 <c>CR</c> —— 光标回到行首却不下移,对端的应答随即盖掉刚敲的那一行;</item>
///   <item>退格是 <c>DEL</c>(0x7F)—— VT 引擎不画它,屏幕上的字删不掉;</item>
///   <item>方向键是 <c>ESC [ A</c> 之类 —— 喂回去就是在本地真的移动光标。</item>
/// </list>
/// <para>
/// 这里做的是终端驱动在 ECHO + ICANON 下做的那部分显示:CR / LF / CR LF 一律显示成换行,
/// 退格擦掉本行上一个字符(擦不过行首,提示符不会被擦掉),控制序列与其余 C0 控制字符不显示。
/// 线上的字节不受影响 —— 这只是显示。
/// </para>
/// <para>
/// 宽字符按 UTF-8 首字节粗判(CJK、韩文、补充平面的 emoji 记两格):退格要擦几格只取决于它,
/// 判错的代价只是半个字残影,不值得为此带一张 Unicode 宽度表。
/// </para>
/// <para>状态跨调用保持(一个控制序列、一对 CR LF 都可能被切在两次写入之间),调用方须串行调用。</para>
/// </summary>
internal sealed class LocalEchoRenderer
{
    private const byte Cr = 0x0D;
    private const byte Lf = 0x0A;

    /// <summary>本行最多记这么多个字符的宽度;更长的行只是退格擦不回最早那部分。</summary>
    private const int MaxTrackedCells = 4096;

    private enum State
    {
        Text,
        Escape,
        ControlSequence,
        SingleShift
    }

    /// <summary>本行已回显字符的显示宽度(1 或 2),退格按它擦。换行即清空。</summary>
    private readonly List<byte> _widths = [];

    private State _state;
    private bool _afterCr;

    /// <summary>把一次写入翻成要喂回终端的显示字节。</summary>
    /// <param name="input">用户这次写入的字节。</param>
    /// <returns>要显示的字节;可能为空。</returns>
    public byte[] Render(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length + 8);
        foreach (byte value in input)
        {
            switch (_state)
            {
                case State.Escape:
                    if (value == (byte)'[')
                    {
                        _state = State.ControlSequence;
                        continue;
                    }
                    if (value == (byte)'O')
                    {
                        _state = State.SingleShift;
                        continue;
                    }
                    // 单独按下的 ESC(或 Alt+键):ESC 本身不显示,这个字节照常处理。
                    _state = State.Text;
                    break;
                case State.ControlSequence:
                    // CSI 的参数与中间字节在 0x20–0x3F,终止字节在 0x40–0x7E。
                    if (value is >= 0x40 and <= 0x7E)
                    {
                        _state = State.Text;
                    }
                    continue;
                case State.SingleShift:
                    _state = State.Text; // ESC O x(小键盘、部分终端的方向键):x 是终止字节。
                    continue;
            }
            RenderText(value, output);
        }
        return [.. output];
    }

    private void RenderText(byte value, List<byte> output)
    {
        bool afterCr = _afterCr;
        _afterCr = false;
        switch (value)
        {
            case 0x1B:
                _state = State.Escape;
                break;
            case Cr:
                NewLine(output);
                _afterCr = true;
                break;
            case Lf:
                if (!afterCr)
                {
                    NewLine(output); // 裸 LF 也得回到行首,否则就是阶梯。
                }
                break;
            case 0x08 or 0x7F:
                Erase(output);
                break;
            case 0x09:
                output.Add(value);
                Track(1); // 制表位的真实宽度不可知;按一格记,退格时最多少擦几格。
                break;
            case < 0x20:
                break; // Ctrl-C / Ctrl-D 之类没有字形。
            case >= 0x80 and < 0xC0:
                output.Add(value); // UTF-8 续字节:属于前一个字符,不另占格。
                break;
            default:
                output.Add(value);
                Track(value is >= 0xE3 and <= 0xED or >= 0xF0 ? (byte)2 : (byte)1);
                break;
        }
    }

    private void NewLine(List<byte> output)
    {
        output.Add(Cr);
        output.Add(Lf);
        _widths.Clear();
    }

    private void Erase(List<byte> output)
    {
        if (_widths.Count == 0)
        {
            return; // 已在行首:别把提示符也擦了。
        }
        int width = _widths[^1];
        _widths.RemoveAt(_widths.Count - 1);
        for (int i = 0; i < width; i++)
        {
            output.Add(0x08);
        }
        for (int i = 0; i < width; i++)
        {
            output.Add((byte)' ');
        }
        for (int i = 0; i < width; i++)
        {
            output.Add(0x08);
        }
    }

    private void Track(byte width)
    {
        if (_widths.Count < MaxTrackedCells)
        {
            _widths.Add(width);
        }
    }
}
