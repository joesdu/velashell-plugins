namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>一份 <c>system df</c> 里"能删掉多少"的拆分。</summary>
/// <param name="Images">未被任何容器引用的镜像。</param>
/// <param name="Volumes">引用计数为 0 的本地卷。</param>
/// <param name="BuildCache">未在使用的构建缓存。</param>
/// <param name="UnusedImages">上述镜像的个数。</param>
/// <param name="UnusedVolumes">上述卷的个数。</param>
public readonly record struct ReclaimBreakdown(
    long Images,
    long Volumes,
    long BuildCache,
    int UnusedImages,
    int UnusedVolumes)
{
    /// <summary>合计可回收字节。</summary>
    public long Total => Images + Volumes + BuildCache;

    /// <summary>一句话说清这些空间躺在哪儿。</summary>
    public string Describe() => Total <= 0
        ? "没有可回收的空间"
        : $"{UnusedImages} 个未使用镜像 · {UnusedVolumes} 个游离卷";
}

/// <summary>
/// <c>system df</c> 的口径换算。
/// <para>
/// 单独拎出来是因为总览页与系统页都要给出"可回收多少",而这两处一旦各算各的,
/// 用户就会在同一个面板的两张卡上看到两个数 —— 那比不显示更糟。
/// </para>
/// </summary>
public static class DiskMath
{
    /// <summary>按 <c>docker system prune -a --volumes</c> 的口径算可回收空间。</summary>
    public static ReclaimBreakdown Reclaimable(DiskUsage? usage)
    {
        if (usage is null)
        {
            return default;
        }
        // "未使用"跟着 Containers == 0 走,与 daemon 自己 prune 时的判断一致;
        // 悬空镜像只是其中一个子集,拿它当分母会把可回收量算少。
        ImageSummary[] unusedImages = [.. (usage.Images ?? []).Where(static i => i.Containers <= 0)];
        VolumeSummary[] unusedVolumes = [.. (usage.Volumes ?? []).Where(static v => v.UsageData is { RefCount: <= 0 })];
        return new(
            ReclaimableImageBytes(usage, unusedImages),
            unusedVolumes.Sum(static v => v.UsageData is { Size: > 0 } u ? u.Size : 0),
            (usage.BuildCache ?? []).Where(static c => !c.InUse).Sum(static c => c.Size),
            unusedImages.Length,
            unusedVolumes.Length);
    }

    /// <summary>
    /// 镜像这一段的可回收字节,口径同 docker CLI(<c>system df</c> 的 RECLAIMABLE 列):
    /// <c>LayersSize − Σ(在用镜像的 Size − SharedSize)</c>,不小于 0。
    /// <para>
    /// 不能把未使用镜像的 <c>Size</c> 直接相加:<c>Size</c> 含与其它镜像共享的层,
    /// 两个基于同一个基础镜像的旧版本会把那几层算两遍,报出一个比磁盘上实际能腾出来的
    /// 还大的数。<c>LayersSize</c> 是去重后的层总量,减掉在用镜像独占的那部分才是能删的。
    /// </para>
    /// <para>
    /// 老 daemon 不报 <c>LayersSize</c> 时退回逐个相加 —— 偏大,但总比报 0 强。
    /// </para>
    /// </summary>
    private static long ReclaimableImageBytes(DiskUsage usage, ImageSummary[] unusedImages)
    {
        if (usage.LayersSize <= 0)
        {
            return unusedImages.Sum(static i => i.Size);
        }
        long used = 0;
        foreach (ImageSummary image in usage.Images ?? [])
        {
            // SharedSize 为 -1 表示 daemon 没算;CLI 同样跳过这种镜像。
            if (image.Containers > 0 && image.Size >= 0 && image.SharedSize >= 0)
            {
                used += image.Size - image.SharedSize;
            }
        }
        return Math.Max(0, usage.LayersSize - used);
    }
}