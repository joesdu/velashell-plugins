using System.ComponentModel;
using System.Reflection;
using System.Text;
using Avalonia.Headless;
using VelaShell.Plugin.DockerPanel.Docker;
using VelaShell.Plugin.DockerPanel.Ui;
using VelaShell.Plugin.DockerPanel.Ui.Pages;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.DockerPanel.Tests;

/// <summary>
/// 界面层的健壮性:并发、重入、释放与筛选。
/// <para>
/// 这些都是"单跑看不出来、用久了才出事"的毛病 —— 静态事件把整张视图模型图钉在内存里、
/// 读流线程与 UI 线程同时碰一个字典、换主机之后还留着上一台的状态。
/// </para>
/// </summary>
[TestClass]
public class UiRobustnessTests
{
    // 视图模型的通知、闸门的 Ui.Post 都要一条真的在泵的 UI 线程,理由见 DockerPanelHeadlessApp。
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void InitSession(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(UiRobustnessTests).Assembly);

    /// <summary>在 headless UI 线程上跑一段测试体(lambda 必须带返回值,理由见 PanelLogicTests.OnUi)。</summary>
    private static void OnUi(Func<Task> body) =>
        _session.Dispatch(async () =>
        {
            await body();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();

    // ── KeyedCollection ───────────────────────────────────────

    private sealed class Item(string key, int value)
    {
        public string Key { get; } = key;

        public int Value { get; set; } = value;
    }

    [TestMethod]
    public void Merge_KeepsInstancesFollowsOrderAndDropsStale()
    {
        var collection = new KeyedCollection<Item>(static i => i.Key);
        Item a = new("a", 1), b = new("b", 2), c = new("c", 3);
        collection.Add(a);
        collection.Add(b);
        collection.Add(c);

        collection.Merge([new("c", 30), new("d", 4), new("a", 10)], static (current, incoming) => current.Value = incoming.Value);

        string[] keys = [.. collection.Select(static i => i.Key)];
        Assert.AreSequenceEqual(new[] { "c", "d", "a" }, keys);
        // 同 key 的项保留原实例 —— 选中态、展开态都挂在实例上。
        Assert.AreSame(c, collection[0]);
        Assert.AreSame(a, collection[2]);
        Assert.AreEqual(30, c.Value);
        Assert.AreEqual(10, a.Value);
    }

    private sealed record Project(string Name, string Status);

    [TestMethod]
    public void MergeReplacing_SwapsChangedRecordsAndKeepsUnchangedOnes()
    {
        var collection = new KeyedCollection<Project>(static p => p.Name);
        Project web = new("web", "running(2)"), db = new("db", "running(1)");
        collection.Add(web);
        collection.Add(db);

        collection.MergeReplacing([new("db", "running(1)"), new("web", "exited(2)")]);

        Assert.AreEqual(2, collection.Count);
        Assert.AreSame(db, collection[0]);
        Assert.AreEqual("exited(2)", collection[1].Status);
    }

    // ── 拉取进度聚合:读流线程写、UI 线程读 ─────────────────────

    [TestMethod]
    public async Task PullAggregator_SurvivesConcurrentAcceptAndRead()
    {
        var aggregator = new PullAggregator();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        Task writer = Task.Run(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                aggregator.Accept(new PullProgressFrame
                {
                    Id = $"layer{i % 50}",
                    Status = "Downloading",
                    ProgressDetail = new() { Current = i, Total = 1000 }
                });
            }
        }, TestContext.CancellationToken);
        int reads = 0;
        while (!stop.IsCancellationRequested)
        {
            // 早先这里会撞上"集合在枚举时被修改"。
            _ = aggregator.Snapshot();
            _ = aggregator.Summary;
            _ = aggregator.Progress;
            reads++;
        }
        await writer;
        Assert.IsGreaterThan(0, reads);
        Assert.AreEqual(50, aggregator.LayerCount);
    }

    // ── 事件噪声 ──────────────────────────────────────────────

    [TestMethod]
    public void HealthCheckAndPanelOwnExecsAreNotRefreshTriggers()
    {
        static DockerEvent Container(string action) => new() { Type = "container", Action = action };

        // 健康检查每几秒一组,带着命令参数。
        Assert.IsTrue(DockerPanelViewModel.IsIgnorableEvent(Container("exec_start: /bin/sh -c curl -f localhost")));
        Assert.IsTrue(DockerPanelViewModel.IsIgnorableEvent(Container("exec_create: df -PB1 /var/lib/docker")));
        Assert.IsTrue(DockerPanelViewModel.IsIgnorableEvent(Container("exec_die")));
        Assert.IsTrue(DockerPanelViewModel.IsIgnorableEvent(Container("top")));
        Assert.IsTrue(DockerPanelViewModel.IsIgnorableEvent(Container("archive-path")));
        // 真正改变状态的事件必须照常刷新。
        Assert.IsFalse(DockerPanelViewModel.IsIgnorableEvent(Container("start")));
        Assert.IsFalse(DockerPanelViewModel.IsIgnorableEvent(Container("die")));
        Assert.IsFalse(DockerPanelViewModel.IsIgnorableEvent(Container("health_status: unhealthy")));
        Assert.IsFalse(DockerPanelViewModel.IsIgnorableEvent(new DockerEvent { Type = "image", Action = "pull" }));
    }

