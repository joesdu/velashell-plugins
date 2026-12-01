using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using VelaShell.Plugin.DockerPanel.Docker;

namespace VelaShell.Plugin.DockerPanel.Tests;

/// <summary>
/// Docker 层几处真机才会撞上的问题:凭据头的填充、仓库键的写法、写回文件丢属主与权限、
/// 长文件名、符号链接、BusyBox 的 ls、连接池被长连接吃光、帧解码的内存上限、大文件差异。
/// </summary>
[TestClass]
public class DockerCoreFixTests
{
    // ── X-Registry-Auth ─────────────────────────────────────────

    [TestMethod]
    public void RegistryAuthHeader_KeepsBase64PaddingForEveryCredentialLength()
    {
        // daemon 用 Go 的 base64.URLEncoding(带填充)严格解码。去掉 = 的话,
        // JSON 长度不是 3 的倍数的那三分之二凭据会解出 "unexpected EOF"。
        for (int length = 1; length <= 12; length++)
        {
            var entry = new DockerAuthEntry { Username = new string('u', length), Password = "p+/?" + new string('x', length) };
            string? header = RegistryAuthProvider.BuildAuthHeader(entry, "ghcr.io");

            Assert.IsNotNull(header);
            Assert.AreEqual(0, header.Length % 4, $"长度 {length}:带填充的 base64 长度必须是 4 的倍数");
            Assert.IsFalse(header.Contains('+') || header.Contains('/'), "必须是 URL 安全字母表");
            // 严格解码:还原成标准字母表后交给不容忍缺填充的 Convert.FromBase64String。
            byte[] decoded = Convert.FromBase64String(header.Replace('-', '+').Replace('_', '/'));
            using var doc = JsonDocument.Parse(decoded);
            Assert.AreEqual(entry.Username, doc.RootElement.GetProperty("username").GetString());
            Assert.AreEqual(entry.Password, doc.RootElement.GetProperty("password").GetString());
        }
    }

    [TestMethod]
    public void RegistryAuth_TreatsExplicitDockerIoAsDockerHub()
    {
        Assert.AreEqual(RegistryAuthProvider.DockerHub, RegistryAuthProvider.ResolveRegistry("docker.io/library/nginx"));
        Assert.AreEqual(RegistryAuthProvider.DockerHub, RegistryAuthProvider.ResolveRegistry("index.docker.io/acme/api"));
        Assert.AreEqual(RegistryAuthProvider.DockerHub, RegistryAuthProvider.ResolveRegistry("registry-1.docker.io/acme/api"));
    }

    [TestMethod]
    public void RegistryAuth_MatchesConfigKeysByNormalisedHostname()
    {
        Dictionary<string, string> auths = new()
        {
            ["https://ghcr.io"] = "ghcr",
            ["https://index.docker.io/v1/"] = "hub",
            ["http://registry.example.com:5000/v2/"] = "private"
        };

        Assert.IsTrue(RegistryAuthProvider.TryFindRegistryEntry(auths, "ghcr.io", out string? ghcr));
        Assert.AreEqual("ghcr", ghcr);
        Assert.IsTrue(RegistryAuthProvider.TryFindRegistryEntry(auths,
            RegistryAuthProvider.ResolveRegistry("docker.io/acme/api"), out string? hub));
        Assert.AreEqual("hub", hub);
        Assert.IsTrue(RegistryAuthProvider.TryFindRegistryEntry(auths, "registry.example.com:5000", out string? priv));
        Assert.AreEqual("private", priv);
        Assert.IsFalse(RegistryAuthProvider.TryFindRegistryEntry(auths, "quay.io", out _));
    }

    // ── tar:属主、权限、长名字、链接 ─────────────────────────────

    [TestMethod]
    public async Task Tar_RoundTripsModeOwnerAndNames()
    {
        byte[] archive = TarUtil.CreateSingleFile("entrypoint.sh", "#!/bin/sh\n"u8, 0b111_101_101, null,
            1000, 1001, "app", "appgroup");

        TarEntryInfo? entry = await TarUtil.ReadFirstEntryAsync(new MemoryStream(archive), 1 << 20, readContent: true,
            CancellationToken.None);

        Assert.IsNotNull(entry);
        Assert.AreEqual(0b111_101_101, entry.Mode);
        Assert.AreEqual(1000, entry.Uid);
        Assert.AreEqual(1001, entry.Gid);
        Assert.AreEqual("app", entry.UserName);
        Assert.AreEqual("appgroup", entry.GroupName);
    }

