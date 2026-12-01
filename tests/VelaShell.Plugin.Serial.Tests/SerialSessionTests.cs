using System.IO.Ports;
using System.Text;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Serial.Tests;

/// <summary>
/// 会话:读循环、EOF 归一化、写侧序列化与控制线动作。
/// 全部跑在 <see cref="FakeSerialPort" /> 上 —— 串口没有环回可用,而这几条恰恰是
/// "真机上偶尔出事、事后无从复现"的地方。
/// </summary>
[TestClass]
public sealed class SerialSessionTests
{
    private static SerialConfig Config(
        SerialEnterMode enterMode = SerialEnterMode.Cr,
        bool localEcho = false,
        bool implicitLf = false,
        int delayPerByteMs = 0) =>
        new("COM-TEST", 115200, 8, StopBits.One, Parity.None, Handshake.None,
            Dtr: true, Rts: true, enterMode, implicitLf, ImplicitCr: false, localEcho,
            SerialConfig.ParseDelay(delayPerByteMs), TimeSpan.Zero);

    private static SerialSession Open(FakeSerialPort port, SerialConfig? config = null) =>
        SerialSession.Connect(config ?? Config(), new CollectingLogger(), _ => port);

    /// <summary>读满 <paramref name="expected" /> 个字节,或到超时为止。</summary>
    private static async Task<byte[]> ReadExactAsync(SerialSession session, int expected)
    {
        var got = new List<byte>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[64];
        while (got.Count < expected)
        {
            int read = await session.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                break;
            }
            got.AddRange(buffer.AsSpan(0, read));
        }
        return [.. got];
    }

    [TestMethod]
    public async Task Read_DeliversWhatTheDeviceSent()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);
        port.Feed(Encoding.ASCII.GetBytes("hello"));

        byte[] got = await ReadExactAsync(session, 5);

        Assert.AreEqual("hello", Encoding.ASCII.GetString(got));
    }

    [TestMethod]
    public async Task Read_AppliesTheReceiveDiscipline()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port, Config(implicitLf: true));
        port.Feed("a\rb"u8.ToArray());

        byte[] got = await ReadExactAsync(session, 4);

        Assert.AreSequenceEqual("a\r\nb"u8.ToArray(), got);
    }

    [TestMethod]
    public async Task Read_SpansMoreThanOneCallWhenTheBufferIsSmall()
    {
        // 宿主给的缓冲区未必装得下一整块;剩下的必须留到下一次读,不能丢。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);
        port.Feed(Encoding.ASCII.GetBytes("abcdef"));

        byte[] small = new byte[2];
        var got = new List<byte>();
        for (int i = 0; i < 3; i++)
        {
            int read = await session.ReadAsync(small, CancellationToken.None);
            got.AddRange(small.AsSpan(0, read));
        }

        Assert.AreEqual("abcdef", Encoding.ASCII.GetString([.. got]));
    }

    [TestMethod]
    public async Task Read_ReturnsEofWhenTheAdapterIsUnplugged()
    {
        // 这是串口最典型的"异常":USB 转串口被拔掉,驱动层一路抛 IOException。
        // **必须归一成 EOF** —— 抛给宿主只会得到一个红色异常框,而归一成 EOF
        // 才能走到标签页那条"已断开 + 可重连"的既有路径上。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);
        port.Feed(Encoding.ASCII.GetBytes("hi"));
        _ = await ReadExactAsync(session, 2);

        port.Fail(new IOException("The device is not connected."));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int read = await session.ReadAsync(new byte[16], timeout.Token);
        Assert.AreEqual(0, read, "拔线应当表现为 EOF 而不是异常");
    }

    [TestMethod]
    public async Task Read_ReturnsEofAfterUnauthorizedAccess()
    {
        // 设备断电 / 驱动卸载在 Windows 上给的是 UnauthorizedAccessException,同样归一。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);
        port.Fail(new UnauthorizedAccessException());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, await session.ReadAsync(new byte[16], timeout.Token));
    }

    [TestMethod]
    public async Task Dispose_ClosesThePortFromTheReaderThread()
    {
        // 端口由**读线程自己**在退出时关 —— 这正是绕开 dotnet/runtime#20362
        // (Close() 在硬件流控卡住时永久阻塞)的做法。
        var port = new FakeSerialPort();
        SerialSession session = Open(port);

        await session.DisposeAsync();

        Assert.IsTrue(port.IsDisposed);
        Assert.IsFalse(session.IsOpen);
    }

    [TestMethod]
    public async Task Dispose_IsIdempotent()
    {
        var port = new FakeSerialPort();
        SerialSession session = Open(port);

        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.IsTrue(port.IsDisposed);
    }

    [TestMethod]
    public async Task Read_ReturnsEofAfterDispose()
    {
        var port = new FakeSerialPort();
        SerialSession session = Open(port);
        await session.DisposeAsync();

        Assert.AreEqual(0, await session.ReadAsync(new byte[16], CancellationToken.None));
    }

    [TestMethod]
    public async Task Write_PutsBytesOnTheWireUnchangedByDefault()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);

        await session.WriteAsync("ls\r"u8.ToArray(), CancellationToken.None);

        Assert.AreSequenceEqual("ls\r"u8.ToArray(), port.Written);
    }

    [TestMethod]
    public async Task Write_AppliesTheEnterModeRewrite()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port, Config(SerialEnterMode.CrLf));

        await session.WriteAsync("x\r"u8.ToArray(), CancellationToken.None);

        Assert.AreSequenceEqual("x\r\n"u8.ToArray(), port.Written);
    }

    [TestMethod]
    public async Task Write_EchoesLocallyBeforeTheDeviceAnswers()
    {
        // 对着从不回显的设备(裸 UART 模块),没有这条用户就是"打字看不见"。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port, Config(localEcho: true));

        await session.WriteAsync("A\r"u8.ToArray(), CancellationToken.None);
        byte[] echoed = await ReadExactAsync(session, 3);

        Assert.AreSequenceEqual("A\r\n"u8.ToArray(), echoed);
        Assert.AreSequenceEqual("A\r"u8.ToArray(), port.Written, "回显只影响屏幕:线上不该多出那个补显用的 LF");
    }

    [TestMethod]
    public async Task Write_DoesNotEchoWhenEchoIsOff()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);

        await session.WriteAsync("A"u8.ToArray(), CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        int read = 0;
        try
        {
            read = await session.ReadAsync(new byte[8], timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 期望的:没有东西可读。
        }
        Assert.AreEqual(0, read);
    }

    [TestMethod]
    public async Task Write_IsSerialisedAcrossConcurrentCallers()
    {
        // SDK 明写了写会被界面线程与后台任务并发调用。不序列化的后果是
        // "两次粘贴的字节互相穿插",而且节流路径下窗口更大。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port, Config(delayPerByteMs: 1));
        byte[] first = [.. Enumerable.Repeat((byte)'a', 8)];
        byte[] second = [.. Enumerable.Repeat((byte)'b', 8)];

        await Task.WhenAll(
            session.WriteAsync(first, CancellationToken.None).AsTask(),
            session.WriteAsync(second, CancellationToken.None).AsTask());

        string written = Encoding.ASCII.GetString(port.Written);
        Assert.IsTrue(written is "aaaaaaaabbbbbbbb" or "bbbbbbbbaaaaaaaa",
            $"两次写不该交织,实际写出的是 {written}");
    }

    [TestMethod]
    public async Task Write_AfterDispose_IsANoOp()
    {
        var port = new FakeSerialPort();
        SerialSession session = Open(port);
        await session.DisposeAsync();

        await session.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);

        Assert.IsEmpty(port.Written);
    }

    [TestMethod]
    public async Task Resize_IsANoOp()
    {
        // 串口没有窗口尺寸这回事。抛异常会让每一次拉窗口都在日志里刷一条。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);

        await session.ResizeAsync(200, 60, CancellationToken.None);
    }

    // ── 带外动作 ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task SendBreak_AssertsThenClearsTheLine()
    {
        // Cisco ROMMON 口令恢复、U-Boot 打断自动启动、内核 SysRq —— 都靠它。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);

        Assert.IsTrue(await session.SendBreakAsync(CancellationToken.None));

        Assert.AreSequenceEqual([true, false], port.BreakStates);
    }

    [TestMethod]
    public async Task Pulse_ReturnsTheLineToWhereItWas()
    {
        // 复位开发板:翻转 → 等 → **翻回**。不翻回的话板子就一直按着复位不放。
        var port = new FakeSerialPort { DtrEnable = true };
        await using SerialSession session = Open(port);

        Assert.IsTrue(await session.PulseAsync(SerialControlLine.Dtr, CancellationToken.None));

        Assert.IsTrue(port.DtrEnable);
    }

    [TestMethod]
    public async Task Toggle_FlipsAndHolds()
    {
        var port = new FakeSerialPort { DtrEnable = true };
        await using SerialSession session = Open(port);

        Assert.IsTrue(await session.ToggleAsync(SerialControlLine.Dtr, CancellationToken.None));

        Assert.IsFalse(port.DtrEnable);
    }

    [TestMethod]
    public async Task Toggle_LeavesRtsAloneWhenTheDriverOwnsIt()
    {
        // 流控制取 RTS/CTS 时 RtsEnable 的 setter 会直接抛 InvalidOperationException,
        // 不是"设了没生效"。
        var port = new FakeSerialPort { CanControlRts = false, RtsEnable = true };
        await using SerialSession session = Open(port);

        _ = await session.ToggleAsync(SerialControlLine.Rts, CancellationToken.None);

        Assert.IsTrue(port.RtsEnable);
    }

    [TestMethod]
    public async Task ControlActions_AreNoOpsAfterDispose()
    {
        var port = new FakeSerialPort();
        SerialSession session = Open(port);
        await session.DisposeAsync();

        Assert.IsFalse(await session.SendBreakAsync(CancellationToken.None));
        Assert.IsEmpty(port.BreakStates);
    }

    [TestMethod]
    public async Task Write_RaisesActivitySoCommandsCanFindTheSession()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port);
        SerialSession? seen = null;
        session.Activity += s => seen = s;

        await session.WriteAsync("x"u8.ToArray(), CancellationToken.None);

        Assert.AreSame(session, seen);
    }

    // ── 本地回显的显示 ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task Write_LfMode_EchoesANewLine_NotAStaircase()
    {
        // "回车发 LF" 时上线的是裸 LF;原样回显只下移不回行首,每敲一行就往右挪一截。
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port, Config(SerialEnterMode.Lf, localEcho: true));

        await session.WriteAsync("AT\r"u8.ToArray(), CancellationToken.None);
        byte[] echoed = await ReadExactAsync(session, 4);

        Assert.AreSequenceEqual("AT\r\n"u8.ToArray(), echoed);
        Assert.AreSequenceEqual("AT\n"u8.ToArray(), port.Written);
    }

    [TestMethod]
    public async Task Write_EchoesBackspaceAsAnErase()
    {
        var port = new FakeSerialPort();
        await using SerialSession session = Open(port, Config(localEcho: true));

        await session.WriteAsync("ab\x7f"u8.ToArray(), CancellationToken.None);
        byte[] echoed = await ReadExactAsync(session, 5);

        Assert.AreSequenceEqual("ab\b \b"u8.ToArray(), echoed);
        Assert.AreSequenceEqual("ab\x7f"u8.ToArray(), port.Written, "线上照发 DEL,擦字只是显示");
    }

    // ── 发送节流 ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task PacedWrite_NeverRunsOnTheCallersThread()
    {
        // 只设了行间隔时,以前的第一次 Task.Delay(0) 会同步完成:整行的阻塞写跑在调用方(可能是界面线程)上。
        var port = new ThreadRecordingPort();
        SerialConfig config = Config() with { TxDelayPerLine = TimeSpan.FromMilliseconds(5) };
        await using var session = SerialSession.Connect(config, new CollectingLogger(), _ => port);
        int caller = Environment.CurrentManagedThreadId;

        await session.WriteAsync("ab\r"u8.ToArray(), CancellationToken.None);

        Assert.AreSequenceEqual("ab\r"u8.ToArray(), port.Inner.Written);
        Assert.DoesNotContain(caller, port.WriterThreads);
    }

    [TestMethod]
    public async Task Dispose_StopsAPacedWriteInProgress()
    {
        // 50ms/字节 × 100 字节 = 5 秒。关标签不能等它写完,也不能让关闭路径抛异常。
        var port = new FakeSerialPort();
        SerialSession session = Open(port, Config(delayPerByteMs: 50));
        Task writing = session.WriteAsync(new byte[100], CancellationToken.None).AsTask();
        await Task.Delay(200);

        await session.DisposeAsync();
        await writing.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsLessThan(100, port.Written.Length);
    }

    [TestMethod]
    [DataRow("a\r\nb", 1, false, DisplayName = "CR followed by LF")]
    [DataRow("a\r\nb", 2, true, DisplayName = "LF after CR")]
    [DataRow("a\rb", 1, true, DisplayName = "bare CR")]
    [DataRow("a\r", 1, true, DisplayName = "CR at the end")]
    [DataRow("a\nb", 1, true, DisplayName = "bare LF")]
    [DataRow("ab", 0, false, DisplayName = "text")]
    public void EndsLine_CountsCrLfAsOneLine(string text, int index, bool expected)
    {
        // CR LF 只算一行:"回车发 CR LF" 时每行只等一次行间隔。
        Assert.AreEqual(expected, SerialSession.EndsLine(Encoding.ASCII.GetBytes(text), index));
    }

    [TestMethod]
    public void PacingWait_IsFinerThanTheSystemTimer()
    {
        // Task.Delay(1ms) 在 Windows 上实际约 15.6ms:十次就是 150ms 以上。上界放宽到 100ms,
        // 只钉"不是定时器粒度",不在繁忙的 CI 上赌精确值。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
        {
            SerialSession.PacingWait(TimeSpan.FromMilliseconds(2), CancellationToken.None);
        }
        clock.Stop();

        Assert.IsGreaterThanOrEqualTo(20L, clock.ElapsedMilliseconds);
        Assert.IsLessThan(100L, clock.ElapsedMilliseconds);
    }

    [TestMethod]
    public void PacingWait_WakesUpWhenCancelled()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        _ = Assert.ThrowsExactly<OperationCanceledException>(
            () => SerialSession.PacingWait(TimeSpan.FromSeconds(30), cancel.Token));

        Assert.IsLessThan(5000L, clock.ElapsedMilliseconds);
    }

    /// <summary>记下每次写发生在哪条线程上的端口。</summary>
    private sealed class ThreadRecordingPort : ISerialPortHandle
    {
        private readonly System.Collections.Concurrent.ConcurrentBag<int> _threads = [];

        public FakeSerialPort Inner { get; } = new();

        public int[] WriterThreads => [.. _threads];

        public string PortName => Inner.PortName;

        public bool CanControlRts => Inner.CanControlRts;

        public bool DtrEnable { get => Inner.DtrEnable; set => Inner.DtrEnable = value; }

        public bool RtsEnable { get => Inner.RtsEnable; set => Inner.RtsEnable = value; }

        public int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);

        public void Write(byte[] buffer, int offset, int count)
        {
            _threads.Add(Environment.CurrentManagedThreadId);
            Inner.Write(buffer, offset, count);
        }

        public void SetBreak(bool on) => Inner.SetBreak(on);

        public void Dispose() => Inner.Dispose();
    }
}
