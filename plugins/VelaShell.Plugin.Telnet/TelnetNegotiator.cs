using System.Text;

namespace VelaShell.Plugin.Telnet;

/// <summary>
/// Telnet 选项协商与 IAC 编解码的纯状态机(不碰套接字,因此可以逐字节单测)。
/// <para>
/// 三件事必须一处做全,漏一处的表现都是"平时都好,偶尔莫名其妙":
/// </para>
/// <list type="number">
///   <item><b>IAC 双写/还原覆盖所有字节路径</b> —— 出方向的字面 0xFF 发成 <c>IAC IAC</c>,
///     入方向还原。漏了它,输出里恰好出现 0xFF 时(二进制、UTF-8 尾字节、ZMODEM 帧)
///     后续字节会被当成命令吃掉。</item>
///   <item><b>子协商载荷里的 0xFF 同样要双写</b> —— NAWS 只在窗口宽或高恰为 255
///     (或 65280+)时才踩到,几乎必然被漏掉。</item>
///   <item><b>只在状态真的变化时回应</b> —— RFC 854 的要求。对已生效的选项再回一次
///     WILL/DO 就是协商回环,两端能一直对着刷。我们**主动请求**过的选项还要记成"待确认"
///     (RFC 1143 的 WANTYES):对端的 DO/WILL 是对我们请求的确认,不是新请求,不再回应;
///     对端的 DONT/WONT 是拒绝,同样不回应。</item>
/// </list>
/// <para>
/// 线程:读泵调 <see cref="Process" />,写侧调 <see cref="EncodeOutbound" /> 与
/// <see cref="BuildWindowSize" />,界面线程读几个状态属性 —— 选项表是 <see cref="HashSet{T}" />,
/// 读写并发不安全,所以全部入口共用一把锁(每次持有的时间是微秒级)。
/// </para>
/// </summary>
/// <param name="config">协商策略(TERM、回车模式、是否要 BINARY)。</param>
internal sealed class TelnetNegotiator(TelnetConfig config)
{
    /// <summary>子协商载荷最多保留这么多字节。我们只处理 TERMINAL-TYPE SEND(2 字节),更长的一律不关心。</summary>
    internal const int MaxStoredSubnegotiation = 1024;

    /// <summary>
    /// 一段子协商超过这么多字节仍没等到 <c>IAC SE</c>,就当它坏了、回到数据态。
    /// 不设这道闸,一台发了 <c>IAC SB</c> 却永远不发 <c>IAC SE</c> 的设备(固件 bug)
    /// 会让之后的全部输出都被当成子协商吞掉 —— 屏幕从此不动。
    /// 64KB 远大于任何正常的子协商(MUD 的 GMCP 之类 JSON 载荷也是 KB 级)。
    /// </summary>
    internal const int MaxSubnegotiation = 64 * 1024;

    /// <summary>入方向解析状态。</summary>
    private enum State
    {
        Data,
        Iac,
        Negotiate,
        SubnegotiationStart,
        Subnegotiation,
        SubnegotiationIac
    }

    private readonly Lock _gate = new();

    // 本端(我们 WILL 了什么)与对端(我们 DO 了什么)的启用状态。
    private readonly HashSet<byte> _localEnabled = [];
    private readonly HashSet<byte> _remoteEnabled = [];

    // 我们主动发出、还没等到回音的请求(RFC 1143 的 WANTYES)。
    private readonly HashSet<byte> _localRequested = [];
    private readonly HashSet<byte> _remoteRequested = [];

    private readonly List<byte> _subnegotiation = [];
    private int _subnegotiationLength;

    private State _state = State.Data;
    private byte _command;
    private bool _lastWasCarriageReturn;

    /// <summary>
    /// 上一次出方向写入以裸 CR 收尾,我们已经替它补了 LF / NUL。
    /// 下一次写入若正好以同一个字节开头(粘贴的 CRLF 恰好被切在两次写入之间),就吞掉它,
    /// 否则线上会是 <c>CR LF LF</c> —— 多出一个空行。
    /// </summary>
    private bool _outboundEndedWithCarriageReturn;