    [TestMethod]
    public void Tar_WritesLongUtf8NamesThroughAPaxHeader()
    {
        // 150 多字节、带多字节字符 —— ustar 的 100 字节名字段放不下,以前会被静默截断、
        // 甚至劈开一个 UTF-8 字符,写到另一个文件名上去。
        string name = new string('a', 90) + "配置文件-非常长的名字-" + new string('b', 40) + ".conf";
        Assert.IsGreaterThan(100, Encoding.UTF8.GetByteCount(name));
        byte[] archive = TarUtil.CreateSingleFile(name, "x"u8);

        // 用 BCL 的读取器独立校验(Docker 那边是 Go 的 archive/tar,同样认 PAX)。
        using var reader = new TarReader(new MemoryStream(archive));
        TarEntry? entry = reader.GetNextEntry();
        Assert.IsNotNull(entry);
        Assert.AreEqual(name, entry.Name);
        Assert.AreEqual(TarEntryType.RegularFile, entry.EntryType);
    }

    [TestMethod]
    public async Task Tar_ReportsSymlinksInsteadOfPretendingTheyAreMissing()
    {
        byte[] archive = SymlinkTar("nginx.conf", "../nginx-real/nginx.conf");

        TarEntryInfo? entry = await TarUtil.ReadFirstEntryAsync(new MemoryStream(archive), 1 << 20, readContent: true,
            CancellationToken.None);

        Assert.IsNotNull(entry);
        Assert.IsTrue(entry.IsLink);
        Assert.AreEqual("../nginx-real/nginx.conf", entry.LinkName);
    }

    [TestMethod]
    public void ResolveLinkTarget_HandlesRelativeAndAbsoluteTargets()
    {
        Assert.AreEqual("/etc/nginx-real/nginx.conf",
            DockerClient.ResolveLinkTarget("/etc/nginx/nginx.conf", "../nginx-real/nginx.conf"));
        Assert.AreEqual("/usr/share/zoneinfo/UTC", DockerClient.ResolveLinkTarget("/etc/localtime", "/usr/share/zoneinfo/UTC"));
        Assert.AreEqual("/etc/a/b", DockerClient.ResolveLinkTarget("/etc/a/link", "./b"));
        Assert.AreEqual("/x", DockerClient.ResolveLinkTarget("/link", "../../x"));
    }

