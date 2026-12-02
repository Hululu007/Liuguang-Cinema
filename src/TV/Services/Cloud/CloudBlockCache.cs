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

    private sealed class ProgressiveBlock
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
                if (_recycled || !_completed || _activeReaders > 0 || Buffer.Length != expectedLength) return false;
                _recycled = true;
                buffer = Buffer;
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

                await waiter.Task.WaitAsync(token).ConfigureAwait(false);
            }
        }
    }

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _providerGate;
    private readonly Func<CancellationToken, Task<CloudPlayResult>>? _refresh;
    private readonly Action<Uri, IReadOnlyDictionary<string, string>, CloudPlayResult?>? _onUpstreamUpdated;
    private readonly CancellationTokenSource _lifetime;
    private readonly ConcurrentDictionary<long, ProgressiveBlock> _blocks = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _adaptSync = new();
    private readonly object _prefetchSync = new();

    private CancellationTokenSource _prefetchCts;
    private long _lastDemandBlock = -1;
    private int _lastDemandOffsetInBlock;
    private int _prefetchCancellations;
    private int _inflightPrefetches;

    private Uri _originUri;
    private Uri _resolvedUri;
    private IReadOnlyDictionary<string, string> _headers;
    private EntityTagHeaderValue? _entityTag;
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
    private double _observedConsumptionBytesPerSec;
    private long _consumptionWindowStartTick;
    private long _consumptionWindowBytes;
    private int _fastBlocks;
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
        int maxCacheBytes = DefaultMaxCacheBytes)
    {
        _http = http;
        _originUri = originUri;
        _resolvedUri = resolvedUri;
        _headers = headers;
        _totalLength = totalLength;
        _contentType = contentType;
        _entityTag = entityTag;
        _blockSize = Math.Clamp(blockSize, 512 * 1024, 4 * 1024 * 1024);
        _maxBlocks = Math.Clamp(maxCacheBytes / _blockSize, 4, 128);
        _maxThreads = Math.Clamp(maxThreads, 1, 6);
        _throughput = throughput;
        _activeThreads = _maxThreads;
        _preferredConcurrency = _maxThreads;
        _providerGate = providerGate;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _refresh = refresh;
        _onUpstreamUpdated = onUpstreamUpdated;
    }

    public long TotalLength => _totalLength;
    public string ContentType => _contentType;
    public EntityTagHeaderValue? EntityTag => _entityTag;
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
        _ = Task.Run(async () =>
        {
            using (responseOwner)
            await using (initialStream)
            {
                try
                {
                    await PumpStreamIntoBlockAsync(initialStream, block, _throughput, _lifetime.Token).ConfigureAwait(false);
                    block.Complete();
                }
                catch (Exception ex)
                {
                    block.Fail(ex);
                    _blocks.TryRemove(new KeyValuePair<long, ProgressiveBlock>(blockIndex, block));
                }
            }
        });
    }

    internal bool HasCachedBlockAt(long byteOffset)
    {
        if (IsDisposed || _totalLength <= 0 || byteOffset < 0 || byteOffset >= _totalLength) return false;
        var blockIndex = byteOffset / _blockSize;
        return _blocks.TryGetValue(blockIndex, out var block) && block.Error is null;
    }

    public Stream OpenRangeStream(long start, long endInclusive, bool isPreview = false) =>
        new RangeReaderStream(this, start, endInclusive, isPreview);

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
            _prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        }
        Interlocked.Increment(ref _prefetchCancellations);
        try { oldCts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldCts.Dispose(); }
    }

    private CancellationToken CurrentPrefetchToken()
    {
        lock (_prefetchSync)
            return _prefetchCts.Token;
    }

    private ProgressiveBlock GetOrStartBlock(long blockIndex, bool isDemand, int offsetInBlock = 0, bool isPreview = false)
    {
        if (isDemand) NotifyDemandBlock(blockIndex, offsetInBlock);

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
            EvictIfNeeded(blockIndex);
            var fetchToken = isDemand || isPreview ? _lifetime.Token : CurrentPrefetchToken();
            _ = FetchBlockAsync(blockIndex, created, isDemand, fetchToken);
        }
        else
        {
            ReturnUnusedBuffer(created.Buffer);
        }
        return actual;
    }

    private void ScheduleLookahead(long currentBlockIndex, long maxBlockIndex)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var targetSec = Volatile.Read(ref _targetBufferSeconds);
        var bitrate = EstimatedBitrateBytesPerSec;
        var effectiveBitrate = bitrate > 0 ? Math.Clamp(bitrate, 250_000, 15_000_000) : 1_500_000;
        var targetBlocks = (int)Math.Ceiling(targetSec * effectiveBitrate / _blockSize);
        var lookahead = Math.Clamp(targetBlocks, 2, Math.Min(16, _maxBlocks / 2));

        // On weak/jittery links preferredConcurrency=1 ensures sequential N+1 priority without TCP self-contention.
        var prefetchLimit = Math.Clamp(Math.Min(Volatile.Read(ref _activeThreads), Volatile.Read(ref _preferredConcurrency)), 1, _maxThreads);
        var inflight = Volatile.Read(ref _inflightPrefetches);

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
        var lastBlockIndex = (_totalLength - 1) / _blockSize;
        var candidates = _blocks.Values
            .Where(b => b.IsCompleted
                && b.BlockIndex != protectedBlockIndex
                && b.BlockIndex != 0
                && b.BlockIndex != lastBlockIndex
                && (b.BlockIndex < protectedBlockIndex || b.BlockIndex > protectedBlockIndex + 16))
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
            await _providerGate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var maxAttempts = isDemand ? 4 : 3;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    var currentUri = _resolvedUri;
                    var currentHeaders = _headers;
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
                    if (_entityTag is { IsWeak: false })
                        request.Headers.IfRange = new RangeConditionHeaderValue(_entityTag);

                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerDeadline.Token).ConfigureAwait(false);
                    _throughput?.RecordLatency(sw.Elapsed);

                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    {
                        if (Uri.TryCreate(currentUri, location, out var nextUri) && nextUri.Scheme is "http" or "https" && nextUri.UserInfo.Length == 0)
                        {
                            var scoped = MediaRequestHeaders.ForTarget(currentHeaders, _originUri, nextUri);
                            _resolvedUri = nextUri;
                            _headers = scoped;
                            _onUpstreamUpdated?.Invoke(nextUri, scoped, null);
                            continue;
                        }
                    }

                    if (_refresh is not null && (int)response.StatusCode is 401 or 403 or 412)
                    {
                        await RefreshUpstreamAsync(currentUri, token).ConfigureAwait(false);
                        continue;
                    }

                    if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    {
                        ThrottleDown();
                        await Task.Delay(RetryDelay(attempt, response.Headers.RetryAfter?.Delta), token).ConfigureAwait(false);
                        continue;
                    }

                    response.EnsureSuccessStatusCode();
                    var cr = response.Content.Headers.ContentRange;
                    var expectedSlice = block.ExpectedLength - offset;
                    if (response.StatusCode != HttpStatusCode.PartialContent || cr is not { Unit: "bytes" } ||
                        cr.From != blockStart + offset || cr.To != blockEnd || cr.Length != _totalLength ||
                        response.Content.Headers.ContentLength is { } cl && cl != expectedSlice)
                        throw new InvalidDataException("网盘服务器返回了不一致的分块范围。");

                    await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await PumpStreamIntoBlockAsync(stream, block, _throughput, token).ConfigureAwait(false);
                    AdjustSpeed(sw.Elapsed);
                    block.Complete();
                    return;
                }
                catch (Exception ex) when (attempt + 1 < maxAttempts && !token.IsCancellationRequested &&
                    ex is IOException or HttpRequestException or OperationCanceledException)
                {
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
            if (acquired) _providerGate.Release();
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

    private static async Task PumpStreamIntoBlockAsync(Stream source, ProgressiveBlock block, NetworkThroughputMeter? throughput, CancellationToken token)
    {
        var temp = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        long windowBytes = 0;
        var windowStarted = Stopwatch.GetTimestamp();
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
            System.Buffers.ArrayPool<byte>.Shared.Return(temp);
        }
    }

    private async Task RefreshUpstreamAsync(Uri failedUri, CancellationToken token)
    {
        await _refreshLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_resolvedUri != failedUri) return;
            var refreshed = await _refresh!(token).ConfigureAwait(false);
            var nextUri = new Uri(refreshed.Url);
            _originUri = nextUri;
            _resolvedUri = nextUri;
            _headers = refreshed.Headers;
            _entityTag = null;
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
            _fastBlocks = 0;
            if (_activeThreads > 1) _activeThreads--;
        }
    }

    private void AdjustSpeed(TimeSpan elapsed)
    {
        lock (_adaptSync)
        {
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
        _refreshLock.Dispose();
    }

    private sealed class RangeReaderStream(CloudBlockCache cache, long start, long endInclusive, bool isPreview = false) : Stream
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

            // Preview thumbnail probes must not shift demand cursor or cancel main playback lookahead.
            var block = cache.GetOrStartBlock(blockIndex, isDemand: !isPreview, offsetInBlock: offsetInBlock, isPreview: isPreview);

            if (!isPreview && blockIndex != _lastLookaheadBlock)
            {
                _lastLookaheadBlock = blockIndex;
                cache.ScheduleLookahead(blockIndex, _maxBlockIndex);
            }

            try
            {
                var read = await block.ReadAsync(offsetInBlock, slice, cancellationToken).ConfigureAwait(false);
                _position += read;
                if (!isPreview) cache.RecordConsumption(read);
                return read;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && block.IsPrefetch)
            {
                // The block was a speculative prefetch cancelled by a concurrent seek; retry cleanly as a demand block
                block = cache.GetOrStartBlock(blockIndex, isDemand: !isPreview, offsetInBlock: offsetInBlock, isPreview: isPreview);
                var read = await block.ReadAsync(offsetInBlock, slice, cancellationToken).ConfigureAwait(false);
                _position += read;
                if (!isPreview) cache.RecordConsumption(read);
                return read;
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
