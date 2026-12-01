using Avalonia.Threading;
using VelaShell.Plugin.DockerPanel.Docker;

namespace VelaShell.Plugin.DockerPanel.Ui;

public sealed partial class DockerPanelViewModel
{
    /// <summary>事件密集时的合并窗口。<c>compose up</c> 一次能推来几十条事件,逐条刷新等于把远端敲成筛子。</summary>
    private static readonly TimeSpan CoalesceWindow = TimeSpan.FromMilliseconds(350);

    /// <summary>事件流断掉时的兜底轮询间隔。</summary>
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 不改变任何列表内容的容器事件(冒号前的那一段)。
    /// <para>
    /// 健康检查每隔几秒就是一组 <c>exec_create / exec_start / exec_die</c>;面板自己读进程表是
    /// <c>top</c>,读写容器内文件是 <c>archive-path / extract-to-dir</c>,开终端是 <c>exec_*</c>
    /// 加 <c>resize</c>。拿它们去触发刷新,轻则每几秒白刷一次,重则成环:
    /// 系统页刷新时借容器跑一次 <c>df</c> → <c>exec_*</c> 事件 → 再刷新 → 再跑 <c>df</c>……
    /// </para>
    /// </summary>
    private static readonly HashSet<string> IgnoredContainerActions = new(StringComparer.Ordinal)
    {
        "exec_create", "exec_start", "exec_die", "exec_detach",
        "top", "attach", "detach", "resize", "archive-path", "extract-to-dir", "export"
    };

    private CancellationTokenSource? _eventCts;
    private Task? _eventTask;
    private DispatcherTimer? _coalesceTimer;
    private DispatcherTimer? _fallbackTimer;
    private DateTimeOffset _eventsSince;
    // 最近一条事件的时刻(Unix 纳秒)。重连时从这里续上,而不是从"现在往前 5 秒" ——
    // 退避最长 15 秒,后者会把断线期间的大半截事件漏掉。
    private long _lastEventNanos;
    // 合并窗口里来过需要容器列表的事件,而当前页不是容器页:那份列表仍要在后台跟上,
    // 采样的目标与状态栏的计数都靠它。
    private bool _containersStale;

    /// <summary>
    /// 事件流接上了没有。顶栏那枚「实时」徽章绑的就是它 ——
    /// <b>徽章亮着,才代表事件流真的接上了</b>;灭了就说明现在看到的东西最多滞后 30 秒。
    /// </summary>
    public bool EventsConnected
    {
        get;
        private set
        {
            if (SetField(ref field, value))
            {
                OnPropertiesChanged(nameof(EventsText), nameof(EventsDegraded), nameof(EventsDegradedText));
            }
        }
    }

    /// <summary>状态栏右侧那句关于事件流的话。</summary>
    public string EventsText => EventsConnected
        ? "事件流 已连接"
        : Settings.AutoRefreshFallback ? "事件流 断开 · 已退化为 30s 轮询" : "事件流 断开";

    /// <summary>
    /// 已经连上 daemon,但事件流断了。
    /// <para>
    /// 这一档要在**页面里**说,不能只让顶栏那枚徽章灭掉:此刻列表看起来一切正常,
    /// 而它显示的可能是 30 秒前的世界 —— 在这种状态下按「删除」是要出事的。
    /// </para>
    /// </summary>
    public bool EventsDegraded => IsReady && !EventsConnected;

    /// <summary>退化横幅上的那句话。</summary>
    public string EventsDegradedText => Settings.AutoRefreshFallback
        ? "事件流已断开,已退化为 30 秒定时刷新 —— 看到的状态最多可能滞后 30 秒。"
        : "事件流已断开,且自动刷新是关的 —— 现在看到的状态不会自己更新。";

    /// <summary>
    /// 这条事件是不是"不改变任何列表"的噪声。
    /// <para>动作串可能带参数(<c>exec_start: sh -c 'curl -f localhost'</c>),只比冒号前那一段。</para>
    /// </summary>
    internal static bool IsIgnorableEvent(DockerEvent dockerEvent)
    {
        if (dockerEvent.Type != "container" || dockerEvent.Action is not { Length: > 0 } action)
        {
            return false;
        }
        int colon = action.IndexOf(':');
        string verb = (colon >= 0 ? action[..colon] : action).Trim();
        return IgnoredContainerActions.Contains(verb);
    }