    /// <summary>当前窗口列数(NAWS 生效后每次变化都会重发)。</summary>
    private int _columns = 80;

    /// <summary>当前窗口行数。</summary>
    private int _rows = 24;

    /// <summary>对端是否已启用 ECHO(它负责回显我们的输入)。</summary>
    public bool RemoteEcho => IsEnabled(_remoteEnabled, TelnetProtocol.OptionEcho);

    /// <summary>对端是否已启用 SUPPRESS-GO-AHEAD。</summary>
    public bool RemoteSuppressGoAhead => IsEnabled(_remoteEnabled, TelnetProtocol.OptionSuppressGoAhead);

    /// <summary>出方向是否已进入 BINARY(8 位透明:不再改写回车)。</summary>
    public bool BinaryOutbound => IsEnabled(_localEnabled, TelnetProtocol.OptionBinary);

    /// <summary>入方向是否已进入 BINARY(不再做 CR NUL → CR 归一)。</summary>
    public bool BinaryInbound => IsEnabled(_remoteEnabled, TelnetProtocol.OptionBinary);

    /// <summary>NAWS 是否已启用(对端 DO 过)。</summary>
    public bool NawsEnabled => IsEnabled(_localEnabled, TelnetProtocol.OptionNaws);

    /// <summary>
    /// 连接建立后主动发出的第一批协商。
    /// <para>
    /// 只发**我们真正想要**的四项(+ 可选 BINARY):TERMINAL-TYPE 与 NAWS 由我们提供,
    /// ECHO 与 SGA 要对端提供 —— RFC 858 明确这两项同时生效才是"逐字符回显",
    /// 也就是 vim/htop 能工作的前提。每一项都记成"待确认",对端的应答据此识别为确认而非新请求。
    /// </para>
    /// </summary>
    /// <param name="columns">初始列数。</param>
    /// <param name="rows">初始行数。</param>
    /// <returns>要发给对端的字节。</returns>
    public byte[] BuildInitialRequests(int columns, int rows)
    {
        lock (_gate)
        {
            _columns = Normalize(columns, 80);
            _rows = Normalize(rows, 24);
            List<byte> output = [];
            RequestLocal(output, TelnetProtocol.OptionTerminalType);
            RequestLocal(output, TelnetProtocol.OptionNaws);
            RequestLocal(output, TelnetProtocol.OptionSuppressGoAhead);
            RequestRemote(output, TelnetProtocol.OptionSuppressGoAhead);
            RequestRemote(output, TelnetProtocol.OptionEcho);
            if (config.RequestBinary)
            {
                // 按方向分别协商:我们要发 8 位透明(WILL),也要能收 8 位透明(DO)。
                RequestLocal(output, TelnetProtocol.OptionBinary);
                RequestRemote(output, TelnetProtocol.OptionBinary);
            }
            return [.. output];
        }
    }

