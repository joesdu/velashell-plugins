using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Controls;
using VelaShell.Plugin.DockerPanel.Docker;
using VelaShell.PluginSdk.RemoteExec;

namespace VelaShell.Plugin.DockerPanel.Ui.Pages;

/// <summary>
/// 执行记录 / 合并日志里的一行。
/// <para>
/// 合并日志多两样东西:这一行来自哪个服务(<c>compose logs</c> 把服务名写在
/// <c>名字 | 正文</c> 的前缀里),以及正文认出来的级别。两者都只是用来<b>取颜色</b> ——
/// 七个服务的日志混在一起时,靠颜色分辨来源比逐行读名字快得多,而级别决定正文的语气。
/// </para>
/// </summary>
public sealed class OutputLine(string time, string text, bool isError, bool isCommand,
    string source = "", int sourceIndex = 0)
{
    /// <summary>时刻。</summary>
    public string Time { get; } = time;

    /// <summary>来自哪个服务;执行记录里为空。</summary>
    public string Source { get; } = source;

    /// <summary>服务在项目里的序号 —— 界面按它取一个稳定的颜色。</summary>
    public int SourceIndex { get; } = sourceIndex;

    /// <summary>有没有服务名这一列。</summary>
    public bool HasSource => Source.Length > 0;

    /// <summary>文本。</summary>
    public string Text { get; } = text;

    /// <summary>来自标准错误。</summary>
    public bool IsError { get; } = isError;

    /// <summary>是不是那条命令本身。</summary>
    public bool IsCommand { get; } = isCommand;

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
}

/// <summary>
/// 拆 <c>docker compose logs</c> 的一行。
/// <para>
/// 它的格式是 <c>服务名   | 正文</c>(名字右侧补空格对齐)。看着好拆,但正文里完全可能
/// 也有竖线 —— <c>2026-08-23 | INFO | ok</c> 这种自带竖线的日志格式很常见,
/// 只按"第一根竖线"切会把时间戳当成服务名,日志本身就被改了样子。
/// </para>
/// <para>
/// 所以前缀必须是一个**认得的**名字:调用方给一个判定,拿项目里真实的服务名 / 容器名去比。
/// 认不出来就整行当正文 —— 最坏也只是少一列颜色。<c>Attaching to …</c> 这类 compose
/// 自己说的话本来就没有前缀,走的也是这一条。
/// </para>
/// </summary>
public static class MergedLog
{
    /// <summary>服务名最长认到这里。再长就不必拿去比了。</summary>
    private const int MaxNameLength = 64;

    /// <summary>拆出服务名与正文。</summary>
    /// <param name="line">compose 吐出来的一行。</param>
    /// <param name="known">这个名字是不是本项目的服务 / 容器。</param>
    public static (string Source, string Body) Split(string line, Func<string, bool> known)
    {
        int bar = line.IndexOf('|');
        if (bar is <= 0 or > MaxNameLength)
        {
            return ("", line);
        }
        string name = line[..bar].TrimEnd();
        if (name.Length == 0 || name.AsSpan().ContainsAny(' ', '\t') || !known(name))
        {
            return ("", line);
        }
        // 竖线后面 compose 固定跟一个空格;没有也无所谓,别把正文的第一个字符吃掉。
        string body = line[(bar + 1)..];
        return (name, body.StartsWith(' ') ? body[1..] : body);
    }
}

/// <summary>Compose 页的页签。</summary>
public enum ComposeTab
{
    /// <summary>compose.yaml。</summary>
    Yaml,

    /// <summary>.env。</summary>
    Env,

    /// <summary>服务列表。</summary>
    Services,

    /// <summary>展开后的配置。</summary>
    Config,

    /// <summary>项目的合并日志。</summary>
    Logs
}

/// <summary>Compose 页。</summary>
public sealed class ComposePageViewModel : PageViewModel
{
    private string _originalYaml = "";
    private string _originalEnv = "";
    private CancellationTokenSource? _logsCts;
    // 日志是一行一行涌进来的,但界面不该一行一行地排版 —— 见 LineBuffer。
    private readonly LineBuffer<OutputLine> _output;
    private readonly LineBuffer<OutputLine> _logs;
    // 服务列表里没有的日志来源(已删掉的容器、一次性任务),各自也要一个稳定的颜色序号。
    // 它在读日志流的线程上被写,在 UI 线程上被清 —— 所以是并发字典。
    private readonly ConcurrentDictionary<string, int> _extraSources = new(StringComparer.Ordinal);
    // 服务名 / 容器名 → 颜色序号的不可变快照。每次服务列表变了在 UI 线程上整份换掉;
    // 读日志流的线程只读这份快照,不去枚举 UI 线程随时在改的 Services。
    private IReadOnlyDictionary<string, int> _sourceIndex = new Dictionary<string, int>();
    private int _extraNext;
    // 按路径打开 / 新建出来的项目。compose ls 只列"起过的"项目,刷新时不能把它们冲掉。
    private readonly Dictionary<string, ComposeProject> _manualProjects = new(StringComparer.Ordinal);
    private int _lastExitCode;

