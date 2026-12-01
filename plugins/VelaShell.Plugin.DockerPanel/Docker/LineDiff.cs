namespace VelaShell.Plugin.DockerPanel.Docker;

/// <summary>一行在差异里的角色。</summary>
public enum DiffMarker
{
    /// <summary>没变。</summary>
    None,

    /// <summary>新增。</summary>
    Added,

    /// <summary>删除。</summary>
    Removed,

    /// <summary>改过(同一位置上的替换)。</summary>
    Changed
}

/// <summary>差异里的一行。</summary>
/// <param name="Marker">角色。</param>
/// <param name="OldNumber">在原文里的行号;新增行为 0。</param>
/// <param name="NewNumber">在新文里的行号;删除行为 0。</param>
/// <param name="Text">行内容。</param>
public readonly record struct DiffLine(DiffMarker Marker, int OldNumber, int NewNumber, string Text);

/// <summary>
/// <see cref="LineDiff.Compute" /> 的结果:按顺序的差异行,外加"是不是近似结果"。
/// </summary>
public sealed class LineDiffResult(List<DiffLine> lines, bool isApproximate) : IReadOnlyList<DiffLine>
{
    /// <summary>
    /// 改动太散(编辑距离超过 <see cref="LineDiff.MaxEditDistance" />),中间那段没有逐行对齐,
    /// 而是整段标成"删掉旧的、加上新的"。行数统计因此偏大,界面可以据此说明。
    /// </summary>
    public bool IsApproximate { get; } = isApproximate;

    /// <inheritdoc />
    public DiffLine this[int index] => lines[index];

    /// <inheritdoc />
    public int Count => lines.Count;

    /// <inheritdoc />
    public IEnumerator<DiffLine> GetEnumerator() => lines.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// 按行比对两段文本。
/// <para>
/// 求的是最短编辑脚本(等价于最长公共子序列),不是逐行对齐:在一个配置文件顶部插一行,
/// 逐行对齐会把**之后的每一行**都标成改过,那样的差异视图等于没有。
/// </para>
/// <para>
/// 算法:先剥掉公共前缀与后缀(编辑一个文件,绝大部分行都在这两段里),
/// 中间剩下的用 Myers 的 O((N+M)·D) 贪心算法 —— D 是编辑距离,改几行就是几。
/// 以前用的是 O(N·M) 的 LCS 表:5 千行的文件每敲一个键分配约 100 MB,3 万行直接 OOM,
/// 而插件与宿主同进程,OOM 带走的是整个 VelaShell。
/// D 超过 <see cref="MaxEditDistance" /> 时不再找最优对齐,退化为整段替换并标记
/// <see cref="LineDiffResult.IsApproximate" /> —— 内存与时间都有硬上限。
/// </para>
/// </summary>
public static class LineDiff
{
    /// <summary>相邻的一删一增合并成"改过";改动行超过这个规模的 4 倍就不合并了。</summary>
    private const int MaxPairedChange = 200;

    /// <summary>
    /// 精确对齐的编辑距离上限。回溯要保存每一步的 V 数组,内存约 D² 个 int:
    /// 1000 对应约 4 MB,时间约 (N+M)·1000 次比较。
    /// </summary>
    public const int MaxEditDistance = 1000;

