using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VelaShell.Plugin.DockerPanel.Docker;

namespace VelaShell.Plugin.DockerPanel.Ui.Pages;

/// <summary>合并流里的一个来源。</summary>
/// <param name="ContainerId">容器 id。</param>
/// <param name="Name">容器名(显示在来源列上)。</param>
/// <param name="Tty">容器是否分配了 TTY(决定日志流要不要解多路复用帧)。</param>
public readonly record struct LogSource(string ContainerId, string Name, bool Tty);

/// <summary>日志里的一行。</summary>
public sealed class LogLineItem(string timestamp, string source, int sourceIndex, bool isError, string text)
    : ObservableObject
{
    /// <summary>时间戳文本;没开时间戳时为空。</summary>
    public string Timestamp { get; } = timestamp;

    /// <summary>来源容器名;单容器时为空。</summary>
    public string Source { get; } = source;

    /// <summary>
    /// 来源在当前来源列表里的序号。界面按它取一个稳定的颜色 ——
    /// 合并五条流时,靠颜色分辨来源比逐行读容器名快得多。
    /// </summary>
    public int SourceIndex { get; } = sourceIndex;

    /// <summary>有没有来源列。</summary>
    public bool HasSource => Source.Length > 0;

    /// <summary>来自标准错误。</summary>
    public bool IsError { get; } = isError;

    /// <summary>正文。</summary>
    public string Text { get; } = text;

    /// <summary>认出来的级别。</summary>
    public LogLevel Level { get; } = LogLevels.Detect(text);

    /// <summary>级别文字;认不出来时为空。</summary>
    public string LevelLabel => LogLevels.Label(Level);

    /// <summary>有没有级别标记。</summary>
    public bool HasLevel => Level != LogLevel.None;

    /// <summary>
    /// 这一行的语气。标准错误一律按错误算 —— 哪怕正文里没有 ERROR 字样,
    /// 它走的是 stderr 这件事本身就是信息。
    /// </summary>
    public RowTone Tone => IsError ? RowTone.Danger : LogLevels.Tone(Level);

    /// <summary>
    /// 是不是当前搜索的命中行。改了要通知:搜索词变了之后已经画出来的行也得换底色,
    /// 不通知的话高亮停在上一次搜索的结果上。
    /// </summary>
    public bool Matched
    {
        get;
        set => SetField(ref field, value);
    }
}

/// <summary>来源选择器里的一项。</summary>
public sealed class LogSourceItem(LogSource source, string status, RowTone tone, int index) : ObservableObject
{

    /// <summary>底层来源。</summary>
    public LogSource Source { get; } = source;

    /// <summary>容器名。</summary>
    public string Name => Source.Name;

    /// <summary>状态短语(运行中 / 已停止 / 退出 1…)。</summary>
    public string Status { get; } = status;

    /// <summary>状态语气。</summary>
    public RowTone Tone { get; } = tone;

    /// <summary>颜色序号(与 <see cref="LogLineItem.SourceIndex" /> 对齐)。</summary>
    public int Index { get; set; } = index;

    /// <summary>过滤后是否显示。</summary>
    public bool Visible
    {
        get;
        set => SetField(ref field, value);
    } = true;

    /// <summary>选中没有。</summary>
    public bool Selected
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                SelectionChanged?.Invoke(this);
            }
        }
    }

    /// <summary>勾选变了(参数是变了的那一项)。</summary>
    public event Action<LogSourceItem>? SelectionChanged;
}

/// <summary>
/// 日志视图。
/// <para>
/// 「跟随」是一条真正的 <c>docker logs -f</c>,不是按间隔补拉:新行到达即出现。
/// 刷屏的容器一秒能吐几千行,所以界面**攒批**更新(每 120ms 交一次),
/// 并把缓冲钉在 512 KB 上 —— <b>按行截断</b>,半行开头的日志比少几行更难读。
/// </para>
/// </summary>
public sealed partial class LogsViewModel : ObservableObject, IAsyncDisposable
{
    /// <summary>缓冲上限。</summary>
    private const int MaxBufferedChars = 512 * 1024;

    /// <summary>缓冲里最多留多少行。</summary>
    private const int MaxLines = 5000;

    /// <summary>
    /// 合并流最多同时接几条。每条 <c>logs -f</c> 是一条长连接、占一个 SSH 通道;
    /// 不设上限的话「全选」一下就能把事件流、终端、统计要用的通道全吃光。
    /// </summary>
    public const int MaxMergedSources = DockerClient.MaxFollowStreams; // 与 DockerClient 的长连接流配额一致

