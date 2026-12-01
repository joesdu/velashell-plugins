using Avalonia.Media.Imaging;
using VelaShell.Plugin.Mongo.Core;

namespace VelaShell.Plugin.Mongo.Ui.GridFs;

/// <summary>
/// 缩略图的跨刷新缓存(LRU)。F5、搜索、改名、删除、批量上传时每秒一次的重列都会换一批
/// <see cref="GridFsEntry" />,没有它每次都要把最多 120 张图整块重新下一遍。
/// <para>
/// 键是 <c>_id + uploadDate + length</c>:GridFS 文件不可改写,同一个 <c>_id</c> 内容变了只可能是删了重传,
/// 上传时间跟着变。解不了的图也记一笔(<see langword="null" />),免得每次重列都再下一遍去失败。
/// 被挤出去的位图就地 <see cref="Bitmap.Dispose" />;容量要大于一屏最多给的张数,正在显示的那些才不会被挤掉。
/// 只在 UI 线程上用。
/// </para>
/// </summary>
internal sealed class GridFsThumbnailCache(int capacity) : IDisposable
{
    private readonly Dictionary<string, LinkedListNode<(string Key, Bitmap? Bitmap)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, Bitmap? Bitmap)> _order = new();

    /// <summary>当前条数。</summary>
    public int Count => _map.Count;

    /// <summary>一个文件的缓存键。</summary>
    public static string Key(GridFsFile file) =>
        $"{file.Id.BsonType}:{file.Id}|{file.UploadDate?.Ticks ?? 0}|{file.Length}";

    /// <summary>取一张(命中即挪到最近用过);<paramref name="bitmap" /> 为 <see langword="null" /> 表示"解不了"。</summary>
    public bool TryGet(string key, out Bitmap? bitmap)
    {
        if (_map.TryGetValue(key, out LinkedListNode<(string Key, Bitmap? Bitmap)>? node))
        {
            _order.Remove(node);
            _order.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return true;
        }
        bitmap = null;
        return false;
    }

    /// <summary>
    /// 放一张,返回该用的那一张;超出容量时挤掉最久没用的并释放它。
    /// 已经有了(被取消的上一轮与这一轮同时解了同一张)就留旧的、释放新的 —— 旧的可能已经挂在界面上了。
    /// </summary>
    public Bitmap? Add(string key, Bitmap? bitmap)
    {
        if (_map.TryGetValue(key, out LinkedListNode<(string Key, Bitmap? Bitmap)>? existing))
        {
            if (!ReferenceEquals(existing.Value.Bitmap, bitmap))
            {
                bitmap?.Dispose();
            }
            _order.Remove(existing);
            _order.AddFirst(existing);
            return existing.Value.Bitmap;
        }
        _map[key] = _order.AddFirst((key, bitmap));
        while (_map.Count > capacity && _order.Last is { } last)
        {
            _order.RemoveLast();
            _map.Remove(last.Value.Key);
            last.Value.Bitmap?.Dispose();
        }
        return bitmap;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach ((_, Bitmap? bitmap) in _order)
        {
            bitmap?.Dispose();
        }
        _order.Clear();
        _map.Clear();
    }
}