    private static byte[] SymlinkTar(string name, string target)
    {
        var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target });
        }
        return output.ToArray();
    }

    // ── 经假 daemon 的文件读写 ───────────────────────────────────

    private static FakeResponse Tar(byte[] archive) => new(200, archive, "application/x-tar");

    private static FakeResponse NotFound(string message) => FakeResponse.Json(404, $$"""{"message":"{{message}}"}""");

    private static TarEntry ReadPutEntry(FakeRequest put)
    {
        using var reader = new TarReader(new MemoryStream(put.Body));
        return reader.GetNextEntry() ?? throw new AssertFailedException("PUT 的 tar 里没有条目");
    }

    [TestMethod]
    public async Task ReadFile_FollowsSymlinksAndReturnsOwnerAndMode()
    {
        byte[] real = TarUtil.CreateSingleFile("nginx.conf", "worker_processes 1;\n"u8, 0b110_100_000, null, 101, 101,
            "nginx", "nginx");
        var transport = new FakeDockerTransport(r => r.QueryValue("path") switch
        {
            "/etc/nginx/nginx.conf" => Tar(SymlinkTar("nginx.conf", "../nginx-real/nginx.conf")),
            "/etc/nginx-real/nginx.conf" => Tar(real),
            _ => NotFound("not found")
        });
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        ContainerFile file = await client.ReadFileWithMetadataAsync("c1", "/etc/nginx/nginx.conf");

        Assert.AreEqual("/etc/nginx-real/nginx.conf", file.Path);
        Assert.AreEqual("worker_processes 1;\n", Encoding.UTF8.GetString(file.Content));
        Assert.AreEqual(new ContainerFileMetadata(0b110_100_000, 101, 101, "nginx", "nginx"), file.Metadata);
        byte[] plain = await client.ReadFileAsync("c1", "/etc/nginx/nginx.conf");
        Assert.HasCount(file.Content.Length, plain);
    }

    [TestMethod]
    public async Task ReadFile_GivesUpOnSymlinkLoops()
    {
        var transport = new FakeDockerTransport(r => r.QueryValue("path") switch
        {
            "/a" => Tar(SymlinkTar("a", "b")),
            "/b" => Tar(SymlinkTar("b", "a")),
            _ => NotFound("not found")
        });
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        DockerApiException ex = await Assert.ThrowsExactlyAsync<DockerApiException>(() => client.ReadFileAsync("c1", "/a"));
        Assert.Contains("符号链接", ex.Message);
    }

    [TestMethod]
    public async Task WriteFile_KeepsTheOriginalOwnerAndModeAndWritesThroughTheSymlink()
    {
        // entrypoint.sh 0755、属主 app(1000):写回之后还得是这样,否则容器下次启动就起不来。
        byte[] original = TarUtil.CreateSingleFile("entrypoint.sh", "#!/bin/sh\n"u8, 0b111_101_101, null, 1000, 1000,
            "app", "app");
        var transport = new FakeDockerTransport(r => r.Method switch
        {
            "PUT" => new(200, []),
            _ => r.QueryValue("path") switch
            {
                "/entrypoint.sh" => Tar(SymlinkTar("entrypoint.sh", "app/entrypoint.sh")),
                "/app/entrypoint.sh" => Tar(original),
                _ => NotFound("Could not find the file")
            }
        });
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        await client.WriteFileAsync("c1", "/entrypoint.sh", "#!/bin/sh\necho hi\n"u8.ToArray());

        FakeRequest put = transport.Requests.Single(static r => r.Method == "PUT");
        // 写到链接指向的真文件所在目录 —— 链接本身不被换成普通文件。
        Assert.AreEqual("/app", put.QueryValue("path"));
        TarEntry entry = ReadPutEntry(put);
        Assert.AreEqual("entrypoint.sh", entry.Name);
        Assert.AreEqual((UnixFileMode)0b111_101_101, entry.Mode);
        Assert.AreEqual(1000, entry.Uid);
        Assert.AreEqual(1000, entry.Gid);
    }

    [TestMethod]
    public async Task WriteFile_UsesDefaultsOnlyForNewFiles()
    {
        var transport = new FakeDockerTransport(r => r.Method == "PUT" ? new(200, []) : NotFound("Could not find the file"));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        await client.WriteFileAsync("c1", "/tmp/new.txt", "hello"u8.ToArray());

        TarEntry entry = ReadPutEntry(transport.Requests.Single(static r => r.Method == "PUT"));
        Assert.AreEqual((UnixFileMode)0b110_100_100, entry.Mode);
        Assert.AreEqual(0, entry.Uid);
    }

    [TestMethod]
    public async Task WriteFile_WithExplicitMetadataSkipsTheProbe()
    {
        var transport = new FakeDockerTransport(static _ => new(200, []));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        await client.WriteFileAsync("c1", "/srv/secret.key", "k"u8.ToArray(), new ContainerFileMetadata(0b110_000_000, 33, 33));

        Assert.HasCount(1, transport.Requests);
        TarEntry entry = ReadPutEntry(transport.Requests[0]);
        Assert.AreEqual((UnixFileMode)0b110_000_000, entry.Mode);
        Assert.AreEqual(33, entry.Uid);
    }

    // ── 错误状态码不再被当成内容 ─────────────────────────────────

    [TestMethod]
    public async Task RawInspect_ThrowsOnErrorStatusInsteadOfShowingTheErrorBody()
    {
        var transport = new FakeDockerTransport(static _ => NotFound("No such container: ghost"));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        DockerApiException ex = await Assert.ThrowsExactlyAsync<DockerApiException>(() => client.InspectContainerRawAsync("ghost"));
        Assert.IsTrue(ex.IsNotFound);
        Assert.AreEqual("No such container: ghost", ex.Message);
        _ = await Assert.ThrowsExactlyAsync<DockerApiException>(() => client.ChangesAsync("ghost"));
        _ = await Assert.ThrowsExactlyAsync<DockerApiException>(() => client.StatsSnapshotAsync("ghost"));
    }

    [TestMethod]
    public async Task Changes_StillTreatsJsonNullAsNoChanges()
    {
        var transport = new FakeDockerTransport(static _ => FakeResponse.Json(200, "null"));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        FilesystemChange[] changes = await client.ChangesAsync("c1");

        Assert.IsEmpty(changes);
    }

    // ── 连接池 ──────────────────────────────────────────────────

    [TestMethod]
    public void ConnectionBudget_FitsTheTunnelQuotaAndLeavesRoomForExec()
    {
        Assert.IsGreaterThanOrEqualTo(2, DockerClient.DirectConnections);
        Assert.IsGreaterThanOrEqualTo(4, DockerClient.MaxFollowStreams);
    }

    [TestMethod]
    public async Task LongLivedStreams_DoNotStarveOrdinaryRequests()
    {
        // 以前全部共用一个 6 条的池:事件流 + 几条跟随日志一占满,普通请求排队 30 秒后
        // 被报成"daemon 连不上"。现在长连接走自己的池子。
        var transport = new FakeDockerTransport(static r => r.Path switch
        {
            "/version" => FakeResponse.Json(200, """{"Version":"27.0.0","ApiVersion":"1.47"}"""),
            _ => new(200, [], Hang: true)
        });
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);
        using var cts = new CancellationTokenSource();
        List<Task> streams = [];
        for (int i = 0; i < 1 + DockerClient.MaxFollowStreams; i++)
        {
            streams.Add(client.StreamEventsAsync(null, static _ => { }, cts.Token));
        }
        // 等这些长连接真的建起来。
        Stopwatch wait = Stopwatch.StartNew();
        while (transport.Requests.Count(static r => r.Path == "/events") < streams.Count && wait.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }

        Task<SystemVersion> version = client.VersionAsync();
        Task finished = await Task.WhenAny(version, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.AreSame(version, finished, "长连接占满时普通请求也必须立刻有位子");
        SystemVersion result = await version;
        Assert.AreEqual("1.47", result.ApiVersion);
        Assert.IsLessThanOrEqualTo(DockerClient.TunnelQuota - DockerClient.DirectConnections, transport.PeakConnections);
        await cts.CancelAsync();
        foreach (Task stream in streams)
        {
            try
            {
                await stream;
            }
            catch (Exception)
            {
                // 取消掉的流以什么异常结束都行。
            }
        }
    }

    // ── exec ────────────────────────────────────────────────────

    private static byte[] Frame(byte kind, string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        byte[] frame = new byte[8 + payload.Length];
        frame[0] = kind;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    private static Func<FakeRequest, FakeResponse> ExecDaemon(Func<FakeResponse> start, bool running = false) => r =>
        r.Path switch
        {
            "/containers/c1/exec" => FakeResponse.Json(201, """{"Id":"e1"}"""),
            "/exec/e1/start" => start(),
            "/exec/e1/json" => FakeResponse.Json(200, $$"""{"ExitCode":3,"Running":{{(running ? "true" : "false")}}}"""),
            _ => NotFound("unexpected " + r.Path)
        };

    [TestMethod]
    public async Task ExecCapture_ReportsTheDaemonMessageWhenStartFails()
    {
        var transport = new FakeDockerTransport(ExecDaemon(
            static () => FakeResponse.Json(409, """{"message":"container c1 is not running"}""")));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        DockerApiException ex = await Assert.ThrowsExactlyAsync<DockerApiException>(() =>
            client.ExecCaptureAsync("c1", ["ls"]));

        Assert.IsTrue(ex.IsConflict);
        Assert.Contains("container c1 is not running", ex.Message);
    }

    [TestMethod]
    public async Task ExecCapture_SplitsStreamsAndReadsTheExitCode()
    {
        byte[] frames = [.. Frame(1, "out\n"), .. Frame(2, "err\n")];
        var transport = new FakeDockerTransport(ExecDaemon(() => new(101, frames, Hijack: true)));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        ExecCapture result = await client.ExecCaptureAsync("c1", ["sh"]);

        Assert.AreEqual("out\n", result.StandardOutput);
        Assert.AreEqual("err\n", result.StandardError);
        Assert.AreEqual(3, result.ExitCode);
        Assert.IsFalse(result.IsTruncated);
    }

    [TestMethod]
    public async Task ExecCapture_CapsTheCollectedOutput()
    {
        string line = new string('x', 1023) + "\n";
        var payload = new MemoryStream();
        for (int i = 0; i < (DockerClient.MaxExecCaptureBytes / 1024) + 512; i++)
        {
            payload.Write(Frame(1, line));
        }
        byte[] frames = payload.ToArray();
        var transport = new FakeDockerTransport(ExecDaemon(() => new(101, frames, Hijack: true), running: true));
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        ExecCapture result = await client.ExecCaptureAsync("c1", ["yes"]);

        Assert.IsTrue(result.IsTruncated);
        Assert.IsLessThanOrEqualTo(DockerClient.MaxExecCaptureBytes, result.StandardOutput.Length);
        // 截断时命令还在跑:退出码没有意义,不能报成成功。
        Assert.AreEqual(-1, result.ExitCode);
        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task ExecCapture_TimesOutEvenWhenTheStreamIgnoresCancellation()
    {
        // 隧道流的 ReadAsync 不理会取消令牌:只能靠释放流打断,否则这里永远等下去。
        var transport = new FakeDockerTransport(ExecDaemon(static () => new(101, [], Hijack: true, Hang: true)))
        {
            IgnoreReadCancellation = true
        };
        await using var client = new DockerClient(DockerEndpoint.Local("t"), transport);

        Task<ExecCapture> capture = client.ExecCaptureAsync("c1", ["sleep", "infinity"], timeout: TimeSpan.FromMilliseconds(300));
        Task finished = await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.AreSame(capture, finished, "超时必须真的打断读取");
        _ = await Assert.ThrowsExactlyAsync<TimeoutException>(() => capture);
    }

    // ── ls:BusyBox 与 GNU ──────────────────────────────────────

    [TestMethod]
    public void ListCommand_PicksTheLsFlavourByCapabilityNotByFailure()
    {
        string command = DockerClient.ListCommand("/etc/my dir");

        Assert.StartsWith("if ls --time-style=long-iso -d / >/dev/null 2>&1; then ", command);
        // A || B 的写法会在 GNU 上碰到悬空链接时把两份列表一起打出来。
        Assert.DoesNotContain("||", command);
        Assert.Contains("'/etc/my dir'", command);
    }

    [TestMethod]
    [DataRow("-rw-r--r--    1 root     root          1842 Aug 21 09:12 default.conf", "default.conf", 1842L, "Aug 21 09:12")]
    [DataRow("drwxr-xr-x    2 root     root          4096 Aug 21  2025 conf.d", "conf.d", 4096L, "Aug 21 2025")]
    [DataRow("-rw-r--r--    1 root     root            10 Aug 21 09:12 my  file.txt", "my  file.txt", 10L, "Aug 21 09:12")]
    [DataRow("-rw-r--r-- 1 nginx nginx 10 2026-08-21 09:12 my file.txt", "my file.txt", 10L, "2026-08-21 09:12")]
    [DataRow("crw-rw-rw-    1 root     root        1,   3 Aug 21 09:12 null", "null", 0L, "Aug 21 09:12")]
    public void ParseLsLine_ReadsBusyBoxAndGnuDateShapes(string line, string name, long size, string modified)
    {
        ContainerFileEntry? entry = DockerClient.ParseLsLine(line, "/etc/nginx");

        Assert.IsNotNull(entry);
        Assert.AreEqual(name, entry.Value.Name);
        Assert.AreEqual(size, entry.Value.Size);
        Assert.AreEqual(modified, entry.Value.Modified);
        Assert.AreEqual("/etc/nginx/" + name, entry.Value.FullPath);
    }

    [TestMethod]
    [DataRow("lrwxrwxrwx    1 root     root            12 Aug 21 09:12 sh -> /bin/busybox")]
    [DataRow("lrwxrwxrwx 1 root root 12 2026-08-21 09:12 sh -> /bin/busybox")]
    public void ParseLsLine_SplitsSymlinksInBothFlavours(string line)
    {
        ContainerFileEntry? entry = DockerClient.ParseLsLine(line, "/bin");

        Assert.IsNotNull(entry);
        Assert.IsTrue(entry.Value.IsSymlink);
        Assert.AreEqual("sh", entry.Value.Name);
        Assert.AreEqual("/bin/busybox", entry.Value.LinkTarget);
    }

    [TestMethod]
    public void ParseLsLine_KeepsSpacesInSymlinkNamesAndTargets()
    {
        ContainerFileEntry? entry = DockerClient.ParseLsLine(
            "lrwxrwxrwx    1 root     root            10 Aug 21  2025 my link -> my target", "/srv");

        Assert.IsNotNull(entry);
        Assert.AreEqual("my link", entry.Value.Name);
        Assert.AreEqual("my target", entry.Value.LinkTarget);
    }

    // ── 帧解码 ──────────────────────────────────────────────────

    private static async Task<List<DockerLogLine>> DecodeAsync(byte[] data, bool tty = false)
    {
        List<DockerLogLine> lines = [];
        await new DockerFrameDecoder(tty, timestamps: false).ReadAsync(new MemoryStream(data), lines.Add, CancellationToken.None);
        return lines;
    }

    private static byte[] RawFrame(byte kind, ReadOnlySpan<byte> payload)
    {
        byte[] frame = new byte[8 + payload.Length];
        frame[0] = kind;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(8));
        return frame;
    }

    [TestMethod]
    public async Task Decoder_KeepsAPerStreamUtf8Decoder()
    {
        // stdout 的一个三字节字符被劈开,中间夹着一帧 stderr。共用一个解码器时,
        // stderr 的字节会被接到 stdout 那半个字符后面,两边一起变成乱码。
        byte[] word = Encoding.UTF8.GetBytes("容\n");
        byte[] data = [.. RawFrame(1, word.AsSpan(0, 2)), .. RawFrame(2, "err\n"u8), .. RawFrame(1, word.AsSpan(2))];

        List<DockerLogLine> lines = await DecodeAsync(data);

        Assert.AreEqual("err", lines.Single(static l => l.Kind == DockerStreamKind.StdErr).Text);
        Assert.AreEqual("容", lines.Single(static l => l.Kind == DockerStreamKind.StdOut).Text);
    }

    [TestMethod]
    public async Task Decoder_TreatsLoneCarriageReturnAsALineBreak()
    {
        // 进度条靠 \r 原地重画:不当换行的话这一"行"永远不结束,缓冲无限长。
        List<DockerLogLine> lines = await DecodeAsync(Encoding.UTF8.GetBytes("10%\r20%\r\ndone\n"), tty: true);

        Assert.AreSequenceEqual(["10%", "20%", "done"], [.. lines.Select(static l => l.Text)]);
    }

    [TestMethod]
    public async Task Decoder_KeepsCrLfSplitAcrossFramesAsOneBreak()
    {
        byte[] data = [.. RawFrame(1, "a\r"u8), .. RawFrame(1, "\nb\n"u8)];

        List<DockerLogLine> lines = await DecodeAsync(data);

        Assert.AreSequenceEqual(["a", "b"], [.. lines.Select(static l => l.Text)]);
    }

    [TestMethod]
    public async Task Decoder_ForceEmitsOverlongLines()
    {
        string huge = new('z', (DockerFrameDecoder.MaxLineChars * 3) + 17);

        List<DockerLogLine> lines = await DecodeAsync(Encoding.UTF8.GetBytes(huge), tty: true);

        Assert.IsTrue(lines.All(static l => l.Text.Length <= DockerFrameDecoder.MaxLineChars));
        Assert.AreEqual(huge, string.Concat(lines.Select(static l => l.Text)));
    }

    [TestMethod]
    public async Task Decoder_RejectsABogusFrameLengthMidStream()
    {
        byte[] bogus = new byte[8];
        bogus[0] = 1;
        BinaryPrimitives.WriteInt32BigEndian(bogus.AsSpan(4, 4), 600_000_000);
        byte[] data = [.. RawFrame(1, "ok\n"u8), .. bogus];

        // 以前会照着这个长度分配 600 MB。
        _ = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => DecodeAsync(data));
    }

    [TestMethod]
    public async Task Decoder_FallsBackToRawTextWhenTheFirstHeaderIsNotAHeader()
    {
        // 第一帧就不像帧头 = 容器其实有 TTY:按裸文本读,而不是吃掉前 8 个字符。
        List<DockerLogLine> lines = await DecodeAsync("hello world from a tty\n"u8.ToArray());

        Assert.HasCount(1, lines);
        Assert.AreEqual("hello world from a tty", lines[0].Text);
    }

    [TestMethod]
    public async Task Decoder_RoutesSystemErrorFramesToStderr()
    {
        List<DockerLogLine> lines = await DecodeAsync(RawFrame(3, "daemon exploded\n"u8));

        Assert.AreEqual(DockerStreamKind.StdErr, lines.Single().Kind);
    }

    // ── 大文件差异 ──────────────────────────────────────────────

    [TestMethod]
    public void LineDiff_HandlesAFiftyThousandLineFileWithOneEditQuicklyAndSmall()
    {
        string[] lines = [.. Enumerable.Range(0, 50_000).Select(static i => $"line {i} = value {i * 7}")];
        string before = string.Join('\n', lines);
        lines[25_000] = "line 25000 = edited";
        string after = string.Join('\n', lines);

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Stopwatch watch = Stopwatch.StartNew();
        LineDiffResult diff = LineDiff.Compute(before, after);
        watch.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        // 旧的 O(n·m) 表:50k × 50k 个 int ≈ 10 GB,直接 OOM、带走宿主。
        Assert.AreEqual(1, LineDiff.CountChanged(diff));
        Assert.IsFalse(diff.IsApproximate);
        Assert.IsLessThan(64L * 1024 * 1024, allocated, $"分配了 {allocated:N0} 字节");
        Assert.IsLessThan(TimeSpan.FromSeconds(2), watch.Elapsed);
    }

    [TestMethod]
    public void LineDiff_FindsScatteredEditsInALargeFileExactly()
    {
        // 首尾各改一处:前后缀剥离之后中间还剩近五万行,靠的是 Myers 的 O((N+M)·D)。
        string[] lines = [.. Enumerable.Range(0, 50_000).Select(static i => $"row {i}")];
        string before = string.Join('\n', lines);
        lines[10] = "changed near the top";
        lines[49_990] = "changed near the bottom";
        string after = string.Join('\n', lines);

        LineDiffResult diff = LineDiff.Compute(before, after);

        Assert.IsFalse(diff.IsApproximate);
        Assert.AreEqual(2, LineDiff.CountChanged(diff));
        Assert.AreEqual(11, diff.Single(static l => l.Text == "changed near the top").NewNumber);
    }

    [TestMethod]
    public void LineDiff_DegradesToAFlaggedReplacementWhenEditsAreTooDense()
    {
        string before = string.Join('\n', Enumerable.Range(0, 3000).Select(static i => $"old {i}"));
        string after = string.Join('\n', Enumerable.Range(0, 3000).Select(static i => $"new {i}"));

        Stopwatch watch = Stopwatch.StartNew();
        LineDiffResult diff = LineDiff.Compute(before, after);

        Assert.IsTrue(diff.IsApproximate);
        Assert.IsLessThan(TimeSpan.FromSeconds(5), watch.Elapsed);
        Assert.AreEqual(3000, diff.Count(static l => l.Marker == DiffMarker.Removed));
    }

    [TestMethod]
    public void LineDiff_ProducesAMinimalValidEditScript()
    {
        // 随机小样本对照 O(n·m) 的参考 LCS:脚本既要能还原两边,长度也要最短。
        var random = new Random(20261201);
        for (int round = 0; round < 300; round++)
        {
            string[] a = [.. Enumerable.Range(0, random.Next(0, 14)).Select(_ => ((char)('a' + random.Next(4))).ToString())];
            string[] b = [.. Enumerable.Range(0, random.Next(0, 14)).Select(_ => ((char)('a' + random.Next(4))).ToString())];

            LineDiffResult diff = LineDiff.Compute(string.Join('\n', a), string.Join('\n', b));

            // 空串按"零行"算,与 Split 的口径一致。
            string[] expectOld = a.Length == 1 && a[0].Length == 0 ? [] : a;
            List<string> rebuiltOld = [];
            List<string> rebuiltNew = [];
            int edits = 0;
            foreach (DiffLine line in diff)
            {
                switch (line.Marker)
                {
                    case DiffMarker.None:
                        rebuiltOld.Add(line.Text);
                        rebuiltNew.Add(line.Text);
                        break;
                    case DiffMarker.Removed:
                        rebuiltOld.Add(line.Text);
                        edits++;
                        break;
                    case DiffMarker.Added:
                        rebuiltNew.Add(line.Text);
                        edits++;
                        break;
                    case DiffMarker.Changed:
                        rebuiltOld.Add(a[line.OldNumber - 1]);
                        rebuiltNew.Add(line.Text);
                        edits += 2;
                        break;
                }
            }
            CollectionAssert.AreEqual(a, rebuiltOld, $"round {round}");
            CollectionAssert.AreEqual(b, rebuiltNew, $"round {round}");
            Assert.AreEqual(a.Length + b.Length - (2 * ReferenceLcs(a, b)), edits, $"round {round}");
        }
    }

    private static int ReferenceLcs(string[] a, string[] b)
    {
        int[,] table = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
        {
            for (int j = b.Length - 1; j >= 0; j--)
            {
                table[i, j] = a[i] == b[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);
            }
        }
        return table[0, 0];
    }

    // ── 显示口径 ────────────────────────────────────────────────

    [TestMethod]
    public void Prettify_KeepsChineseAndPunctuationReadable()
    {
        string pretty = DockerJson.Prettify("""{"Labels":{"desc":"网关 & <api>+"}}""");

        Assert.Contains("网关 & <api>+", pretty);
        Assert.DoesNotContain("\\u", pretty);
    }

    [TestMethod]
    public void Stats_PrefersCgroupV1TotalInactiveFileOverCache()
    {
        ContainerStats? sample = JsonSerializer.Deserialize<ContainerStats>("""
            { "memory_stats": { "usage": 1000, "limit": 4000, "stats": { "cache": 500, "total_inactive_file": 300 } } }
            """, DockerJson.Options);

        // docker stats 扣的是 total_inactive_file,不是整块 cache(cache 里有活跃页,扣了会报少)。
        Assert.AreEqual(700UL, sample!.MemoryUsed);
    }

    [TestMethod]
    public void Reclaimable_UsesLayersSizeMinusWhatUsedImagesHoldExclusively()
    {
        var usage = new DiskUsage
        {
            Images =
            [
                new() { Id = "sha256:a", Size = 300, SharedSize = 100, Containers = 2 },
                new() { Id = "sha256:b", Size = 400, SharedSize = 100, Containers = 0 }
            ],
            LayersSize = 600
        };

        // CLI 口径:600 − (300 − 100) = 400。
        Assert.AreEqual(400, DiskMath.Reclaimable(usage).Images);
    }

    // ── 语法高亮的注释规则 ──────────────────────────────────────

    private static string CommentBegin(string resource, out System.Xml.Linq.XDocument doc)
    {
        using Stream stream = typeof(DockerClient).Assembly.GetManifestResourceStream(
                                  $"VelaShell.Plugin.DockerPanel.Syntax.{resource}.xshd")
                              ?? throw new AssertFailedException("找不到 " + resource);
        doc = System.Xml.Linq.XDocument.Load(stream);
        System.Xml.Linq.XNamespace ns = "http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008";
        return doc.Descendants(ns + "Span").Single(static s => (string?)s.Attribute("color") == "Comment")
                  .Attribute("begin")!.Value;
    }

    [TestMethod]
    [DataRow("Yaml", "# 整行注释", 0)]
    [DataRow("Yaml", "image: nginx  # 行尾注释", 14)]
    [DataRow("Yaml", "url: http://example.com/a#b", -1)]
    [DataRow("Yaml", "image: repo/app#tag", -1)]
    [DataRow("DotEnv", "# comment", 0)]
    [DataRow("DotEnv", "PASSWORD=abc#123", -1)]
    [DataRow("DotEnv", "PORT=5432 # 数据库端口", 10)]
    [DataRow("DotEnv", "DSN=host;port=5432", -1)]
    public void SyntaxComments_StartOnlyAtLineStartOrAfterWhitespace(string resource, string line, int expected)
    {
        // AvaloniaEdit 按行、从当前位置往后做正则匹配;lookbehind 看得到同一行前面的字符。
        string begin = CommentBegin(resource, out _);
        System.Text.RegularExpressions.Match match = new System.Text.RegularExpressions.Regex(begin).Match(line);

        Assert.AreEqual(expected, match.Success ? match.Index : -1);
    }

    [TestMethod]
    public void DotEnvSyntax_HasNoSemicolonComment()
    {
        _ = CommentBegin("DotEnv", out System.Xml.Linq.XDocument doc);
        System.Xml.Linq.XNamespace ns = "http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008";

        Assert.HasCount(1, doc.Descendants(ns + "Span").Where(static s => (string?)s.Attribute("color") == "Comment"));
    }
}