    /// <summary>当前页签。</summary>
    public ComposeTab Tab
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertiesChanged(nameof(IsYamlTab), nameof(IsEnvTab), nameof(IsServicesTab),
                    nameof(IsConfigTab), nameof(IsLogsTab));
            }
        }
    } = ComposeTab.Yaml;

    /// <summary>在 compose.yaml 页签。</summary>
    public bool IsYamlTab => Tab == ComposeTab.Yaml;

    /// <summary>在 .env 页签。</summary>
    public bool IsEnvTab => Tab == ComposeTab.Env;

    /// <summary>在服务页签。</summary>
    public bool IsServicesTab => Tab == ComposeTab.Services;

    /// <summary>在 config 展开页签。</summary>
    public bool IsConfigTab => Tab == ComposeTab.Config;

    /// <summary>在合并日志页签。</summary>
    public bool IsLogsTab => Tab == ComposeTab.Logs;

    /// <summary>项目的 <c>.env</c> 内容。</summary>
    public string Env
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                OnPropertiesChanged(nameof(EnvModified), nameof(EnvModifiedText));
            }
        }
    } = "";

    /// <summary><c>.env</c> 改过了。</summary>
    public bool EnvModified => Env != _originalEnv;

    /// <summary><c>.env</c> 的未保存提示。</summary>
    public string EnvModifiedText => EnvModified ? "未保存 · 保存需手打 save" : "";

    /// <summary>这个项目有没有 <c>.env</c>。</summary>
    public bool HasEnv
    {
        get;
        private set => SetField(ref field, value);
    }

    /// <summary><c>compose config</c> 展开后的结果。</summary>
    public string Config
    {
        get;
        private set => SetField(ref field, value);
    } = "";

    /// <summary>合并日志的行。</summary>
    public ObservableCollection<OutputLine> Logs { get; } = [];

    /// <summary>日志正在跟随。</summary>
    public bool LogsFollowing
    {
        get;
        private set => SetField(ref field, value);
    }

    /// <summary>最近一次子命令的退出码文本(执行记录头上那个 chip)。</summary>
    public string ExitCodeText => _lastExitCode == 0 ? "退出码 0" : $"退出码 {_lastExitCode}";

    /// <summary>最近一次子命令的语气。</summary>
    public RowTone ExitTone => _lastExitCode == 0 ? RowTone.Ok : RowTone.Danger;

    /// <summary>建 Compose 页。</summary>
    public ComposePageViewModel(DockerPanelViewModel shell) : base(shell)
    {
        _output = new(Output, 2000);
        _logs = new(Logs, 5000);
        SelectCommand = new RelayCommand(p => p is ComposeProject project ? SelectAsync(project) : Task.CompletedTask);
        UpCommand = new RelayCommand(_ => RunAsync("up -d", "启动项目"));
        StopCommand = new RelayCommand(_ => RunAsync("stop", "停止项目"));
        RestartCommand = new RelayCommand(_ => RunAsync("restart", "重启项目"));
        PullCommand = new RelayCommand(_ => RunAsync("pull", "拉取镜像"));
        BuildCommand = new RelayCommand(_ => RunAsync("build", "构建镜像"));
        DownCommand = new RelayCommand(_ => DownAsync(withVolumes: false));
        DownVolumesCommand = new RelayCommand(_ => DownAsync(withVolumes: true));
        ConfigCommand = new RelayCommand(_ => ShowConfigAsync());
        SaveCommand = new RelayCommand(_ => SaveYamlAsync());
        RevertCommand = new RelayCommand(_ => Yaml = _originalYaml);
        ClearOutputCommand = new RelayCommand(_ => _output.Clear());
        OpenByPathCommand = new RelayCommand(_ => OpenByPathAsync());
        RefreshCommand = new RelayCommand(_ => RefreshAsync(Shell.Lifetime));
        SetTabCommand = new RelayCommand(p => p is ComposeTab tab ? SetTabAsync(tab) : Task.CompletedTask);
        SaveEnvCommand = new RelayCommand(_ => SaveEnvAsync());
        RevertEnvCommand = new RelayCommand(_ =>
        {
            Env = _originalEnv;
            return Task.CompletedTask;
        });
        ServiceLogsCommand = new RelayCommand(p => p is ComposeService s
            ? RunForServiceAsync("logs --tail 200 --no-color", s, $"{s.Service} 的日志")
            : Task.CompletedTask);
        ServiceRestartCommand = new RelayCommand(p => p is ComposeService s
            ? RunForServiceAsync("restart", s, $"重启 {s.Service}")
            : Task.CompletedTask);
        ServiceTerminalCommand = new RelayCommand(p => p is ComposeService s
            ? OpenServiceTerminalAsync(s)
            : Task.CompletedTask);
        ToggleLogsCommand = new RelayCommand(_ => ToggleLogsAsync());
        ClearLogsCommand = new RelayCommand(_ =>
        {
            _logs.Clear();
            return Task.CompletedTask;
        });
        CopyOutputCommand = new RelayCommand(_ => Shell.Context.Clipboard.SetTextAsync(
            string.Join('\n', Output.Select(o => $"{o.Time} {o.Text}")), Shell.Lifetime));
        NewProjectCommand = new RelayCommand(_ => NewProjectAsync());
    }

    /// <summary>切页签。</summary>
    public RelayCommand SetTabCommand { get; }

    /// <summary>保存 <c>.env</c>。</summary>
    public RelayCommand SaveEnvCommand { get; }

    /// <summary>撤销 <c>.env</c> 的改动。</summary>
    public RelayCommand RevertEnvCommand { get; }

    /// <summary>看某个服务的日志。</summary>
    public RelayCommand ServiceLogsCommand { get; }

    /// <summary>重启某个服务。</summary>
    public RelayCommand ServiceRestartCommand { get; }

    /// <summary>进某个服务的终端。</summary>
    public RelayCommand ServiceTerminalCommand { get; }

    /// <summary>开始 / 停止跟随合并日志。</summary>
    public RelayCommand ToggleLogsCommand { get; }

    /// <summary>清空合并日志。</summary>
    public RelayCommand ClearLogsCommand { get; }

    /// <summary>复制执行记录。</summary>
    public RelayCommand CopyOutputCommand { get; }

    /// <summary>新建一个 compose 项目。</summary>
    public RelayCommand NewProjectCommand { get; }

    /// <inheritdoc />
    public override PanelPage Page => PanelPage.Compose;

    /// <inheritdoc />
    public override string Title => "Compose";

    /// <summary>项目。</summary>
    public KeyedCollection<ComposeProject> Projects { get; } = new(static p => p.Name);

    /// <summary>选中项目的服务。</summary>
    public ObservableCollection<ComposeService> Services { get; } = [];

    /// <summary>服务表的列宽。</summary>
    public ComposeServiceColumns Columns { get; } = new();

    /// <inheritdoc />
    public override ListColumns ColumnLayout => Columns;

    /// <inheritdoc />
    public override IEnumerable<string> ColumnTexts(string key) => key switch
    {
        "service" => Services.Select(static s => s.Service),
        "name" => Services.Select(static s => s.Name),
        "status" => Services.Select(static s => s.Status ?? ""),
        "ports" => Services.Select(static s => s.PortsText),
        _ => []
    };

    /// <summary>执行记录。</summary>
    public ObservableCollection<OutputLine> Output { get; } = [];

    /// <summary>当前项目。</summary>
    public ComposeProject? Selected
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertiesChanged(nameof(HasSelection), nameof(ProjectName), nameof(ProjectStatus),
                    nameof(ProjectPrefix), nameof(ProjectFile));
            }
        }
    }

    /// <summary>选了项目没有。</summary>
    public bool HasSelection => Selected is not null;

    /// <summary>项目名。</summary>
    public string ProjectName => Selected?.Name ?? "";

    /// <summary>项目状态串。</summary>
    public string ProjectStatus => Selected?.Status ?? "";

    /// <summary>compose 命令的固定前缀(显示给用户看清楚)。</summary>
    public string ProjectPrefix => Selected is { } project
        ? $"-p {project.Name}  -f {project.PrimaryFile}  --project-directory {project.ProjectDirectory}"
        : "";

    /// <summary>compose 文件路径。</summary>
    public string ProjectFile => Selected?.PrimaryFile ?? "";

    /// <summary>compose 文件内容。</summary>
    public string Yaml
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                OnPropertiesChanged(nameof(IsModified), nameof(ModifiedText));
            }
        }
    } = "";

    /// <summary>改过了没有。</summary>
    public bool IsModified => Yaml != _originalYaml && _originalYaml.Length > 0;

    /// <summary>改动摘要。</summary>
    public string ModifiedText => IsModified ? "未保存 · 保存需手打 save" : "";

    /// <summary>出错信息。</summary>
    public string Error
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    } = "";

    /// <summary>有没有出错。</summary>
    public bool HasError => Error.Length > 0;

    /// <summary>有 compose 命令在跑。</summary>
    public bool Running
    {
        get;
        private set => SetField(ref field, value);
    }

    /// <summary>这台机器上有没有 compose v2。</summary>
    public bool ComposeAvailable
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertyChanged(nameof(UnavailableHint));
            }
        }
    } = true;

    /// <summary>compose 用不了时的说明。</summary>
    public string UnavailableHint => Shell.Compose is { IsLocal: true }
        ? "本机的 PATH 上找不到 docker compose(v2)。Docker Desktop 自带它,若刚装好请重开一次终端 / 宿主程序让 PATH 生效;compose v1 那个独立的 docker-compose 没有 ls 子命令,面板列不出项目。"
        : "远端没有 docker compose(v2)。compose v1 那个独立的 docker-compose 没有 ls 子命令,面板列不出项目。";

    /// <summary>列表空了。</summary>
    public bool IsEmpty => LoadedOnce && Projects.Count == 0;

    /// <summary>选一个项目。</summary>
    public RelayCommand SelectCommand { get; }

    /// <summary>up -d。</summary>
    public RelayCommand UpCommand { get; }

    /// <summary>stop。</summary>
    public RelayCommand StopCommand { get; }

    /// <summary>restart。</summary>
    public RelayCommand RestartCommand { get; }

    /// <summary>pull。</summary>
    public RelayCommand PullCommand { get; }

    /// <summary>build。</summary>
    public RelayCommand BuildCommand { get; }

    /// <summary>down。</summary>
    public RelayCommand DownCommand { get; }

    /// <summary>down -v。</summary>
    public RelayCommand DownVolumesCommand { get; }

    /// <summary>展开配置(顺带校验语法)。</summary>
    public RelayCommand ConfigCommand { get; }

    /// <summary>保存 compose 文件。</summary>
    public RelayCommand SaveCommand { get; }

    /// <summary>撤销未保存的修改。</summary>
    public RelayCommand RevertCommand { get; }

    /// <summary>清空执行记录。</summary>
    public RelayCommand ClearOutputCommand { get; }

    /// <summary>按路径打开一个项目。</summary>
    public RelayCommand OpenByPathCommand { get; }

    /// <summary>刷新。</summary>
    public RelayCommand RefreshCommand { get; }

    /// <inheritdoc />
    public override async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (Shell.Compose is not { } compose)
        {
            return;
        }
        Busy = true;
        try
        {
            ComposeAvailable = await compose.IsAvailableAsync(cancellationToken).ConfigureAwait(true);
            ComposeProject[] projects = ComposeAvailable
                ? await compose.ListProjectsAsync(cancellationToken).ConfigureAwait(true)
                : [];
            string? keep = Selected?.Name;
            // 当前选中的项目即使从 compose ls 里消失了(刚 down 掉),也留在列表里 ——
            // 否则右侧还开着它的 compose.yaml(也许还有没保存的修改),左边却找不到它。
            if (Selected is { } current && projects.All(p => p.Name != current.Name))
            {
                _manualProjects.TryAdd(current.Name, current);
            }
            // 按 key 就地合并,而不是 Clear + Add:那会把按路径打开的项目冲掉,
            // 每来一条容器事件,选中项都会变成一个不在列表里的孤儿。
            Dictionary<string, ComposeProject> merged = new(StringComparer.Ordinal);
            foreach (ComposeProject project in projects)
            {
                merged[project.Name] = project;
            }
            foreach ((string name, ComposeProject project) in _manualProjects)
            {
                // compose ls 认得它了(起过了)就以 ls 的为准 —— 状态串是真的。
                merged.TryAdd(name, project);
            }
            Projects.MergeReplacing([.. merged.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)]);
            LoadedOnce = true;
            OnPropertyChanged(nameof(IsEmpty));
            if (keep is not null && Projects.FirstOrDefault(p => p.Name == keep) is { } same)
            {
                Selected = same;
                await LoadServicesAsync(same, cancellationToken).ConfigureAwait(true);
            }
            else if (Selected is null && Projects.Count > 0)
            {
                await SelectAsync(Projects[0]).ConfigureAwait(true);
            }
        }
        finally
        {
            Busy = false;
        }
    }

    /// <inheritdoc />
    public override void Reset()
    {
        // 先掐掉上一台主机的 compose logs -f:不掐的话它会继续往新主机的日志页里写。
        CancelLogs();
        Projects.Clear();
        _manualProjects.Clear();
        Services.Clear();
        PublishSourceIndex();
        _output.Clear();
        _logs.Clear();
        _extraSources.Clear();
        Volatile.Write(ref _extraNext, 0);
        Selected = null;
        Yaml = "";
        _originalYaml = "";
        Error = "";
        LoadedOnce = false;
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <inheritdoc />
    public override bool WantsRefresh(DockerEvent dockerEvent) => dockerEvent.Type == "container";

    /// <summary>
    /// 把用户送到 Compose 页并选中这个项目 —— 执行记录就在那一页的右侧那一栏。
    /// <para>已经在这一页、而且选的就是它,就什么都不做:重选一次会把刚出的那份记录冲掉。</para>
    /// </summary>
    private async Task ShowOutputAsync(ComposeProject project)
    {
        await Shell.GoToAsync(PanelPage.Compose).ConfigureAwait(true);
        if (Selected?.Name != project.Name)
        {
            await SelectAsync(project).ConfigureAwait(true);
        }
    }

    private async Task SelectAsync(ComposeProject project)
    {
        await StopLogsAsync().ConfigureAwait(true);
        Selected = project;
        Error = "";
        Config = "";
        _logs.Clear();
        // 换项目就换一组服务,旧的颜色序号留着只会让新项目的颜色对不上名字。
        _extraSources.Clear();
        Volatile.Write(ref _extraNext, 0);
        Tab = ComposeTab.Yaml;
        await LoadServicesAsync(project, Shell.Lifetime).ConfigureAwait(true);
        await LoadYamlAsync(project).ConfigureAwait(true);
        await LoadEnvAsync(project).ConfigureAwait(true);
    }

    private async Task SetTabAsync(ComposeTab tab)
    {
        Tab = tab;
        switch (tab)
        {
            // config 展开要跑一次 compose 命令,只在进这一页时跑,而且只跑一次。
            case ComposeTab.Config when Config.Length == 0:
                await ShowConfigAsync().ConfigureAwait(true);
                break;
            case ComposeTab.Logs when !LogsFollowing && Logs.Count == 0:
                await ToggleLogsAsync().ConfigureAwait(true);
                break;
        }
    }

    /// <summary>
    /// 读项目的 <c>.env</c>。
    /// <para>
    /// 读不到就当没有 —— 大多数项目根本没有这个文件,把"文件不存在"报成错误
    /// 会让一个正常的项目看起来出了问题。
    /// </para>
    /// </summary>
    private async Task LoadEnvAsync(ComposeProject project)
    {
        _originalEnv = "";
        Env = "";
        HasEnv = false;
        if (Shell.Compose is not { } compose || ComposeCli.EnvPath(project) is not { Length: > 0 } path)
        {
            return;
        }
        try
        {
            _originalEnv = await compose.ReadFileAsync(path, Shell.Lifetime).ConfigureAwait(true);
            Env = _originalEnv;
            HasEnv = true;
        }
        catch (Exception)
        {
            HasEnv = false;
        }
    }

    private async Task SaveEnvAsync()
    {
        if (Shell.Compose is not { } compose || Selected is not { } project || !EnvModified)
        {
            return;
        }
        string path = ComposeCli.EnvPath(project);
        bool confirmed = await Shell.Confirm.AskAsync(Shell.BuildConfirm(new()
        {
            Title = $"覆盖 {path}?",
            Icon = "Docker.shield-alert",
            Tier = ConfirmTier.DataLoss,
            ConfirmWord = "save",
            ConfirmLabel = compose.IsLocal ? "写回本机" : "写回远端",
            ConfirmIcon = "Icon.save",
            HostName = "",
            Commands = [compose.IsLocal ? $"WRITE {path}" : $"SFTP PUT {path}"],
            CommandNote = compose.IsLocal
                ? ".env 直接落盘覆盖,不经 shell。"
                : ".env 经 SFTP 覆盖写,不经 shell。",
            DataLossHeadline = "原文件会被整体覆盖,无法撤销",
            DataLossPoints =
            [
                "这里常放的是口令与密钥 —— 覆盖之前确认你手上这份是完整的。",
                "已经在跑的容器不会因此重新读取环境变量,要 up -d 重建才生效。"
            ]
        })).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }
        try
        {
            await compose.WriteFileAsync(path, Env, Shell.Lifetime).ConfigureAwait(true);
            _originalEnv = Env;
            OnPropertiesChanged(nameof(EnvModified), nameof(EnvModifiedText));
            HasEnv = true;
            Log($"✔ 已写回 {path}");
            _ = Shell.Feedback.Notify(FeedbackKind.Success, "已写回 .env",
                "已在跑的容器要 up -d 重建才会读到新值。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Shell.Feedback.ReportError("写回 .env", ex);
        }
    }

    /// <summary>
    /// 把界面上那串固定写法(<c>"up -d"</c>)切成 argv。
    /// <para>
    /// 这些串全是代码里的字面量、不含用户输入,所以按空格切是安全的;
    /// 项目名、文件路径这些真会带空格的东西从来不走这里,它们由 <c>ComposeCli</c>
    /// 自己按 argv 拼进前缀。
    /// </para>
    /// </summary>
    private static string[] Argv(string arguments) =>
        arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private async Task RunForServiceAsync(string arguments, ComposeService service, string title)
    {
        if (Shell.Compose is not { } compose || Selected is not { } project || Running)
        {
            return;
        }
        Running = true;
        Log($"$ docker compose {ProjectPrefix} {arguments} {service.Service}", isCommand: true);
        try
        {
            int exit = await compose.RunForServiceAsync(project, Argv(arguments), service.Service,
                new DirectProgress<ExecOutput>(output =>
                    Log(output.Line, output.Stream == ExecStream.StandardError)),
                Shell.Lifetime).ConfigureAwait(true);
            _lastExitCode = exit;
            OnPropertiesChanged(nameof(ExitCodeText), nameof(ExitTone));
            Log(exit == 0 ? $"✔ {title} 完成" : $"✘ {title} 失败 · 退出码 {exit}", isError: exit != 0);
            await LoadServicesAsync(project, Shell.Lifetime).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(ex.Message, isError: true);
            Shell.Feedback.ReportError(title, ex);
        }
        finally
        {
            // 最后那几行不必再等一个 120ms 的节拍。
            _output.Flush();
            Running = false;
        }
    }

    /// <summary>进这个服务对应容器的终端(借容器页的详情抽屉)。</summary>
    private async Task OpenServiceTerminalAsync(ComposeService service)
    {
        await Shell.GoToAsync(PanelPage.Containers).ConfigureAwait(true);
        ContainerRow? row = Shell.Containers.View.FirstOrDefault(r => r.Name == service.Name);
        if (row is null)
        {
            Shell.Feedback.Status(FeedbackKind.Warning, $"容器列表里没有 {service.Name} —— 它可能还没起来。");
            return;
        }
        Shell.Containers.RowTerminalCommand.Execute(row);
    }

    /// <summary>
    /// 跟随项目的合并日志。
    /// <para>
    /// 交给 <c>compose logs -f</c> 去并,而不是面板自己并 N 条 <c>docker logs</c> ——
    /// compose 认得项目里有哪些服务,包括面板列表还没刷到的那些。
    /// </para>
    /// </summary>
    private async Task ToggleLogsAsync()
    {
        if (LogsFollowing)
        {
            await StopLogsAsync().ConfigureAwait(true);
            return;
        }
        if (Shell.Compose is not { } compose || Selected is not { } project)
        {
            return;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Shell.Lifetime);
        _logsCts = cts;
        CancellationToken token = cts.Token;
        LogsFollowing = true;
        string tail = Shell.Settings.LogTail;
        _ = Task.Run(async () =>
        {
            try
            {
                _ = await compose.FollowLogsAsync(project, tail == "all" ? "all" : tail,
                    new DirectProgress<ExecOutput>(output =>
                    {
                        // 被掐掉之后到达的行不再收:换了项目 / 换了主机,它们属于上一个。
                        if (!token.IsCancellationRequested)
                        {
                            _logs.Add(MergedLine(output));
                        }
                    }), token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    _logs.Add(new(DateTimeOffset.Now.ToString("HH:mm:ss"),
                        $"日志流断开:{ex.Message}", true, false));
                }
            }
            // 只有**这一条**流还是当前那条时才改状态:旧流的收尾晚到,
            // 会把刚开起来的新流标成"没在跟随"。
            Ui.Post(() =>
            {
                if (ReferenceEquals(_logsCts, cts))
                {
                    _logsCts = null;
                    cts.Dispose();
                    LogsFollowing = false;
                }
            });
        }, token);
    }

    /// <summary>
    /// 把 <c>compose logs</c> 的一行变成界面上的一行:拆出服务名,给它一个稳定的颜色序号。
    /// <para>
    /// 序号取自 <see cref="Services" /> 里的次序,而不是"第几个说话的" —— 后者会让
    /// 同一个服务在两次打开日志时拿到不同的颜色,颜色就失去了指认的作用。
    /// </para>
    /// </summary>
    private OutputLine MergedLine(ExecOutput output)
    {
        // 在读流的线程上:只碰不可变快照与并发字典。
        IReadOnlyDictionary<string, int> index = Volatile.Read(ref _sourceIndex);
        (string? source, string? body) = MergedLog.Split(output.Line,
            name => index.ContainsKey(name) || _extraSources.ContainsKey(name));
        return new(DateTimeOffset.Now.ToString("HH:mm:ss"), body,
            output.Stream == ExecStream.StandardError, false, source, SourceIndex(index, source));
    }

    /// <summary>
    /// 按当前服务列表发布一份"名字 → 颜色序号"的快照。只在 UI 线程上调用(服务列表变了之后)。
    /// <para>
    /// compose logs 的前缀有时是服务名、有时是容器名(取决于 compose 的版本与
    /// <c>container_name</c> 有没有写),两个都登记。
    /// </para>
    /// </summary>
    private void PublishSourceIndex()
    {
        Dictionary<string, int> index = new(StringComparer.Ordinal);
        for (int i = 0; i < Services.Count; i++)
        {
            _ = index.TryAdd(Services[i].Service, i);
            _ = index.TryAdd(Services[i].Name, i);
        }
        Volatile.Write(ref _sourceIndex, index);
    }

    /// <summary>
    /// 这个前缀是不是本项目里的一个服务。
    /// <para>
    /// compose logs 的前缀有时是服务名、有时是容器名(取决于 compose 的版本与
    /// <c>container_name</c> 有没有写),两个都认。
    /// </para>
    /// </summary>
    private int SourceIndex(IReadOnlyDictionary<string, int> index, string source)
    {
        if (source.Length == 0)
        {
            return 0;
        }
        if (index.TryGetValue(source, out int known))
        {
            return known;
        }
        // 服务列表里没有的来源(还没刷新到的、一次性任务),各自也要一个稳定的序号:
        // 排在全部服务之后,按第一次出现的先后。
        return _extraSources.GetOrAdd(source, static (_, self) =>
            Volatile.Read(ref self._sourceIndex).Count + Interlocked.Increment(ref self._extraNext) - 1, this);
    }

    private Task StopLogsAsync()
    {
        CancelLogs();
        return Task.CompletedTask;
    }

    /// <summary>掐掉正在跟随的 compose logs(同步完成:Reset 里等不起)。</summary>
    private void CancelLogs()
    {
        if (_logsCts is not { } cts)
        {
            return;
        }
        _logsCts = null;
        cts.Cancel();
        cts.Dispose();
        LogsFollowing = false;
    }

    /// <summary>
    /// 新建一个 compose 项目:写一个骨架 <c>compose.yaml</c>,然后按路径打开它。
    /// <para>
    /// <b>不</b>顺手 <c>up -d</c> —— 骨架里的服务是占位的,起起来只会得到一个失败的容器。
    /// </para>
    /// </summary>
    private async Task NewProjectAsync()
    {
        if (Shell.Compose is not { } compose)
        {
            return;
        }
        var form = new NewComposeProjectForm(compose.IsLocal);
        if (!await Shell.ShowFormAsync(form).ConfigureAwait(true))
        {
            return;
        }
        string path = ComposePath.Combine(form.Directory, "compose.yaml");
        try
        {
            await compose.WriteFileAsync(path, NewComposeProjectForm.Skeleton(form.ProjectName), Shell.Lifetime)
                         .ConfigureAwait(true);
            Log($"✔ 已创建 {path}");
            _ = Shell.Feedback.Notify(FeedbackKind.Success, "项目已创建",
                $"{path} —— 改完 compose.yaml 之后按 up -d 起它。");
            // 带上表单里的项目名:骨架里写的就是它,按目录名重新推一遍可能对不上。
            await OpenPathAsync(path, form.ProjectName).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Shell.Feedback.ReportError("新建 Compose 项目", ex);
        }
    }

    private async Task LoadServicesAsync(ComposeProject project, CancellationToken cancellationToken)
    {
        if (Shell.Compose is not { } compose)
        {
            return;
        }
        ComposeService[] services = await compose.ListServicesAsync(project, cancellationToken).ConfigureAwait(true);
        Services.Clear();
        foreach (ComposeService service in services)
        {
            Services.Add(service);
        }
        PublishSourceIndex();
    }

    private async Task LoadYamlAsync(ComposeProject project)
    {
        if (Shell.Compose is not { } compose || project.PrimaryFile.Length == 0)
        {
            Yaml = "";
            _originalYaml = "";
            return;
        }
        try
        {
            // 直接读文件,不经 shell —— 免得被登录 shell 的输出、locale 与引用规则搅进来。
            _originalYaml = await compose.ReadFileAsync(project.PrimaryFile, Shell.Lifetime).ConfigureAwait(true);
            Yaml = _originalYaml;
            Error = "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _originalYaml = "";
            Yaml = "";
            Error = $"读不到 {project.PrimaryFile}:{ex.Message}";
        }
    }

    private void Log(string text, bool isError = false, bool isCommand = false) =>
        _output.Add(new(DateTimeOffset.Now.ToString("HH:mm:ss"), text, isError, isCommand));

    private async Task RunAsync(string arguments, string title)
    {
        if (Shell.Compose is not { } compose || Selected is not { } project || Running)
        {
            return;
        }
        Running = true;
        PanelTask task = Shell.Tasks.Start("Docker.boxes", $"{title} · {project.Name}", indeterminate: true);
        Log($"$ docker compose {ProjectPrefix} {arguments}", isCommand: true);
        try
        {
            int exit = await compose.RunAsync(project, Argv(arguments),
                new DirectProgress<ExecOutput>(output =>
                    Log(output.Line, output.Stream == ExecStream.StandardError)),
                task.Token).ConfigureAwait(true);
            _lastExitCode = exit;
            OnPropertiesChanged(nameof(ExitCodeText), nameof(ExitTone));
            if (exit == 0)
            {
                task.Finish(PanelTaskState.Succeeded, "完成");
                Log($"✔ {title} 完成 · 退出码 0");
                Shell.Feedback.Status(FeedbackKind.Success, $"{title} 完成 · {project.Name}");
            }
            else
            {
                task.Finish(PanelTaskState.Failed, $"退出码 {exit}");
                Log($"✘ {title} 失败 · 退出码 {exit}", isError: true);
                // 执行记录就在 Compose 页右侧那一栏 —— 把用户送过去并选中出事的那个项目。
                // 原来这颗按钮挂的是一个空 lambda:点了什么都不会发生。
                _ = Shell.Feedback.Notify(FeedbackKind.Error, $"{title} 失败", $"{project.Name} · 退出码 {exit}",
                    new ToastAction("查看执行记录", () => _ = ShowOutputAsync(project)));
            }
            await RefreshAsync(Shell.Lifetime).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            task.Finish(PanelTaskState.Cancelled, "已取消");
            Log("! 已取消", isError: true);
        }
        catch (Exception ex)
        {
            task.Finish(PanelTaskState.Failed, "失败", ex.Message);
            Log(ex.Message, isError: true);
            Shell.Feedback.ReportError(title, ex);
        }
        finally
        {
            // 最后那几行不必再等一个 120ms 的节拍。
            _output.Flush();
            Running = false;
        }
    }

    private async Task DownAsync(bool withVolumes)
    {
        if (Selected is not { } project)
        {
            return;
        }
        bool confirmed = await Shell.Confirm.AskAsync(Shell.BuildConfirm(new()
        {
            Title = withVolumes ? $"down -v 项目 {project.Name}?" : $"down 项目 {project.Name}?",
            Icon = withVolumes ? "Docker.shield-alert" : "Icon.trash-2",
            Tier = withVolumes ? ConfirmTier.DataLoss : ConfirmTier.Destructive,
            ConfirmWord = "delete",
            ConfirmLabel = withVolumes ? "停止并删除卷" : "停止并删除容器",
            HostName = "",
            Commands = [$"docker compose {ProjectPrefix} down{(withVolumes ? " -v" : "")}"],
            CommandNote = "compose 会按依赖顺序停止并删除这个项目的容器与网络。",
            Consequences = withVolumes
                ? []
                :
                [
                    new(2, "项目的容器与默认网络会被删除。"),
                    new(1, "命名卷不受影响 —— 数据还在,下次 up 会挂回去。"),
                    new(0, "compose 文件不动,随时可以再 up 起来。")
                ],
            DataLossHeadline = withVolumes ? "-v 会把这个项目的命名卷一起删掉,数据永久丢失" : null,
            DataLossPoints = withVolumes
                ?
                [
                    "数据库、上传目录、缓存 —— 只要是这个项目声明的命名卷,全部清空。",
                    "Docker 不做回收站,也没有快照。",
                    "只想停服务的话用不带 -v 的 down,或者直接 stop。"
                ]
                : []
        })).ConfigureAwait(true);
        if (confirmed)
        {
            await RunAsync(withVolumes ? "down -v" : "down", withVolumes ? "down -v" : "down").ConfigureAwait(true);
        }
    }

    private async Task ShowConfigAsync()
    {
        if (Shell.Compose is not { } compose || Selected is not { } project)
        {
            return;
        }
        Log($"$ docker compose {ProjectPrefix} config", isCommand: true);
        Config = "正在展开…";
        try
        {
            ExecResult result = await compose.ConfigAsync(project, Shell.Lifetime).ConfigureAwait(true);
            // 展开的结果进它自己那一页,不再倒进执行记录 —— 几百行 YAML 会把记录冲干净。
            Config = result.IsSuccess ? result.Output : result.Error;
            Log(result.IsSuccess ? "✔ 配置可以解析 —— 语法没问题" : "✘ 配置有问题(见 config 页签)",
                isError: !result.IsSuccess);
            Shell.Feedback.Status(result.IsSuccess ? FeedbackKind.Success : FeedbackKind.Error,
                result.IsSuccess ? "配置可以解析 —— 语法没问题" : $"配置有问题:{result.FailureText}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Shell.Feedback.ReportError("展开配置", ex);
        }
    }

    private async Task SaveYamlAsync()
    {
        if (Shell.Compose is not { } compose || Selected is not { } project || !IsModified)
        {
            return;
        }
        bool confirmed = await Shell.Confirm.AskAsync(Shell.BuildConfirm(new()
        {
            Title = $"覆盖 {project.PrimaryFile}?",
            Icon = "Docker.shield-alert",
            Tier = ConfirmTier.DataLoss,
            ConfirmWord = "save",
            ConfirmLabel = compose.IsLocal ? "写回本机" : "写回远端",
            ConfirmIcon = "Icon.save",
            HostName = "",
            Commands = [compose.IsLocal ? $"WRITE {project.PrimaryFile}" : $"SFTP PUT {project.PrimaryFile}"],
            CommandNote = compose.IsLocal ? "直接写这个文件,不经过 shell。" : "经 SFTP 直接写,不经过 shell。",
            DataLossHeadline = compose.IsLocal ? "这份 compose 文件会被整体覆盖" : "远端那份 compose 文件会被整体覆盖",
            DataLossPoints =
            [
                "面板不做备份,那个位置也没有版本历史 —— 除非那个目录在 git 里。",
                "保存不会自动 up:改动要等下一次 up -d 才生效。",
                "保存前建议先跑一次 config 确认语法能解析。"
            ]
        })).ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }
        try
        {
            await compose.WriteFileAsync(project.PrimaryFile, Yaml, Shell.Lifetime).ConfigureAwait(true);
            _originalYaml = Yaml;
            OnPropertiesChanged(nameof(IsModified), nameof(ModifiedText));
            _ = Shell.Feedback.Notify(FeedbackKind.Success, "已写回", project.PrimaryFile);
            Log($"✔ 已写回 {project.PrimaryFile}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Shell.Feedback.ReportError("写回 compose 文件", ex);
        }
    }

    private async Task OpenByPathAsync()
    {
        if (Shell.Compose is not { } compose)
        {
            return;
        }
        var form = new OpenComposeForm(compose.IsLocal);
        if (!await Shell.ShowFormAsync(form).ConfigureAwait(true))
        {
            return;
        }
        await OpenPathAsync(form.FilePath, form.ProjectName).ConfigureAwait(true);
    }

    /// <summary>把一个 compose 文件加进项目列表并选中它。</summary>
    private async Task OpenPathAsync(string filePath, string? projectName = null)
    {
        string name = projectName is { Length: > 0 } given ? given.Trim() : DeriveProjectName(filePath);
        if (name.Length == 0)
        {
            Shell.Feedback.Status(FeedbackKind.Warning, $"从 {filePath} 推不出项目名 —— 请在表单里填一个。");
            return;
        }
        // 同一个文件已经在列表里(compose ls 列出来的,或者之前打开过)就直接选它。
        ComposeProject project = Projects.FirstOrDefault(p => p.PrimaryFile == filePath)
                                 ?? Projects.FirstOrDefault(p => p.Name == name)
                                 ?? new ComposeProject(name, "(未起过)", filePath);
        if (!Projects.Contains(project))
        {
            // 记下来:compose ls 只列起过的项目,下一次刷新不能把它冲掉。
            _manualProjects[project.Name] = project;
            int at = 0;
            while (at < Projects.Count && StringComparer.OrdinalIgnoreCase.Compare(Projects[at].Name, project.Name) < 0)
            {
                at++;
            }
            Projects.Insert(at, project);
        }
        await SelectAsync(project).ConfigureAwait(true);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>
    /// 按 compose 自己的规则从文件路径推项目名:取所在目录名,转小写,只留字母、数字、<c>-</c> 与 <c>_</c>,
    /// 去掉开头不是字母数字的部分。
    /// <para>
    /// 两种分隔符都认(本机端点上是 <c>D:\stacks\web\compose.yaml</c>):早先只按 <c>/</c> 切,
    /// Windows 路径推出来是空串,于是下发的是 <c>compose -p ""</c>,当场失败。
    /// 不归一化的话,目录名里的大写与空格会让 compose 拒绝这个名字,或者起出和命令行不同前缀的容器。
    /// </para>
    /// </summary>
    internal static string DeriveProjectName(string filePath)
    {
        string directory = ComposePath.DirectoryOf(filePath);
        string segment = directory == filePath.TrimEnd('/', '\\') ? "" : ComposePath.LastSegment(directory);
        var sb = new System.Text.StringBuilder(segment.Length);
        foreach (char c in segment.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c) || ((c is '-' or '_') && sb.Length > 0))
            {
                _ = sb.Append(c);
            }
        }
        return sb.ToString();
    }
}

