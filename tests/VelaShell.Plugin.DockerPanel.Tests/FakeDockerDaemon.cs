using System.Text;
using VelaShell.Plugin.DockerPanel.Docker;

namespace VelaShell.Plugin.DockerPanel.Tests;

/// <summary>假 daemon 收到的一条请求。</summary>
internal sealed record FakeRequest(string Method, string Path, string Query, byte[] Body)
{
    /// <summary>取一个查询参数(已解码);没有返回 null。</summary>
    public string? QueryValue(string key)
    {
        foreach (string pair in Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string k = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            if (k == key)
            {
                return eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        return null;
    }
}

/// <summary>假 daemon 的一条响应。</summary>
/// <param name="Status">状态码。</param>
/// <param name="Body">响应体。</param>
/// <param name="ContentType">内容类型。</param>
/// <param name="Hijack">劫持连接:回 101,写完 <paramref name="Body" /> 后(除非 <paramref name="Hang" />)关闭读端。</param>
/// <param name="Hang">只发响应头(分块编码,一块都不发),然后永远不再出声 —— 模拟长连接或卡住的流。</param>
internal sealed record FakeResponse(int Status, byte[] Body, string ContentType = "application/json",
    bool Hijack = false, bool Hang = false)
{
    public static FakeResponse Json(int status, string json) => new(status, Encoding.UTF8.GetBytes(json));
}

/// <summary>
/// 一个在内存里说 HTTP/1.1 的假 daemon:每次 <see cref="ConnectAsync" /> 给一条新"连接",
/// 请求交给 <c>handler</c> 决定怎么回。足够让 <see cref="DockerClient" /> 的连接池、
/// 劫持端点与错误路径真的跑一遍。
/// </summary>
internal sealed class FakeDockerTransport(Func<FakeRequest, FakeResponse> handler) : IDockerTransport
{
    private readonly Lock _gate = new();
    private readonly List<FakeRequest> _requests = [];
    private int _open;
    private int _peak;

    /// <summary>
    /// 为真时连接的 <c>ReadAsync</c> 不理会取消令牌 —— SSH 隧道流就可能这样,
    /// 只能靠释放流来打断。
    /// </summary>
    public bool IgnoreReadCancellation { get; init; }

    public string Description => "fake docker";

    /// <summary>同时打开的连接数的峰值。</summary>
    public int PeakConnections => Volatile.Read(ref _peak);

    public IReadOnlyList<FakeRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public Task<Stream> ConnectAsync(CancellationToken cancellationToken = default)
    {
        int open = Interlocked.Increment(ref _open);
        int peak;
        while (open > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, open, peak) != peak)
        {
        }
        return Task.FromResult<Stream>(new FakeConnection(this));
    }

    internal FakeResponse Handle(FakeRequest request)
    {
        lock (_gate)
        {
            _requests.Add(request);
        }
        return handler(request);
    }

    internal void Closed() => Interlocked.Decrement(ref _open);

    private sealed class FakeConnection(FakeDockerTransport owner) : Stream
    {
        private readonly Lock _lock = new();
        private readonly List<byte> _incoming = [];
        private readonly Queue<byte[]> _outgoing = new();
        private readonly SemaphoreSlim _signal = new(0);
        private byte[]? _current;
        private int _currentOffset;
        private bool _eof;
        private bool _hijacked;
        private bool _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_lock)
            {
                if (_hijacked)
                {
                    return;
                }
                _incoming.AddRange(buffer.ToArray());
                Process();
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                lock (_lock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_current is null && _outgoing.Count > 0)
                    {
                        _current = _outgoing.Dequeue();
                        _currentOffset = 0;
                    }
                    if (_current is not null)
                    {
                        int n = Math.Min(buffer.Length, _current.Length - _currentOffset);
                        _current.AsSpan(_currentOffset, n).CopyTo(buffer.Span);
                        _currentOffset += n;
                        if (_currentOffset >= _current.Length)
                        {
                            _current = null;
                        }
                        return n;
                    }
                    if (_eof)
                    {
                        return 0;
                    }
                }
                if (owner.IgnoreReadCancellation)
                {
                    await _signal.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            bool first;
            lock (_lock)
            {
                first = !_disposed;
                _disposed = true;
            }
            if (first)
            {
                owner.Closed();
                _ = _signal.Release();
            }
            base.Dispose(disposing);
        }

        /// <summary>请求攒齐了就交给 handler,把响应排进读队列。调用方持锁。</summary>
        private void Process()
        {
            while (!_hijacked)
            {
                int headEnd = IndexOf(_incoming, "\r\n\r\n"u8);
                if (headEnd < 0)
                {
                    return;
                }
                string head = Encoding.ASCII.GetString([.. _incoming.GetRange(0, headEnd)]);
                string[] lines = head.Split("\r\n");
                string[] requestLine = lines[0].Split(' ');
                Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }
                }
                int bodyStart = headEnd + 4;
                byte[] body;
                int consumed;
                if (headers.TryGetValue("Content-Length", out string? lengthText))
                {
                    int length = int.Parse(lengthText, System.Globalization.CultureInfo.InvariantCulture);
                    if (_incoming.Count < bodyStart + length)
                    {
                        return;
                    }
                    body = [.. _incoming.GetRange(bodyStart, length)];
                    consumed = bodyStart + length;
                }
                else if (headers.TryGetValue("Transfer-Encoding", out string? te) && te.Contains("chunked"))
                {
                    if (!TryDecodeChunked(bodyStart, out body, out consumed))
                    {
                        return;
                    }
                }
                else
                {
                    body = [];
                    consumed = bodyStart;
                }
                _incoming.RemoveRange(0, consumed);

                string target = requestLine[1];
                int q = target.IndexOf('?');
                var request = new FakeRequest(requestLine[0], q < 0 ? target : target[..q], q < 0 ? "" : target[q..], body);
                FakeResponse response = owner.Handle(request);
                Enqueue(response);
            }
        }

        private void Enqueue(FakeResponse response)
        {
            var sb = new StringBuilder();
            if (response.Hijack && response.Status == 101)
            {
                _ = sb.Append("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\n")
                      .Append("Connection: Upgrade\r\nUpgrade: tcp\r\n\r\n");
                _hijacked = true;
            }
            else
            {
                _ = sb.Append("HTTP/1.1 ").Append(response.Status).Append(" X\r\n")
                      .Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
                _ = response.Hang
                    ? sb.Append("Transfer-Encoding: chunked\r\n\r\n")
                    : sb.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n\r\n");
            }
            _outgoing.Enqueue(Encoding.ASCII.GetBytes(sb.ToString()));
            if (!response.Hang || response.Hijack)
            {
                if (response.Body.Length > 0)
                {
                    _outgoing.Enqueue(response.Body);
                }
            }
            if (_hijacked && !response.Hang)
            {
                _eof = true;
            }
            _ = _signal.Release();
        }

        private bool TryDecodeChunked(int start, out byte[] body, out int consumed)
        {
            var output = new List<byte>();
            int pos = start;
            body = [];
            consumed = 0;
            while (true)
            {
                int lineEnd = IndexOf(_incoming, "\r\n"u8, pos);
                if (lineEnd < 0)
                {
                    return false;
                }
                string sizeText = Encoding.ASCII.GetString([.. _incoming.GetRange(pos, lineEnd - pos)]).Split(';')[0];
                int size = int.Parse(sizeText, System.Globalization.NumberStyles.HexNumber, null);
                pos = lineEnd + 2;
                if (size == 0)
                {
                    if (_incoming.Count < pos + 2)
                    {
                        return false;
                    }
                    consumed = pos + 2;
                    body = [.. output];
                    return true;
                }
                if (_incoming.Count < pos + size + 2)
                {
                    return false;
                }
                output.AddRange(_incoming.GetRange(pos, size));
                pos += size + 2;
            }
        }

        private static int IndexOf(List<byte> data, ReadOnlySpan<byte> pattern, int start = 0)
        {
            for (int i = start; i <= data.Count - pattern.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    return i;
                }
            }
            return -1;
        }
    }
}