    /// <summary>
    /// 处理一段收到的原始字节:命令与子协商就地消化(应答写进 <paramref name="responses" />),
    /// 剩下的净数据写进 <paramref name="data" /> 交给终端引擎。
    /// </summary>
    /// <param name="input">收到的原始字节。</param>
    /// <param name="data">输出:去掉协议字节后的净数据。</param>
    /// <param name="responses">输出:要回给对端的协商字节。</param>
    public void Process(ReadOnlySpan<byte> input, List<byte> data, List<byte> responses)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(responses);
        lock (_gate)
        {
            foreach (byte current in input)
            {
                Step(current, data, responses);
            }
        }
    }

    private void Step(byte current, List<byte> data, List<byte> responses)
    {
        switch (_state)
        {
            case State.Data:
                if (current == TelnetProtocol.Iac)
                {
                    _state = State.Iac;
                    break;
                }
                Emit(data, current);
                break;

            case State.Iac:
                if (current == TelnetProtocol.Iac)
                {
                    // IAC IAC = 一个字面的 0xFF。
                    _state = State.Data;
                    Emit(data, TelnetProtocol.Iac);
                    break;
                }
                if (current is TelnetProtocol.Will or TelnetProtocol.Wont
                    or TelnetProtocol.Do or TelnetProtocol.Dont)
                {
                    _command = current;
                    _state = State.Negotiate;
                    break;
                }
                if (current == TelnetProtocol.Sb)
                {
                    _state = State.SubnegotiationStart;
                    break;
                }
                // 其余单字节命令(GA / NOP / DM…)对全屏终端没有意义,吃掉即可。
                _state = State.Data;
                break;

            case State.Negotiate:
                Negotiate(_command, current, responses);
                _state = State.Data;
                break;

            case State.SubnegotiationStart:
                _subnegotiation.Clear();
                _subnegotiation.Add(current); // 选项码
                _subnegotiationLength = 1;
                _state = State.Subnegotiation;
                break;

            case State.Subnegotiation:
                if (current == TelnetProtocol.Iac)
                {
                    _state = State.SubnegotiationIac;
                    break;
                }
                AppendSubnegotiation(current, data);
                break;

            case State.SubnegotiationIac:
                if (current == TelnetProtocol.Iac)
                {
                    // 载荷里的字面 0xFF(对端按规范双写过)。
                    _state = State.Subnegotiation;
                    AppendSubnegotiation(TelnetProtocol.Iac, data);
                    break;
                }
                if (current == TelnetProtocol.Se)
                {
                    HandleSubnegotiation(responses);
                    _subnegotiation.Clear();
                    _state = State.Data;
                    break;
                }
                // 规范外的写法:当作子协商被打断,回到数据态重新同步。
                _subnegotiation.Clear();
                _state = State.Data;
                break;
        }
    }

    /// <summary>
    /// 收一个子协商载荷字节。超过 <see cref="MaxStoredSubnegotiation" /> 的部分不再保存(内存有界),
    /// 超过 <see cref="MaxSubnegotiation" /> 还没结束就放弃这段子协商,当前字节起按数据处理。
    /// </summary>
    private void AppendSubnegotiation(byte value, List<byte> data)
    {
        if (++_subnegotiationLength > MaxSubnegotiation)
        {
            _subnegotiation.Clear();
            _state = State.Data;
            Emit(data, value);
            return;
        }
        if (_subnegotiation.Count < MaxStoredSubnegotiation)
        {
            _subnegotiation.Add(value);
        }
    }

    /// <summary>
    /// 把要发给对端的用户数据编码成线上字节:0xFF 双写,并按需改写回车。
    /// <para>
    /// **BINARY 生效后一律不改写**。这是刻意的:CR 改写只对"用户敲的回车"成立,
    /// 而这个方法看到的还有粘贴内容与 ZMODEM 帧 —— 对整条出方向流改写会把它们打坏。
    /// BINARY 谈成时按 8 位透明原样发;没谈成才退回 NVT 的 CR 规则(那种对端本来也跑不了 ZMODEM)。
    /// </para>
    /// <para>
    /// 调用方必须串行调用(会话在写锁里调):跨调用记着"上一次是否以裸 CR 收尾"。
    /// </para>
    /// </summary>
    /// <param name="data">用户数据。</param>
    /// <returns>线上字节。</returns>
    public byte[] EncodeOutbound(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            List<byte> output = [with(data.Length + 8)];
            bool rewriteCarriageReturn = !_localEnabled.Contains(TelnetProtocol.OptionBinary)
                                         && config.EnterMode != TelnetEnterMode.Cr;
            byte filler = config.EnterMode == TelnetEnterMode.CrLf ? (byte)0x0A : (byte)0x00;
            int start = 0;
            if (_outboundEndedWithCarriageReturn)
            {
                _outboundEndedWithCarriageReturn = false;
                // 上一次已经替那个 CR 补过 filler:本次若正以它开头,就是同一个换行的后半截。
                if (rewriteCarriageReturn && data.Length > 0 && data[0] == filler)
                {
                    start = 1;
                }
            }
            for (int index = start; index < data.Length; index++)
            {
                byte current = data[index];
                if (current == TelnetProtocol.Iac)
                {
                    output.Add(TelnetProtocol.Iac);
                    output.Add(TelnetProtocol.Iac);
                    continue;
                }
                output.Add(current);
                if (!rewriteCarriageReturn || current != 0x0D)
                {
                    continue;
                }
                // 已经是 CR LF 就别再补:补了会变成两行。
                if (index + 1 < data.Length && data[index + 1] is 0x0A or 0x00)
                {
                    continue;
                }
                output.Add(filler);
                _outboundEndedWithCarriageReturn = index == data.Length - 1;
            }
            return [.. output];
        }
    }

    /// <summary>
    /// 构造 NAWS 子协商帧;NAWS 未启用或尺寸没变时返回 <see langword="null" />。
    /// 载荷里等于 0xFF 的字节按 RFC 1073 双写(宽或高恰为 255 时才会遇到)。
    /// </summary>
    /// <param name="columns">列数。</param>
    /// <param name="rows">行数。</param>
    /// <returns>要发送的字节;无需发送时为 null。</returns>
    public byte[]? BuildWindowSize(int columns, int rows)
    {
        lock (_gate)
        {
            int normalizedColumns = Normalize(columns, _columns);
            int normalizedRows = Normalize(rows, _rows);
            bool unchanged = normalizedColumns == _columns && normalizedRows == _rows;
            _columns = normalizedColumns;
            _rows = normalizedRows;
            return !_localEnabled.Contains(TelnetProtocol.OptionNaws) || unchanged
                ? null
                : BuildWindowSizeFrame(normalizedColumns, normalizedRows);
        }
    }

    private static byte[] BuildWindowSizeFrame(int columns, int rows)
    {
        List<byte> frame =
        [
            TelnetProtocol.Iac,
            TelnetProtocol.Sb,
            TelnetProtocol.OptionNaws
        ];
        AppendEscaped(frame, (byte)(columns >> 8));
        AppendEscaped(frame, (byte)(columns & 0xFF));
        AppendEscaped(frame, (byte)(rows >> 8));
        AppendEscaped(frame, (byte)(rows & 0xFF));
        frame.Add(TelnetProtocol.Iac);
        frame.Add(TelnetProtocol.Se);
        return [.. frame];
    }

    private void Negotiate(byte command, byte option, List<byte> responses)
    {
        switch (command)
        {
            // 对端说"我要启用 x":我们想要就 DO,不想要就 DONT。
            case TelnetProtocol.Will:
                if (WantRemote(option))
                {
                    bool requested = _remoteRequested.Remove(option);
                    // 状态变了才回;是对我们 DO 的确认时也不回(RFC 1143),否则两端对刷。
                    if (_remoteEnabled.Add(option) && !requested)
                    {
                        Command(responses, TelnetProtocol.Do, option);
                    }
                    break;
                }
                Command(responses, TelnetProtocol.Dont, option);
                break;

            // 对端说"我不启用 x":拒绝我们的请求时不回,撤销已生效的选项时回 DONT。
            case TelnetProtocol.Wont:
                if (_remoteRequested.Remove(option))
                {
                    _ = _remoteEnabled.Remove(option);
                    break;
                }
                if (_remoteEnabled.Remove(option))
                {
                    Command(responses, TelnetProtocol.Dont, option);
                }
                break;

            // 对端说"请你启用 x":我们能做就 WILL。
            case TelnetProtocol.Do:
                if (WantLocal(option))
                {
                    bool requested = _localRequested.Remove(option);
                    if (_localEnabled.Add(option) && !requested)
                    {
                        Command(responses, TelnetProtocol.Will, option);
                    }
                    if (option == TelnetProtocol.OptionNaws)
                    {
                        // NAWS 一旦启用必须立刻上报一次当前尺寸,否则对端一直按 80x24 画,
                        // 直到用户碰巧拉一下窗口才对上(htop/vim 在此之前全是错位的)。
                        responses.AddRange(BuildWindowSizeFrame(_columns, _rows));
                    }
                    break;
                }
                Command(responses, TelnetProtocol.Wont, option);
                break;

            // 对端说"请你别启用 x"。
            case TelnetProtocol.Dont:
                if (_localRequested.Remove(option))
                {
                    _ = _localEnabled.Remove(option);
                    break;
                }
                if (_localEnabled.Remove(option))
                {
                    Command(responses, TelnetProtocol.Wont, option);
                }
                break;
        }
    }

    private void HandleSubnegotiation(List<byte> responses)
    {
        if (_subnegotiation.Count == 0)
        {
            return;
        }
        byte option = _subnegotiation[0];
        if (option != TelnetProtocol.OptionTerminalType
            || _subnegotiation.Count < 2
            || _subnegotiation[1] != TelnetProtocol.TerminalTypeSend)
        {
            return;
        }
        // IAC SB 24 IS <term> IAC SE。对端可能反复 SEND 以枚举我们支持的类型;
        // 我们只有一个,按惯例每次都回同一个(枚举方看到重复即停止)。
        responses.Add(TelnetProtocol.Iac);
        responses.Add(TelnetProtocol.Sb);
        responses.Add(TelnetProtocol.OptionTerminalType);
        responses.Add(TelnetProtocol.TerminalTypeIs);
        foreach (byte value in Encoding.ASCII.GetBytes(TerminalTypeName()))
        {
            AppendEscaped(responses, value);
        }
        responses.Add(TelnetProtocol.Iac);
        responses.Add(TelnetProtocol.Se);
    }

    /// <summary>TERM 名:表单留空时退回 <c>xterm-256color</c>,并裁到 40 字符以内。</summary>
    private string TerminalTypeName()
    {
        string name = string.IsNullOrWhiteSpace(config.TerminalType) ? "xterm-256color" : config.TerminalType.Trim();
        return name.Length > 40 ? name[..40] : name;
    }

    /// <summary>我们希望对端启用的选项。其余一律 DONT —— 不认识的选项开着只会带来意外。</summary>
    private bool WantRemote(byte option) => option switch
    {
        TelnetProtocol.OptionEcho => true,
        TelnetProtocol.OptionSuppressGoAhead => true,
        TelnetProtocol.OptionBinary => config.RequestBinary,
        _ => false
    };

    /// <summary>我们自己能提供的选项。</summary>
    private bool WantLocal(byte option) => option switch
    {
        TelnetProtocol.OptionTerminalType => true,
        TelnetProtocol.OptionNaws => true,
        TelnetProtocol.OptionSuppressGoAhead => true,
        TelnetProtocol.OptionBinary => config.RequestBinary,
        // ECHO 由对端做。我们回显自己的输入是"本地回显",那是显示层的事,
        // 不该让对端以为我们会把它的输出再回给它。
        _ => false
    };

    /// <summary>
    /// 写一个净数据字节。非 BINARY 入方向时按 RFC 854 把 <c>CR NUL</c> 归一成裸 CR:
    /// NUL 喂进 VT 引擎虽然无害,但会污染回滚缓冲与"导出缓冲区"的结果。
    /// </summary>
    private void Emit(List<byte> data, byte value)
    {
        if (!_remoteEnabled.Contains(TelnetProtocol.OptionBinary) && _lastWasCarriageReturn && value == 0x00)
        {
            _lastWasCarriageReturn = false;
            return;
        }
        _lastWasCarriageReturn = value == 0x0D;
        data.Add(value);
    }

    private bool IsEnabled(HashSet<byte> options, byte option)
    {
        lock (_gate)
        {
            return options.Contains(option);
        }
    }

    private void RequestLocal(List<byte> output, byte option)
    {
        if (!_localEnabled.Contains(option) && _localRequested.Add(option))
        {
            Command(output, TelnetProtocol.Will, option);
        }
    }

    private void RequestRemote(List<byte> output, byte option)
    {
        if (!_remoteEnabled.Contains(option) && _remoteRequested.Add(option))
        {
            Command(output, TelnetProtocol.Do, option);
        }
    }

    private static void AppendEscaped(List<byte> output, byte value)
    {
        output.Add(value);
        if (value == TelnetProtocol.Iac)
        {
            output.Add(TelnetProtocol.Iac);
        }
    }

    private static void Command(List<byte> output, byte command, byte option)
    {
        output.Add(TelnetProtocol.Iac);
        output.Add(command);
        output.Add(option);
    }

    /// <summary>行列钳到 1–65535(NAWS 是两个 16 位值);非法值退回上一次的有效值。</summary>
    private static int Normalize(int value, int fallback) => value is > 0 and <= 65535 ? value : fallback;
}
