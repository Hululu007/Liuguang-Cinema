using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using TV.Models;
using TV.Services.Http;
using TV.Services.Playback;

namespace TV.Services.Cloud;

/// <summary>
/// Shared, bounded, progressive-streaming block cache for a single cloud/DASH/direct media session.
/// Features seek-aware demand priority, adaptive weak-network concurrency &amp; lookahead horizon,
/// incremental real-time throughput/TTFB metering, and forward buffer telemetry reporting.
/// </summary>
internal sealed class CloudBlockCache : IDisposable
{
    private const int DefaultMaxCacheBytes = 128 * 1024 * 1024;
    internal const int DefaultAudioMaxCacheBytes = 16 * 1024 * 1024;
    private const int MaxRecycledBuffers = 8;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(15);

    internal sealed class ProgressiveBlock
    {
        private readonly object _sync = new();
        private readonly List<TaskCompletionSource<bool>> _waiters = [];
        public byte[] Buffer { get; }
        public int ExpectedLength { get; }
        public long BlockIndex { get; }
        public bool IsPrefetch { get; }
        public long LastAccessTick;
        private int _written;
        private int _activeReaders;
        private bool _completed;
        private bool _recycled;
        private bool _sharedWithClient;
        private Exception? _error;

        public ProgressiveBlock(long blockIndex, int expectedLength, bool isPrefetch = false, byte[]? recycledBuffer = null)
        {
            BlockIndex = blockIndex;
            ExpectedLength = expectedLength;
            IsPrefetch = isPrefetch;
            Buffer = recycledBuffer is not null && recycledBuffer.Length == expectedLength
                ? recycledBuffer
                : GC.AllocateUninitializedArray<byte>(expectedLength);
            LastAccessTick = Environment.TickCount64;
        }

        public int Written => Volatile.Read(ref _written);
        public bool IsCompleted => Volatile.Read(ref _completed);
        public Exception? Error => Volatile.Read(ref _error);
        public bool TryTakeBufferForRecycle(int expectedLength, out byte[]? buffer)
        {
            buffer = null;
            lock (_sync)
            {
                if (_recycled || _sharedWithClient || !_completed || _activeReaders > 0 || Buffer.Length != expectedLength) return false;
                _recycled = true;
                buffer = Buffer;
                return true;
            }
        }

        public bool TryShare(int offset, int length, out ReadOnlyMemory<byte> bytes)
        {
            lock (_sync)
            {
                bytes = default;
                if (_recycled || _error is not null || length > _written - offset) return false;
                // Appends only touch unwritten bytes. A response can outlive cache eviction.
                _sharedWithClient = true;
                bytes = Buffer.AsMemory(offset, length);
                return true;
            }
        }

        public bool TryShareAvailable(int offset, int maxLength, out ReadOnlyMemory<byte> bytes)
        {
            lock (_sync)
            {
                bytes = default;
                if (_recycled || _error is not null || offset < 0 || maxLength <= 0) return false;
                var available = Math.Min(maxLength, _written - offset);
                if (available <= 0) return false;
                _sharedWithClient = true;
                bytes = Buffer.AsMemory(offset, available);
                return true;
            }
        }

        public void Append(ReadOnlySpan<byte> data)
        {
            List<TaskCompletionSource<bool>>? toNotify = null;
            lock (_sync)
            {
                var copy = Math.Min(data.Length, ExpectedLength - _written);
                if (copy > 0)
                {
                    data[..copy].CopyTo(Buffer.AsSpan(_written, copy));
                    _written += copy;
                }
                if (_waiters.Count > 0)
                {
                    toNotify = [.. _waiters];
                    _waiters.Clear();
                }
            }
            if (toNotify is not null)
                foreach (var waiter in toNotify) waiter.TrySetResult(true);
        }

        public void Complete()
        {
            List<TaskCompletionSource<bool>>? toNotify = null;
            lock (_sync)
            {
                _completed = true;
                if (_waiters.Count > 0)
                {
                    toNotify = [.. _waiters];
                    _waiters.Clear();
                }
            }
            if (toNotify is not null)
                foreach (var waiter in toNotify) waiter.TrySetResult(true);
        }

        public void Fail(Exception ex)
        {
            List<TaskCompletionSource<bool>>? toNotify = null;
            lock (_sync)
            {
                _error = ex;
                _completed = true;
                if (_waiters.Count > 0)
                {
                    toNotify = [.. _waiters];
                    _waiters.Clear();
                }
            }
            if (toNotify is not null)
                foreach (var waiter in toNotify) waiter.TrySetResult(false);
        }