/// <summary>按路径打开一个 compose 项目。</summary>
public sealed class OpenComposeForm : PanelForm
{
    private readonly TextField _path;
    private readonly TextField _name;

    private readonly bool _isLocal;

    /// <summary>建表单。<paramref name="isLocal" /> 决定占位示例写成哪种路径。</summary>
    public OpenComposeForm(bool isLocal)
    {
        _isLocal = isLocal;
        _path = new("compose 文件路径")
        {
            Placeholder = isLocal ? @"D:\stacks\web-stack\compose.yaml" : "/srv/stacks/web-stack/compose.yaml"
        };
        _name = new("项目名") { Hint = "留空按目录名推导", Placeholder = "web-stack" };
        Watch(_path);
        Watch(_name);
        UpdatePreview();
    }

    /// <inheritdoc />
    public override string Title => "按路径打开项目";

    /// <inheritdoc />
    public override string Icon => "Icon.folder-open";

    /// <inheritdoc />
    public override string ConfirmLabel => "打开";

    /// <inheritdoc />
    public override string FooterHint => "compose ls 只认得起过至少一次的项目";

    /// <summary>文件路径。</summary>
    public string FilePath => _path.Value.Trim();

    /// <summary>项目名。</summary>
    public string ProjectName
    {
        get
        {
            if (_name.Value.Trim() is { Length: > 0 } explicitName)
            {
                return explicitName;
            }
            // 项目名默认取**文件所在目录**的名字 —— compose 自己也是这么推的。
            return ComposePageViewModel.DeriveProjectName(FilePath);
        }
    }