    private readonly DockerPanelViewModel _shell;
    private readonly Func<bool> _ttyAccessor;
    private readonly List<LogLineItem> _pending = [];
    private readonly Lock _pendingGate = new();
    private readonly List<LogSource> _sources = [];
    // 收到的全部行(按行截断之后)。界面上的 Lines 只是它按「仅错误」筛过的一份视图 ——
    // 早先筛选发生在入队时,被筛掉的行就此丢了:关掉「仅错误」也找不回来。
    private readonly List<LogLineItem> _buffer = [];
    // 重开流的串行化:设置项、来源勾选、跟随开关都会触发重开,而且常常是一口气好几次。
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private readonly Dictionary<(string Pattern, bool Regex), Regex?> _filterCache = [];
    // 每次重开(以及停止)加一。流的回调带着自己的号,号对不上的行直接丢掉 ——
    // 上一代流在被取消的那一瞬间还可能再吐几行,它们不该混进新的时间线。
    private int _generation;
    private int _droppedSources;
    private DateTimeOffset _startedAt;
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _flushTimer;
    private Regex? _filter;
    private long _bufferedChars;
    private bool _started;
    private bool _disposed;

    /// <summary>单容器(详情抽屉的日志页签)。</summary>
    public LogsViewModel(DockerPanelViewModel shell, string containerId, Func<bool> ttyAccessor)
        : this(shell, ttyAccessor) => _sources.Add(new(containerId, "", false));

    /// <summary>多容器合并流(容器页的日志模式)。</summary>
    public LogsViewModel(DockerPanelViewModel shell, IEnumerable<LogSource> sources)
        : this(shell, static () => false) => SetSourceList(sources);

    private LogsViewModel(DockerPanelViewModel shell, Func<bool> ttyAccessor)
    {
        _shell = shell;
        _ttyAccessor = ttyAccessor;
    }

    /// <summary>界面上的行。</summary>
    public ObservableCollection<LogLineItem> Lines { get; } = [];

    /// <summary>当前接着几条流。</summary>
    public int SourceCount => _sources.Count;

    /// <summary>合并了多于一条流(界面据此显示来源列)。</summary>
    public bool IsMerged => _sources.Count > 1;

    /// <summary>当前来源的名字(顶部 chips 用)。</summary>
    public IReadOnlyList<LogSource> Sources => _sources;

    /// <summary>
    /// 顶部 chip 上那个 × 该做什么。由拥有来源清单的那一方(容器页)装上。
    /// <para>
    /// 不在这里直接改 <see cref="_sources" />:左边面板的勾选才是唯一的真相,
    /// 两处各改各的,取消一个来源之后左边还亮着,就成了两套互相矛盾的状态。
    /// </para>
    /// </summary>
    public Func<LogSource, Task>? SourceRemover { get; set; }

    /// <summary>能不能从 chip 上摘掉来源(单容器的日志页签不能)。</summary>
    public bool CanRemoveSources => SourceRemover is not null;

    /// <summary>从合并流里摘掉一条来源。</summary>
    public RelayCommand RemoveSourceCommand => field ??= new(p =>
        p is LogSource source && SourceRemover is { } remover ? remover(source) : Task.CompletedTask);

    /// <summary>底部那句"几条流、跑了多久"。</summary>
    public string StreamSummary
    {
        get
        {
            if (_sources.Count == 0)
            {
                return "没有选中任何来源";
            }
            string elapsed = _startedAt == default ? "" : $" · 已运行 {Humanize.Duration(DateTimeOffset.UtcNow - _startedAt)}";
            return $"docker logs{(Follow ? " -f" : "")} · {_sources.Count} 条流{elapsed}";
        }
    }

    /// <summary>
    /// 换一组来源并重开流。
    /// <para>
    /// 换来源会清屏:合并流的行序是**到达顺序**,把旧来源的行留着而新来源从头补 tail,
    /// 拼出来的时间线是假的。
    /// </para>
    /// </summary>
    public async Task SetSourcesAsync(IEnumerable<LogSource> sources)
    {
        SetSourceList(sources);
        OnPropertiesChanged(nameof(SourceCount), nameof(IsMerged), nameof(Sources), nameof(StreamSummary));
        if (_started)
        {
            await RestartAsync().ConfigureAwait(true);
        }
    }