        public async ValueTask<int> ReadAsync(int offsetInBlock, Memory<byte> destination, CancellationToken token)
        {
            if (destination.Length == 0) return 0;
            Volatile.Write(ref LastAccessTick, Environment.TickCount64);
            while (true)
            {
                TaskCompletionSource<bool>? waiter = null;
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_recycled, this);
                    var available = _written - offsetInBlock;
                    if (available > 0)
                    {
                        var count = Math.Min(available, destination.Length);
                        _activeReaders++;
                        try { Buffer.AsMemory(offsetInBlock, count).CopyTo(destination); }
                        finally { _activeReaders--; }
                        return count;
                    }
                    if (_completed)
                    {
                        if (_error is not null) throw _error;
                        return 0;
                    }
                    waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(waiter);
                }

                try { await waiter.Task.WaitAsync(token).ConfigureAwait(false); }
                finally { lock (_sync) _waiters.Remove(waiter); }
            }
        }
    }

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _providerGate;
    private readonly Func<CancellationToken, Task<CloudPlayResult>>? _refresh;
    private readonly Action<Uri, IReadOnlyDictionary<string, string>, CloudPlayResult?>? _onUpstreamUpdated;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _lifetimeToken;
    private readonly ConcurrentDictionary<long, ProgressiveBlock> _blocks = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _adaptSync = new();
    private readonly object _prefetchSync = new();

    private CancellationTokenSource _prefetchCts;
    private long _lastDemandBlock = -1;
    private int _lastDemandOffsetInBlock;
    private int _prefetchCancellations;
    private int _inflightPrefetches;

    private sealed record UpstreamState(Uri Origin, Uri Resolved, IReadOnlyDictionary<string, string> Headers, EntityTagHeaderValue? EntityTag);
    private volatile UpstreamState _upstream;
    private long _totalLength;
    private string _contentType;
    private readonly int _blockSize;
    private int _maxBlocks;
    private readonly int _maxThreads;
    private readonly Stack<byte[]> _bufferPool = new();
    private readonly object _poolSync = new();
    private readonly NetworkThroughputMeter? _throughput;
    private int _activeThreads;
    private int _preferredConcurrency;
    private double _targetBufferSeconds = 12;
    private double _hintedBitrateBytesPerSec;
    private int _splitTailPending;
    private double _observedConsumptionBytesPerSec;
    private long _consumptionWindowStartTick;
    private long _consumptionWindowBytes;
    private int _fastBlocks;
    private readonly VideoRangeBudget? _videoBudget;
    private readonly VideoRangeThroughput? _videoTransfers;
    private double _fileBitrateBytesPerSec;

    internal ThroughputSample? VideoThroughput => _videoTransfers?.Snapshot(Environment.TickCount64);

    internal void SetMediaDuration(long durationMs)
    {
        // A proxy cursor can advance in read-ahead bursts or stop while the CDN
        // stalls. Neither is a reliable estimate of the encoded rate.
        if (_videoBudget is null || durationMs <= 0 || _totalLength <= 0) return;
        var rate = 1000d * _totalLength / durationMs;
        if (rate is >= 32_000 and <= 125_000_000) Volatile.Write(ref _fileBitrateBytesPerSec, rate);
    }
    private int _disposed;

    public CloudBlockCache(
        HttpClient http,
        Uri originUri,
        Uri resolvedUri,
        IReadOnlyDictionary<string, string> headers,
        long totalLength,
        string contentType,
        EntityTagHeaderValue? entityTag,
        int blockSize,
        int maxThreads,
        SemaphoreSlim providerGate,
        Func<CancellationToken, Task<CloudPlayResult>>? refresh,
        Action<Uri, IReadOnlyDictionary<string, string>, CloudPlayResult?>? onUpstreamUpdated,
        CancellationToken parentToken,
        NetworkThroughputMeter? throughput = null,
        int maxCacheBytes = DefaultMaxCacheBytes,
        bool boundedVideo = false, bool reserveProbe = false)
    {
        _http = http;
        _upstream = new UpstreamState(originUri, resolvedUri, headers, entityTag);
        _totalLength = totalLength;
        _contentType = contentType;
        _blockSize = Math.Clamp(blockSize, 512 * 1024, 4 * 1024 * 1024);
        _maxBlocks = Math.Clamp(maxCacheBytes / _blockSize, 4, 128);
        _maxThreads = Math.Clamp(maxThreads, 1, 6);
        _throughput = throughput;
        _activeThreads = _maxThreads;
        if (boundedVideo)
        {
            _videoBudget = new(_maxThreads, reserveProbe);
            _videoTransfers = new();
        }
        _preferredConcurrency = _maxThreads;
        _providerGate = providerGate;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _lifetimeToken = _lifetime.Token;
        _prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        _refresh = refresh;
        _onUpstreamUpdated = onUpstreamUpdated;
    }

    public long TotalLength => _totalLength;
    public string ContentType => _contentType;
    public EntityTagHeaderValue? EntityTag => _upstream.EntityTag;
    public int BlockSize => _blockSize;
    internal int PrefetchCancellations => Volatile.Read(ref _prefetchCancellations);
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal long GetCachedBytes()
    {
        long bytes = 0;
        foreach (var block in _blocks.Values) bytes += block.Written;
        return bytes;
    }

    internal int GetCachedBlockCount() => _blocks.Count;

    internal void SetMaxBytes(long maxBytes)
    {
        var blocks = Math.Clamp((int)(maxBytes / _blockSize), 4, 128);
        Volatile.Write(ref _maxBlocks, blocks);
        var demand = Volatile.Read(ref _lastDemandBlock);
        EvictIfNeeded(Math.Max(0, demand));
    }

    internal (long FreedBytes, int RemovedBlocks) ClearCachedBlocks()
    {
        long freed = 0;
        var removed = 0;
        foreach (var key in _blocks.Keys.ToArray())
        {
            if (_blocks.TryRemove(key, out var block))
            {
                freed += block.Written;
                removed++;
            }
        }
        lock (_poolSync) _bufferPool.Clear();
        return (freed, removed);
    }

    private byte[]? TryRentRecycledBuffer(int expectedLength)
    {
        if (expectedLength != _blockSize) return null;
        lock (_poolSync)
            return _bufferPool.Count > 0 ? _bufferPool.Pop() : null;
    }

    private void ReturnUnusedBuffer(byte[] buffer)
    {
        if (buffer.Length != _blockSize) return;
        lock (_poolSync)
        {
            if (_bufferPool.Count < MaxRecycledBuffers) _bufferPool.Push(buffer);
        }
    }

    private void RecycleBuffer(ProgressiveBlock block)
    {
        if (!block.TryTakeBufferForRecycle(_blockSize, out var buffer) || buffer is null) return;
        ReturnUnusedBuffer(buffer);
    }

    internal void SetAdaptiveProfile(double targetBufferSeconds, int preferredConcurrency, double streamBitrateBytesPerSec = 0)
    {
        if (double.IsFinite(targetBufferSeconds))
            Volatile.Write(ref _targetBufferSeconds, Math.Clamp(targetBufferSeconds, 6, 36));
        Volatile.Write(ref _preferredConcurrency, Math.Clamp(preferredConcurrency, 1, _maxThreads));
        if (double.IsFinite(streamBitrateBytesPerSec) && streamBitrateBytesPerSec > 0)
            Volatile.Write(ref _hintedBitrateBytesPerSec, streamBitrateBytesPerSec);
    }

    /// <summary>Returns consecutive forward cached bytes ahead of the active playback read cursor.</summary>
    internal long GetBufferedBytesAhead()
    {
        if (IsDisposed || _totalLength <= 0) return 0;
        var demandBlock = Volatile.Read(ref _lastDemandBlock);
        if (demandBlock < 0) demandBlock = 0;
        var offsetInBlock = Math.Max(0, Volatile.Read(ref _lastDemandOffsetInBlock));
        var maxBlock = (_totalLength - 1) / _blockSize;
        long total = 0;

        for (var idx = demandBlock; idx <= maxBlock && idx <= demandBlock + 32; idx++)
        {
            if (!_blocks.TryGetValue(idx, out var block) || block.Error is not null) break;
            var written = block.Written;
            if (idx == demandBlock)
            {
                if (written > offsetInBlock) total += written - offsetInBlock;
            }
            else
            {
                total += written;
            }
            if (!block.IsCompleted) break;
        }
        return total;
    }

    internal double EstimatedBitrateBytesPerSec
    {
        get
        {
            var hinted = Volatile.Read(ref _hintedBitrateBytesPerSec);
            if (hinted > 0) return hinted;
            var fileRate = Volatile.Read(ref _fileBitrateBytesPerSec);
            if (fileRate > 0) return fileRate;
            var observed = Volatile.Read(ref _observedConsumptionBytesPerSec);
            return observed > 0 ? observed : 0;
        }
    }

    internal double GetBufferedSeconds(double fallbackBitrateBytesPerSec = 0)
    {
        var bytes = GetBufferedBytesAhead();
        if (bytes <= 0) return 0;
        var rate = EstimatedBitrateBytesPerSec;
        if (rate <= 0) rate = fallbackBitrateBytesPerSec > 0 ? fallbackBitrateBytesPerSec : 1_250_000; // ~10 Mbps conservative default
        return Math.Clamp(bytes / Math.Max(64_000, rate), 0, 120);
    }

    internal void PrewarmVideoStart(long videoBitsPerSecond)
    {
        if (IsDisposed || Volatile.Read(ref _lastDemandBlock) > 0) return;
        var highRate = _videoBudget != null && videoBitsPerSecond is >= 20_000_000 and <= 1_000_000_000;
        if (highRate)
        {
            Volatile.Write(ref _hintedBitrateBytesPerSec, videoBitsPerSecond / 8d);
            if (_maxThreads >= 3 && Volatile.Read(ref _maxBlocks) >= 16)
                Interlocked.CompareExchange(ref _splitTailPending, 1, 0);
        }
        // The first range is already streaming. Never start more than two
        // adjacent reads here and leave the final measurement slot unused.
        PrewarmOffset(highRate && _maxThreads >= 3 ? _blockSize : 0);
    }

    internal void PrewarmOffset(long byteOffset)
    {
        if (IsDisposed || _totalLength <= 0) return;
        var clamped = Math.Clamp(byteOffset, 0, _totalLength - 1);
        var blockIndex = clamped / _blockSize;
        var maxBlock = (_totalLength - 1) / _blockSize;
        _ = GetOrStartBlock(blockIndex, isDemand: false);
        if (blockIndex + 1 <= maxBlock)
            _ = GetOrStartBlock(blockIndex + 1, isDemand: false);
    }

    public void SeedFromStream(long blockIndex, Stream initialStream, int expectedLength, IDisposable responseOwner)
    {
        if (Volatile.Read(ref _disposed) != 0 || expectedLength <= 0)
        {
            responseOwner.Dispose();
            return;
        }
        var block = new ProgressiveBlock(blockIndex, expectedLength, isPrefetch: false);
        if (!_blocks.TryAdd(blockIndex, block))
        {
            responseOwner.Dispose();
            return;
        }
        _ = PumpInitialBlockAsync(block, initialStream, responseOwner);
    }

    private async Task PumpInitialBlockAsync(ProgressiveBlock block, Stream source, IDisposable owner)
    {
        try
        {
            using (owner)
            await using (source.ConfigureAwait(false))
                await PumpStreamIntoBlockAsync(source, block, _throughput, _lifetimeToken).ConfigureAwait(false);
            block.Complete();
        }
        catch (Exception ex) when (!_lifetimeToken.IsCancellationRequested &&
            ex is IOException or HttpRequestException or OperationCanceledException)
        {
            // Readers may already have consumed the prefix. Keep their block and fetch only the missing suffix.
            await FetchBlockAsync(block.BlockIndex, block, isDemand: true, _lifetimeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            block.Fail(ex);
            _blocks.TryRemove(new KeyValuePair<long, ProgressiveBlock>(block.BlockIndex, block));
        }
    }

    internal bool HasCachedBlockAt(long byteOffset)
    {
        if (IsDisposed || _totalLength <= 0 || byteOffset < 0 || byteOffset >= _totalLength) return false;
        var blockIndex = byteOffset / _blockSize;
        return _blocks.TryGetValue(blockIndex, out var block) && block.Error is null;
    }

    internal List<ReadOnlyMemory<byte>>? TryGetCachedRange(long start, long endInclusive)
    {
        if (IsDisposed || start < 0 || endInclusive < start || endInclusive >= _totalLength) return null;
        if (endInclusive / _blockSize - start / _blockSize >= _blocks.Count) return null;
        var chunks = new List<ReadOnlyMemory<byte>>();
        while (start <= endInclusive)
        {
            var index = start / _blockSize;
            var offset = (int)(start % _blockSize);
            var length = (int)Math.Min(_blockSize - offset, endInclusive - start + 1);
            if (!_blocks.TryGetValue(index, out var block) || !block.TryShare(offset, length, out var bytes)) return null;
            chunks.Add(bytes);
            start += length;
        }
        return chunks;
    }

    /// <summary>
    /// Returns a contiguous resident cached prefix starting at <paramref name="start"/> (capped by
    /// <paramref name="maxEndInclusive"/> and <paramref name="maxBytes"/>) without triggering any upstream I/O
    /// or evicting playback blocks. Allows preview decoders issuing open-ended Range: bytes=X- requests
    /// to reuse already-buffered bytes cleanly.
    /// </summary>
    internal List<ReadOnlyMemory<byte>>? TryGetCachedPrefix(long start, long maxEndInclusive, long maxBytes, out long actualEndInclusive)
    {
        actualEndInclusive = start - 1;
        if (IsDisposed || start < 0 || maxEndInclusive < start || start >= _totalLength || maxBytes <= 0) return null;
        var limitEnd = Math.Min(Math.Min(maxEndInclusive, _totalLength - 1), start + maxBytes - 1);
        var chunks = new List<ReadOnlyMemory<byte>>();
        var cursor = start;
        while (cursor <= limitEnd)
        {
            var index = cursor / _blockSize;
            var offset = (int)(cursor % _blockSize);
            var length = (int)Math.Min(_blockSize - offset, limitEnd - cursor + 1);
            if (!_blocks.TryGetValue(index, out var block) || !block.TryShareAvailable(offset, length, out var bytes))
                break;
            chunks.Add(bytes);
            cursor += bytes.Length;
            actualEndInclusive = cursor - 1;
            if (bytes.Length < length) break;
        }
        return chunks.Count > 0 ? chunks : null;
    }

    public Stream OpenRangeStream(long start, long endInclusive) => new RangeReaderStream(this, start, endInclusive);

    internal void NotifyDemandBlock(long blockIndex, int offsetInBlock = 0)
    {
        Volatile.Write(ref _lastDemandOffsetInBlock, Math.Max(0, offsetInBlock));
        var previous = Interlocked.Exchange(ref _lastDemandBlock, blockIndex);
        if (previous < 0) return;
        var lastBlockIndex = _totalLength > 0 ? (_totalLength - 1) / _blockSize : 0;
        // Do NOT wipe startup block 1 prefetch when an MP4 demuxer probes the tail moov atom at file open.
        var isInitialMoovProbe = previous <= 1 && blockIndex >= lastBlockIndex - 1 && lastBlockIndex > 4;
        if (Math.Abs(blockIndex - previous) > 3 && !isInitialMoovProbe)
            CancelStalePrefetches();
    }

    private void RecordConsumption(int bytesRead)
    {
        if (bytesRead <= 0) return;
        var now = Environment.TickCount64;
        lock (_adaptSync)
        {
            if (_consumptionWindowStartTick == 0)
            {
                _consumptionWindowStartTick = now;
                _consumptionWindowBytes = bytesRead;
                return;
            }
            _consumptionWindowBytes += bytesRead;
            var elapsedMs = now - _consumptionWindowStartTick;
            if (elapsedMs >= 2000)
            {
                var rate = _consumptionWindowBytes * 1000.0 / elapsedMs;
                // Ignore unrealistic fast local seek-burst spikes (>40 MB/s) when estimating media playback bitrate.
                if (rate is >= 32_000 and <= 35_000_000)
                {
                    var prev = _observedConsumptionBytesPerSec;
                    _observedConsumptionBytesPerSec = prev <= 0 ? rate : prev * 0.75 + rate * 0.25;
                }
                _consumptionWindowStartTick = now;
                _consumptionWindowBytes = 0;
            }
        }
    }

    private void CancelStalePrefetches()
    {
        CancellationTokenSource oldCts;
        lock (_prefetchSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            oldCts = _prefetchCts;
            _prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        }
        Interlocked.Increment(ref _prefetchCancellations);
        try { oldCts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldCts.Dispose(); }
    }

    private CancellationToken CurrentPrefetchToken()
    {
        lock (_prefetchSync)
            return IsDisposed ? new CancellationToken(canceled: true) : _prefetchCts.Token;
    }

    // On a resumed split MP4, the demuxer rereads the header and sometimes
    // the tail before seeking to the old playhead. Those reads must neither
    // discard its reserve nor start a new forward window at byte zero.
    private bool IsMetadataProbe(long index)
    {
        if (_videoBudget == null || Volatile.Read(ref _maxBlocks) < 16) return false;
        var cursor = Volatile.Read(ref _lastDemandBlock);
        var tail = (_totalLength - 1) / _blockSize;
        // A cold MP4 open often goes head -> trailer -> head. Treating
        // the trailer as demand parks the cursor at EOF and starves the
        // initial queue, even if cancellation was suppressed at the jump.
        if (cursor is >= 0 and <= 1 && tail > 4 && index >= tail - 1) return true;
        return cursor > 4 && (index <= 1 || index == tail && index > cursor + 3);
    }

    private ProgressiveBlock GetOrStartBlock(long blockIndex, bool isDemand, int offsetInBlock = 0, bool probe = false)
    {
        if (isDemand && !probe) NotifyDemandBlock(blockIndex, offsetInBlock);

        if (_blocks.TryGetValue(blockIndex, out var existing))
        {
            if (existing.Error is null)
            {
                Volatile.Write(ref existing.LastAccessTick, Environment.TickCount64);
                return existing;
            }
            _blocks.TryRemove(new KeyValuePair<long, ProgressiveBlock>(blockIndex, existing));
        }

        var blockStart = blockIndex * _blockSize;
        var expected = (int)Math.Min(_blockSize, _totalLength - blockStart);
        var created = new ProgressiveBlock(blockIndex, expected, isPrefetch: !isDemand, TryRentRecycledBuffer(expected));
        var actual = _blocks.GetOrAdd(blockIndex, created);
        if (ReferenceEquals(actual, created))
        {
            // An ahead-of-playback fill must not evict the reader's active interval.
            var cursor = Volatile.Read(ref _lastDemandBlock);
            EvictIfNeeded(isDemand && !probe || cursor < 0 ? blockIndex : cursor);
            var fetchToken = isDemand ? _lifetimeToken : CurrentPrefetchToken();
            _ = FetchBlockAsync(blockIndex, created, isDemand, fetchToken);
        }
        else
        {
            ReturnUnusedBuffer(created.Buffer);
        }
        return actual;
    }

    internal static int ForwardBlocks(double targetSeconds, double rate, int size, int capacity, bool measuredVideo)
    {
        // Leave room for the current block, file probes and a backward seek. The
        // ordinary window stays small for audio, unmeasured traffic and low-memory hosts.
        var large = measuredVideo && rate >= 2_500_000 && targetSeconds > 12 && capacity >= 24;
        var cap = large ? Math.Min(32,capacity * 3 / 4) : Math.Min(16,capacity / 2);
        return Math.Clamp((int)Math.Ceiling(targetSeconds * rate / size),2,Math.Max(2,cap));
    }

    private void ScheduleLookahead(long currentBlockIndex, long maxBlockIndex)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var targetSec = Volatile.Read(ref _targetBufferSeconds);
        var bitrate = EstimatedBitrateBytesPerSec;
        var effectiveBitrate = bitrate > 0 ? Math.Clamp(bitrate, 250_000, 15_000_000) : 1_500_000;
        var measured = _videoBudget != null &&
            (Volatile.Read(ref _hintedBitrateBytesPerSec) > 0 || Volatile.Read(ref _fileBitrateBytesPerSec) > 0);
        var lookahead = ForwardBlocks(targetSec,effectiveBitrate,_blockSize,Volatile.Read(ref _maxBlocks),measured);

        // On weak/jittery links preferredConcurrency=1 ensures sequential N+1 priority without TCP self-contention.
        var prefetchLimit = Math.Clamp(Math.Min(Volatile.Read(ref _activeThreads), Volatile.Read(ref _preferredConcurrency)), 1, _maxThreads);
        if (_videoBudget is { } budget)
        {
            var buffered = GetBufferedSeconds(effectiveBitrate);
            lock (_adaptSync)
                prefetchLimit = budget.Limit(Environment.TickCount64, prefetchLimit, bitrate, buffered,
                    knownRate: measured, refillSeconds: targetSec <= 12 ? 8 :
                        Math.Min(targetSec * 0.7,lookahead * (double)_blockSize / effectiveBitrate * 0.85));
        }
        var inflight = Volatile.Read(ref _inflightPrefetches);
        // VLC may first inspect the MP4 trailer on *reopen*. Piggyback on
        // one spare prefetch slot only after contiguous video is buffered.
        // Never compete with a cold start, an interactive seek or a single reader.
        if (Volatile.Read(ref _splitTailPending) == 1 && currentBlockIndex >= 2 &&
            inflight < prefetchLimit && prefetchLimit >= 2 && _providerGate.CurrentCount > 1 &&
            maxBlockIndex == (_totalLength - 1) / _blockSize && maxBlockIndex > currentBlockIndex + lookahead &&
            GetBufferedBytesAhead() >= Math.Max(3L * _blockSize, effectiveBitrate * 2) &&
            Interlocked.CompareExchange(ref _splitTailPending, 2, 1) == 1)
        {
            _ = GetOrStartBlock(maxBlockIndex, isDemand: false);
            inflight++;
        }

        for (var i = 1; i <= lookahead; i++)
        {
            if (inflight >= prefetchLimit) break;
            var target = currentBlockIndex + i;
            if (target > maxBlockIndex) break;
            if (_blocks.ContainsKey(target)) continue;
            // Reserve at least 1 slot in _providerGate for instant interactive seek demands
            if (_providerGate.CurrentCount <= 1 && i > 1) break;
            _ = GetOrStartBlock(target, isDemand: false);
            inflight++;
        }
    }

    private void EvictIfNeeded(long protectedBlockIndex)
    {
        var limit = Volatile.Read(ref _maxBlocks);
        if (_blocks.Count <= limit) return;
        var protectedAhead = Math.Clamp(limit / 4, 1, 16);
        var lastBlockIndex = (_totalLength - 1) / _blockSize;
        var candidates = _blocks.Values
            .Where(b => b.IsCompleted
                && b.BlockIndex != protectedBlockIndex
                && b.BlockIndex != 0
                && (b.BlockIndex != 1 || _videoBudget == null || limit < 16)
                && b.BlockIndex != lastBlockIndex
                && b.BlockIndex != protectedBlockIndex + 1
                && (b.BlockIndex < protectedBlockIndex || b.BlockIndex > protectedBlockIndex + protectedAhead))
            .OrderBy(b => b.LastAccessTick)
            .Take(_blocks.Count - limit + 2)
            .ToArray();

        foreach (var candidate in candidates)
            if (_blocks.TryRemove(new KeyValuePair<long, ProgressiveBlock>(candidate.BlockIndex, candidate)))
                RecycleBuffer(candidate);
    }

    private async Task FetchBlockAsync(long blockIndex, ProgressiveBlock block, bool isDemand, CancellationToken token)
    {
        var blockStart = blockIndex * _blockSize;
        var blockEnd = blockStart + block.ExpectedLength - 1;

        var acquired = false;
        if (!isDemand) Interlocked.Increment(ref _inflightPrefetches);
        try
        {
            var maxAttempts = isDemand ? 4 : 3;
            var redirectCount = 0;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (!acquired)
                {
                    await _providerGate.WaitAsync(token).ConfigureAwait(false);
                    acquired = true;
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    var upstream = _upstream;
                    var currentUri = upstream.Resolved;
                    var currentHeaders = upstream.Headers;
                    var offset = block.Written;
                    if (offset >= block.ExpectedLength)
                    {
                        block.Complete();
                        return;
                    }

                    using var headerDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    headerDeadline.CancelAfter(HeaderTimeout);

                    using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                    foreach (var (name, value) in currentHeaders)
                        if (!name.Equals("Host", StringComparison.OrdinalIgnoreCase) && !name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                            request.Headers.TryAddWithoutValidation(name, value);
                    request.Headers.Range = new RangeHeaderValue(blockStart + offset, blockEnd);
                    if (upstream.EntityTag is { IsWeak: false })
                        request.Headers.IfRange = new RangeConditionHeaderValue(upstream.EntityTag);

                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerDeadline.Token).ConfigureAwait(false);
                    _throughput?.RecordLatency(sw.Elapsed);

                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    {
                        if (Uri.TryCreate(currentUri, location, out var nextUri) && nextUri.Scheme is "http" or "https" && nextUri.UserInfo.Length == 0 &&
                            !(currentUri.Scheme == Uri.UriSchemeHttps && nextUri.Scheme != Uri.UriSchemeHttps) && redirectCount < 7)
                        {
                            redirectCount++;
                            var scoped = MediaRequestHeaders.ForTarget(currentHeaders, upstream.Origin, nextUri);
                            _upstream = new UpstreamState(upstream.Origin, nextUri, scoped, upstream.EntityTag);
                            _onUpstreamUpdated?.Invoke(nextUri, scoped, null);
                            attempt--;
                            continue;
                        }
                        throw new InvalidDataException("网盘重定向地址无效、发生 HTTPS 降级或超过 7 跳。");
                    }

                    if (_refresh is not null && (int)response.StatusCode is 401 or 403 or 412)
                    {
                        acquired = false;
                        try { _providerGate.Release(); } catch (ObjectDisposedException) { }
                        await RefreshUpstreamAsync(currentUri, token).ConfigureAwait(false);
                        continue;
                    }

                    if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    {
                        ThrottleDown();
                        var delay = RetryDelay(attempt, response.Headers.RetryAfter?.Delta);
                        acquired = false;
                        try { _providerGate.Release(); } catch (ObjectDisposedException) { }
                        await Task.Delay(delay, token).ConfigureAwait(false);
                        continue;
                    }

                    response.EnsureSuccessStatusCode();
                    if (upstream.EntityTag is { IsWeak: false } tag && response.Headers.ETag is { } actual && !tag.Equals(actual))
                        throw new InvalidDataException("网盘媒体版本已变化，无法继续拼接分块。");
                    var cr = response.Content.Headers.ContentRange;
                    var expectedSlice = block.ExpectedLength - offset;
                    if (response.StatusCode != HttpStatusCode.PartialContent || cr is not { Unit: "bytes" } ||
                        cr.From != blockStart + offset || cr.To != blockEnd || cr.Length != _totalLength ||
                        response.Content.Headers.ContentLength is { } cl && cl != expectedSlice)
                        throw new InvalidDataException("网盘服务器返回了不一致的分块范围。");

                    await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await PumpStreamIntoBlockAsync(stream, block, _throughput, token).ConfigureAwait(false);
                    AdjustSpeed(sw.Elapsed, expectedSlice);
                    block.Complete();
                    return;
                }
                catch (Exception ex) when (attempt + 1 < maxAttempts && !token.IsCancellationRequested &&
                    ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    if (acquired)
                    {
                        acquired = false;
                        try { _providerGate.Release(); } catch (ObjectDisposedException) { }
                    }
                    await Task.Delay(RetryDelay(attempt, null), token).ConfigureAwait(false);
                }
            }
            throw new IOException("网盘媒体分块读取重试耗尽。");
        }
        catch (Exception ex)
        {
            block.Fail(ex);
            _blocks.TryRemove(new KeyValuePair<long, ProgressiveBlock>(blockIndex, block));
        }
        finally
        {
            if (acquired)
            {
                try { _providerGate.Release(); } catch (ObjectDisposedException) { }
            }
            if (!isDemand)
            {
                Interlocked.Decrement(ref _inflightPrefetches);
                // Chain next lookahead block cleanly in order once a sequential prefetch finishes.
                if (!token.IsCancellationRequested && !IsDisposed && block.Error is null && _totalLength > 0)
                {
                    var demand = Volatile.Read(ref _lastDemandBlock);
                    if (demand >= 0) ScheduleLookahead(demand, (_totalLength - 1) / _blockSize);
                }
            }
        }
    }

    private async Task PumpStreamIntoBlockAsync(Stream source, ProgressiveBlock block, NetworkThroughputMeter? throughput, CancellationToken token)
    {
        var temp = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        long windowBytes = 0;
        var windowStarted = Stopwatch.GetTimestamp();
        _videoTransfers?.Start(Environment.TickCount64);
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            while (block.Written < block.ExpectedLength)
            {
                idle.CancelAfter(ReadIdleTimeout);
                var toRead = Math.Min(temp.Length, block.ExpectedLength - block.Written);
                var read = await source.ReadAsync(temp.AsMemory(0, toRead), idle.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (block.Written < block.ExpectedLength)
                        throw new IOException("网盘分块连接提前中断。");
                    break;
                }
                block.Append(temp.AsSpan(0, read));
                _videoTransfers?.Record(read, Environment.TickCount64);

                if (throughput is not null)
                {
                    windowBytes += read;
                    var elapsedTicks = Stopwatch.GetTimestamp() - windowStarted;
                    var elapsedSec = (double)elapsedTicks / Stopwatch.Frequency;
                    if (windowBytes >= 256 * 1024 || elapsedSec >= 0.5)
                    {
                        throughput.Record(windowBytes, TimeSpan.FromSeconds(elapsedSec));
                        windowBytes = 0;
                        windowStarted = Stopwatch.GetTimestamp();
                    }
                }
            }
            if (throughput is not null && windowBytes > 0)
            {
                var elapsedSec = (double)(Stopwatch.GetTimestamp() - windowStarted) / Stopwatch.Frequency;
                if (elapsedSec > 0) throughput.Record(windowBytes, TimeSpan.FromSeconds(elapsedSec));
            }
        }
        finally
        {
            _videoTransfers?.Finish(Environment.TickCount64);
            System.Buffers.ArrayPool<byte>.Shared.Return(temp);
        }
    }

    private async Task RefreshUpstreamAsync(Uri failedUri, CancellationToken token)
    {
        await _refreshLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_upstream.Resolved != failedUri) return;
            var refreshed = await _refresh!(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var nextUri = new Uri(refreshed.Url);
            _upstream = new UpstreamState(nextUri, nextUri, refreshed.Headers, _upstream.EntityTag);
            _onUpstreamUpdated?.Invoke(nextUri, refreshed.Headers, refreshed);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter)
    {
        var milliseconds = retryAfter is { } value
            ? Math.Clamp(value.TotalMilliseconds, 300, 4000)
            : Math.Min(4000, 300 * (1 << attempt));
        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds * (0.85 + Random.Shared.NextDouble() * 0.3), 200, 4000));
    }

    private void ThrottleDown()
    {
        lock (_adaptSync)
        {
            if (_videoBudget is { } budget)
            {
                budget.Backoff(Environment.TickCount64, rejected: true);
                return;
            }
            _fastBlocks = 0;
            if (_activeThreads > 1) _activeThreads--;
        }
    }

    private void AdjustSpeed(TimeSpan elapsed, int bytes)
    {
        lock (_adaptSync)
        {
            if (_videoBudget is { } budget)
            {
                budget.Completed(Environment.TickCount64, bytes, elapsed.TotalSeconds);
                return;
            }
            if (elapsed > TimeSpan.FromSeconds(5))
            {
                _fastBlocks = 0;
                if (_activeThreads > 1) _activeThreads--;
            }
            else if (elapsed < TimeSpan.FromMilliseconds(1400))
            {
                if (++_fastBlocks >= 3 && _activeThreads < _maxThreads)
                {
                    _activeThreads++;
                    _fastBlocks = 0;
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_prefetchSync)
        {
            try { _prefetchCts.Cancel(); } catch { }
            _prefetchCts.Dispose();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
        _blocks.Clear();
        lock (_poolSync) _bufferPool.Clear();
        // An in-flight URL refresh may still release this managed gate after cancellation.
    }

    private sealed class RangeReaderStream(CloudBlockCache cache, long start, long endInclusive) : Stream
    {
        private readonly long _start = start;
        private long _position = start;
        private readonly long _endExclusive = endInclusive + 1;
        private readonly long _maxBlockIndex = endInclusive / cache._blockSize;
        private long _lastLookaheadBlock = -1;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0 || _position >= _endExclusive) return 0;

            var blockIndex = _position / cache._blockSize;
            var offsetInBlock = (int)(_position - blockIndex * cache._blockSize);
            var remainingInRange = _endExclusive - _position;
            var slice = buffer.Length > remainingInRange ? buffer[..(int)remainingInRange] : buffer;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(cache.IsDisposed, cache);
                var probe = cache.IsMetadataProbe(blockIndex);
                var block = cache.GetOrStartBlock(blockIndex, isDemand: true, offsetInBlock: offsetInBlock, probe: probe);
                if (!probe && blockIndex != _lastLookaheadBlock)
                {
                    _lastLookaheadBlock = blockIndex;
                    cache.ScheduleLookahead(blockIndex, _maxBlockIndex);
                }
                try
                {
                    var read = await block.ReadAsync(offsetInBlock, slice, cancellationToken).ConfigureAwait(false);
                    _position += read;
                    if (!probe) cache.RecordConsumption(read);
                    return read;
                }
                catch (OperationCanceledException) when (block.IsPrefetch && !cancellationToken.IsCancellationRequested && !cache.IsDisposed) { }
                catch (ObjectDisposedException) when (!cache.IsDisposed) { } // Eviction raced the read.
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _endExclusive - _start;
        public override long Position { get => _position - _start; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