    /// <inheritdoc />
    public override bool Validate()
    {
        if (FilePath.Length == 0)
        {
            _path.Error = "路径不能为空。";
            return false;
        }
        if (!ComposePath.IsAbsolute(FilePath))
        {
            _path.Error = _isLocal
                ? "要用绝对路径(带盘符,或 / 打头)—— 相对路径会以面板的工作目录为基准,那多半不是你想要的。"
                : "要用绝对路径 —— 相对路径会以登录目录为基准,那多半不是你想要的。";
            return false;
        }
        return true;
    }

    /// <inheritdoc />
    protected override void UpdatePreview()
    {
        CommandPreview = $"docker compose -p {ProjectName} -f {FilePath} --project-directory <文件所在目录>";
        CommandNote = "三个参数一起钉住:少 -f 找不到 yml,少 -p 项目名会被重新推导,少 --project-directory 里面的相对路径会挂错盘。";
    }
}

/// <summary>
/// 新建一个 compose 项目。
/// <para>
/// 只写一个骨架 <c>compose.yaml</c>,**不**顺手 <c>up -d</c> ——
/// 骨架里的服务是占位的,起起来只会得到一个失败的容器和一条看不懂的报错。
/// </para>
/// </summary>
public sealed class NewComposeProjectForm : PanelForm
{
    private readonly TextField _directory;
    private readonly TextField _name;