    // ── Compose 项目名 ────────────────────────────────────────

    [TestMethod]
    public void ProjectName_IsDerivedFromWindowsAndPosixPathsLikeComposeDoes()
    {
        Assert.AreEqual("web-stack", ComposePageViewModel.DeriveProjectName("/srv/stacks/web-stack/compose.yaml"));
        // 早先只按 '/' 切:本机 Windows 路径推出来是空串,下发的是 compose -p ""。
        Assert.AreEqual("web-stack", ComposePageViewModel.DeriveProjectName(@"D:\stacks\web-stack\compose.yaml"));
        // compose 会把目录名转小写、去掉不合法的字符;不照做的话起出来的容器前缀和命令行不一样。
        Assert.AreEqual("mystack_v2", ComposePageViewModel.DeriveProjectName(@"D:\stacks\My Stack_v2\compose.yaml"));
        Assert.AreEqual("", ComposePageViewModel.DeriveProjectName("/compose.yaml"));
    }

    // ── 容器内文件:编码 ──────────────────────────────────────

    [TestMethod]
    public void Utf8Bom_IsStrippedForEditingAndRestoredOnSave()
    {
        byte[] original = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("listen 80;\n中文\n")];

        (string text, bool bom, bool valid) = ContainerFilesViewModel.DecodeText(original);