    /// <summary>换来源清单,超出 <see cref="MaxMergedSources" /> 的部分不接(并记下来告诉用户)。</summary>
    private void SetSourceList(IEnumerable<LogSource> sources)
    {
        List<LogSource> all = [.. sources];
        _droppedSources = Math.Max(0, all.Count - MaxMergedSources);
        _sources.Clear();
        _sources.AddRange(all.Take(MaxMergedSources));
    }

    /// <summary>是否跟随(<c>-f</c>)。</summary>
    public bool Follow
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                OnPropertyChanged(nameof(FollowLabel));
                _ = RestartAsync();
            }
        }
    } = true;

    /// <summary>跟随按钮上的字。开着时说"跟随中" —— 这颗按钮本身就是状态灯。</summary>
    public string FollowLabel => Follow ? "跟随中" : "跟随";

    /// <summary>
    /// 只看标准错误(stderr)。只是**视图**上的筛选:缓冲里所有行都还在,
    /// 关掉之后原样回来;打开时已经显示的 stdout 行也会一起藏起来。
    /// </summary>
    public bool ErrorsOnly
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                RebuildView();
            }
        }
    }

    /// <summary>搜索词。</summary>
    public string Search
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                CompileFilter();
                ApplyFilter();
            }
        }
    } = "";

    /// <summary>搜索按正则解释。</summary>
    public bool UseRegex
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                CompileFilter();
                ApplyFilter();
            }
        }
    }

    /// <summary>命中数。</summary>
    public int MatchCount
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertyChanged(nameof(MatchText));
            }
        }
    }

    /// <summary>命中数文本;正则写坏了 / 太慢被停用时换成一句说明。</summary>
    public string MatchText => FilterHint.Length > 0 ? FilterHint : Search.Length == 0 ? "" : $"{MatchCount} 处";

    /// <summary>搜索词用不了时的那句说明(没写完的正则、匹配超时);能用时为空。</summary>
    public string FilterHint
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertyChanged(nameof(MatchText));
            }
        }
    } = "";

    /// <summary>底部状态条那句话。</summary>
    public string StatusText
    {
        get;
        private set => SetField(ref field, value);
    } = "";

    /// <summary>缓冲用量文本。</summary>
    public string BufferText => $"缓冲 {Humanize.Bytes(_bufferedChars)} / {Humanize.Bytes(MaxBufferedChars)}(按行截断)";

    /// <summary>行数文本。</summary>
    public string LineCountText => $"{Lines.Count:N0} 行";

    /// <summary>补多少行历史。</summary>
    public string Tail
    {
        get => _shell.Settings.LogTail;
        set
        {
            _shell.Settings.LogTail = value;
            OnPropertyChanged();
            _ = RestartAsync();
        }
    }

    /// <summary>带时间戳。</summary>
    public bool Timestamps
    {
        get => _shell.Settings.LogTimestamps;
        set
        {
            _shell.Settings.LogTimestamps = value;
            OnPropertyChanged();
            _ = RestartAsync();
        }
    }

    /// <summary>自动换行。</summary>
    public bool Wrap
    {
        get => _shell.Settings.LogWrap;
        set
        {
            _shell.Settings.LogWrap = value;
            OnPropertyChanged();
        }
    }

    /// <summary>切换跟随。</summary>
    public RelayCommand ToggleFollowCommand => field ??= new(_ => Follow = !Follow);

    /// <summary>清屏。</summary>
    public RelayCommand ClearCommand => field ??= new(_ =>
    {
        _buffer.Clear();
        Lines.Clear();
        _bufferedChars = 0;
        MatchCount = 0;
        OnPropertiesChanged(nameof(BufferText), nameof(LineCountText));
    });

    /// <summary>复制全部。</summary>
    public RelayCommand CopyCommand => field ??= new(_ =>
    {
        var sb = new StringBuilder();
        foreach (LogLineItem line in Lines)
        {
            if (line.Timestamp.Length > 0)
            {
                _ = sb.Append(line.Timestamp).Append(' ');
            }
            _ = sb.AppendLine(line.Text);
        }
        return _shell.Context.Clipboard.SetTextAsync(sb.ToString(), _shell.Lifetime);
    });

    /// <summary>把当前缓冲里的行存成本地文件。</summary>
    public RelayCommand DownloadCommand => field ??= new(_ => DownloadAsync());

    /// <summary>能不能弹本地文件对话框。</summary>
    public static bool CanPickFiles => FilePicker.IsAvailable;

    /// <summary>
    /// 导出当前缓冲。
    /// <para>
    /// 导的是**界面上这些行**,不是重新去 daemon 拉一遍 —— 用户按下按钮时看到的那一屏
    /// (含筛选与来源合并的结果)才是他要的东西;重拉会得到一份不一样的、没有来源标记的日志。
    /// </para>
    /// </summary>
    private async Task DownloadAsync()
    {
        string suggested = _sources.Count == 1 && _sources[0].Name.Length > 0
            ? $"{_sources[0].Name}.log"
            : $"docker-logs-{_sources.Count}.log";
        IStorageFile? target = await FilePicker
            .PickSaveAsync("保存日志", suggested, "log").ConfigureAwait(true);
        if (target is null)
        {
            return;
        }
        try
        {
            await using Stream output = await target.OpenWriteAsync().ConfigureAwait(true);
            await using var writer = new StreamWriter(output, Encoding.UTF8);
            foreach (LogLineItem line in Lines)
            {
                if (line.Timestamp.Length > 0)
                {
                    await writer.WriteAsync(line.Timestamp + " ").ConfigureAwait(true);
                }
                if (line.HasSource)
                {
                    await writer.WriteAsync($"[{line.Source}] ").ConfigureAwait(true);
                }
                await writer.WriteLineAsync(line.Text).ConfigureAwait(true);
            }
            _ = _shell.Feedback.Notify(FeedbackKind.Success, "日志已保存", $"{target.Name} · {Lines.Count:N0} 行");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _shell.Feedback.ReportError("保存日志", ex);
        }
    }

    /// <summary>设置补历史的行数。</summary>
    public RelayCommand SetTailCommand => field ??= new(p =>
    {
        if (p is string tail)
        {
            Tail = tail;
        }
    });

    /// <summary>第一次进这一页时才起流。</summary>
    public async Task EnsureStartedAsync()
    {
        if (_started || _disposed)
        {
            return;
        }
        _started = true;
        await RestartAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 按当前选项重开一条日志流。
    /// <para>
    /// <b>串行化。</b>跟随 / 行数 / 时间戳的开关、来源的勾选都会触发重开,而且常常一口气来好几次
    /// (「全选」是逐项改勾选)。早先几次重开交错执行:后一次在等前一次的取消时,前一次已经把
    /// 新建的令牌源换了上去,于是被取消、被释放的是**新**流,旧流漏掉了 —— 结果是重复行与泄漏的通道。
    /// 现在每次重开领一个号、排队进闸;轮到自己时号已经不是最新的,就让给后来的那一次。
    /// </para>
    /// </summary>
    public async Task RestartAsync()
    {
        if (!_started || _disposed)
        {
            return;
        }
        int generation = Interlocked.Increment(ref _generation);
        await _restartGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (generation != Volatile.Read(ref _generation) || _disposed)
            {
                return;
            }
            await CancelStreamsAsync().ConfigureAwait(true);
            // 等取消的时候可能又来了一次重开(或者面板关了)—— 那就别再起这一代的流。
            if (generation != Volatile.Read(ref _generation) || _disposed)
            {
                return;
            }
            ResetBuffer();
            if (_shell.Client is not { } client)
            {
                return;
            }
            if (_sources.Count == 0)
            {
                StatusText = "没有选中任何来源";
                OnPropertiesChanged(nameof(BufferText), nameof(LineCountText), nameof(StreamSummary));
                return;
            }
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_shell.Lifetime);
            _cts = cts;
            StartStreams(client, generation, cts.Token);
        }
        finally
        {
            _ = _restartGate.Release();
        }
    }

    /// <summary>取消当前这一代的流。先把字段摘下来再等,等的时候别人看到的已经是"没有流"。</summary>
    private async Task CancelStreamsAsync()
    {
        CancellationTokenSource? cts = _cts;
        _cts = null;
        if (cts is null)
        {
            return;
        }
        await cts.CancelAsync().ConfigureAwait(true);
        cts.Dispose();
    }

    /// <summary>清掉缓冲、界面与还没交出去的那一批(换代时用)。</summary>
    private void ResetBuffer()
    {
        lock (_pendingGate)
        {
            _pending.Clear();
        }
        _buffer.Clear();
        Lines.Clear();
        _bufferedChars = 0;
        MatchCount = 0;
        OnPropertiesChanged(nameof(BufferText), nameof(LineCountText));
    }

    private void StartStreams(DockerClient client, int generation, CancellationToken token)
    {
        _startedAt = DateTimeOffset.UtcNow;
        StartFlushTimer();
        StatusText = _droppedSources > 0
            ? $"最多同时合并 {MaxMergedSources} 条流 —— 另外 {_droppedSources} 个来源没有接"
            : Follow ? "跟随中 · 新行即时到达" : "已加载历史";
        OnPropertyChanged(nameof(StreamSummary));
        bool timestamps = Timestamps;
        bool follow = Follow;
        string tail = Tail;
        // 在 UI 线程上取定:回调在读流的线程上跑,不能再去读 _sources(它随勾选随时在变)。
        bool merged = _sources.Count > 1;
        int live = _sources.Count;

        // 每个来源一条独立的流,全部写进同一个待刷队列 ——
        // 合并的顺序就是**到达顺序**,不按时间戳重排:重排要缓冲、要等,
        // 而"跟随"这个功能的全部意义就是不等。
        for (int i = 0; i < _sources.Count; i++)
        {
            LogSource source = _sources[i];
            int index = i;
            // 单容器的 TTY 由抽屉现问(它知道 inspect 读回来没有);合并流的每个来源各自带着。
            bool tty = merged ? source.Tty : _ttyAccessor();
            _ = Task.Run(async () =>
            {
                try
                {
                    await client.StreamLogsAsync(source.ContainerId, tty, follow, tail, timestamps, null,
                        line => Enqueue(line, timestamps, merged, source, index, generation), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // 一条流断了不该把整块面板说成失败 —— 另外几条还在跑。
                    Ui.Post(() =>
                    {
                        if (generation == Volatile.Read(ref _generation))
                        {
                            StatusText = merged
                                ? $"{source.Name} 的日志流断开:{ex.Message}"
                                : $"日志流断开:{ex.Message}";
                        }
                    });
                    return;
                }
                Ui.Post(() =>
                {
                    if (generation == Volatile.Read(ref _generation) && --live <= 0)
                    {
                        StatusText = follow ? "全部流已结束(容器可能停了)" : "已加载历史";
                    }
                });
            }, token);
        }
    }

    private void Enqueue(DockerLogLine line, bool timestamps, bool merged, LogSource source, int index, int generation)
    {
        var item = new LogLineItem(
            timestamps && line.Timestamp is { } stamp ? stamp.ToLocalTime().ToString("HH:mm:ss.fff") : "",
            // 只有合并流才显示来源列:单容器时那一列每行都一样,纯属占地方。
            merged ? source.Name : "",
            index,
            line.Kind == DockerStreamKind.StdErr,
            line.Text);
        lock (_pendingGate)
        {
            // 在锁里对号:换代时先加号、再在锁里清队列,两者不会错过彼此。
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _pending.Add(item);
        }
    }

    private void StartFlushTimer()
    {
        _flushTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        if (_flushTimer.IsEnabled)
        {
            return;
        }
        _flushTimer.Tick += OnFlush;
        _flushTimer.Start();
    }

    private void OnFlush(object? sender, EventArgs e)
    {
        List<LogLineItem> batch;
        lock (_pendingGate)
        {
            if (_pending.Count == 0)
            {
                return;
            }
            batch = [.. _pending];
            _pending.Clear();
        }
        AppendBatch(batch);
    }

    /// <summary>
    /// 把一批行收进缓冲,并把通过筛选的那些摆上界面。只在 UI 线程上调用。
    /// <para>
    /// 先裁这一批、再裁旧行:<c>tail=all</c> 的开头一批就可能是几万行,
    /// 全加进去再从头一行一行删是 O(n²) 的白干。
    /// </para>
    /// </summary>
    internal void AppendBatch(IReadOnlyList<LogLineItem> batch)
    {
        int skip = Math.Max(0, batch.Count - MaxLines);
        for (int i = skip; i < batch.Count; i++)
        {
            LogLineItem item = batch[i];
            item.Matched = Matches(item.Text);
            _buffer.Add(item);
            _bufferedChars += item.Text.Length + 1;
            if (Visible(item))
            {
                Lines.Add(item);
            }
        }
        // 按行截断:从最旧的开始扔,直到缓冲回到上限之内。
        int drop = 0;
        long chars = _bufferedChars;
        while (drop < _buffer.Count && (chars > MaxBufferedChars || _buffer.Count - drop > MaxLines))
        {
            chars -= _buffer[drop].Text.Length + 1;
            drop++;
        }
        if (drop > 0)
        {
            // 界面上的行是缓冲按同一顺序筛出来的子序列,所以被扔掉的可见行恰好是 Lines 打头那几行。
            int visibleDrop = 0;
            for (int i = 0; i < drop; i++)
            {
                if (Visible(_buffer[i]))
                {
                    visibleDrop++;
                }
            }
            for (int i = 0; i < visibleDrop && Lines.Count > 0; i++)
            {
                Lines.RemoveAt(0);
            }
            _buffer.RemoveRange(0, drop);
            _bufferedChars = chars;
        }
        MatchCount = _filter is null ? 0 : Lines.Count(static l => l.Matched);
        OnPropertiesChanged(nameof(BufferText), nameof(LineCountText), nameof(StreamSummary));
    }

    /// <summary>缓冲里的行数(含被「仅错误」藏起来的那些)。</summary>
    internal int BufferedLineCount => _buffer.Count;

    /// <summary>这一行在当前筛选下该不该显示。</summary>
    private bool Visible(LogLineItem item) => !ErrorsOnly || item.IsError;

    /// <summary>按当前筛选把界面上的行从缓冲重摆一遍(切「仅错误」时)。</summary>
    private void RebuildView()
    {
        Lines.Clear();
        foreach (LogLineItem item in _buffer)
        {
            if (Visible(item))
            {
                Lines.Add(item);
            }
        }
        MatchCount = _filter is null ? 0 : Lines.Count(static l => l.Matched);
        OnPropertyChanged(nameof(LineCountText));
    }

    /// <summary>
    /// 编译搜索词。
    /// <para>
    /// 不用 <see cref="RegexOptions.Compiled" />:那会为每个搜索词生成一份 IL,
    /// 而这里**每敲一个字**就是一个新搜索词 —— 编译的成本远大于它在几千行上省下的时间。
    /// 编译过的搜索词留一份小缓存,退格回去不必重来。
    /// </para>
    /// </summary>
    private void CompileFilter()
    {
        FilterHint = "";
        if (Search.Length == 0)
        {
            _filter = null;
            return;
        }
        (string, bool) key = (Search, UseRegex);
        if (!_filterCache.TryGetValue(key, out Regex? regex))
        {
            try
            {
                regex = new(UseRegex ? Search : Regex.Escape(Search),
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException)
            {
                // 正则还没写完就开始匹配是常态,写坏了不该把日志视图弄崩。
                regex = null;
            }
            if (_filterCache.Count >= 32)
            {
                _filterCache.Clear();
            }
            _filterCache[key] = regex;
        }
        _filter = regex;
        if (regex is null)
        {
            FilterHint = "正则还没写完整";
        }
    }

    /// <summary>
    /// 一行命中没有。
    /// <para>
    /// 匹配超时(灾难性回溯的正则)不能漏到界面线程上 —— 那是一个直接的崩溃。
    /// 而且一行超时就该整个停用:几千行每行再等 100ms,界面就是好几分钟不动。
    /// </para>
    /// </summary>
    private bool Matches(string text)
    {
        if (_filter is not { } filter)
        {
            return false;
        }
        try
        {
            return filter.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            _filter = null;
            _filterCache[(Search, UseRegex)] = null;
            FilterHint = "这个正则太慢(单行匹配超时),已停用 —— 换个更具体的写法";
            return false;
        }
    }

    private void ApplyFilter()
    {
        foreach (LogLineItem line in _buffer)
        {
            line.Matched = Matches(line.Text);
        }
        if (_filter is null)
        {
            // 匹配途中被停用时,前面已经标上的那些也要撤掉。
            foreach (LogLineItem line in _buffer)
            {
                line.Matched = false;
            }
        }
        MatchCount = _filter is null ? 0 : Lines.Count(static l => l.Matched);
    }

    /// <summary>停掉流。之后迟到的行一律丢弃。</summary>
    public async Task StopAsync()
    {
        _ = Interlocked.Increment(ref _generation);
        if (_flushTimer is { IsEnabled: true } timer)
        {
            timer.Stop();
            timer.Tick -= OnFlush;
        }
        await CancelStreamsAsync().ConfigureAwait(true);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}