    private readonly bool _isLocal;

    /// <summary>建表单。<paramref name="isLocal" /> 决定占位示例写成哪种路径。</summary>
    public NewComposeProjectForm(bool isLocal)
    {
        _isLocal = isLocal;
        _directory = new("项目目录") { Placeholder = isLocal ? @"D:\stacks\new-stack" : "/srv/stacks/new-stack" };
        _name = new("项目名") { Hint = "留空按目录名推导", Placeholder = "new-stack" };
        Watch(_directory);
        Watch(_name);
        UpdatePreview();
    }

    /// <inheritdoc />
    public override string Title => "新建 Compose 项目";

    /// <inheritdoc />
    public override string Icon => "Docker.file-code";

    /// <inheritdoc />
    public override string ConfirmLabel => "创建";

    /// <inheritdoc />
    public override string ConfirmIcon => "Icon.plus";

    /// <inheritdoc />
    public override string FooterHint => "只写文件,不起容器 —— 改完 compose.yaml 再按 up -d";

    /// <summary>项目目录。</summary>
    public string Directory => _directory.Value.Trim();

    /// <summary>项目名。</summary>
    public string ProjectName => _name.Value.Trim() is { Length: > 0 } explicitName ? explicitName : ComposePageViewModel.DeriveProjectName(ComposePath.Combine(Directory, "compose.yaml"));