    /// <summary>比出差异。</summary>
    public static LineDiffResult Compute(string oldText, string newText)
    {
        string[] a = Split(oldText);
        string[] b = Split(newText);

        // 公共前缀 / 后缀:不进核心算法。
        int prefix = 0;
        int limit = Math.Min(a.Length, b.Length);
        while (prefix < limit && a[prefix] == b[prefix])
        {
            prefix++;
        }
        int suffix = 0;
        while (suffix < limit - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
        {
            suffix++;
        }
        int n = a.Length - prefix - suffix;
        int m = b.Length - prefix - suffix;

        List<DiffLine> result = new(Math.Max(a.Length, b.Length) + 1);
        for (int k = 0; k < prefix; k++)
        {
            result.Add(new(DiffMarker.None, k + 1, k + 1, a[k]));
        }
        bool approximate = false;
        if (n > 0 || m > 0)
        {
            approximate = !TryMyers(a, b, prefix, n, m, result);
        }
        for (int k = 0; k < suffix; k++)
        {
            int i = a.Length - suffix + k;
            int j = b.Length - suffix + k;
            result.Add(new(DiffMarker.None, i + 1, j + 1, a[i]));
        }
        return new(Pair(result), approximate);
    }

    /// <summary>新文里有多少行与原文不同(底部那句"已修改 N 行")。</summary>
    public static int CountChanged(IReadOnlyList<DiffLine> lines) =>
        lines.Count(static l => l.Marker != DiffMarker.None);

    /// <summary>
    /// 对 <c>a[offset..offset+n)</c> 与 <c>b[offset..offset+m)</c> 跑 Myers,把结果追加进 <paramref name="output" />。
    /// 编辑距离超限时改为整段替换并返回 false。
    /// </summary>
    private static bool TryMyers(string[] a, string[] b, int offset, int n, int m, List<DiffLine> output)
    {
        if (n == 0 || m == 0)
        {
            AppendReplacement(a, b, offset, n, m, output);
            return true;
        }
        // 先把行映射成整数 id:核心循环里比的是 int,不是字符串。
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int[] x = new int[n];
        int[] y = new int[m];
        for (int i = 0; i < n; i++)
        {
            x[i] = IdOf(ids, a[offset + i]);
        }
        for (int j = 0; j < m; j++)
        {
            y[j] = IdOf(ids, b[offset + j]);
        }

        int cap = Math.Min(MaxEditDistance, n + m);
        int center = cap + 1;
        int[] v = new int[(2 * cap) + 3];
        // trace[d] = 第 d 步开始前 V 在 [-d-1, d+1] 上的快照,回溯时用。
        List<int[]> trace = [];
        int found = -1;
        for (int d = 0; d <= cap && found < 0; d++)
        {
            int[] snapshot = new int[(2 * d) + 3];
            Array.Copy(v, center - d - 1, snapshot, 0, snapshot.Length);
            trace.Add(snapshot);
            for (int k = -d; k <= d; k += 2)
            {
                int px = k == -d || (k != d && v[center + k - 1] < v[center + k + 1])
                    ? v[center + k + 1]          // 从 k+1 往下走:插入 b 的一行
                    : v[center + k - 1] + 1;     // 从 k-1 往右走:删掉 a 的一行
                int py = px - k;
                while (px < n && py < m && x[px] == y[py])
                {
                    px++;
                    py++;
                }
                v[center + k] = px;
                if (px >= n && py >= m)
                {
                    found = d;
                    break;
                }
            }
        }
        if (found < 0)
        {
            AppendReplacement(a, b, offset, n, m, output);
            return false;
        }

        // 倒着回溯,攒好再翻转。
        List<DiffLine> reversed = new(n + m);
        int cx = n;
        int cy = m;
        for (int d = found; d > 0; d--)
        {
            int[] prev = trace[d];
            int k = cx - cy;
            int prevK = k == -d || (k != d && prev[k - 1 + d + 1] < prev[k + 1 + d + 1]) ? k + 1 : k - 1;
            int prevX = prev[prevK + d + 1];
            int prevY = prevX - prevK;
            while (cx > prevX && cy > prevY)
            {
                cx--;
                cy--;
                reversed.Add(new(DiffMarker.None, offset + cx + 1, offset + cy + 1, a[offset + cx]));
            }
            if (cx == prevX)
            {
                reversed.Add(new(DiffMarker.Added, 0, offset + prevY + 1, b[offset + prevY]));
            }
            else
            {
                reversed.Add(new(DiffMarker.Removed, offset + prevX + 1, 0, a[offset + prevX]));
            }
            cx = prevX;
            cy = prevY;
        }
        while (cx > 0 && cy > 0)
        {
            cx--;
            cy--;
            reversed.Add(new(DiffMarker.None, offset + cx + 1, offset + cy + 1, a[offset + cx]));
        }
        reversed.Reverse();
        output.AddRange(reversed);
        return true;
    }

    private static int IdOf(Dictionary<string, int> ids, string line)
    {
        ref int slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(ids, line, out bool exists);
        if (!exists)
        {
            slot = ids.Count;
        }
        return slot;
    }

    /// <summary>整段替换:先列出全部删除,再列出全部新增。</summary>
    private static void AppendReplacement(string[] a, string[] b, int offset, int n, int m, List<DiffLine> output)
    {
        for (int i = 0; i < n; i++)
        {
            output.Add(new(DiffMarker.Removed, offset + i + 1, 0, a[offset + i]));
        }
        for (int j = 0; j < m; j++)
        {
            output.Add(new(DiffMarker.Added, 0, offset + j + 1, b[offset + j]));
        }
    }

    /// <summary>
    /// 把"紧挨着的一删一增"合并成一条"改过"。
    /// <para>
    /// 改一行的值(<c>listen 80;</c> → <c>listen 8080;</c>)在 LCS 里天然是一删一增,
    /// 但人看到的是**一行改了**。不合并的话,一个改了三处的文件会显示成六行差异。
    /// 门槛看的是**改动行数**而不是文件总行数 —— 大文件里改一行,也该显示成一行改动。
    /// </para>
    /// </summary>
    private static List<DiffLine> Pair(List<DiffLine> lines)
    {
        int changes = CountChanged(lines);
        if (changes > MaxPairedChange * 4)
        {
            return lines;
        }
        List<DiffLine> paired = [with(lines.Count)];
        for (int k = 0; k < lines.Count; k++)
        {
            DiffLine current = lines[k];
            if (current.Marker == DiffMarker.Removed
                && k + 1 < lines.Count
                && lines[k + 1].Marker == DiffMarker.Added)
            {
                DiffLine next = lines[k + 1];
                paired.Add(new(DiffMarker.Changed, current.OldNumber, next.NewNumber, next.Text));
                k++;
                continue;
            }
            paired.Add(current);
        }
        return paired;
    }

    private static string[] Split(string text) =>
        text.Length == 0 ? [] : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}