        Assert.IsTrue(valid);
        Assert.IsTrue(bom);
        Assert.AreEqual("listen 80;\n中文\n", text);
        byte[] written = ContainerFilesViewModel.EncodeText(text, bom);
        Assert.AreSequenceEqual(original, written);
    }

    [TestMethod]
    public void NonUtf8File_IsReportedInvalidInsteadOfSilentlyReplaced()
    {
        // "中文" 的 GBK 编码:按 UTF-8 宽松解码再写回,会变成一串 EF BF BD。
        byte[] gbk = [0xD6, 0xD0, 0xCE, 0xC4, 0x0A];

        (_, bool bom, bool valid) = ContainerFilesViewModel.DecodeText(gbk);

        Assert.IsFalse(valid);
        Assert.IsFalse(bom);
    }

    [TestMethod]
    public void CaretLookup_FindsLineAndColumnByBinarySearch()
    {
        // "ab\ncd\n\nxyz":行首在 0、3、6、7。
        int[] starts = [0, 3, 6, 7];
        Assert.AreEqual((1, 1), ContainerFilesView.LocateCaret(starts, 0));
        Assert.AreEqual((1, 3), ContainerFilesView.LocateCaret(starts, 2));
        Assert.AreEqual((2, 1), ContainerFilesView.LocateCaret(starts, 3));
        Assert.AreEqual((3, 1), ContainerFilesView.LocateCaret(starts, 6));
        Assert.AreEqual((4, 4), ContainerFilesView.LocateCaret(starts, 10));
    }

    // ── 日志视图 ──────────────────────────────────────────────

    private static LogLineItem Line(string text, bool stderr = false) => new("", "", 0, stderr, text);

    [TestMethod]
    public void ErrorsOnly_FiltersTheViewWithoutDroppingBufferedLines() => OnUi(async () =>
    {
        var shell = new DockerPanelViewModel(new TestPluginContext());
        await using var logs = new LogsViewModel(shell, [new("a", "web", false), new("b", "db", false)]);
        logs.AppendBatch([Line("GET / 200"), Line("panic: boom", stderr: true), Line("GET /health 200")]);

        logs.ErrorsOnly = true;
        Assert.HasCount(1, logs.Lines);
        Assert.AreEqual(3, logs.BufferedLineCount);

        // 早先被筛掉的行在入队时就丢了:关掉「仅错误」也回不来。
        logs.ErrorsOnly = false;
        Assert.HasCount(3, logs.Lines);
        await shell.DisposeAsync();
    });

    [TestMethod]
    public void SearchChange_NotifiesMatchedSoHighlightFollows() => OnUi(async () =>
    {
        var shell = new DockerPanelViewModel(new TestPluginContext());
        await using var logs = new LogsViewModel(shell, [new("a", "web", false), new("b", "db", false)]);
        LogLineItem line = Line("connection refused");
        logs.AppendBatch([line]);
        List<string?> changed = [];
        line.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        logs.Search = "refused";

        Assert.IsTrue(line.Matched);
        Assert.Contains(nameof(LogLineItem.Matched), changed);
        Assert.AreEqual(1, logs.MatchCount);
        await shell.DisposeAsync();
    });

    [TestMethod]
    public void BrokenRegex_ShowsAHintInsteadOfThrowing() => OnUi(async () =>
    {
        var shell = new DockerPanelViewModel(new TestPluginContext());
        await using var logs = new LogsViewModel(shell, [new("a", "web", false), new("b", "db", false)]);
        logs.AppendBatch([Line("error (code 5)")]);

        logs.UseRegex = true;
        logs.Search = "(code";

        Assert.AreEqual("正则还没写完整", logs.MatchText);
        Assert.AreEqual(0, logs.MatchCount);
        await shell.DisposeAsync();
    });

    [TestMethod]
    public void MergedLogs_AreCappedAtTheLongStreamQuota() => OnUi(async () =>
    {
        var shell = new DockerPanelViewModel(new TestPluginContext());
        LogSource[] sources = [.. Enumerable.Range(0, 12).Select(static i => new LogSource($"id{i}", $"c{i}", false))];

        await using var logs = new LogsViewModel(shell, sources);

        Assert.AreEqual(LogsViewModel.MaxMergedSources, logs.SourceCount);
        await shell.DisposeAsync();
    });

    // ── 外壳的生命周期 ────────────────────────────────────────

    [TestMethod]
    public void Dispose_IsIdempotentAndReleasesTheStaticCommandErrorHook() => OnUi(async () =>
    {
        var shell = new DockerPanelViewModel(new TestPluginContext());
        Assert.IsTrue(HooksCommandErrors(shell));

        await shell.DisposeAsync();
        // 宿主关标签与插件停用各调一次 —— 第二次不能炸。
        await shell.DisposeAsync();

        // 静态事件不退订,整张视图模型图就随每次开面板泄漏一份。
        Assert.IsFalse(HooksCommandErrors(shell));
    });

    private static bool HooksCommandErrors(DockerPanelViewModel shell)
    {
        FieldInfo field = typeof(RelayCommand).GetField(nameof(RelayCommand.UnhandledCommandError),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var handler = (Delegate?)field.GetValue(null);
        return handler?.GetInvocationList().Any(d => ReferenceEquals(d.Target, shell)) == true;
    }

    [TestMethod]
    public void ConfirmGate_SaysSoWhenASecondRequestIsRejected() => OnUi(async () =>
    {
        var gate = new ConfirmGate();
        ConfirmRequest? rejected = null;
        gate.RejectedWhileBusy += r => rejected = r;

        Task<bool> first = gate.AskAsync(new() { Title = "删除 3 个卷?", HostName = "prod", ConfirmLabel = "删除" });
        bool second = await gate.AskAsync(new() { Title = "删除容器 web?", HostName = "prod", ConfirmLabel = "删除" });

        Assert.IsFalse(second);
        Assert.AreEqual("删除容器 web?", rejected?.Title);
        gate.CancelPending();
        Assert.IsFalse(await first);
    });

    [TestMethod]
    public void ReloadingEndpoints_KeepsTheSameItemInstances() => OnUi(async () =>
    {
        var context = new TestPluginContext();
        _ = context.FakeSessions.AddConnected("prod-01", 22, "deploy");
        var shell = new DockerPanelViewModel(context);

        await shell.ReloadEndpointsAsync();
        EndpointItem[] first = [.. shell.Endpoints];
        await shell.ReloadEndpointsAsync();
        EndpointItem[] second = [.. shell.Endpoints];

        // 整表重建会让 SelectedEndpoint 指着一个不在列表里的旧实例。
        Assert.HasCount(2, second);
        Assert.AreSame(first[0], second[0]);
        Assert.AreSame(first[1], second[1]);
        await shell.DisposeAsync();
    });

    [TestMethod]
    public void CompactRowsSetting_ReachesTheListRowHeight() => OnUi(async () =>
    {
        var shell = new DockerPanelViewModel(new TestPluginContext());
        List<string?> changed = [];
        ((INotifyPropertyChanged)shell.Containers).PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.AreEqual(32, shell.Containers.RowHeight);

        shell.Settings.CompactRows = false;

        Assert.AreEqual(40, shell.Images.RowHeight);
        Assert.Contains(nameof(PageViewModel.RowHeight), changed);
        await shell.DisposeAsync();
    });

    public TestContext TestContext { get; set; } = null!;
}