    /// <summary>骨架内容。注释里写清下一步该干什么,而不是丢一个空文件给用户。</summary>
    public static string Skeleton(string projectName) =>
        $"""
         # {projectName} —— 由 VelaShell Docker 面板创建
         # 把下面这个占位服务换成你自己的,然后在面板里按 up -d。

         services:
           app:
             image: nginx:alpine
             restart: unless-stopped
             ports:
               - "8080:80"

         """;

    /// <inheritdoc />
    public override bool Validate()
    {
        if (Directory.Length == 0)
        {
            _directory.Error = "目录不能为空。";
            return false;
        }
        if (!ComposePath.IsAbsolute(Directory))
        {
            _directory.Error = _isLocal
                ? "要用绝对路径(带盘符,或 / 打头)—— 相对路径会以面板的工作目录为基准,那多半不是你想要的。"
                : "要用绝对路径 —— 相对路径会以登录目录为基准,那多半不是你想要的。";
            return false;
        }
        return true;
    }

    /// <inheritdoc />
    protected override void UpdatePreview()
    {
        CommandPreview = $"{(_isLocal ? "WRITE" : "SFTP PUT")} {ComposePath.Combine(Directory, "compose.yaml")}";
        CommandNote = $"随后用 -p {ProjectName} 打开它。目录必须已经存在 —— 面板不替你 mkdir。";
    }
}

