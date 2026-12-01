using VelaShell.Plugin.DockerPanel.Ui;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.Plugin.DockerPanel;

/// <summary>
/// Docker 面板插件的入口。
/// <para>
/// 只做三件事:注册命令、按需开面板、停用时收干净。真正的东西都在
/// <see cref="DockerPanelViewModel" /> 与 <see cref="DockerPanelView" /> 里。
/// </para>
/// </summary>
[VelaPlugin]
public sealed class DockerPanelPlugin : IVelaPlugin
{
    private IPluginContext? _context;
    private IPluginPanel? _panel;
    private DockerPanelViewModel? _viewModel;
    private IDisposable? _command;

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        // 转换器取的那些画刷要跟着宿主换肤走。订阅的是宿主 Application 的资源变更,
        // 是一条从宿主指向本程序集的引用 —— 停用时必须 Detach,否则 ALC 回收不掉。
        ThemeBrushes.Attach();
        _command = context.Commands.Register(new(
            "velashell.dockerpanel.open",
            "Docker: 打开 Docker 管理面板",
            "Docker",
            _ => OpenPanelAsync()));
        // 激活即打开:用户是按了命令面板里那一条才走到这里的,再让他找一次入口没有道理。
        await OpenPanelAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeactivateAsync(CancellationToken cancellationToken)
    {
        _command?.Dispose();
        _command = null;
        // 先把字段摘下来再 await:关面板会同步触发 Closed,那边看到字段已空就不会再释放一遍。
        DockerPanelViewModel? viewModel = _viewModel;
        _viewModel = null;
        if (_panel is { } panel)
        {
            _panel = null;
            await panel.CloseAsync().ConfigureAwait(false);
        }
        if (viewModel is not null)
        {
            // 事件流、日志流、统计流、隧道 —— 全都挂在这个对象上,它一走远端就干净了。
            await viewModel.DisposeAsync().ConfigureAwait(false);
        }
        // 撤掉挂在宿主 Application 上的资源订阅(见 ActivateAsync)。
        ThemeBrushes.Detach();
        _context = null;
    }

    private async Task OpenPanelAsync()
    {
        if (_context is not { } context)
        {
            return;
        }
        // 已经开着就把它带到眼前 —— 再开一个重复的不对,什么都不做又像是按钮坏了。
        if (_panel is { IsOpen: true } existing)
        {
            await existing.ActivateAsync().ConfigureAwait(false);
            return;
        }
        var viewModel = new DockerPanelViewModel(context);
        _viewModel = viewModel;
        try
        {
            _panel = await context.Ui.ShowPanelAsync(
                // 图标不填的话,这条标签顶的是所有插件共用的那个通用插头 —— 与 Redis / S3 /
                // 串口的标签并排时,图标那一格等于白占。路径数据与取舍见 DockerIcon。
                new() { Title = "Docker", Icon = DockerIcon.Panel, DisplayMode = PanelDisplayMode.Document },
                () => new DockerPanelView(viewModel),
                context.Shutdown).ConfigureAwait(false);
            IPluginPanel panel = _panel;
            panel.Closed += () => OnPanelClosed(panel, viewModel, context);
            await viewModel.InitializeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            context.Log.Error($"failed to open the docker panel: {ex.Message}");
            if (ReferenceEquals(_viewModel, viewModel))
            {
                _viewModel = null;
                await viewModel.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 面板被用户关掉。
    /// <para>
    /// 事件处理器只能是 <c>void</c>,所以这里自己兜住一切:<c>async void</c> 里漏出去的异常
    /// 会直接打到宿主的同步上下文上,把整个 VelaShell 带走。
    /// 释放权只归"把 <see cref="_viewModel" /> 从这个实例摘下来"的那一方 ——
    /// 停用路径先摘了,这里就什么都不做,不会出现两条路径并发释放同一个对象。
    /// </para>
    /// </summary>
    private async void OnPanelClosed(IPluginPanel panel, DockerPanelViewModel viewModel, IPluginContext context)
    {
        try
        {
            if (ReferenceEquals(_panel, panel))
            {
                _panel = null;
            }
            if (!ReferenceEquals(_viewModel, viewModel))
            {
                return;
            }
            // 先摘字段、后 await:释放期间再次触发的停用不会再拿到它。
            _viewModel = null;
            await viewModel.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            context.Log.Error($"failed to dispose the docker panel: {ex.Message}");
        }
    }
}
