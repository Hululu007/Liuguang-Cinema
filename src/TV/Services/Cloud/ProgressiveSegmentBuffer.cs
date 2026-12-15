using System.Buffers;

namespace TV.Services.Cloud;

internal sealed class ProgressiveSegmentBuffer : IDisposable
{
    private const int ChunkSize = 64 * 1024;
    private readonly object _sync = new();
    private readonly List<byte[]> _chunks = [];
    private readonly List<TaskCompletionSource<bool>> _waiters = [];
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _length;
    private long _expectedLength = -1;
    private bool _completed;
    private Exception? _error;
    private bool _disposed;

    internal Task<bool> Ready => _ready.Task;
    internal string ContentType { get; private set; } = "video/mp2t";
    internal long ContentLength => Volatile.Read(ref _expectedLength);
    internal int Length => Volatile.Read(ref _length);
    internal bool IsCompleted => Volatile.Read(ref _completed);
    internal Exception? Error => Volatile.Read(ref _error);

    internal void Start(long expectedLength, string contentType)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _expectedLength = expectedLength;
            ContentType = contentType;
        }
        _ready.TrySetResult(true);
    }

    internal void Append(ReadOnlySpan<byte> data)
    {
        List<TaskCompletionSource<bool>>? notify = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed) throw new InvalidOperationException("分片下载已经结束。");
            while (data.Length > 0)
            {
                var chunkIndex = _length / ChunkSize;
                var chunkOffset = _length % ChunkSize;
                if (chunkIndex == _chunks.Count) _chunks.Add(ArrayPool<byte>.Shared.Rent(ChunkSize));
                var count = Math.Min(data.Length, ChunkSize - chunkOffset);
                data[..count].CopyTo(_chunks[chunkIndex].AsSpan(chunkOffset, count));
                _length += count;
                data = data[count..];
            }
            if (_waiters.Count > 0)
            {
                notify = [.. _waiters];
                _waiters.Clear();
            }
        }
        if (notify is not null)
            foreach (var waiter in notify) waiter.TrySetResult(true);
    }

    internal void Complete()
    {
        List<TaskCompletionSource<bool>>? notify = null;
        lock (_sync)
        {
            if (_disposed || _completed) return;
            if (_expectedLength >= 0 && _length != _expectedLength)
                _error = new IOException("媒体分片长度与响应头不一致。");
            _completed = true;
            notify = [.. _waiters];
            _waiters.Clear();
        }
        foreach (var waiter in notify) waiter.TrySetResult(true);
    }

    internal void Fail(Exception error)
    {
        List<TaskCompletionSource<bool>> notify;
        lock (_sync)
        {
            if (_disposed || _completed) return;
            _error = error;
            _completed = true;
            notify = [.. _waiters];
            _waiters.Clear();
        }
        // An abandoned look-ahead download may never have a reader. Report
        // failure as data. Error and ReadAsync retain the original exception.
        _ready.TrySetResult(false);
        foreach (var waiter in notify) waiter.TrySetResult(false);
    }

    internal async ValueTask<int> ReadAsync(int offset, Memory<byte> destination, CancellationToken token)
    {
        if (destination.Length == 0) return 0;
        while (true)
        {
            TaskCompletionSource<bool> waiter;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var available = _length - offset;
                if (available > 0)
                {
                    var count = Math.Min(available, destination.Length);
                    for (var copied = 0; copied < count;)
                    {
                        var position = offset + copied;
                        var chunk = _chunks[position / ChunkSize];
                        var chunkOffset = position % ChunkSize;
                        var part = Math.Min(count - copied, ChunkSize - chunkOffset);
                        chunk.AsSpan(chunkOffset, part).CopyTo(destination.Span[copied..]);
                        copied += part;
                    }
                    return count;
                }
                if (_error is not null) throw _error;
                if (_completed) return 0;
                waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(waiter);
            }
            try { await waiter.Task.WaitAsync(token).ConfigureAwait(false); }
            finally
            {
                // A cancelled reader must not accumulate waiters while the upstream is stalled.
                lock (_sync) _waiters.Remove(waiter);
            }
        }
    }

    internal Stream OpenStream() => new Reader(this);

    internal bool MatchesPrefix(int offset, ReadOnlySpan<byte> data)
    {
        lock (_sync)
        {
            if (_disposed || offset < 0 || offset > _length - data.Length) return false;
            while (!data.IsEmpty)
            {
                var part = Math.Min(data.Length, ChunkSize - offset % ChunkSize);
                if (!data[..part].SequenceEqual(_chunks[offset / ChunkSize].AsSpan(offset % ChunkSize, part))) return false;
                offset += part;
                data = data[part..];
            }
            return true;
        }
    }

    /// <summary>
    /// Non-destructively copies a completed, error-free segment into a standalone byte array so
    /// preview requests can borrow already-prefetched HLS segments without consuming or racing
    /// the main playback reader.
    /// </summary>
    internal bool TryCopyCompleted(out byte[] data, out string contentType)
    {
        lock (_sync)
        {
            if (_disposed || !_completed || _error is not null || _length <= 0)
            {
                data = [];
                contentType = ContentType;
                return false;
            }
            data = GC.AllocateUninitializedArray<byte>(_length);
            var copied = 0;
            for (var i = 0; i < _chunks.Count && copied < _length; i++)
            {
                var part = Math.Min(ChunkSize, _length - copied);
                _chunks[i].AsSpan(0, part).CopyTo(data.AsSpan(copied, part));
                copied += part;
            }
            contentType = ContentType;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            for (var i = 0; i < _chunks.Count; i++)
                ArrayPool<byte>.Shared.Return(_chunks[i]);
            _chunks.Clear();
            foreach (var waiter in _waiters) waiter.TrySetCanceled();
            _waiters.Clear();
        }
        _ready.TrySetCanceled();
    }

    private sealed class Reader(ProgressiveSegmentBuffer buffer) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
        {
            var read = await buffer.ReadAsync(_position, destination, token).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] bytes, int offset, int count, CancellationToken token) =>
            ReadAsync(bytes.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] bytes, int offset, int count) =>
            ReadAsync(bytes.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => buffer.ContentLength >= 0 ? buffer.ContentLength : buffer.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] bytes, int offset, int count) => throw new NotSupportedException();
    }
}