/// <summary>
/// 服务表的列宽。
/// <para>
/// 缺省值合计 600,加上行首行尾的固定占位与四条轨道之后仍给中间那根 * 留了余量 ——
/// 四列一上来就把宽度占满的话,每一列的"还能拖多宽"当场就是 0,拖谁都只会缩到下限。
/// 端口那一列最容易长(一个服务映射四五个端口是常事),所以它的自适应上限放得比别的宽。
/// </para>
/// </summary>
public sealed class ComposeServiceColumns : ListColumns
{

    /// <inheritdoc />
    public override IReadOnlyList<string> Keys { get; } = ["service", "name", "status", "ports"];

    /// <summary>服务列。</summary>
    public GridLength Service
    {
        get;
        set => SetField(ref field, Clamp(value, "service"));
    } = new(130);

    /// <summary>容器列。</summary>
    public GridLength Name
    {
        get;
        set => SetField(ref field, Clamp(value, "name"));
    } = new(190);

    /// <summary>状态列。</summary>
    public GridLength Status
    {
        get;
        set => SetField(ref field, Clamp(value, "status"));
    } = new(130);

    /// <summary>端口列。</summary>
    public GridLength Ports
    {
        get;
        set => SetField(ref field, Clamp(value, "ports"));
    } = new(150);

    /// <inheritdoc />
    public override double Get(string key) => key switch
    {
        "service" => Service.Value,
        "name" => Name.Value,
        "status" => Status.Value,
        _ => Ports.Value
    };

    /// <inheritdoc />
    public override void Set(string key, double width)
    {
        GridLength value = new(width);
        switch (key)
        {
            case "service":
                Service = value;
                break;
            case "name":
                Name = value;
                break;
            case "status":
                Status = value;
                break;
            default:
                Ports = value;
                break;
        }
    }

    /// <inheritdoc />
    public override double Min(string key) => key switch
    {
        "service" => 80,
        "name" => 110,
        _ => 90
    };

    /// <inheritdoc />
    public override double MaxAutoFit(string key) => key == "ports" ? 520 : 420;
}
