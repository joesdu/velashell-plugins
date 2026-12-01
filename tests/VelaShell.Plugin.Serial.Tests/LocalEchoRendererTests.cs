using System.Text;

namespace VelaShell.Plugin.Serial.Tests;

/// <summary>
/// 本地回显的显示规则:按键 → 屏幕上该出现的字节。期望值按字节手写。
/// <para>Telnet 插件里有一份相同的实现与相同的用例,改一边请同步另一边。</para>
/// </summary>
[TestClass]
public sealed class LocalEchoRendererTests
{
    private static string Render(LocalEchoRenderer renderer, string input) =>
        Encoding.UTF8.GetString(renderer.Render(Encoding.UTF8.GetBytes(input)));

    [TestMethod]
    public void BareCr_IsShownAsANewLine()
    {
        // 只回行首不下移的话,对端的应答会盖掉刚敲的那一行。
        Assert.AreEqual("hi\r\n", Render(new(), "hi\r"));
    }

    [TestMethod]
    public void BareLf_IsShownAsANewLine_NotAStaircase()
    {
        // "回车发 LF" 模式下上线的是裸 LF:只下移不回行首就是阶梯。
        Assert.AreEqual("hi\r\n", Render(new(), "hi\n"));
    }

    [TestMethod]
    public void CrLf_IsOneNewLine_EvenWhenSplitAcrossWrites()
    {
        var renderer = new LocalEchoRenderer();
        Assert.AreEqual("\r\n", Render(renderer, "\r\n"));
        Assert.AreEqual("a\r\n", Render(renderer, "a\r"));
        Assert.AreEqual("b", Render(renderer, "\nb"));
    }

    [TestMethod]
    public void Backspace_ErasesTheLastCharacter_ButNeverThePrompt()
    {
        var renderer = new LocalEchoRenderer();
        // DEL(0x7F,多数终端的退格键)与 BS(0x08)都擦一格:退格、空格盖掉、再退格。
        Assert.AreEqual("ab\b \b", Render(renderer, "ab\x7f"));
        Assert.AreEqual("\b \b", Render(renderer, "\b"));
        // 本行敲的字已经擦完,再退格不能吃到行首前面的提示符。
        Assert.AreEqual(string.Empty, Render(renderer, "\x7f\x7f"));
    }

    [TestMethod]
    public void Backspace_DoesNotCrossANewLine()
    {
        var renderer = new LocalEchoRenderer();
        _ = Render(renderer, "abc\r");
        Assert.AreEqual(string.Empty, Render(renderer, "\x7f"));
    }

    [TestMethod]
    public void Backspace_ErasesBothCellsOfAWideCharacter()
    {
        var renderer = new LocalEchoRenderer();
        Assert.AreEqual("中", Render(renderer, "中"));
        Assert.AreEqual("\b\b  \b\b", Render(renderer, "\x7f"));
        Assert.AreEqual("é\b \b", Render(new(), "é\x7f"));
    }

    [TestMethod]
    public void CursorKeys_AreNotEchoed()
    {
        // 方向键喂回去就是在本地真的移动光标。CSI(ESC [)与 SS3(ESC O)两种写法都要吞。
        Assert.AreEqual("ab", Render(new(), "a\x1b[Ab\x1bOD"));
        Assert.AreEqual("x", Render(new(), "\x1b[1;5Cx"));
    }

    [TestMethod]
    public void ControlSequence_SplitAcrossWrites_IsStillSwallowed()
    {
        var renderer = new LocalEchoRenderer();
        Assert.AreEqual(string.Empty, Render(renderer, "\x1b["));
        Assert.AreEqual("z", Render(renderer, "Az"));
    }

    [TestMethod]
    public void LoneEscape_DoesNotEatTheNextCharacter()
    {
        // vi 用户按一下 ESC 再敲 i:ESC 本身不显示,i 必须显示。
        Assert.AreEqual("i", Render(new(), "\x1bi"));
    }

    [TestMethod]
    public void OtherControlCharacters_HaveNoGlyph()
    {
        Assert.AreEqual("ab", Render(new(), "a\u0003\u0004b"));
        Assert.AreEqual("a\tb", Render(new(), "a\tb"));
    }
}
