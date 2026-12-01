using System.IO.Ports;
using System.Text;

namespace VelaShell.Plugin.Serial.Tests;

/// <summary>
/// 行规程:串口最容易出错、也最容易被"看着好像对了"糊弄过去的一层。
/// 期望值一律按字节手写,不是"跑一遍看输出写什么"。
/// </summary>
[TestClass]
public sealed class SerialLineDisciplineTests
{
    private const byte Cr = 0x0D;
    private const byte Lf = 0x0A;

    private static SerialConfig Config(
        bool implicitLf = false,
        bool implicitCr = false,
        SerialEnterMode enterMode = SerialEnterMode.Cr) =>
        new("COM1", 115200, 8, StopBits.One, Parity.None, Handshake.None,
            Dtr: true, Rts: true, enterMode, implicitLf, implicitCr, LocalEcho: false,
            TxDelayPerByte: TimeSpan.Zero, TxDelayPerLine: TimeSpan.Zero);

    private static byte[] Receive(SerialLineDiscipline discipline, params byte[] data) =>
        discipline.Receive(data).ToArray();

    // ── 入方向 ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void Receive_WithBothSwitchesOff_PassesBytesThrough()
    {
        var discipline = new SerialLineDiscipline(Config());

        byte[] result = Receive(discipline, "a\rb\n"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'a', Cr, (byte)'b', Lf], result);
    }

    [TestMethod]
    public void Receive_ImplicitLf_TerminatesABareCr()
    {
        // 症状:设备只发 CR,于是每一行都盖在上一行上。这是串口最常见的一条抱怨。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));

        byte[] result = Receive(discipline, "a\rb"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'a', Cr, Lf, (byte)'b'], result);
    }

    [TestMethod]
    public void Receive_ImplicitLf_LeavesAProperCrLfAlone()
    {
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));

        byte[] result = Receive(discipline, "a\r\nb"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'a', Cr, Lf, (byte)'b'], result);
    }

    [TestMethod]
    public void Receive_ImplicitLf_HandlesConsecutiveCrs()
    {
        // CR CR 是"回行首两次"。开了补 LF 就该是两次换行 —— 漏掉第一次是很容易犯的循环写法错误。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));

        byte[] result = Receive(discipline, "\r\rx"u8.ToArray());

        Assert.AreSequenceEqual([Cr, Lf, Cr, Lf, (byte)'x'], result);
    }

    [TestMethod]
    public void Receive_ImplicitLf_TerminatesACrThatEndsTheChunk()
    {
        // 设备发完 "hello\r" 就不说话了(提示符、进度行)是常态。
        // 把这个 CR 扣下来等下一块,那一行就永远不出现。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));

        byte[] result = Receive(discipline, "h\r"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'h', Cr, Lf], result);
    }

    [TestMethod]
    public void Receive_ImplicitLf_DoesNotDoubleWhenCrLfIsSplitAcrossChunks()
    {
        // 上一条的代价:先补了 LF,那么紧接着到货的那个 LF 必须吞掉,
        // 否则一次 CRLF 被读取切开就变成了空行。**跨块状态**正是这层最容易漏的地方。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));

        byte[] first = Receive(discipline, "h\r"u8.ToArray());
        byte[] second = Receive(discipline, "\ni"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'h', Cr, Lf], first);
        Assert.AreSequenceEqual([(byte)'i'], second);
    }

    [TestMethod]
    public void Receive_ImplicitLf_SwallowsOnlyTheImmediateLf()
    {
        // 吞掉的必须只有紧挨着的那一个;第二块开头是别的字节时,一个字节都不能少。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));

        _ = Receive(discipline, "\r"u8.ToArray());
        byte[] second = Receive(discipline, "x\n"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'x', Lf], second, "上一块末尾那个 CR 已经结清,第二块开头不该再补 LF;而这里的裸 LF 也不该被吞");
    }

    [TestMethod]
    public void Receive_ImplicitCr_FixesTheStaircase()
    {
        // 症状:设备只发 LF,VT 引擎只下移不回行首,输出一路往右下走成阶梯。
        var discipline = new SerialLineDiscipline(Config(implicitCr: true));

        byte[] result = Receive(discipline, "a\nb"u8.ToArray());

        Assert.AreSequenceEqual([(byte)'a', Cr, Lf, (byte)'b'], result);
    }

    [TestMethod]
    public void Receive_ImplicitCr_LeavesAProperCrLfAlone()
    {
        var discipline = new SerialLineDiscipline(Config(implicitCr: true));

        byte[] result = Receive(discipline, "\r\n"u8.ToArray());

        Assert.AreSequenceEqual([Cr, Lf], result);
    }

    [TestMethod]
    public void Receive_ImplicitCr_LeavesACrLfSplitAcrossChunksAlone()
    {
        var discipline = new SerialLineDiscipline(Config(implicitCr: true));

        _ = Receive(discipline, "a\r"u8.ToArray());
        byte[] second = Receive(discipline, "\nb"u8.ToArray());

        Assert.AreSequenceEqual([Lf, (byte)'b'], second, "上一块以 CR 收尾,这个 LF 就是它的另一半,不该再补一个 CR");
    }

    // ── 出方向 ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void Transmit_Cr_IsTheIdentity()
    {
        // 默认路径。传输层不碰字节 —— 粘贴内容与 ZMODEM 帧因此天然安全。
        var discipline = new SerialLineDiscipline(Config());
        byte[] payload = [0x00, 0xFF, Cr, Lf, 0x18];

        Assert.AreSequenceEqual(payload, discipline.Transmit(payload).ToArray());
    }

    [TestMethod]
    public void Transmit_CrLf_ExpandsABareCr()
    {
        var discipline = new SerialLineDiscipline(Config(enterMode: SerialEnterMode.CrLf));

        byte[] result = discipline.Transmit("ls\r"u8.ToArray()).ToArray();

        Assert.AreSequenceEqual([(byte)'l', (byte)'s', Cr, Lf], result);
    }

    [TestMethod]
    public void Transmit_CrLf_DoesNotDoubleAnExistingCrLf()
    {
        // 粘贴一段 Windows 换行的文本时,不做这条判断就会把每一行都打成 CR LF LF。
        var discipline = new SerialLineDiscipline(Config(enterMode: SerialEnterMode.CrLf));

        byte[] result = discipline.Transmit("a\r\nb"u8.ToArray()).ToArray();

        Assert.AreSequenceEqual([(byte)'a', Cr, Lf, (byte)'b'], result);
    }

    [TestMethod]
    public void Transmit_Lf_ReplacesCrAndCollapsesCrLf()
    {
        var discipline = new SerialLineDiscipline(Config(enterMode: SerialEnterMode.Lf));

        Assert.AreSequenceEqual([(byte)'a', Lf], discipline.Transmit("a\r"u8.ToArray()).ToArray());
        Assert.AreSequenceEqual([(byte)'a', Lf], discipline.Transmit("a\r\n"u8.ToArray()).ToArray());
    }

    [TestMethod]
    public void Transmit_CrLf_DoesNotDoubleACrLfSplitAcrossWrites()
    {
        // 宿主分块写入一段粘贴时,CRLF 可能正好切在两块之间:前一块的 CR 已经发成 CR LF,
        // 后一块开头那个 LF 是同一个换行的后半截,再发就多出一个空行。
        var discipline = new SerialLineDiscipline(Config(enterMode: SerialEnterMode.CrLf));

        byte[] first = discipline.Transmit("a\r"u8.ToArray()).ToArray();
        byte[] second = discipline.Transmit("\nb"u8.ToArray()).ToArray();

        Assert.AreSequenceEqual([(byte)'a', Cr, Lf], first);
        Assert.AreSequenceEqual([(byte)'b'], second);
    }

    [TestMethod]
    public void Transmit_Lf_DoesNotDoubleACrLfSplitAcrossWrites()
    {
        var discipline = new SerialLineDiscipline(Config(enterMode: SerialEnterMode.Lf));

        byte[] first = discipline.Transmit("a\r"u8.ToArray()).ToArray();
        byte[] second = discipline.Transmit("\nb"u8.ToArray()).ToArray();

        Assert.AreSequenceEqual([(byte)'a', Lf], first);
        Assert.AreSequenceEqual([(byte)'b'], second);
    }

    [TestMethod]
    public void Transmit_OnlySwallowsTheLfImmediatelyAfterASplitCr()
    {
        // 前一块不是以 CR 收尾时,下一块开头的 LF 是真的换行,必须照发。
        var discipline = new SerialLineDiscipline(Config(enterMode: SerialEnterMode.CrLf));

        _ = discipline.Transmit("a\r"u8.ToArray());
        _ = discipline.Transmit("b"u8.ToArray());
        byte[] third = discipline.Transmit("\n"u8.ToArray()).ToArray();

        Assert.AreSequenceEqual([Lf], third);
    }

    [TestMethod]
    public void Receive_IsByteTransparent()
    {
        // 8 位透明:0x00 与 0xFF 必须原样过去。ZMODEM 与固件烧写全靠这一条,
        // 而破坏它的表现是"平时都好、传文件时随机损坏"。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true, implicitCr: true));
        byte[] payload = [.. Enumerable.Range(0, 256).Select(static i => (byte)i).Where(static b => b is not (Cr or Lf))];

        byte[] result = Receive(discipline, payload);

        Assert.AreSequenceEqual(payload, result);
    }

    [TestMethod]
    public void Receive_HandlesUtf8SplitAcrossChunks()
    {
        // 行规程只认 CR/LF 两个字节,多字节字符被切开也不该受影响 ——
        // 解码是宿主 VT 引擎的事,这一层碰它就是越界。
        var discipline = new SerialLineDiscipline(Config(implicitLf: true));
        byte[] utf8 = Encoding.UTF8.GetBytes("中文");

        byte[] first = Receive(discipline, utf8[..3]);
        byte[] second = Receive(discipline, utf8[3..]);

        Assert.AreSequenceEqual(utf8, [.. first, .. second]);
    }
}