    /// <summary>起事件流。</summary>
    private void StartEventStream()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _eventCts = cts;
        _eventsSince = DateTimeOffset.UtcNow;
        Interlocked.Exchange(ref _lastEventNanos, 0);
        CancellationToken token = cts.Token;
        _eventTask = Task.Run(() => EventLoopAsync(token), token);
    }

    /// <summary>停事件流并等它收尾。重复调用、并发调用都安全。</summary>
    private async Task StopEventStreamAsync()
    {
        StopTimers();
        EventsConnected = false;
        // 先把字段摘下来再等:等的这段时间里另一次调用进来,看到的已经是"没有流",
        // 不会去 Dispose 同一个令牌源,也不会把下一条刚起的流当成旧的掐掉。
        CancellationTokenSource? cts = Interlocked.Exchange(ref _eventCts, null);
        Task? task = Interlocked.Exchange(ref _eventTask, null);
        if (cts is null)
        {
            return;
        }
        await cts.CancelAsync().ConfigureAwait(false);
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 收尾时的异常一律吞掉:这条流本来就是被我们掐断的。
            }
        }
        cts.Dispose();
    }

    private async Task EventLoopAsync(CancellationToken token)
    {
        // 退避从 1 秒起、封顶 15 秒:daemon 重启时不该被我们每 100ms 敲一次,
        // 但用户也不该为了看到界面复活而等上一分钟。
        var backoff = TimeSpan.FromSeconds(1);
        bool reconnecting = false;
        while (!token.IsCancellationRequested)
        {
            DockerClient? client = Client;
            if (client is null)
            {
                return;
            }
            try
            {
                Ui.Post(() =>
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }
                    EventsConnected = true;
                    StopFallbackTimer();
                    // 断过一次:补回来的事件会触发刷新,但断线期间若什么都没发生就不会有事件 ——
                    // 而兜底轮询也可能刚好没赶上。接上时主动刷一次当前页,不赌这两件事。
                    if (reconnecting)
                    {
                        _ = RefreshActiveAsync();
                    }
                });
                await client.StreamEventsAsync(_eventsSince, OnDockerEvent, token).ConfigureAwait(false);
                // 流正常结束(daemon 关了连接)也走重连,而不是安静地不再更新。
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Context.Log.Debug($"docker events stream ended: {ex.Message}");
                backoff = backoff < TimeSpan.FromSeconds(15) ? backoff * 2 : TimeSpan.FromSeconds(15);
            }
            DateTimeOffset droppedAt = DateTimeOffset.UtcNow;
            Ui.Post(() =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }
                EventsConnected = false;
                StartFallbackTimer();
            });
            try
            {
                await Task.Delay(backoff, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            // 重连时从上次收到的最后一条事件续上(往前多让 1 秒,宁可重复一条也不漏一条),
            // 把断线期间发生的事补回来 —— 否则界面会漏掉整段"你没看见但确实发生了"的变化。
            // 一条事件都没收到过,就从流断掉那一刻往前 1 秒算。
            long lastNanos = Interlocked.Read(ref _lastEventNanos);
            DateTimeOffset resumeFrom = lastNanos > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(lastNanos / 1_000_000)
                : droppedAt;
            _eventsSince = resumeFrom.AddSeconds(-1);
            reconnecting = true;
        }
    }

    /// <summary>
    /// 一条事件到了。在**读流的线程**上被调用,所以这里只做判断与投递,不碰界面。
    /// </summary>
    private void OnDockerEvent(DockerEvent dockerEvent)
    {
        long nanos = dockerEvent.TimeNano > 0 ? dockerEvent.TimeNano : dockerEvent.Time * 1_000_000_000;
        if (nanos > Interlocked.Read(ref _lastEventNanos))
        {
            Interlocked.Exchange(ref _lastEventNanos, nanos);
        }
        if (IsIgnorableEvent(dockerEvent))
        {
            return;
        }
        Ui.Post(() =>
        {
            Overview.AcceptEvent(dockerEvent);
            // 只看**当前页**要不要。系统页刻意说"不要"(它的刷新要 daemon 把每个卷 du 一遍),
            // 早先"总览要就刷当前页"的写法把这条约定绕过去了。
            // 总览不在前台时不必替它刷:切回总览本来就会整页重拉一次。
            bool wanted = ActivePage?.WantsRefresh(dockerEvent) ?? false;
            if (dockerEvent.Type == "container" && !ReferenceEquals(ActivePage, Containers))
            {
                _containersStale = true;
            }
            if (!wanted && !_containersStale)
            {
                return;
            }
            RequestCoalescedRefresh(refreshActive: wanted);
        });
    }

    private bool _coalescedActiveRefresh;

    /// <summary>把这一刻起 350ms 内的所有刷新请求并成一次。</summary>
    private void RequestCoalescedRefresh(bool refreshActive)
    {
        _coalescedActiveRefresh |= refreshActive;
        _coalesceTimer ??= CreateTimer(CoalesceWindow, () =>
        {
            StopCoalesceTimer();
            bool active = _coalescedActiveRefresh;
            bool containers = _containersStale;
            _coalescedActiveRefresh = false;
            _containersStale = false;
            if (active)
            {
                _ = RefreshActiveAsync();
            }
            if (containers && !ReferenceEquals(ActivePage, Containers))
            {
                _ = RefreshContainersQuietlyAsync();
            }
        });
        // 重新计时:事件还在涌进来的时候不急着刷,等它停下来那一刻刷一次就够了。
        _coalesceTimer.Stop();
        _coalesceTimer.Start();
    }

    /// <summary>
    /// 容器页不在前台时,在后台把容器列表跟上(一次 <c>/containers/json</c>)。
    /// 总览的 CPU / 内存卡与 Top 5 吃的是它的采样,状态栏的计数也来自它。失败不打扰用户。
    /// </summary>
    private async Task RefreshContainersQuietlyAsync()
    {
        if (!IsReady)
        {
            return;
        }
        try
        {
            await Containers.RefreshAsync(Lifetime).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Context.Log.Debug($"background containers refresh failed: {ex.Message}");
        }
    }

    private void StartFallbackTimer()
    {
        if (!Settings.AutoRefreshFallback || _fallbackTimer is not null)
        {
            return;
        }
        _fallbackTimer = CreateTimer(FallbackInterval, () => _ = RefreshActiveAsync());
        _fallbackTimer.Start();
    }

    private void StopFallbackTimer()
    {
        _fallbackTimer?.Stop();
        _fallbackTimer = null;
    }

    private void StopCoalesceTimer()
    {
        _coalesceTimer?.Stop();
        _coalesceTimer = null;
    }

    private void StopTimers()
    {
        Ui.Post(() =>
        {
            StopCoalesceTimer();
            StopFallbackTimer();
            _coalescedActiveRefresh = false;
            _containersStale = false;
        });
    }

    private static DispatcherTimer CreateTimer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) => tick();
        return timer;
    }
}
