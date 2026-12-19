using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using TV.Models;
using TV.Services.Http;
using TV.Services.Playback;

namespace TV.Services.Cloud;

internal readonly record struct ProxyPlaybackTelemetry(
    double BytesPerSecond,
    double Stability,
    double BufferedSeconds,
    double AverageRttMs = 0,
    double StreamBitrateBytesPerSec = 0,
    bool ThroughputStale = false);

public sealed partial class CloudMediaProxy : IDisposable
{
    private sealed class CleanupState
    {
        public HlsCleanupReport? Report;
        public HlsVodTimeline? Timeline;
        private string? _owner;
        private bool _multiple;

        public void PublishTimeline(string owner, HlsVodTimeline timeline)
        {
            // Sibling playlists (audio, video, quality variants) share this state.
            // A manual skip must not come from a different rendition.
            lock (this)
            {
                _owner ??= owner;
                _multiple |= _owner != owner;
                Volatile.Write(ref Timeline, timeline.ForPlayback(Timeline, _multiple));
            }
        }
    }

    private sealed record CachedCleanup(Uri Origin, string Original, HlsCleanupResult Result, HlsRepeat[]? Repeats);

    // A lookahead transfer, a preview and an actual player GET may refer to
    // the same segment. Only the last one can hold up the demuxer's seek.
    private sealed class VodRead : IDisposable
    {
        private readonly Session _owner;
        private long _progress = Environment.TickCount64;
        internal readonly long Index;
        internal readonly CancellationToken Token;
        internal VodRead(Session owner, long index, CancellationToken token)
        {
            _owner = owner;
            Index = index;
            Token = token;
            lock (owner.Sync)
                if (index == owner.LastRequestedSegmentIndex && owner.HlsPrefetchCts?.Token == token)
                    Volatile.Write(ref owner.Reading, this);
        }

        internal bool IsStalled(bool preparing) =>
            Environment.TickCount64 - Volatile.Read(ref _progress) >= (preparing ? 320 : 1200);
        internal void Progress() => Volatile.Write(ref _progress, Environment.TickCount64);
        private TaskCompletionSource? _released;
        internal Task WatchRelease()
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = Interlocked.CompareExchange(ref _released, signal, null) ?? signal;
            if (!ReferenceEquals(Volatile.Read(ref _owner.Reading), this)) release.TrySetResult();
            return release.Task;
        }

        public void Dispose()
        {
            Interlocked.CompareExchange(ref _owner.Reading, null, this);
            Volatile.Read(ref _released)?.TrySetResult();
        }
    }

    private sealed class Session
    {
        public Session(CloudPlayResult result, CloudProviderKind? provider, int threads, int chunkSize, DateTimeOffset expiresAt,
            string? manifest, Func<CancellationToken, Task<CloudPlayResult>>? refresh, CleanupState cleanup)
        {
            Result = result;
            Provider = provider;
            Threads = threads;
            ChunkSize = chunkSize;
            ExpiresAt = expiresAt;
            Manifest = manifest;
            Refresh = refresh;
            Cleanup = cleanup;
        }

        public CloudPlayResult Result { get; set; }
        public string? Id { get; init; }
        public int OpeningFailure;
        public CloudProviderKind? Provider { get; }
        public int Threads { get; }
        public int ChunkSize { get; }
        public DateTimeOffset ExpiresAt { get; set; }
        public string? Manifest { get; }
        public Func<CancellationToken, Task<CloudPlayResult>>? Refresh { get; }
        public CleanupState Cleanup { get; }
        public CachedCleanup? CleanedPlaylist;
        public ConcurrentDictionary<string, Lazy<string>> Resources { get; } = new(StringComparer.Ordinal);
        public Uri? ResolvedUri { get; set; }
        public IReadOnlyDictionary<string, string>? ResolvedHeaders { get; set; }
        public CloudBlockCache? BlockCache { get; set; }
        public CancellationTokenSource? SplitPrime { get; set; }
        public List<CloudBlockCache>? RetiredCaches { get; set; }
        public HlsSegmentLink[]? NextSegments { get; set; }
        public HlsSegmentLink[]? AllSegments { get; set; }
        public string? PlaylistOwnerId { get; set; }
        public bool PreserveTimeline { get; init; }
        public bool IsDashBase { get; init; }
        public bool IsLive { get; set; }
        public HlsTransportClock.Segment? TransportTiming { get; init; }
        public long SegmentIndex { get; set; } = -1;
        public long LastRequestedSegmentIndex { get; set; } = -1;
        internal long OpeningMediaSequence = -1;
        public HashSet<string>? CurrentLiveResourceKeys { get; set; }
        public HashSet<string>? PreviousLiveResourceKeys { get; set; }
        public CancellationTokenSource? HlsPrefetchCts { get; set; }
        public SeekPrefetch? Destination;
        public long SeekTicket;
        public VodRead? Reading;
        public bool Released { get; set; }
        public int InflightPrefetches;
        public readonly object Sync = new();
    }

    private sealed record HlsSegmentLink(string Id, double DurationSeconds, long SegmentIndex);

    private sealed class SegmentDownload(string ownerId, long segmentIndex, double durationSeconds, bool isLive)
    {
        internal string OwnerId { get; } = ownerId;
        internal long SegmentIndex { get; } = segmentIndex;
        internal double DurationSeconds { get; } = durationSeconds;
        internal bool IsLive { get; } = isLive;
        internal ProgressiveSegmentBuffer Buffer { get; } = new();
        internal Uri? FinalUri { get; set; }
        internal long ReservedBytes;
        internal long CreatedAtTick { get; } = Environment.TickCount64;
    }

    private const long MaxHlsSegmentCacheBytes = 256L * 1024 * 1024;
    private const long MaxOwnerHlsSegmentCacheBytes = 128L * 1024 * 1024;
    private const long MaxLiveHlsSegmentCacheBytes = 64L * 1024 * 1024;
    private const int MaxLiveLookaheadSegments = 2;
    private const int MaxVodLookaheadSegments = 16;
    private const int MaxProxySessions = 16384;
    private const int MaxRetiredBlockCaches = 4;
    private const int MaxRequestHeaderBytes = 32 * 1024;
    private const long PreviewMaxCachedPrefixBytes = 2L * 1024 * 1024;

    private long _dynamicMaxGlobalCacheBytes = MaxHlsSegmentCacheBytes;
    private long _dynamicMaxOwnerCacheBytes = MaxOwnerHlsSegmentCacheBytes;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<CloudProviderKind, SemaphoreSlim> _gates = new();
    private readonly SemaphoreSlim _mediaRangeGate = new(10);
    private readonly SemaphoreSlim _hlsPrefetchGate = new(4);
    private readonly SemaphoreSlim _previewGate = new(2, 2);
    private readonly SemaphoreSlim _connections = new(64);
    private readonly ConcurrentDictionary<string, SegmentDownload> _segmentPrefetches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _segmentOwnerBytes = new(StringComparer.Ordinal);
    private readonly object _segmentBudgetSync = new();
    private readonly NetworkThroughputMeter _throughput = new();
    private long _segmentCacheBytes;
    private double _targetBufferSeconds = 12;
    private int _recommendedConcurrency = 2;
    private double _streamBitrateHintBytesPerSec;
    private double _observedHlsBitrateBytesPerSec;
    private string? _activeHlsOwner;
    private CloudBlockCache? _activeBlockCache;
    private readonly CancellationTokenSource _cts = new();
    private readonly HttpClient _http;
    private readonly HttpClient _publicHttp;
    private readonly Func<bool> _cleanHls;
    private readonly Func<bool> _smartPrefetch;
    private long _nextSweepAt;
    private readonly string _authority;

    public CloudMediaProxy(DnsResolverService? dns = null, Func<bool>? cleanHls = null, Func<bool>? smartPrefetch = null)
    {
        _cleanHls = cleanHls ?? (() => true);
        _smartPrefetch = smartPrefetch ?? (() => true);
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(6),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            MaxConnectionsPerServer = 12,
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseCookies = false
        };
        if (dns is not null) handler.ConnectCallback = dns.ConnectAsync;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _publicHttp = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(6),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            MaxConnectionsPerServer = 12,
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false, // PublicHttpRoute selects the system proxy after validation.
            ConnectCallback = SourceHttpClient.ConnectPublicAsync
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _listener.Start();
        _authority = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        BaseUrl = $"http://{_authority}/";
        _ = AcceptLoopAsync();
    }

    public string BaseUrl { get; }

    internal bool OwnsAddress(Uri address) => address.Scheme == "http" && address.UserInfo.Length == 0 &&
        address.Authority == _authority && address.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal) &&
        _sessions.ContainsKey(address.AbsolutePath[7..].Split('/', 2)[0].Split('.', 2)[0]);
    internal bool CanShareMedia(Uri root, Uri address)
    {
        // CleanupState is unique per registration and inherited by that playlist's children.
        // Merely owning the listener is not proof that two URLs belong to the same title.
        Session? Eligible(Uri value)
        {
            if (!OwnsAddress(value) || value.Fragment.Length > 0 || value.Query.Length > 0 ||
                value.AbsolutePath.AsSpan(7).Contains('/')) return null;
            var id = value.AbsolutePath[7..].Split('.', 2)[0];
            if (!_sessions.TryGetValue(id, out var entry) || entry.Provider != null || entry.Refresh != null ||
                entry.IsDashBase || entry.Released || MediaRequestHeaders.MayContainCredentials(entry.Result.Headers) ||
                !Uri.TryCreate(entry.Result.Url, UriKind.Absolute, out var source) || !SourceHttpClient.IsPublicHttpAddress(source))
                return null;
            return entry;
        }
        return Eligible(root) is { } parent && (root == address ||
            Eligible(address) is { } child && ReferenceEquals(parent.Cleanup, child.Cleanup));
    }

    public event EventHandler<CloudProviderKind>? AuthenticationRequired;

    internal void ResetPlaybackTelemetry()
    {
        _throughput.Reset();
        Volatile.Write(ref _observedHlsBitrateBytesPerSec, 0);
        Volatile.Write(ref _streamBitrateHintBytesPerSec, 0);
    }

    private CloudBlockCache? MediaCache(string? address)
    {
        if (address == null) return Volatile.Read(ref _activeBlockCache);
        if (!address.StartsWith(BaseUrl, StringComparison.Ordinal) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || !OwnsAddress(uri) ||
            uri.AbsolutePath.AsSpan(7).Contains('/')) return null;
        var id = uri.AbsolutePath[7..].Split('.', 2)[0];
        return _sessions.TryGetValue(id, out var session) &&
            !session.Released && !session.IsLive && !session.IsDashBase && session.PlaylistOwnerId == null
            ? session.BlockCache : null;
    }

    internal ProxyPlaybackTelemetry GetPlaybackTelemetry(string? address = null, long durationMs = 0)
    {
        var throughput = _throughput.Snapshot();
        var primary = MediaCache(address);
        var owner = primary is { IsDisposed: false } && address != null ? null : Volatile.Read(ref _activeHlsOwner);
        double buffered = 0;
        double streamRate = Volatile.Read(ref _streamBitrateHintBytesPerSec);

        if (!string.IsNullOrEmpty(owner))
        {
            var lastRequested = _sessions.TryGetValue(owner, out var ownerSession)
                ? ownerSession.LastRequestedSegmentIndex : -1L;
            var ownerSegments = new List<SegmentDownload>();
            foreach (var entry in _segmentPrefetches.Values)
            {
                if (entry.OwnerId != owner || entry.Buffer.Error is not null) continue;
                if (lastRequested >= 0 && entry.SegmentIndex < lastRequested) continue;
                ownerSegments.Add(entry);
            }
            ownerSegments.Sort(static (a, b) => a.SegmentIndex.CompareTo(b.SegmentIndex));
            long expectedNext = -1;
            foreach (var entry in ownerSegments)
            {
                if (expectedNext < 0)
                {
                    // Allow starting from current segment or immediate next segment (current may already be popped).
                    if (lastRequested >= 0 && entry.SegmentIndex > lastRequested + 1) break;
                    expectedNext = entry.SegmentIndex + 1;
                }
                else
                {
                    if (entry.SegmentIndex > expectedNext) break;
                    expectedNext = Math.Max(expectedNext, entry.SegmentIndex + 1);
                }
                if (entry.Buffer.IsCompleted)
                {
                    buffered += entry.DurationSeconds;
                }
                else if (entry.Buffer.ContentLength > 0 && entry.Buffer.Length > 0)
                {
                    // Count real fractional in-progress download progress so weak-network telemetry stays accurate.
                    buffered += entry.DurationSeconds * Math.Clamp((double)entry.Buffer.Length / entry.Buffer.ContentLength, 0, 0.95);
                }
                // Later segments are unreachable until this hole has been filled.
                if (!entry.Buffer.IsCompleted) break;
            }
            var hlsRate = Volatile.Read(ref _observedHlsBitrateBytesPerSec);
            if (hlsRate > 0) streamRate = hlsRate;
        }

        if (buffered <= 0.01 && primary is { IsDisposed: false } blockCache)
        {
            if (address != null) blockCache.SetMediaDuration(durationMs);
            if (blockCache.VideoThroughput is { BytesPerSecond: > 0 } video)
                throughput = video with { AverageRttMs = throughput.AverageRttMs };
            buffered = blockCache.GetBufferedSeconds(streamRate);
            var blockRate = blockCache.EstimatedBitrateBytesPerSec;
            if (blockRate > 0) streamRate = blockRate;
        }

        return new(throughput.BytesPerSecond, throughput.Stability, buffered, throughput.AverageRttMs, streamRate, throughput.IsStale);
    }

    internal void SetTargetBufferSeconds(double seconds) =>
        SetAdaptiveProfile(seconds, Volatile.Read(ref _recommendedConcurrency), Volatile.Read(ref _streamBitrateHintBytesPerSec));

    internal void SetAdaptiveProfile(double targetBufferSeconds, int recommendedConcurrency, double streamBitrateBytesPerSec = 0, string? address = null)
    {
        var clampedBuffer = double.IsFinite(targetBufferSeconds) ? Math.Clamp(targetBufferSeconds, 6, 36) : 12;
        var clampedConc = Math.Clamp(recommendedConcurrency, 1, 4);
        Volatile.Write(ref _targetBufferSeconds, clampedBuffer);
        Volatile.Write(ref _recommendedConcurrency, clampedConc);
        if (address != null)
        {
            // A secondary audio track, cast, new quality prewarm or old title must
            // never inherit this file's bandwidth hint.
            MediaCache(address)?.SetAdaptiveProfile(clampedBuffer, clampedConc, streamBitrateBytesPerSec);
            return;
        }
        if (double.IsFinite(streamBitrateBytesPerSec) && streamBitrateBytesPerSec > 0)
            Volatile.Write(ref _streamBitrateHintBytesPerSec, streamBitrateBytesPerSec);
        foreach (var session in _sessions.Values)
        {
            if (session.BlockCache is { IsDisposed: false } cache)
                cache.SetAdaptiveProfile(clampedBuffer, clampedConc, streamBitrateBytesPerSec);
        }
    }

    internal void ApplyMemoryBudget(long globalMaxBytes, long ownerMaxBytes)
    {
        var global = Math.Clamp(globalMaxBytes, 32L * 1024 * 1024, MaxHlsSegmentCacheBytes);
        var owner = Math.Clamp(ownerMaxBytes, 24L * 1024 * 1024, global);
        Volatile.Write(ref _dynamicMaxGlobalCacheBytes, global);
        Volatile.Write(ref _dynamicMaxOwnerCacheBytes, owner);

        foreach (var session in _sessions.Values)
        {
            if (session.BlockCache is { IsDisposed: false } cache)
            {
                var isAudio = cache.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
                cache.SetMaxBytes(isAudio ? Math.Min(owner, CloudBlockCache.DefaultAudioMaxCacheBytes) : owner);
            }
        }
        var activeOwner = Volatile.Read(ref _activeHlsOwner);
        if (!string.IsNullOrEmpty(activeOwner)) TrimSegmentCache(activeOwner);
    }

    internal (long Bytes, int Items, IReadOnlyList<(string Name, string Detail, long Bytes)> Entries) GetMemoryCacheStats()
    {
        var entries = new List<(string Name, string Detail, long Bytes)>();
        long totalBytes = 0;

        foreach (var pair in _segmentPrefetches)
        {
            var seg = pair.Value;
            var len = seg.Buffer.Length;
            if (len <= 0) continue;
            totalBytes += len;
            entries.Add(($"HLS 预取分片 #{seg.SegmentIndex + 1}", $"会话 {seg.OwnerId} · 时长 {seg.DurationSeconds:0.#}s", len));
        }

        foreach (var session in _sessions.Values)
        {
            if (session.BlockCache is { IsDisposed: false } cache)
            {
                var bytes = cache.GetCachedBytes();
                var blocks = cache.GetCachedBlockCount();
                if (bytes <= 0) continue;
                totalBytes += bytes;
                var kind = cache.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? "音频流块缓存" : "视频流块缓存";
                entries.Add(($"{kind} ({blocks} 块)", $"{cache.ContentType} · 总长 {Maintenance.CleanupCategory.FormatSize(cache.TotalLength)}", bytes));
            }
        }

        return (totalBytes, entries.Count, entries);
    }

    internal (long FreedBytes, int ClearedItems) ClearMemoryCaches()
    {
        long freed = 0;
        var cleared = 0;
        foreach (var id in _segmentPrefetches.Keys.ToArray())
        {
            if (_segmentPrefetches.TryGetValue(id, out var entry))
            {
                var len = entry.Buffer.Length;
                ReleaseSegmentEntry(id);
                freed += len;
                cleared++;
            }
        }
        foreach (var session in _sessions.Values)
        {
            if (session.BlockCache is { IsDisposed: false } cache)
            {
                var (bytes, blocks) = cache.ClearCachedBlocks();
                freed += bytes;
                cleared += blocks;
            }
        }
        return (freed, cleared);
    }

    // Only prime the two selected local range sessions. Never walk a manifest,
    // refresh a drive login or use an address owned by a different listener.
    internal async Task PrimeSplitStartAsync(string video, Uri audio, CancellationToken token, long videoBitsPerSecond = 0)
    {
        Session? Candidate(Uri value)
        {
            if (!value.IsAbsoluteUri || !OwnsAddress(value) || value.Query.Length != 0 || value.Fragment.Length != 0 ||
                value.AbsolutePath.AsSpan(7).Contains('/')) return null;
            var id = value.AbsolutePath[7..].Split('.', 2)[0];
            return _sessions.TryGetValue(id, out var item) &&
                item is { Released: false, IsLive: false, IsDashBase: false, PlaylistOwnerId: null,
                    Manifest: null, Provider: null, Refresh: null, Result.UseBoundedRanges: true } &&
                PlanBlockFetch(item, null) is not null ? item : null;
        }
        token.ThrowIfCancellationRequested();
        if (!_smartPrefetch() || !Uri.TryCreate(video, UriKind.Absolute, out var uri) || Candidate(uri) is not { } primary ||
            Candidate(audio) is not { } companion || primary == companion) return;
        await Task.WhenAll(Prime(primary, video, true), Prime(companion, audio.AbsoluteUri, false)).ConfigureAwait(false);

        async Task Prime(Session item, string address, bool lookAhead)
        {
            CancellationTokenSource owner;
            CancellationToken current;
            lock (item.Sync)
            {
                if (item.Released || item.SplitPrime != null || token.IsCancellationRequested) return;
                if (item.BlockCache != null && (!lookAhead || videoBitsPerSecond < 20_000_000)) return;
                owner = CancellationTokenSource.CreateLinkedTokenSource(token, _cts.Token);
                current = owner.Token;
                item.SplitPrime = owner;
            }
            try
            {
                await PrewarmAddressAsync(address, 0, 0, current).ConfigureAwait(false);
                // A metadata probe may already own the first block. Reuse it and
                // overlap the next one or two with renderer/audio startup.
                if (lookAhead && !current.IsCancellationRequested && _smartPrefetch())
                    item.BlockCache?.PrewarmVideoStart(videoBitsPerSecond);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or
                HttpRequestException or IOException or InvalidDataException or FormatException)
            {
                Diagnostics.Log($"首段预读跳过 ({ex.GetType().Name})");
            }
            finally
            {
                lock (item.Sync)
                {
                    // ReleaseSession takes ownership when the user changes title.
                    if (item.SplitPrime == owner)
                    {
                        item.SplitPrime = null;
                        owner.Dispose();
                    }
                }
            }
        }
    }
    internal async Task PrewarmAddressAsync(string? address, long startPositionMs, long durationMs, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Authority != _authority)
            return;
        var id = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('.', 2)[0];
        if (string.IsNullOrEmpty(id) || !_sessions.TryGetValue(id, out var session)) return;

        try
        {
            // Case 1: Pre-warm HLS VOD playlist & target timestamp segment into RAM before switching players.
            if (session.Manifest is { } master && !DashManifest.IsPlaylist(session.Result.Url, session.Result.ContentType))
            {
                var rewritten = RewritePlaylist(master, new Uri(session.Result.Url), session, out _, skipColdStart: true);
                if (session.AllSegments is { Length: > 0 } allSegs)
                {
                    await PrewarmHlsSegmentAtAsync(id, session, allSegs, startPositionMs, token).ConfigureAwait(false);
                    return;
                }
                // Follow single-variant master playlist down to its media playlist to pre-warm the exact target segment.
                var childUrl = rewritten.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith(BaseUrl, StringComparison.Ordinal) && l.Contains(".m3u8", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(childUrl) && !string.Equals(childUrl, address, StringComparison.Ordinal))
                    await PrewarmAddressAsync(childUrl, startPositionMs, durationMs, token).ConfigureAwait(false);
                return;
            }
            if (HlsManifest.IsPlaylist(session.Result.Url, session.Result.ContentType) && !session.IsLive)
            {
                var origin = new Uri(session.Result.Url);
                var upstream = await SendUpstreamAsync(HttpMethod.Get, origin, session.ResolvedUri ?? origin,
                    session.ResolvedHeaders ?? session.Result.Headers, null, null, token: token).ConfigureAwait(false);
                using var response = upstream.Response;
                if (response.IsSuccessStatusCode)
                {
                    await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, token).ConfigureAwait(false);
                    var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    if (HlsManifest.IsManifest(text))
                    {
                        _ = RewritePlaylist(text, upstream.FinalUri, session, out _, skipColdStart: true);
                        if (session.AllSegments is { Length: > 0 } allSegs)
                            await PrewarmHlsSegmentAtAsync(id, session, allSegs, startPositionMs, token).ConfigureAwait(false);
                    }
                }
                return;
            }

            // Case 2: Pre-warm rangeable CloudBlockCache (Bilibili DASH / Cloud Drive) initial block + target offset block.
            if (session.BlockCache is { IsDisposed: false } existingCache)
            {
                if (startPositionMs > 0 && durationMs > 0 && existingCache.TotalLength > existingCache.BlockSize)
                {
                    var approxOffset = (long)(existingCache.TotalLength * Math.Clamp((double)startPositionMs / durationMs, 0, 0.98));
                    existingCache.PrewarmOffset(approxOffset);
                }
                return;
            }
            if (PlanBlockFetch(session, null) is { } planned)
            {
                var origin = new Uri(session.Result.Url);
                var upstream = await SendUpstreamAsync(HttpMethod.Get, origin, session.ResolvedUri ?? origin,
                    session.ResolvedHeaders ?? session.Result.Headers, planned.InitialRange, null, token: token).ConfigureAwait(false);
                var response = upstream.Response;
                var keepResponse = false;
                try
                {
                    if (AcceptInitialRange(response, planned) && response.Content.Headers.ContentRange is { Length: { } totalLen } received && totalLen > planned.BlockSize)
                    {
                        var contentType = ResolveContentType(response, session.Result.ContentType);
                        var cache = EnsureBlockCache(session, origin, upstream.FinalUri, upstream.Headers, totalLen, contentType, response.Headers.ETag, planned.BlockSize);
                        session.ResolvedUri = upstream.FinalUri;
                        session.ResolvedHeaders = upstream.Headers;
                        var expectedBlockLen = (int)Math.Min(cache.BlockSize, totalLen);
                        if (received.From == 0 && received.To == expectedBlockLen - 1)
                        {
                            var initialStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                            cache.SeedFromStream(0, initialStream, expectedBlockLen, response);
                            keepResponse = true;
                        }
                        if (startPositionMs > 0 && durationMs > 0 && totalLen > cache.BlockSize * 2L)
                        {
                            var approxOffset = (long)(totalLen * Math.Clamp((double)startPositionMs / durationMs, 0, 0.98));
                            cache.PrewarmOffset(approxOffset);
                        }
                    }
                }
                finally
                {
                    if (!keepResponse) response.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            Diagnostics.Log($"无缝切流预热跳过: {ex.GetType().Name}");
        }
    }

    // Probe through a separate reader on the same in-flight download as the
    // player. Cancellation stops only the probe. Releasing the owner stops I/O.
    internal async Task<(Uri Origin, byte[] Prefix)?> ReadHlsStartAsync(string address, CancellationToken token)
    {
        if (!_smartPrefetch() || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || !OwnsAddress(uri))
            return null;
        var id = uri.AbsolutePath[7..].Split('.', 2)[0];
        if (!_sessions.TryGetValue(id, out var session) || session.IsLive || session.Manifest == null ||
            session.Result.UnwrapPngHlsSegments) return null;
        token.ThrowIfCancellationRequested();
        _ = RewritePlaylist(session.Manifest, new Uri(session.Result.Url), session, out _, skipColdStart: true);
        if (session.AllSegments is not { Length: > 0 } segments) return null;
        await PrewarmHlsSegmentAtAsync(id, session, segments, 0, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!_segmentPrefetches.TryGetValue(segments[0].Id, out var active) || active.OwnerId != id ||
            active.FinalUri is not { } origin || active.Buffer.Error != null) return null;
        await using var reader = active.Buffer.OpenStream();
        var prefix = new byte[64 * 1024];
        var size = await reader.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, cancellationToken: token)
            .ConfigureAwait(false);
        if (size == 0) return null;
        return (origin, size == prefix.Length ? prefix : prefix[..size]);
    }

    // Native Stop joins the input thread. Wake a blocked request before
    // joining it, but leave the registration intact for same-source retries.
    internal void CancelVodReads(string address)
    {
        if (GetHlsState(address) is not { } cleanup ||
            Volatile.Read(ref _activeHlsOwner) is not { } owner ||
            !_sessions.TryGetValue(owner, out var playlist) || playlist.IsLive ||
            !ReferenceEquals(cleanup, playlist.Cleanup)) return;
        CancellationTokenSource? previous;
        SeekPrefetch? planned;
        lock (playlist.Sync)
        {
            if (playlist.Released) return;
            Interlocked.Increment(ref playlist.SeekTicket);
            previous = playlist.HlsPrefetchCts;
            playlist.HlsPrefetchCts = null;
            planned = playlist.Destination;
            playlist.Destination = null;
            playlist.LastRequestedSegmentIndex = -1;
        }
        if (previous != null) _ = FinishCancelAsync(previous);
        if (planned != null) _ = FinishCancelAsync(planned.Lifetime);
    }

    private static async Task FinishCancelAsync(CancellationTokenSource owner)
    {
        try { using (owner) await owner.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) { Diagnostics.Log($"预读取消失败 ({ex.GetType().Name})"); }
    }

    // A native HLS demux can wait for the end of its current GET before
    // asking for the destination. Only unblock that old read when the media,
    // playlist generation and user intent still match after a short grace.
    internal Task? NotifyVodSeek(string address, long beforeMs, long targetMs, VodSeekPhase phase)
    {
        if (Volatile.Read(ref _activeHlsOwner) is not { } owner ||
            !_sessions.TryGetValue(owner, out var playlist) || playlist.IsLive ||
            !ReferenceEquals(GetHlsState(address), playlist.Cleanup) ||
            playlist.AllSegments is not { Length: > 1 } segments) return null;
        // Even a nearby correction supersedes a pending long jump. Reuse
        // the paused target on resume, without restarting a healthy transfer.
        bool preparing = phase == VodSeekPhase.Draining;
        bool distant = Math.Abs(beforeMs - targetMs) >= 4500;
        var target = distant ? SegmentAt(segments, targetMs) : segments[0];
        Task? existing = null;
        CancellationToken current;
        SeekPrefetch? previous;
        long ticket;
        lock (playlist.Sync)
        {
            if (playlist.Released || playlist.HlsPrefetchCts == null) return null;
            ticket = Interlocked.Increment(ref playlist.SeekTicket);
            previous = playlist.Destination;
            if (distant && !preparing && previous != null && previous.Index == target.SegmentIndex &&
                !previous.Lifetime.IsCancellationRequested && _segmentPrefetches.ContainsKey(target.Id))
            {
                existing = previous.Admitted.Task;
                previous = null;
            }
            else playlist.Destination = null;
            current = playlist.HlsPrefetchCts.Token;
        }
        if (previous != null) _ = FinishCancelAsync(previous.Lifetime);
        if (!distant) return null;
        var read = Volatile.Read(ref playlist.Reading);
        if (preparing && read?.IsStalled(true) != true) return null;
        if (!_sessions.TryGetValue(target.Id, out var part) || part.Result.UnwrapPngHlsSegments) return null;
        var released = preparing ? read!.WatchRelease() : null;
        var admitted = preparing ? null : existing ?? WarmSeek(owner, playlist, target, part, ticket, current);
        if (phase == VodSeekPhase.PausedTarget) return admitted;
        _ = ReleaseStaleReadAsync(owner, playlist, segments, target, ticket, preparing, read, current);
        // Preparation runs synchronously up to the cancellation. A newer ticket
        // or an already advanced stream must not add latency to ordinary seeks.
        return preparing ? (current.IsCancellationRequested ? released : null) : admitted;
    }

    private async Task ReleaseStaleReadAsync(string owner, Session playlist, HlsSegmentLink[] segments,
        HlsSegmentLink target, long ticket, bool preparing, VodRead? observed, CancellationToken current)
    {
        try
        {
            if (!preparing)
            {
                // Cutting a healthy transport stream makes VLC ask for still
                // more old packets to reach its minimum buffer. Wait for a
                // genuine stall, but also watch the next in-flight request.
                // Once the old reference clock has been reset, interrupting a
                // slow but healthy read can also flush valid decoding state.
                for (var sample = 0; sample < 13; sample++)
                {
                    await Task.Delay(sample == 0 ? 900 : 110, current).ConfigureAwait(false);
                    if (Volatile.Read(ref playlist.SeekTicket) != ticket) return;
                    if (Volatile.Read(ref playlist.Reading)?.IsStalled(false) == true) break;
                }
            }
            CancellationTokenSource obsolete;
            lock (playlist.Sync)
            {
                var last = playlist.LastRequestedSegmentIndex;
                var reading = Volatile.Read(ref playlist.Reading);
                if (reading == null || reading.Index != last || reading.Token != current ||
                    !reading.IsStalled(preparing) || preparing && !ReferenceEquals(reading, observed)) return;
                if (playlist.Released || current.IsCancellationRequested || playlist.HlsPrefetchCts is not { } prior ||
                    prior.Token != current || ticket != Volatile.Read(ref playlist.SeekTicket) ||
                    Volatile.Read(ref _activeHlsOwner) != owner || playlist.AllSegments != segments ||
                    last < 0 || Math.Abs(last - target.SegmentIndex) <= 3) return;
                obsolete = prior;
                playlist.HlsPrefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
#if WINUI_PLAYBACK_QA
                Diagnostics.Log($"QA HLS interrupted from={last} to={target.SegmentIndex}");
#endif
            }
            // Never synchronously run cancellation callbacks under the session lock.
            await FinishCancelAsync(obsolete).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { Diagnostics.Log($"HLS 定位预取失败 ({ex.GetType().Name})"); }
    }

    // Native adaptive input can request more of the old timeline before its
    // seek actually reaches us. Give the destination its own cancellation
    // scope, and adopt it only when the native player asks for that segment.
    private sealed record SeekPrefetch(long Index, CancellationTokenSource Lifetime)
    {
        internal readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private Task? WarmSeek(string owner, Session playlist, HlsSegmentLink target, Session part,
        long ticket, CancellationToken current)
    {
        if (!_smartPrefetch()) return null;
        SeekPrefetch planned;
        SegmentDownload entry;
        CancellationToken token;
        lock (playlist.Sync)
        {
            if (playlist.Released || current.IsCancellationRequested || playlist.HlsPrefetchCts?.Token != current ||
                Volatile.Read(ref _activeHlsOwner) != owner || playlist.SeekTicket != ticket ||
                playlist.LastRequestedSegmentIndex < 0 || playlist.Destination != null ||
                Math.Abs(playlist.LastRequestedSegmentIndex - target.SegmentIndex) <= 3 ||
                _segmentPrefetches.ContainsKey(target.Id)) return null;
            try { planned = new(target.SegmentIndex, CancellationTokenSource.CreateLinkedTokenSource(_cts.Token)); }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { return null; }
            entry = new SegmentDownload(owner, target.SegmentIndex, target.DurationSeconds, isLive: false);
            if (!_segmentPrefetches.TryAdd(target.Id, entry))
            {
                planned.Lifetime.Dispose();
                entry.Buffer.Dispose();
                return null;
            }
            playlist.Destination = planned;
            token = planned.Lifetime.Token;
        }
#if WINUI_PLAYBACK_QA
        Diagnostics.Log($"QA HLS destination={target.SegmentIndex} ticket={ticket}");
#endif
        _ = PrefetchSegmentAsync(target.Id, entry, part, null, playlist, null, token);
        _ = ExpireSeekAsync(playlist, planned, token);
        return planned.Admitted.Task;
    }

    private static async Task ExpireSeekAsync(Session playlist, SeekPrefetch planned, CancellationToken token)
    {
        try { await Task.Delay(12_000, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        finally { planned.Admitted.TrySetResult(); }
        lock (playlist.Sync)
        {
            if (!ReferenceEquals(playlist.Destination, planned)) return;
            playlist.Destination = null;
        }
        await FinishCancelAsync(planned.Lifetime).ConfigureAwait(false);
    }

    private static HlsSegmentLink SegmentAt(HlsSegmentLink[] segments, long startPositionMs)
    {
        var targetSeconds = Math.Max(0, startPositionMs / 1000.0);
        var idx = 0;
        var acc = 0d;
        for (var i = 0; i < segments.Length; i++)
        {
            var dur = double.IsFinite(segments[i].DurationSeconds) ? Math.Clamp(segments[i].DurationSeconds, 0.1, 120) : 4;
            if (acc + dur > targetSeconds)
            {
                idx = i;
                break;
            }
            acc += dur;
            idx = i;
        }
        return segments[idx];
    }

    private async Task PrewarmHlsSegmentAtAsync(string ownerId, Session playlistSession, HlsSegmentLink[] segments, long startPositionMs, CancellationToken token)
    {
        if (!_smartPrefetch()) return;
        var targetLink = SegmentAt(segments, startPositionMs);
        if (!_sessions.TryGetValue(targetLink.Id, out var segSession) || segSession.Result.UnwrapPngHlsSegments) return;
        CancellationToken prefetchToken;
        lock (playlistSession.Sync)
        {
            if (playlistSession.Released) return;
            playlistSession.HlsPrefetchCts ??= CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            prefetchToken = playlistSession.HlsPrefetchCts.Token;
        }
        var entry = new SegmentDownload(ownerId, targetLink.SegmentIndex, targetLink.DurationSeconds, isLive: false);
        if (_segmentPrefetches.TryAdd(targetLink.Id, entry))
        {
            _ = PrefetchSegmentAsync(targetLink.Id, entry, segSession, null, playlistSession, null, prefetchToken);
        }
        if (_segmentPrefetches.TryGetValue(targetLink.Id, out var active))
        {
            try
            {
                if (!await active.Buffer.Ready.WaitAsync(token).ConfigureAwait(false))
                    Diagnostics.Log($"HLS 分片预热失败: {active.Buffer.Error?.GetType().Name}");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
    }

    public string Register(CloudPlayResult result, CloudProviderKind? provider, int threads, int chunkSize, string? manifest = null,
        Func<CancellationToken, Task<CloudPlayResult>>? refresh = null, bool preserveTimeline = false, bool isLive = false) =>
        RegisterCore(result, provider, threads, chunkSize, manifest, refresh, preserveTimeline, isLive, new CleanupState());

    private string RegisterCore(CloudPlayResult result, CloudProviderKind? provider, int threads, int chunkSize, string? manifest,
        Func<CancellationToken, Task<CloudPlayResult>>? refresh, bool preserveTimeline, bool isLive, CleanupState cleanup, bool isDashBase = false,
        HlsTransportClock.Segment? transportTiming = null)
    {
        if (!Uri.TryCreate(result.Url, UriKind.Absolute, out var origin) || !MediaRequestHeaders.IsHttpAddress(origin))
            throw new InvalidDataException("媒体地址必须使用 HTTP 或 HTTPS。");
        var now = DateTimeOffset.UtcNow;
        var ticks = Environment.TickCount64;
        var nextSweep = Interlocked.Read(ref _nextSweepAt);
        if (ticks >= nextSweep && Interlocked.CompareExchange(ref _nextSweepAt, ticks + 30_000, nextSweep) == nextSweep)
        {
            foreach (var pair in _sessions)
                if (pair.Value.ExpiresAt < now) ReleaseSession(pair.Key);
        }
        if (_sessions.Count >= MaxProxySessions)
        {
            var activeOwner = Volatile.Read(ref _activeHlsOwner);
            var activeCache = Volatile.Read(ref _activeBlockCache);
            foreach (var pair in _sessions
                .Where(pair => pair.Key != activeOwner &&
                    pair.Value.PlaylistOwnerId != activeOwner &&
                    !ReferenceEquals(pair.Value.BlockCache, activeCache))
                .OrderBy(pair => pair.Value.ExpiresAt)
                .Take(Math.Max(64, _sessions.Count - (MaxProxySessions - 256))))
                ReleaseSession(pair.Key);
        }
        var id = Guid.NewGuid().ToString("N");
        _sessions[id] = new Session(result, provider, Math.Clamp(threads, 1, 6), Math.Clamp(chunkSize, 1, 8) * 1024 * 1024,
            now.AddHours(4), manifest, refresh, cleanup)
        {
            PreserveTimeline = preserveTimeline,
            Id = id,
            IsDashBase = isDashBase,
            TransportTiming = transportTiming,
            IsLive = isLive
        };
        if (isDashBase) return BaseUrl + "media/" + id + "/";
        var extension = DashManifest.IsPlaylist(result.Url, result.ContentType) ? ".mpd" :
            manifest is not null || HlsManifest.IsPlaylist(result.Url, result.ContentType)
                ? ".m3u8" : result.FileExtension ?? Path.GetExtension(origin.AbsolutePath);
        if (extension.Length > 8 || extension.Any(ch => ch != '.' && !char.IsAsciiLetterOrDigit(ch))) extension = string.Empty;
        return BaseUrl + "media/" + id + extension;
    }

    internal int GetOpeningFailure(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !OwnsAddress(uri)) return 0;
        var id = uri.AbsolutePath[7..].Split('.', 2)[0];
        return _sessions.TryGetValue(id, out var session) ? Math.Max(0, Volatile.Read(ref session.OpeningFailure)) : 0;
    }

    internal HlsCleanupReport? GetCleanupReport(string address)
        => GetHlsState(address) is { } state ? Volatile.Read(ref state.Report) : null;

    internal HlsVodTimeline? GetVodTimeline(string address)
        => GetHlsState(address) is { } state ? Volatile.Read(ref state.Timeline) : null;

    private CleanupState? GetHlsState(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Authority != _authority ||
            !uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal)) return null;
        var id = uri.AbsolutePath[7..].Split('.', 2)[0];
        return _sessions.TryGetValue(id, out var session) ? session.Cleanup : null;
    }

    public void ReleaseAddress(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Authority != _authority) return;
        var id = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('.', 2)[0];
        if (!string.IsNullOrWhiteSpace(id)) ReleaseSession(id);
    }

    private void ReleaseSession(string id)
    {
        if (!_sessions.TryRemove(id, out var session)) return;
        CloudBlockCache? blockCache;
        List<CloudBlockCache>? retiredCaches;
        CancellationTokenSource? hlsCts;
        CancellationTokenSource? splitPrime;
        SeekPrefetch? planned;
        lock (session.Sync)
        {
            session.Released = true;
            splitPrime = session.SplitPrime;
            session.SplitPrime = null;
            blockCache = session.BlockCache;
            session.BlockCache = null;
            retiredCaches = session.RetiredCaches;
            session.RetiredCaches = null;
            planned = session.Destination;
            session.Destination = null;
            hlsCts = session.HlsPrefetchCts;
            session.HlsPrefetchCts = null;
        }
        if (ReferenceEquals(Volatile.Read(ref _activeBlockCache), blockCache))
            Volatile.Write(ref _activeBlockCache, null);
        if (string.Equals(Volatile.Read(ref _activeHlsOwner), id, StringComparison.Ordinal))
            Volatile.Write(ref _activeHlsOwner, null);
        if (splitPrime != null) _ = FinishCancelAsync(splitPrime);
        blockCache?.Dispose();
        if (retiredCaches is not null)
            foreach (var retired in retiredCaches) retired.Dispose();
        if (hlsCts is not null)
        {
            try { hlsCts.Cancel(); } catch { }
            hlsCts.Dispose();
        }
        if (planned != null) _ = FinishCancelAsync(planned.Lifetime);
        ReleaseSegmentEntry(id);
        foreach (var resource in session.Resources.Values)
            if (resource.IsValueCreated) ReleaseAddress(resource.Value);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? client = null;
            var slotTaken = false;
            var owned = false;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                // 满载时等待空闲槽位而非立即 RST：客户端 pending connect 收到 RST 会报「由于目标计算机积极拒绝」，
                // 背压等待只会让播放器短暂卡顿；线程池泵式处理使等待窗口很短
                await _connections.WaitAsync(_cts.Token).ConfigureAwait(false);
                slotTaken = true;
                client.NoDelay = true;
                try { client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
                owned = true;
                _ = HandleAsync(client);
                client = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
            {
                // 单个连接的任何异常（典型：对端在设置 NoDelay 前断开导致的 SocketException）都绝不能终止接受循环，
                // 否则监听器无人接收，该端口后续所有连接都会表现为 127.0.0.1 主动拒绝
                Diagnostics.Log("本地媒体代理接受连接失败: " + ex.GetType().Name);
            }
            finally
            {
                if (!owned)
                {
                    if (slotTaken) _connections.Release();
                    client?.Dispose();
                }
            }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                for (var requestCount = 0; requestCount < 64 && !_cts.IsCancellationRequested; requestCount++)
                {
                    if (!await HandleSingleRequestAsync(stream, firstRequest: requestCount == 0).ConfigureAwait(false))
                        break;
                }
            }
            catch (CloudAuthenticationException ex)
            {
                Diagnostics.Log($"Cloud authentication expired: {ex.Provider}");
                AuthenticationRequired?.Invoke(this, ex.Provider);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            catch (HttpRequestException ex)
            {
                Diagnostics.Log($"Cloud proxy failed: {ex.HttpRequestError}, status={(int?)ex.StatusCode}, cause={ex.InnerException?.GetType().Name}");
            }
            catch (Exception ex) { Diagnostics.Log($"Cloud proxy failed: {ex.GetType().Name}"); }
            finally
            {
                try { _connections.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<bool> HandleSingleRequestAsync(NetworkStream stream, bool firstRequest)
    {
        using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        headerTimeout.CancelAfter(TimeSpan.FromSeconds(firstRequest ? 10 : 15));
        var header = await ReadHeaderAsync(stream, headerTimeout.Token).ConfigureAwait(false);
        if (header is null) return false;
        var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return false;
        var requestParts = lines[0].Split(' ');
        if (requestParts.Length != 3 || requestParts[0] is not ("GET" or "HEAD") ||
            !requestParts[1].StartsWith("/media/", StringComparison.Ordinal)) return false;
        var incoming = ParseHeaders(lines);
        if (!string.Equals(incoming.GetValueOrDefault("Host"), _authority, StringComparison.Ordinal))
        {
            await WriteResponseHeadAsync(stream, 403, "Forbidden", "text/plain", 0).ConfigureAwait(false);
            return false;
        }
        var allowKeepAlive = !string.Equals(incoming.GetValueOrDefault("Connection"), "close", StringComparison.OrdinalIgnoreCase);
        var head = requestParts[0] == "HEAD";
        var agent = incoming.GetValueOrDefault("User-Agent");
        var segmentPreview = string.Equals(agent, SeekThumbnailService.SegmentPreviewUserAgent, StringComparison.Ordinal);
        var isPreviewRequest = segmentPreview || string.Equals(agent, SeekThumbnailService.PreviewUserAgent, StringComparison.Ordinal);

        var pathPart = requestParts[1][7..];
        var slashIdx = pathPart.IndexOf('/');
        if (slashIdx > 0)
        {
            return await HandleDashBaseRequestAsync(stream, pathPart[..slashIdx], pathPart[(slashIdx + 1)..],
                incoming, head, agent, isPreviewRequest, allowKeepAlive).ConfigureAwait(false);
        }

        var id = pathPart.Split('?', 2)[0].Split('.', 2)[0];
        if (!_sessions.TryGetValue(id, out var session))
        {
            await WriteResponseHeadAsync(stream, 404, "Not Found", "text/plain", 0, keepAlive: allowKeepAlive).ConfigureAwait(false);
            return allowKeepAlive;
        }
        session.ExpiresAt = DateTimeOffset.UtcNow.AddHours(4);
        if (session.Manifest is { } master)
        {
            var dash = DashManifest.IsPlaylist(session.Result.Url, session.Result.ContentType);
            HlsCleanupReport? cleanup = null;
            var bodyText = dash
                ? RewriteDashManifest(master, new Uri(session.Result.Url), session)
                : RewritePlaylist(master, new Uri(session.Result.Url), session, out cleanup, skipColdStart: head || isPreviewRequest);
            var bytes = Encoding.UTF8.GetBytes(bodyText);
            if (!head && cleanup is not null) Interlocked.CompareExchange(ref session.Cleanup.Report, cleanup, null);
            await WriteResponseHeadAsync(stream, 200, "OK", dash ? DashManifest.ContentType : "application/vnd.apple.mpegurl",
                bytes.Length, keepAlive: allowKeepAlive).ConfigureAwait(false);
            if (!head)
            {
                await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
            }
            return allowKeepAlive;
        }

        var isPngWrappedSegment = session.Result.UnwrapPngHlsSegments && session.Result.FileExtension == ".ts";
        var isDashPlaylist = DashManifest.IsPlaylist(session.Result.Url, session.Result.ContentType);
        // A continuous radio feed has no byte positions. Sending a file range upstream or
        // advertising seeks downstream can cause players to reopen the station indefinitely.
        var liveAudio = session.IsLive && session.PlaylistOwnerId is null && !isDashPlaylist &&
            AudioMedia.IsAudioType(session.Result.ContentType) && !HlsManifest.IsPlaylist(session.Result.Url, session.Result.ContentType);
        var range = liveAudio || isPngWrappedSegment || isDashPlaylist || HlsManifest.IsPlaylist(session.Result.Url, session.Result.ContentType)
            ? null : incoming.GetValueOrDefault("Range");
        // Native HTTP access can express a full segment request as bytes=0-.
        // It must share the existing segment download rather than bypass prefetch.
        if ((session.TransportTiming != null || session.PlaylistOwnerId is not null && session.SegmentIndex >= 0) &&
            RangeHeaderValue.TryParse(range, out var segmentRange) && segmentRange.Unit == "bytes" &&
            segmentRange.Ranges.Count == 1 && segmentRange.Ranges.Single() is { From: 0, To: null }) range = null;

        CancellationToken demandToken = default;
#if WINUI_PLAYBACK_QA
        var jumpStart = 0L;
#endif
        if (!isPreviewRequest && !head && range is null && session.PlaylistOwnerId is { } ownerId &&
            _sessions.TryGetValue(ownerId, out var playlistSession) && session.SegmentIndex >= 0)
        {
            playlistSession.ExpiresAt = DateTimeOffset.UtcNow.AddHours(4);
            var previousOwner = Interlocked.Exchange(ref _activeHlsOwner, ownerId);
            if (!string.Equals(previousOwner, ownerId, StringComparison.Ordinal))
                Volatile.Write(ref _observedHlsBitrateBytesPerSec, 0);
            CancellationToken prefetchToken = _cts.Token;
            CancellationTokenSource? obsolete = null;
            SeekPrefetch? discarded = null;
            var released = false;
            lock (playlistSession.Sync)
            {
                released = playlistSession.Released;
                if (!released)
                {
                    var jumped = playlistSession.LastRequestedSegmentIndex >= 0 &&
                        (session.SegmentIndex < playlistSession.LastRequestedSegmentIndex ||
                         session.SegmentIndex > playlistSession.LastRequestedSegmentIndex + 3);
#if WINUI_PLAYBACK_QA
                    if (jumped)
                    {
                        jumpStart = Environment.TickCount64;
                        Diagnostics.Log($"QA HLS jump from={playlistSession.LastRequestedSegmentIndex} to={session.SegmentIndex} inflight={Volatile.Read(ref playlistSession.InflightPrefetches)}");
                    }
#endif
                    playlistSession.LastRequestedSegmentIndex = session.SegmentIndex;
                    var plan = playlistSession.Destination;
                    if (plan != null && Math.Abs(plan.Index - session.SegmentIndex) <= 1)
                    {
                        obsolete = playlistSession.HlsPrefetchCts;
                        playlistSession.Destination = null;
                        playlistSession.HlsPrefetchCts = plan.Lifetime;
                        plan.Admitted.TrySetResult();
                    }
                    else if (jumped || playlistSession.HlsPrefetchCts is null)
                    {
                        discarded = plan;
                        playlistSession.Destination = null;
                        obsolete = playlistSession.HlsPrefetchCts;
                        playlistSession.HlsPrefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    }
                    prefetchToken = playlistSession.HlsPrefetchCts.Token;
                }
            }
            if (released) return false;
            if (obsolete != null) _ = FinishCancelAsync(obsolete);
            if (discarded != null) _ = FinishCancelAsync(discarded.Lifetime);
            var isLiveSeg = session.IsLive || playlistSession.IsLive;
            var allSegments = playlistSession.AllSegments ?? session.NextSegments;
            // A direct read still belongs to the current seek when lookahead is off.
            if (!isLiveSeg && !isPngWrappedSegment) demandToken = prefetchToken;
            if (_smartPrefetch() && !isPngWrappedSegment)
            {
                // Ensure even on-demand HLS segments (e.g. cold seek targets) flow through ProgressiveSegmentBuffer
                // so they gain 3x retry + HTTP Range 206 mid-segment drop recovery with zero extra latency.
                var alreadyPrefetched = _segmentPrefetches.TryGetValue(id, out var existingDownload);
                if (!alreadyPrefetched)
                {
                    var dur = playlistSession.AllSegments?.FirstOrDefault(s => s.Id == id)?.DurationSeconds ?? 4;
                    var onDemand = new SegmentDownload(ownerId, session.SegmentIndex, dur, isLiveSeg);
                    if (_segmentPrefetches.TryAdd(id, onDemand))
                    {
                        existingDownload = onDemand;
                        _ = PrefetchSegmentAsync(id, onDemand, session, agent, playlistSession, allSegments, prefetchToken);
                    }
                }

                // Cold-start protection: give Segment 0 (and any actively-downloading weak-link segment)
                // 100% exclusive link bandwidth before opening parallel lookahead lanes!
                // Once it completes, PrefetchSegmentAsync's finally block chains the next segment immediately.
                var allowImmediateLookahead = isLiveSeg ||
                    existingDownload?.Buffer.IsCompleted == true ||
                    (session.SegmentIndex > 0 && Volatile.Read(ref _recommendedConcurrency) >= 2 &&
                     _throughput.Snapshot().BytesPerSecond >= 1_500_000);
                if (allowImmediateLookahead && allSegments is { Length: > 0 })
                    ScheduleSegmentPrefetches(allSegments, ownerId, playlistSession, agent, isLiveSeg, prefetchToken);
            }
        }
        using var demand = demandToken.CanBeCanceled && _sessions.TryGetValue(session.PlaylistOwnerId!, out var owner)
            ? new VodRead(owner, session.SegmentIndex, demandToken) : null;
        if (isPreviewRequest && !head && range is null &&
            await TryPeekPrefetchedSegmentAsync(id, stream, allowKeepAlive).ConfigureAwait(false))
            return allowKeepAlive;
        if (!isPreviewRequest && !head && range is null)
        {
#if WINUI_PLAYBACK_QA
            if (jumpStart > 0 && _segmentPrefetches.TryGetValue(id, out var requested))
                Diagnostics.Log($"QA HLS jump index={session.SegmentIndex} age={Environment.TickCount64 - requested.CreatedAtTick}ms queued={Environment.TickCount64 - jumpStart}ms ready={requested.Buffer.Length}B complete={requested.Buffer.IsCompleted}");
#endif
            var served = await TryServePrefetchedSegmentAsync(id, stream, allowKeepAlive, session.TransportTiming, demand).ConfigureAwait(false);
#if WINUI_PLAYBACK_QA
            if (jumpStart > 0)
                Diagnostics.Log($"QA HLS jump index={session.SegmentIndex} served={served.Handled} elapsed={Environment.TickCount64 - jumpStart}ms");
#endif
            if (served.Handled) return served.KeepAlive;
            demandToken.ThrowIfCancellationRequested();
        }

        // A preview may borrow resident bytes from CloudBlockCache without ever fetching missing tail
        // bytes into or evicting playback blocks. For open-ended Range: bytes=X- requests (such as
        // LibVLC's HTTP/prefetch demuxer reading an MP4 moov header then closing to seek), advertise
        // the full remaining Content-Length and stream resident RAM prefix first, opening upstream
        // ONLY if the client continues reading past the cached prefix (preserving RFC 9110 & VLC seek).
        List<ReadOnlyMemory<byte>>? previewBytes = null;
        long previewCachedEnd = -1;
        if (!head && session.BlockCache is { IsDisposed: false } existingCache &&
            TryResolveClientRange(range, existingCache.TotalLength, out var rStart, out var rEnd, out var clientHasRange))
        {
            var canServeFromCache = !isPreviewRequest;
            if (isPreviewRequest)
            {
                // A long MP4's sample tables alone can exceed 2 MiB. Borrow
                // resident blocks for the header without moving the demand cursor.
                var limit = rStart == 0 && existingCache.ContentType.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase)
                    ? 8L * 1024 * 1024 : PreviewMaxCachedPrefixBytes;
                previewBytes = existingCache.TryGetCachedPrefix(rStart, rEnd, limit, out previewCachedEnd);
                if (previewBytes is not null)
                    canServeFromCache = true;
            }
            if (canServeFromCache)
            {
                if (!isPreviewRequest && (!existingCache.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                    Volatile.Read(ref _activeBlockCache) is null or { IsDisposed: true }))
                {
                    Volatile.Write(ref _activeBlockCache, existingCache);
                    Volatile.Write(ref _activeHlsOwner, null);
                }
                var cacheHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (clientHasRange) cacheHeaders["Content-Range"] = $"bytes {rStart}-{rEnd}/{existingCache.TotalLength}";
                if (existingCache.EntityTag is { } etag) cacheHeaders["ETag"] = etag.ToString();
                var replyLen = rEnd - rStart + 1;
                var fullCacheHit = previewBytes is null || previewCachedEnd >= rEnd;
                await WriteResponseHeadAsync(stream, clientHasRange ? 206 : 200, clientHasRange ? "Partial Content" : "OK",
                    existingCache.ContentType, replyLen, cacheHeaders, keepAlive: allowKeepAlive && fullCacheHit).ConfigureAwait(false);
                if (previewBytes is not null)
                {
                    foreach (var bytes in previewBytes) await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                    if (fullCacheHit) return allowKeepAlive;
                    // Client still connected after resident prefix: stream remaining tail via pass-through without populating BlockCache.
                    if (stream is NetworkStream net && !net.Socket.Connected) return false;
                    var tailStart = previewCachedEnd + 1;
                    var tailLen = rEnd - tailStart + 1;
                    var tailOrigin = new Uri(session.Result.Url);
                    (HttpResponseMessage Response, Uri FinalUri, IReadOnlyDictionary<string, string> Headers) tailUpstream;
                    await _previewGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                    try
                    {
                        tailUpstream = await SendUpstreamAsync(HttpMethod.Get, tailOrigin, session.ResolvedUri ?? tailOrigin,
                            session.ResolvedHeaders ?? session.Result.Headers, $"bytes={tailStart}-{rEnd}", null).ConfigureAwait(false);
                    }
                    finally
                    {
                        try { _previewGate.Release(); } catch (ObjectDisposedException) { }
                    }
                    if (tailUpstream.Response.StatusCode == HttpStatusCode.PartialContent &&
                        tailUpstream.Response.Content.Headers.ContentRange?.From == tailStart)
                    {
                        var tailSupportsResume = tailUpstream.Response.Headers.AcceptRanges.Any(v => v.Equals("bytes", StringComparison.OrdinalIgnoreCase)) ||
                            tailUpstream.Response.StatusCode == HttpStatusCode.PartialContent;
                        await CopyPassThroughWithResumeAsync(tailUpstream.Response, stream, session, tailOrigin, tailUpstream.FinalUri,
                            tailUpstream.Headers, null, tailSupportsResume, tailStart, tailLen, isPreviewRequest: true).ConfigureAwait(false);
                    }
                    else
                    {
                        tailUpstream.Response.Dispose();
                    }
                    return false;
                }
                else
                {
                    await using var cachedStream = existingCache.OpenRangeStream(rStart, rEnd);
                    var copied = await CopyToClientAsync(cachedStream, stream, applyReadIdleTimeout: false).ConfigureAwait(false);
                    return allowKeepAlive && copied == replyLen;
                }
            }
        }

        // 3. Issue upstream request (reusing cached resolved CDN URI if valid).
        // Preview upstream connects are bounded by _previewGate (released immediately once headers arrive
        // so a paused warm decoder never deadlocks a subsequent seek connection on the same session).
        var upstreamAgent = isPreviewRequest ? null : agent;
        var origin = new Uri(session.Result.Url);
        var upstreamUri = session.ResolvedUri ?? origin;
        var upstreamHeaders = session.ResolvedHeaders ?? session.Result.Headers;
        var planned = head || isPreviewRequest || session.PlaylistOwnerId is not null || session.TransportTiming != null
            ? null : PlanBlockFetch(session, range);
        (HttpResponseMessage Response, Uri FinalUri, IReadOnlyDictionary<string, string> Headers) upstream;
        if (isPreviewRequest && !head)
        {
#if WINUI_PLAYBACK_QA
            var previewStarted = Environment.TickCount64;
#endif
            await _previewGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
#if WINUI_PLAYBACK_QA
                var queuedMs = Environment.TickCount64 - previewStarted;
#endif
                upstream = await SendUpstreamAsync(HttpMethod.Get, origin, upstreamUri, upstreamHeaders, range, upstreamAgent).ConfigureAwait(false);
#if WINUI_PLAYBACK_QA
                Diagnostics.Log($"QA preview HTTP elapsed={Environment.TickCount64 - previewStarted}ms queued={queuedMs}ms segment={segmentPreview} range={range is not null} status={(int)upstream.Response.StatusCode}");
#endif
            }
            finally
            {
                try { _previewGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
        else
        {
            upstream = await SendUpstreamAsync(head ? HttpMethod.Head : HttpMethod.Get, origin, upstreamUri, upstreamHeaders,
                planned?.InitialRange ?? range, upstreamAgent,
                recoverVodDemand: demandToken.CanBeCanceled, token: demandToken).ConfigureAwait(false);
        }

        // Retrying an expanded range with the original client range helps servers
        // that reject block reads. A 410 already covers the entire resource.
        if (planned is not null && !AcceptInitialRange(upstream.Response, planned))
        {
            if (upstream.Response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Gone))
            {
                upstream.Response.Dispose();
                upstream = await SendUpstreamAsync(HttpMethod.Get, origin, upstreamUri, upstreamHeaders, range, upstreamAgent).ConfigureAwait(false);
            }
            planned = null;
        }

        if (session.Refresh is not null &&
            ((!isPreviewRequest && session.Result.ExpiresAt <= DateTimeOffset.UtcNow) ||
            (int)upstream.Response.StatusCode is 401 or 403 or 412))
        {
            upstream.Response.Dispose();
            var refreshed = await session.Refresh(_cts.Token).ConfigureAwait(false);
            if (!isPreviewRequest)
            {
                List<CloudBlockCache>? retiredToDispose = null;
                lock (session.Sync)
                {
                    session.Result = refreshed;
                    session.ResolvedUri = null;
                    session.ResolvedHeaders = null;
                    if (session.BlockCache is { } staleCache)
                    {
                        session.BlockCache = null;
                        if (session.Released)
                        {
                            // ReleaseSession already drained the retired list; dispose our detached cache after unlocking.
                            retiredToDispose ??= new List<CloudBlockCache>(1);
                            retiredToDispose.Add(staleCache);
                        }
                        else
                        {
                            // In-flight OpenRangeStream readers may still be consuming the old cache. Keep it alive
                            // until the session is released instead of truncating their reads mid-stream.
                            var retired = session.RetiredCaches ??= new List<CloudBlockCache>(MaxRetiredBlockCaches);
                            retired.Add(staleCache);
                            while (retired.Count > MaxRetiredBlockCaches)
                            {
                                retiredToDispose ??= new List<CloudBlockCache>(1);
                                retiredToDispose.Add(retired[0]);
                                retired.RemoveAt(0);
                            }
                        }
                        if (ReferenceEquals(Volatile.Read(ref _activeBlockCache), staleCache))
                            Volatile.Write(ref _activeBlockCache, null);
                    }
                }
                if (retiredToDispose is not null)
                    foreach (var retired in retiredToDispose) retired.Dispose();
            }
            origin = new Uri(refreshed.Url);
            planned = head || isPreviewRequest || session.PlaylistOwnerId is not null ? null : PlanBlockFetch(session, range);
            upstream = await SendUpstreamAsync(head ? HttpMethod.Head : HttpMethod.Get, origin, origin, refreshed.Headers,
                planned?.InitialRange ?? range, upstreamAgent,
                recoverVodDemand: demandToken.CanBeCanceled, token: demandToken).ConfigureAwait(false);
            if (planned is not null && !AcceptInitialRange(upstream.Response, planned))
            {
                if (upstream.Response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Gone))
                {
                    upstream.Response.Dispose();
                    upstream = await SendUpstreamAsync(HttpMethod.Get, origin, origin, refreshed.Headers, range, upstreamAgent).ConfigureAwait(false);
                }
                planned = null;
            }
        }

        // Cache resolved redirect target so future seeks/blocks skip 302 hops
        // Only an actual, terminal player GET on this exact non-refreshable root may
        // shorten startup retries. A successful response permanently disarms the shortcut.
        if (!head && !isPreviewRequest && !session.IsLive && session.PlaylistOwnerId is null &&
            session.Provider is null && session.Refresh is null && !session.IsDashBase)
        {
            if (upstream.Response.IsSuccessStatusCode)
                Interlocked.Exchange(ref session.OpeningFailure, -1);
            else if ((int)upstream.Response.StatusCode is 403 or 404 or 410)
                Interlocked.CompareExchange(ref session.OpeningFailure, (int)upstream.Response.StatusCode, 0);
        }
        if (!isPreviewRequest && upstream.Response.IsSuccessStatusCode)
        {
            session.ResolvedUri = upstream.FinalUri;
            session.ResolvedHeaders = upstream.Headers;
        }

        var response = upstream.Response;
        var disposeResponseHere = true;
        try
        {
            var contentType = ResolveContentType(response, session.Result.ContentType);
            var length = response.Content.Headers.ContentLength ?? -1;
            var sessionHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "Content-Range", "ETag", "Last-Modified", "Content-Disposition" })
                if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                    sessionHeaders[name] = string.Join(',', values);

            if (HlsManifest.IsPlaylist(upstream.FinalUri.AbsoluteUri, contentType) || HlsManifest.IsPlaylist(session.Result.Url, session.Result.ContentType))
            {
                if (head || !response.IsSuccessStatusCode)
                {
                    var headLen = head ? -1 : 0;
                    await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, headLen, keepAlive: allowKeepAlive && headLen >= 0).ConfigureAwait(false);
                    return allowKeepAlive && headLen >= 0;
                }
                await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, _cts.Token).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(_cts.Token).ConfigureAwait(false);
                if (!HlsManifest.IsManifest(text))
                {
                    await WriteResponseHeadAsync(stream, 502, "Bad Gateway", "text/plain", 0, keepAlive: allowKeepAlive).ConfigureAwait(false);
                    return allowKeepAlive;
                }
                var bytes = Encoding.UTF8.GetBytes(RewritePlaylist(text, upstream.FinalUri, session, out var cleanup,
                    skipColdStart: isPreviewRequest));
                if (cleanup is not null) Interlocked.CompareExchange(ref session.Cleanup.Report, cleanup, null);
                await WriteResponseHeadAsync(stream, 200, "OK", "application/vnd.apple.mpegurl", bytes.Length, keepAlive: allowKeepAlive).ConfigureAwait(false);
                await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                return allowKeepAlive;
            }

            if (DashManifest.IsPlaylist(upstream.FinalUri.AbsoluteUri, contentType) || isDashPlaylist)
            {
                if (head || !response.IsSuccessStatusCode)
                {
                    var headLen = head ? -1 : 0;
                    await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, headLen, keepAlive: allowKeepAlive && headLen >= 0).ConfigureAwait(false);
                    return allowKeepAlive && headLen >= 0;
                }
                await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, _cts.Token).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(_cts.Token).ConfigureAwait(false);
                var bytes = Encoding.UTF8.GetBytes(RewriteDashManifest(text, upstream.FinalUri, session));
                await WriteResponseHeadAsync(stream, 200, "OK", DashManifest.ContentType, bytes.Length, keepAlive: allowKeepAlive).ConfigureAwait(false);
                await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                return allowKeepAlive;
            }

            if (head)
            {
                await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, length, sessionHeaders, keepAlive: allowKeepAlive && length >= 0, seekable: !liveAudio).ConfigureAwait(false);
                return allowKeepAlive && length >= 0;
            }

            var statusCode = (int)response.StatusCode;
            var reason = response.ReasonPhrase ?? "OK";
            if (range is null && response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: { } endByte, Length: { } total } &&
                endByte == total - 1 && length == total)
            {
                sessionHeaders.Remove("Content-Range");
                statusCode = 200;
                reason = "OK";
            }

            // 4. Initialize shared CloudBlockCache on first valid rangeable response and stream progressively!
            if (planned is not null && response.Content.Headers.ContentRange is { Length: { } totalLength } received)
            {
                var cache = EnsureBlockCache(session, origin, upstream.FinalUri, upstream.Headers, totalLength, contentType, response.Headers.ETag, planned.BlockSize);
                var end = Math.Min(planned.ClientEnd ?? totalLength - 1, totalLength - 1);
                var blockStart = planned.BlockIndex * cache.BlockSize;
                var expectedBlockLen = (int)Math.Min(cache.BlockSize, totalLength - blockStart);

                // Seed the exact block we just opened so zero bytes are wasted!
                if (received.From == blockStart && received.To == blockStart + expectedBlockLen - 1)
                {
                    var initialStream = await response.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                    cache.SeedFromStream(planned.BlockIndex, initialStream, expectedBlockLen, response);
                    disposeResponseHere = false;
                }

                if (planned.ClientHasRange) sessionHeaders["Content-Range"] = $"bytes {planned.Start}-{end}/{totalLength}";
                else sessionHeaders.Remove("Content-Range");
                statusCode = planned.ClientHasRange ? 206 : 200;
                reason = planned.ClientHasRange ? "Partial Content" : "OK";
                length = end - planned.Start + 1;

                await WriteResponseHeadAsync(stream, statusCode, reason, contentType, length, sessionHeaders, keepAlive: allowKeepAlive).ConfigureAwait(false);
                await using var rangeStream = cache.OpenRangeStream(planned.Start, end);
                var copied = await CopyToClientAsync(rangeStream, stream, applyReadIdleTimeout: false).ConfigureAwait(false);
                return allowKeepAlive && copied == length;
            }

            if (isPngWrappedSegment && statusCode == 200)
            {
                await using var pngSource = await response.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                await SendPngWrappedSegmentAsync(stream, pngSource, length, contentType, sessionHeaders).ConfigureAwait(false);
                return false;
            }
            // A standalone short TS preview is consumed in order. Advertising
            // seeking here can make the demuxer read the tail to find duration.
            var sequential = segmentPreview && !head && statusCode == 200 && range is null &&
                session.PlaylistOwnerId is not null && session.SegmentIndex >= 0;
            var useKeepAlive = allowKeepAlive && length >= 0 && !sequential;
            await WriteResponseHeadAsync(stream, statusCode, reason, contentType, sequential ? -1 : length,
                sessionHeaders, keepAlive: useKeepAlive, seekable: !sequential && !liveAudio).ConfigureAwait(false);
            var supportsResume = !liveAudio && (response.StatusCode == HttpStatusCode.PartialContent ||
                response.Headers.AcceptRanges.Any(v => v.Equals("bytes", StringComparison.OrdinalIgnoreCase)));
            var resumeBaseOffset = response.Content.Headers.ContentRange?.From ?? 0L;
            var completed = await CopyPassThroughWithResumeAsync(
                response, stream, session, origin, upstream.FinalUri, upstream.Headers, upstreamAgent,
                supportsResume, resumeBaseOffset, length, isPreviewRequest, demand).ConfigureAwait(false);
            disposeResponseHere = false;
            return useKeepAlive && completed;
        }
        finally
        {
            if (disposeResponseHere) response.Dispose();
        }
    }

    private async Task<bool> HandleDashBaseRequestAsync(
        NetworkStream stream,
        string baseId,
        string subPath,
        Dictionary<string, string> incoming,
        bool head,
        string? agent,
        bool isPreviewRequest,
        bool allowKeepAlive)
    {
        if (!_sessions.TryGetValue(baseId, out var baseSession) || !baseSession.IsDashBase)
        {
            await WriteResponseHeadAsync(stream, 404, "Not Found", "text/plain", 0, keepAlive: allowKeepAlive).ConfigureAwait(false);
            return allowKeepAlive;
        }
        baseSession.ExpiresAt = DateTimeOffset.UtcNow.AddHours(4);
        var baseUri = new Uri(baseSession.Result.Url);
        if (!Uri.TryCreate(baseUri, subPath, out var targetUri) ||
            !MediaRequestHeaders.IsHttpAddress(targetUri) ||
            !MediaRequestHeaders.SameOrigin(baseUri, targetUri))
        {
            await WriteResponseHeadAsync(stream, 403, "Forbidden", "text/plain", 0).ConfigureAwait(false);
            return false;
        }
        if (string.IsNullOrEmpty(targetUri.Query) && !string.IsNullOrEmpty(baseUri.Query))
            targetUri = new UriBuilder(targetUri) { Query = baseUri.Query }.Uri;

        var range = incoming.GetValueOrDefault("Range");
        var upstreamAgent = isPreviewRequest ? null : agent;
        (HttpResponseMessage Response, Uri FinalUri, IReadOnlyDictionary<string, string> Headers) upstream;
        if (isPreviewRequest && !head)
        {
            await _previewGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                upstream = await SendUpstreamAsync(HttpMethod.Get, baseUri, targetUri,
                    baseSession.Result.Headers, range, upstreamAgent).ConfigureAwait(false);
            }
            finally
            {
                try { _previewGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
        else
        {
            upstream = await SendUpstreamAsync(head ? HttpMethod.Head : HttpMethod.Get, baseUri, targetUri,
                baseSession.Result.Headers, range, upstreamAgent).ConfigureAwait(false);
        }
        using var response = upstream.Response;
        var contentType = ResolveContentType(response, null);
        var length = response.Content.Headers.ContentLength ?? -1;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "Content-Range", "ETag", "Last-Modified" })
            if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                headers[name] = string.Join(',', values);
        if (head)
        {
            await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, length, headers,
                keepAlive: allowKeepAlive && length >= 0).ConfigureAwait(false);
            return allowKeepAlive && length >= 0;
        }
        var useKeepAlive = allowKeepAlive && length >= 0;
        await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, length, headers,
            keepAlive: useKeepAlive).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
        var copied = await CopyToClientAsync(source, stream, measureThroughput: !isPreviewRequest, applyReadIdleTimeout: true,
            maxBytes: length >= 0 ? length : -1).ConfigureAwait(false);
        return useKeepAlive && copied == length;
    }

    private CloudBlockCache EnsureBlockCache(Session session, Uri origin, Uri resolved, IReadOnlyDictionary<string, string> headers,
        long totalLength, string contentType, EntityTagHeaderValue? entityTag, int blockSize)
    {
        lock (session.Sync)
        {
            if (session.Released) throw new OperationCanceledException("媒体会话已释放。");
            if (session.BlockCache is not null) return session.BlockCache;
            var gate = session.Provider is { } provider ? _gates.GetOrAdd(provider, _ => new SemaphoreSlim(6)) : _mediaRangeGate;
            var isAudioTrack = contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
            var maxCacheBytes = isAudioTrack
                ? CloudBlockCache.DefaultAudioMaxCacheBytes
                : (int)Math.Clamp(Volatile.Read(ref _dynamicMaxOwnerCacheBytes), 24L * 1024 * 1024, MaxOwnerHlsSegmentCacheBytes);
            session.BlockCache = new CloudBlockCache(SourceHttpClient.IsPublicHttpAddress(origin) ? _publicHttp : _http,
                origin, resolved, headers, totalLength, contentType, entityTag,
                blockSize, session.Threads, gate, session.Refresh,
                (nextUri, nextHeaders, refreshedResult) =>
                {
                    lock (session.Sync)
                    {
                        if (refreshedResult is not null) session.Result = refreshedResult;
                        session.ResolvedUri = nextUri;
                        session.ResolvedHeaders = nextHeaders;
                    }
                }, _cts.Token, _throughput, maxCacheBytes, boundedVideo: !isAudioTrack && session.Result.UseBoundedRanges,
                reserveProbe: session.Provider is null && session.Threads == 4);
            session.BlockCache.SetAdaptiveProfile(
                Volatile.Read(ref _targetBufferSeconds),
                Volatile.Read(ref _recommendedConcurrency),
                Volatile.Read(ref _streamBitrateHintBytesPerSec));
            if (!isAudioTrack ||
                Volatile.Read(ref _activeBlockCache) is null or { IsDisposed: true })
            {
                Volatile.Write(ref _activeBlockCache, session.BlockCache);
                Volatile.Write(ref _activeHlsOwner, null);
            }
            return session.BlockCache;
        }
    }

    private void ScheduleSegmentPrefetches(HlsSegmentLink[] segments, string ownerId, Session playlistSession, string? agent, bool isLive, CancellationToken prefetchToken)
    {
        if (Volatile.Read(ref playlistSession.Destination) != null) return;
        TrimSegmentCache(ownerId);
        var lastRequested = playlistSession.LastRequestedSegmentIndex;
        var targetSeconds = isLive ? Math.Min(8, Volatile.Read(ref _targetBufferSeconds)) : Volatile.Read(ref _targetBufferSeconds);
        // Priority-ordered bounded concurrency: weak links use 1 sequential lane so segment N+1 gets 100% bandwidth!
        var maxConcurrent = isLive ? Math.Min(2, Volatile.Read(ref _recommendedConcurrency)) : Math.Clamp(Volatile.Read(ref _recommendedConcurrency), 1, 4);
        var maxSegments = isLive ? MaxLiveLookaheadSegments : MaxVodLookaheadSegments;
        var dynamicOwner = Volatile.Read(ref _dynamicMaxOwnerCacheBytes);
        var ownerLimit = isLive ? Math.Min(MaxLiveHlsSegmentCacheBytes, dynamicOwner) : dynamicOwner;
        var scheduledSeconds = 0d;
        var scheduledSegments = 0;

        foreach (var link in segments)
        {
            if (scheduledSeconds >= targetSeconds || scheduledSegments >= maxSegments ||
                prefetchToken.IsCancellationRequested ||
                Volatile.Read(ref _segmentCacheBytes) >= Volatile.Read(ref _dynamicMaxGlobalCacheBytes) ||
                GetOwnerSegmentBytes(ownerId) >= ownerLimit) break;
            if (!_sessions.TryGetValue(link.Id, out var segSession) || segSession.Result.UnwrapPngHlsSegments) continue;
            // Never re-prefetch segments at or behind the active playback cursor (they were already served & popped!).
            if (lastRequested >= 0 && link.SegmentIndex <= lastRequested) continue;
            var duration = double.IsFinite(link.DurationSeconds) ? Math.Clamp(link.DurationSeconds, 0.1, 120) : 4;
            scheduledSeconds += duration;
            scheduledSegments++;
            if (_segmentPrefetches.ContainsKey(link.Id)) continue;
            if (Volatile.Read(ref playlistSession.InflightPrefetches) >= maxConcurrent) break;
            var entry = new SegmentDownload(ownerId, link.SegmentIndex, duration, isLive);
            if (!_segmentPrefetches.TryAdd(link.Id, entry)) continue;
            _ = PrefetchSegmentAsync(link.Id, entry, segSession, agent, playlistSession, segments, prefetchToken);
        }
    }

    private async Task PrefetchSegmentAsync(string segId, SegmentDownload entry, Session session, string? agent,
        Session? playlistSession, HlsSegmentLink[]? chainSegments, CancellationToken prefetchToken)
    {
        var gate = session.Provider is { } provider ? _gates.GetOrAdd(provider, _ => new SemaphoreSlim(6)) : _hlsPrefetchGate;
        var acquired = false;
        if (playlistSession is not null) Interlocked.Increment(ref playlistSession.InflightPrefetches);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await gate.WaitAsync(prefetchToken).ConfigureAwait(false);
            acquired = true;
            var origin = new Uri(session.Result.Url);
            const int maxAttempts = 3;
            EntityTagHeaderValue? initialTag = null;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    prefetchToken.ThrowIfCancellationRequested();
                    var resumeOffset = entry.Buffer.Length;
                    var rangeHeader = resumeOffset > 0 && entry.Buffer.ContentLength > resumeOffset
                        ? $"bytes={resumeOffset}-"
                        : null;
                    var reqStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    var upstream = await SendUpstreamAsync(HttpMethod.Get, origin, session.ResolvedUri ?? origin,
                        session.ResolvedHeaders ?? session.Result.Headers, rangeHeader, agent, token: prefetchToken).ConfigureAwait(false);
                    _throughput.RecordLatency(TimeSpan.FromSeconds((double)(System.Diagnostics.Stopwatch.GetTimestamp() - reqStart) / System.Diagnostics.Stopwatch.Frequency));
                    using var response = upstream.Response;

                    if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    {
                        if (attempt + 1 < maxAttempts)
                        {
                            await Task.Delay(PrefetchRetryDelay(attempt, response.Headers.RetryAfter?.Delta), prefetchToken).ConfigureAwait(false);
                            continue;
                        }
                        throw new IOException($"媒体分片返回 {(int)response.StatusCode}。");
                    }
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException($"媒体分片返回 {(int)response.StatusCode}。", null, response.StatusCode);

                    var skipBytes = 0;
                    if (resumeOffset > 0)
                    {
                        if (initialTag is { IsWeak: false } && response.Headers.ETag is { } tag && !initialTag.Equals(tag))
                            throw new IOException("上游媒体分片版本已变更。");
                        if (response.StatusCode == HttpStatusCode.OK &&
                            response.Content.Headers.ContentLength == entry.Buffer.ContentLength)
                        {
                            // A live CDN can reuse a segment URL. Check the replayed prefix before splicing.
                            skipBytes = resumeOffset;
                        }
                        else if (!MatchesContinuation(response, resumeOffset, entry.Buffer.ContentLength - 1,
                                     entry.Buffer.ContentLength, initialTag))
                        {
                            throw new IOException("上游不支持分片断点续传。");
                        }
                    }
                    else
                    {
                        initialTag = response.Headers.ETag;
                        var contentLength = response.Content.Headers.ContentLength ?? response.Content.Headers.ContentRange?.Length ?? -1;
                        if (response.StatusCode == HttpStatusCode.PartialContent &&
                            !MatchesContinuation(response, 0, contentLength - 1, contentLength, null))
                            throw new IOException("上游未返回完整的媒体分片。");
                        if (contentLength > (entry.IsLive ? MaxLiveHlsSegmentCacheBytes : MaxOwnerHlsSegmentCacheBytes))
                            throw new IOException("媒体分片超过单节目预取预算。");
                        entry.FinalUri = upstream.FinalUri;
                        entry.Buffer.Start(contentLength, response.Content.Headers.ContentType?.MediaType ?? "video/mp2t");
                    }

                    await using var source = await response.Content.ReadAsStreamAsync(prefetchToken).ConfigureAwait(false);
                    var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                    long windowBytes = 0;
                    var windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(prefetchToken);
                        while (true)
                        {
                            idle.CancelAfter(TimeSpan.FromSeconds(15));
                            var read = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                            if (read == 0) break;
                            var offset = 0;
                            if (skipBytes > 0)
                            {
                                var discard = Math.Min(skipBytes, read);
                                if (!entry.Buffer.MatchesPrefix(resumeOffset - skipBytes, buffer.AsSpan(0, discard)))
                                    throw new IOException("分片重试内容已改变，已停止拼接。");
                                skipBytes -= discard;
                                offset = discard;
                                if (offset >= read) continue;
                            }
                            var payloadCount = read - offset;
                            if (!TryReserveSegmentBytes(entry, payloadCount)) throw new IOException("媒体预取已达到有界缓存预算。");
#if WINUI_PLAYBACK_QA
                            if (entry.Buffer.Length == 0 && entry.SegmentIndex == playlistSession?.LastRequestedSegmentIndex)
                                Diagnostics.Log($"QA HLS demand index={entry.SegmentIndex} first={stopwatch.ElapsedMilliseconds}ms upstream={System.Diagnostics.Stopwatch.GetElapsedTime(reqStart).TotalMilliseconds:F0}ms attempt={attempt + 1} size={entry.Buffer.ContentLength}");
#endif
                            entry.Buffer.Append(buffer.AsSpan(offset, payloadCount));
                            windowBytes += payloadCount;
                            var elapsedSec = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - windowStart) / System.Diagnostics.Stopwatch.Frequency;
                            if (windowBytes >= 256 * 1024 || elapsedSec >= 0.5)
                            {
                                _throughput.Record(windowBytes, TimeSpan.FromSeconds(elapsedSec));
                                windowBytes = 0;
                                windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                            }
                        }
                        if (windowBytes > 0)
                        {
                            var elapsedSec = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - windowStart) / System.Diagnostics.Stopwatch.Frequency;
                            if (elapsedSec > 0) _throughput.Record(windowBytes, TimeSpan.FromSeconds(elapsedSec));
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }

                    if (entry.Buffer.ContentLength > 0 && entry.Buffer.Length < entry.Buffer.ContentLength)
                        throw new IOException("媒体分片读取未完整，尝试断点续传。");
                    var completedLength = entry.Buffer.Length;
                    entry.Buffer.Complete();
                    if (entry.Buffer.Error is not null) throw entry.Buffer.Error;
                    if (!_sessions.ContainsKey(segId) || prefetchToken.IsCancellationRequested) throw new OperationCanceledException(prefetchToken);
                    if (entry.DurationSeconds > 0.2 && completedLength > 0)
                    {
                        var segRate = completedLength / entry.DurationSeconds;
                        var prev = Volatile.Read(ref _observedHlsBitrateBytesPerSec);
                        Volatile.Write(ref _observedHlsBitrateBytesPerSec, prev <= 0 ? segRate : prev * 0.7 + segRate * 0.3);
                    }
                    return;
                }
                catch (Exception ex) when (attempt + 1 < maxAttempts && !prefetchToken.IsCancellationRequested &&
                    ex is IOException or HttpRequestException { StatusCode: null } or OperationCanceledException &&
                    (entry.Buffer.Length == 0 || entry.Buffer.ContentLength > entry.Buffer.Length))
                {
                    await Task.Delay(PrefetchRetryDelay(attempt, null), prefetchToken).ConfigureAwait(false);
                }
            }
            throw new IOException("媒体分片预取重试耗尽。");
        }
        catch (Exception ex)
        {
            entry.Buffer.Fail(ex);
            var remainedCached = _segmentPrefetches.TryRemove(new KeyValuePair<string, SegmentDownload>(segId, entry));
            ReleaseSegmentBudget(entry);
            if (remainedCached) entry.Buffer.Dispose();
        }
        finally
        {
            if (acquired)
            {
                try { gate.Release(); } catch (ObjectDisposedException) { }
            }
            if (playlistSession is not null)
            {
                Interlocked.Decrement(ref playlistSession.InflightPrefetches);
                // Chain next lookahead segment in strict order once this segment completes!
                if (!prefetchToken.IsCancellationRequested && entry.Buffer.Error is null &&
                    chainSegments is { Length: > 0 } && _sessions.ContainsKey(entry.OwnerId))
                {
                    ScheduleSegmentPrefetches(chainSegments, entry.OwnerId, playlistSession, agent, entry.IsLive, prefetchToken);
                }
            }
        }
    }

    private static TimeSpan PrefetchRetryDelay(int attempt, TimeSpan? retryAfter)
    {
        var ms = retryAfter is { } v ? Math.Clamp(v.TotalMilliseconds, 200, 3000) : Math.Min(2500, 250 * (1 << attempt));
        return TimeSpan.FromMilliseconds(Math.Clamp(ms * (0.85 + Random.Shared.NextDouble() * 0.3), 180, 3000));
    }

    private async Task<bool> TryPeekPrefetchedSegmentAsync(string id, Stream stream, bool allowKeepAlive)
    {
        if (!_segmentPrefetches.TryGetValue(id, out var entry)) return false;
        if (!entry.Buffer.TryCopyCompleted(out var data, out var contentType)) return false;
        await WriteResponseHeadAsync(stream, 200, "OK", contentType, data.Length, keepAlive: allowKeepAlive).ConfigureAwait(false);
        await stream.WriteAsync(data, _cts.Token).ConfigureAwait(false);
        return true;
    }

    private async Task<(bool Handled, bool KeepAlive)> TryServePrefetchedSegmentAsync(string id, Stream stream, bool allowKeepAlive,
        HlsTransportClock.Segment? timing, VodRead? demand)
    {
        if (!_segmentPrefetches.TryRemove(id, out var entry)) return (false, false);
        Volatile.Write(ref _activeHlsOwner, entry.OwnerId);
        try
        {
            // Ready completes with false on failure. Never fall back to a second response
            // if writing the downstream status or the payload itself failed.
            if (!await entry.Buffer.Ready.WaitAsync(demand?.Token ?? _cts.Token).ConfigureAwait(false) || entry.Buffer.Error != null)
            {
                if (entry.Buffer.Error is HttpRequestException { StatusCode: { } status } &&
                    (int)status is 401 or 403 or 404 or 410 or 451)
                {
                    await WriteResponseHeadAsync(stream, (int)status, status.ToString(), "text/plain", 0,
                        keepAlive: allowKeepAlive).ConfigureAwait(false);
                    return (true, allowKeepAlive);
                }
                return (false, false);
            }
            var expected = entry.Buffer.ContentLength;
            var useKeepAlive = allowKeepAlive && expected >= 0;
            await WriteResponseHeadAsync(stream, 200, "OK", entry.Buffer.ContentType, expected, keepAlive: useKeepAlive).ConfigureAwait(false);
            await using var reader = entry.Buffer.OpenStream();
            var copied = await CopyToClientAsync(reader, stream, applyReadIdleTimeout: false,
                clock: timing == null ? null : new HlsTransportClock(timing), demand: demand).ConfigureAwait(false);
            return (true, useKeepAlive && copied == expected);
        }
        finally
        {
            ReleaseSegmentBudget(entry);
            entry.Buffer.Dispose();
        }
    }

    private long GetOwnerSegmentBytes(string ownerId)
    {
        lock (_segmentBudgetSync)
            return _segmentOwnerBytes.GetValueOrDefault(ownerId);
    }

    private bool TryReserveSegmentBytes(SegmentDownload entry, int count)
    {
        lock (_segmentBudgetSync)
        {
            var ownerBytes = _segmentOwnerBytes.GetValueOrDefault(entry.OwnerId);
            var dynamicOwner = Volatile.Read(ref _dynamicMaxOwnerCacheBytes);
            var dynamicGlobal = Volatile.Read(ref _dynamicMaxGlobalCacheBytes);
            var ownerLimit = entry.IsLive ? Math.Min(MaxLiveHlsSegmentCacheBytes, dynamicOwner) : dynamicOwner;
            if (_segmentCacheBytes + count > dynamicGlobal || ownerBytes + count > ownerLimit) return false;
            _segmentCacheBytes += count;
            _segmentOwnerBytes[entry.OwnerId] = ownerBytes + count;
            entry.ReservedBytes += count;
            return true;
        }
    }

    private void ReleaseSegmentBudget(SegmentDownload entry)
    {
        lock (_segmentBudgetSync)
        {
            var bytes = entry.ReservedBytes;
            if (bytes <= 0) return;
            entry.ReservedBytes = 0;
            _segmentCacheBytes = Math.Max(0, _segmentCacheBytes - bytes);
            var ownerBytes = Math.Max(0, _segmentOwnerBytes.GetValueOrDefault(entry.OwnerId) - bytes);
            if (ownerBytes == 0) _segmentOwnerBytes.Remove(entry.OwnerId);
            else _segmentOwnerBytes[entry.OwnerId] = ownerBytes;
        }
    }

    private void ReleaseSegmentEntry(string id)
    {
        if (!_segmentPrefetches.TryRemove(id, out var entry)) return;
        if (!entry.Buffer.IsCompleted) entry.Buffer.Fail(new OperationCanceledException("媒体分片会话已释放。"));
        ReleaseSegmentBudget(entry);
        entry.Buffer.Dispose();
    }

    // A completed jump target can be far behind the old playback cursor.
    // Do not discard it while VLC drains old packets. Use entry identity
    // so a concurrent replacement cannot be evicted by a stale key.
    private void EvictSegment(KeyValuePair<string, SegmentDownload> pair)
    {
        var entry = pair.Value;
        if (_sessions.TryGetValue(entry.OwnerId, out var playlist))
        {
            lock (playlist.Sync)
            {
                if (playlist.Destination?.Index == entry.SegmentIndex ||
                    playlist.LastRequestedSegmentIndex == entry.SegmentIndex ||
                    !_segmentPrefetches.TryRemove(pair)) return;
            }
        }
        else if (!_segmentPrefetches.TryRemove(pair)) return;
        ReleaseSegmentBudget(entry);
        entry.Buffer.Dispose();
    }

    private void TrimSegmentCache(string ownerId)
    {
        var hasOwner = _sessions.TryGetValue(ownerId, out var owner);
        var current = hasOwner ? owner!.LastRequestedSegmentIndex : -1L;
        var isLiveOwner = hasOwner && owner!.IsLive;
        var maxAhead = isLiveOwner ? MaxLiveLookaheadSegments + 2 : MaxVodLookaheadSegments + 4;
        var stale = _segmentPrefetches.Where(pair => pair.Value.OwnerId == ownerId && pair.Value.Buffer.IsCompleted &&
            pair.Value.Buffer.Error is null && current >= 0 &&
            (pair.Value.SegmentIndex < current - (pair.Value.IsLive ? 0 : 2) ||
             pair.Value.SegmentIndex > current + maxAhead))
            .ToArray();
        foreach (var pair in stale) EvictSegment(pair);

        var dynamicOwner = Volatile.Read(ref _dynamicMaxOwnerCacheBytes);
        var ownerLimit = isLiveOwner ? Math.Min(MaxLiveHlsSegmentCacheBytes, dynamicOwner) : dynamicOwner;
        if (GetOwnerSegmentBytes(ownerId) >= ownerLimit * 0.85)
        {
            var furthestOwner = _segmentPrefetches
                .Where(pair => pair.Value.OwnerId == ownerId && pair.Value.Buffer.IsCompleted && pair.Value.Buffer.Error is null)
                .OrderByDescending(pair => current >= 0 ? Math.Abs(pair.Value.SegmentIndex - current) : 0L)
                .ThenBy(pair => pair.Value.CreatedAtTick)
                .ToArray();
            foreach (var pair in furthestOwner)
            {
                EvictSegment(pair);
                if (GetOwnerSegmentBytes(ownerId) < ownerLimit * 0.75) break;
            }
        }

        var globalLimit = Volatile.Read(ref _dynamicMaxGlobalCacheBytes);
        if (Volatile.Read(ref _segmentCacheBytes) < globalLimit * 0.85) return;
        var oldest = _segmentPrefetches.Where(pair => pair.Value.Buffer.IsCompleted && pair.Value.Buffer.Error is null)
            .OrderBy(pair => pair.Value.CreatedAtTick).ToArray();
        foreach (var pair in oldest)
        {
            EvictSegment(pair);
            if (Volatile.Read(ref _segmentCacheBytes) < globalLimit * 0.75) break;
        }
    }

    private async Task SendPngWrappedSegmentAsync(Stream downstream, Stream upstream, long length, string originalContentType, Dictionary<string, string> headers)
    {
        var buffer = new byte[4096];
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        var read = await upstream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: readTimeout.Token).ConfigureAwait(false);
        var offset = FindPngWrappedTs(buffer.AsSpan(0, read), length);
        if (offset > 0)
        {
            if (length >= 0) length -= offset;
            headers.Remove("Content-Disposition");
            headers.Remove("ETag");
        }
        await WriteResponseHeadAsync(downstream, 200, "OK", offset > 0 ? "video/mp2t" : originalContentType, length, headers).ConfigureAwait(false);
        if (read > offset)
            await downstream.WriteAsync(buffer.AsMemory(offset, read - offset), _cts.Token).ConfigureAwait(false);
        await CopyToClientAsync(upstream, downstream).ConfigureAwait(false);
    }

    private static int FindPngWrappedTs(ReadOnlySpan<byte> bytes, long length)
    {
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        if (!bytes.StartsWith(pngSignature)) return 0;
        const int packetLength = 188;
        for (var offset = 8; bytes.Length - offset >= 12;)
        {
            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (chunkLength > bytes.Length - offset - 12) return 0;
            var isEnd = chunkLength == 0 && bytes.Slice(offset + 4, 4).SequenceEqual("IEND"u8);
            offset += (int)chunkLength + 12;
            if (!isEnd) continue;
            var hasPackets = bytes.Length - offset > 2 * packetLength &&
                bytes[offset] == 0x47 && bytes[offset + packetLength] == 0x47 && bytes[offset + 2 * packetLength] == 0x47;
            return hasPackets && (length < 0 || (length - offset) % packetLength == 0) ? offset : 0;
        }
        return 0;
    }

    private static bool TryResolveClientRange(string? range, long totalLength, out long start, out long endInclusive, out bool clientHasRange)
    {
        start = 0;
        endInclusive = totalLength - 1;
        clientHasRange = false;
        if (totalLength <= 0) return false;
        if (range is null) return true;
        if (!RangeHeaderValue.TryParse(range, out var parsed) || parsed.Unit != "bytes" || parsed.Ranges.Count != 1) return false;
        var segment = parsed.Ranges.Single();
        if (segment.From is { } from)
        {
            if (from < 0 || from >= totalLength) return false;
            start = from;
            endInclusive = segment.To is { } to ? Math.Min(to, totalLength - 1) : totalLength - 1;
            if (endInclusive < start) return false;
        }
        else if (segment.To is { } suffix && suffix > 0)
        {
            start = Math.Max(0, totalLength - suffix);
            endInclusive = totalLength - 1;
        }
        else return false;
        clientHasRange = true;
        return true;
    }

    private sealed record PlannedBlock(long Start, long? ClientEnd, bool ClientHasRange, long BlockIndex, int BlockSize, string InitialRange);

    internal static string ResolveContentType(HttpResponseMessage response, string? declared)
    {
        var upstream = AudioMedia.NormalizeType(response.Content.Headers.ContentType?.MediaType);
        if (upstream is null or "application/octet-stream" or "binary/octet-stream" && AudioMedia.IsAudioType(declared))
            return declared!;
        return upstream ?? "application/octet-stream";
    }

    private static PlannedBlock? PlanBlockFetch(Session session, string? range)
    {
        if (session.Provider is null && !session.Result.UseBoundedRanges) return null;
        if (HlsManifest.IsPlaylist(session.Result.Url, session.Result.ContentType) ||
            DashManifest.IsPlaylist(session.Result.Url, session.Result.ContentType))
            return null;
        if (session.Result.FileExtension is { } ext && CloudSubtitleFiles.IsSubtitle("a" + ext))
            return null;

        var isAudio = AudioMedia.IsAudioType(session.Result.ContentType) ||
            session.Result.FileExtension is { } audioExt && AudioMedia.Extensions.Contains(audioExt);
        var blockSize = isAudio
            ? Math.Clamp(Math.Min(session.ChunkSize, 512 * 1024), 512 * 1024, 1024 * 1024)
            : Math.Clamp(session.ChunkSize, 1024 * 1024, 4 * 1024 * 1024);
        var start = 0L;
        long? cap = null;
        if (range is not null)
        {
            if (!RangeHeaderValue.TryParse(range, out var parsed) || parsed.Unit != "bytes" ||
                parsed.Ranges.Count != 1 || parsed.Ranges.Single() is not { From: { } from } segment) return null;
            start = from;
            cap = segment.To;
        }
        if (start < 0 || start > long.MaxValue - blockSize) return null;
        var blockIndex = start / blockSize;
        var blockStart = blockIndex * blockSize;
        var blockEnd = blockStart + blockSize - 1;
        return new PlannedBlock(start, cap, range is not null, blockIndex, blockSize, $"bytes={blockStart}-{blockEnd}");
    }

    private static bool AcceptInitialRange(HttpResponseMessage response, PlannedBlock plan)
    {
        var blockStart = plan.BlockIndex * plan.BlockSize;
        return response.StatusCode == HttpStatusCode.PartialContent &&
            response.Content.Headers.ContentType?.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) != true &&
            response.Content.Headers.ContentRange is { Unit: "bytes", From: { } from, To: { } to, Length: { } total } &&
            from == blockStart && to == Math.Min(blockStart + plan.BlockSize, total) - 1 &&
            plan.Start < total &&
            response.Content.Headers.ContentLength == to - from + 1;
    }

    private async Task<(HttpResponseMessage Response, Uri FinalUri, IReadOnlyDictionary<string, string> Headers)> SendUpstreamAsync(
        HttpMethod method, Uri origin, Uri currentUri, IReadOnlyDictionary<string, string> headers, string? range, string? agent,
        bool recoverVodDemand = false, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, token);
        deadline.CancelAfter(TimeSpan.FromSeconds(18));
        var uri = currentUri;
        var retry = 0;
        var retryLimit = recoverVodDemand && method == HttpMethod.Get ? 7 : 1;
        for (var count = 0; ; )
        {
            var scoped = new Dictionary<string, string>(MediaRequestHeaders.ForTarget(headers, origin, uri), StringComparer.OrdinalIgnoreCase);
            if (agent is not null) scoped.TryAdd("User-Agent", agent);
            using var request = new HttpRequestMessage(method, uri);
            foreach (var (name, value) in scoped)
                if (!name.Equals("Host", StringComparison.OrdinalIgnoreCase) && !name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(name, value);
            if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
            HttpResponseMessage response;
            try
            {
                response = await (SourceHttpClient.IsPublicHttpAddress(origin) ? _publicHttp : _http)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (retry < retryLimit && CanRetryBeforeHeaders(method, ex, deadline.Token))
            {
                // Rebuild the request with the same scoped headers and Range. Never replay
                // after receiving headers, extend the original deadline or reset redirect limits.
                var delay = retry == 0 ? TimeSpan.FromMilliseconds(180) : PrefetchRetryDelay(retry, null);
                retry++;
                Diagnostics.Log($"媒体响应头前中断，原位置重试 {retry}/{retryLimit} ({ex.HttpRequestError})");
                await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
                continue;
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is null)
                return (response, uri, scoped);
            using (response)
            {
                if (count++ >= 7 || !Uri.TryCreate(uri, response.Headers.Location, out var target) || target.Scheme is not ("http" or "https") ||
                    target.UserInfo.Length > 0 || SourceHttpClient.IsPublicHttpAddress(origin) && !SourceHttpClient.IsPublicHttpAddress(target))
                    throw new InvalidDataException("媒体重定向无效。");
                if (uri.Scheme == "https" && target.Scheme == "http")
                {
                    // OTTIPTV advertises Huya's FLV edge with an HTTP URL. That edge also serves HTTPS.
                    if (!target.IsDefaultPort || !uri.IdnHost.EndsWith(".ottiptv.cc", StringComparison.OrdinalIgnoreCase) ||
                        !target.IdnHost.EndsWith(".flv.huya.com", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("媒体重定向无效。");
                    target = new UriBuilder(target) { Scheme = "https", Port = -1 }.Uri;
                }
                uri = target;
            }
        }
    }

    internal static bool CanRetryBeforeHeaders(HttpMethod method, HttpRequestException error, CancellationToken token) =>
        !token.IsCancellationRequested && (method == HttpMethod.Get || method == HttpMethod.Head) &&
        error.StatusCode is null && error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded;

    private string RewriteDashManifest(string text, Uri baseUri, Session session)
    {
        XDocument doc;
        try
        {
            using var reader = new StringReader(text.TrimStart('\uFEFF'));
            using var xml = XmlReader.Create(reader, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 4 * 1024 * 1024
            });
            doc = XDocument.Load(xml);
        }
        catch (XmlException) { return text; }

        var root = doc.Root;
        if (root?.Name.LocalName != "MPD") return text;
        var ns = root.Name.Namespace;
        var original = new Uri(session.Result.Url);
        var needsProxy = session.Result.Headers.Count > 0;

        string MapDashBase(Uri resolved)
        {
            if (!needsProxy) return resolved.AbsoluteUri;
            var scoped = MediaRequestHeaders.ForTarget(session.Result.Headers, original, resolved);
            var isDirectory = resolved.AbsolutePath.EndsWith('/');
            var cacheKey = (isDirectory ? "dashdir:" : "dashfile:") + resolved.AbsoluteUri;
            return session.Resources.GetOrAdd(cacheKey, _ => new Lazy<string>(() =>
                RegisterCore(new CloudPlayResult(resolved.AbsoluteUri, scoped),
                    session.Provider, session.Threads, Math.Max(1, session.ChunkSize / (1024 * 1024)),
                    null, session.Refresh, session.PreserveTimeline, session.IsLive, session.Cleanup,
                    isDashBase: isDirectory))).Value;
        }

        var defaultDir = new Uri(baseUri, ".");
        if (string.IsNullOrEmpty(defaultDir.Query) && !string.IsNullOrEmpty(baseUri.Query))
            defaultDir = new UriBuilder(defaultDir) { Query = baseUri.Query }.Uri;

        var existingRootBases = root.Elements(ns + "BaseURL").ToArray();
        if (existingRootBases.Length == 0)
            root.AddFirst(new XElement(ns + "BaseURL", MapDashBase(defaultDir)));

        foreach (var baseUrl in root.Descendants(ns + "BaseURL").ToArray())
        {
            var raw = baseUrl.Value.Trim();
            if (string.IsNullOrEmpty(raw) || raw.StartsWith(BaseUrl, StringComparison.Ordinal)) continue;
            if (!Uri.TryCreate(baseUri, raw, out var resolved) || !MediaRequestHeaders.IsHttpAddress(resolved) ||
                SourceHttpClient.IsPublicHttpAddress(original) && !SourceHttpClient.IsPublicHttpAddress(resolved))
                throw new InvalidDataException("DASH 清单包含未通过公网安全校验的地址。");
            if (!Uri.TryCreate(raw, UriKind.Absolute, out _) && MediaRequestHeaders.SameOrigin(baseUri, resolved) &&
                string.IsNullOrEmpty(resolved.Query) && !string.IsNullOrEmpty(baseUri.Query))
                resolved = new UriBuilder(resolved) { Query = baseUri.Query }.Uri;
            baseUrl.Value = MapDashBase(resolved);
        }

        return doc.ToString(SaveOptions.DisableFormatting);
    }

    // Bilibili's three-entry live window often still lists an expired oldest segment (404)
    // when the next two are already available. Native HLS starts at that oldest sequence.
    // Move the initial lower bound only. Repeated reads of that same window are idempotent.
    // Never substitute a later fragment for an earlier ID or shift subsequent live updates.
    internal static void SelectLiveOpeningWindow(string[] lines, Uri origin, ref long openingSequence)
    {
        if (!(origin.IdnHost.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase) ||
              origin.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)) ||
            lines.Length is < 12 or > 20) return;
        const string sequence = "#EXT-X-MEDIA-SEQUENCE:";
        const string time = "#EXT-X-PROGRAM-DATE-TIME:";
        var sequenceLine = -1;
        var first = -1;
        var parts = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (first < 0 && line.StartsWith(sequence, StringComparison.Ordinal))
            {
                if (sequenceLine >= 0) return;
                sequenceLine = i;
                continue;
            }
            if (first < 0 && (line == "#EXTM3U" || line.StartsWith("#EXT-X-VERSION:", StringComparison.Ordinal) ||
                line.StartsWith("#EXT-X-ALLOW-CACHE:", StringComparison.Ordinal) ||
                line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))) continue;
            // Only self-contained, independently timestamped TS entries are eligible.
            if (!line.StartsWith(time, StringComparison.Ordinal) || i + 2 >= lines.Length ||
                !lines[i + 1].TrimStart().StartsWith("#EXTINF:", StringComparison.Ordinal) ||
                !Uri.TryCreate(origin, lines[i + 2].Trim(), out var segment) ||
                segment.Scheme != "https" || segment.IdnHost != origin.IdnHost ||
                !segment.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) return;
            if (first < 0) first = i;
            parts++;
            i += 2;
        }
        if (parts != 3 || sequenceLine < 0 ||
            !long.TryParse(lines[sequenceLine].Trim().AsSpan(sequence.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number > long.MaxValue - 3) return;
        var original = Interlocked.CompareExchange(ref openingSequence, number, -1);
        if (original >= 0 && original != number) return;
        lines[sequenceLine] = sequence + (number + 1).ToString(CultureInfo.InvariantCulture);
        lines[first] = lines[first + 1] = lines[first + 2] = "";
    }

    private string RewritePlaylist(string text, Uri baseUri, Session session, out HlsCleanupReport? cleanup, bool skipColdStart = false)
    {
        var preserveTimeline = session.PreserveTimeline || HlsPlaylistCleaner.HasSeparateRenditions(text);
        cleanup = null;
        HlsRepeat[]? repeats = null;
        if (!session.IsLive && !preserveTimeline && _cleanHls())
        {
            var cached = Volatile.Read(ref session.CleanedPlaylist);
            if (cached == null || cached.Origin != baseUri || cached.Original != text)
            {
                var cleaned = HlsPlaylistCleaner.Analyze(text);
                if (cleaned.Report == null && !session.Result.UnwrapPngHlsSegments &&
                    HlsRepeatFilter.Inspect(baseUri, text) is { } repeated)
                {
                    if (repeated.Verified) cleaned = repeated.Apply();
                    else repeats = repeated.Repeats;
                }
                cached = new CachedCleanup(baseUri, text, cleaned, repeats);
                if ((cleaned.Report != null || repeats != null) && text.Length <= 512 * 1024)
                    Volatile.Write(ref session.CleanedPlaylist, cached);
            }
            text = cached.Result.Playlist;
            cleanup = cached.Result.Report;
            repeats = cached.Repeats;
        }
        var segmentIds = new List<string>();
        var segmentDurations = new List<double>();
        var liveKeys = new HashSet<string>(StringComparer.Ordinal);
        var original = new Uri(session.Result.Url);
        string Resolve(string value, bool isPngWrappedSegment = false, bool trackSegment = false,
            HlsTransportClock.Segment? timing = null)
        {
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
            if (!Uri.TryCreate(baseUri, value, out var uri) || !MediaRequestHeaders.IsHttpAddress(uri) ||
                SourceHttpClient.IsPublicHttpAddress(original) && !SourceHttpClient.IsPublicHttpAddress(uri))
                throw new InvalidDataException("播放列表中包含无效的媒体地址。");
            if (!Uri.TryCreate(value, UriKind.Absolute, out _) && MediaRequestHeaders.SameOrigin(baseUri, uri) &&
                string.IsNullOrEmpty(uri.Query) && !string.IsNullOrEmpty(baseUri.Query))
                uri = new UriBuilder(uri) { Query = baseUri.Query }.Uri;
            var scoped = MediaRequestHeaders.ForTarget(session.Result.Headers, original, uri);
            var cacheKey = (preserveTimeline ? "original:" : "") + (isPngWrappedSegment ? ".ts:" : "") + uri.AbsoluteUri;
            // Identical URIs can occur in several periods with different playback clocks.
            if (timing != null) cacheKey = $"ts:{timing.Target}:" + cacheKey;
            liveKeys.Add(cacheKey);
            var proxied = session.Resources.GetOrAdd(cacheKey, _ => new Lazy<string>(() =>
                RegisterCore(new CloudPlayResult(uri.AbsoluteUri, scoped, FileExtension: isPngWrappedSegment ? ".ts" : null)
                {
                    UnwrapPngHlsSegments = session.Result.UnwrapPngHlsSegments
                }, session.Provider, session.Threads, Math.Max(1, session.ChunkSize / (1024 * 1024)),
                    null, null, preserveTimeline, session.IsLive, session.Cleanup, transportTiming: timing))).Value;
            if (trackSegment && Uri.TryCreate(proxied, UriKind.Absolute, out var proxiedUri))
            {
                var segId = proxiedUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('.', 2)[0];
                if (!string.IsNullOrEmpty(segId)) segmentIds.Add(segId);
            }
            return proxied;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (session.IsLive && !skipColdStart)
            SelectLiveOpeningWindow(lines, baseUri, ref session.OpeningMediaSequence);
        var isMediaPlaylist = Array.Exists(lines, static line => line.TrimStart().StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase));
        var isLive = session.IsLive || isMediaPlaylist && !Array.Exists(lines, static line => line.Trim().Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase));
        if (isLive) session.IsLive = true;
        var timings = isMediaPlaylist && !isLive && !session.Result.UnwrapPngHlsSegments && !preserveTimeline &&
            session.Provider == null ? HlsTransportClock.Plan(baseUri, lines) : null;
        if (timings != null)
        {
            text = string.Join('\n', lines);
            Diagnostics.Log(timings.Any(static t => t?.RebasePcr == true)
                ? "HLS 分片时钟校准已启用" : "HLS 分片连续计数校准已启用");
        }
        if (!isLive && isMediaPlaylist && session.Id is { } owner && HlsVodTimeline.Read(text) is { } timeline)
            session.Cleanup.PublishTimeline(owner, repeats == null ? timeline : timeline with { Repeats = repeats });
        long mediaSequence = 0;
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                _ = long.TryParse(trimmed[22..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out mediaSequence);
                break;
            }
        }
        var hasByteRange = isMediaPlaylist &&
            Array.Exists(lines, static line => line.TrimStart().StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase));
        var hasWrappedSegments = session.Result.UnwrapPngHlsSegments && isMediaPlaylist && !hasByteRange;
        var enableLookahead = isMediaPlaylist && !hasByteRange && _smartPrefetch();
        var trackSegments = enableLookahead || (isMediaPlaylist && !isLive && !hasByteRange && !hasWrappedSegments);
        var pendingDuration = 0d;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[8..].Split(',', 2)[0];
                _ = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration);
            }
            else if (!line.StartsWith('#'))
            {
                var before = segmentIds.Count;
                lines[i] = Resolve(line, hasWrappedSegments, trackSegment: trackSegments, timing: timings?[i]);
                if (segmentIds.Count > before) segmentDurations.Add(pendingDuration);
                pendingDuration = 0;
            }
            else if (line.Contains("URI=", StringComparison.OrdinalIgnoreCase))
                lines[i] = HlsUriAttrPattern().Replace(lines[i], match => "URI=\"" + Resolve(match.Groups[1].Value) + "\"");
        }

        if (isLive && isMediaPlaylist && liveKeys.Count > 0)
        {
            List<string>? expiredValues = null;
            lock (session.Sync)
            {
                var keepPrevious = session.CurrentLiveResourceKeys;
                session.PreviousLiveResourceKeys = keepPrevious;
                session.CurrentLiveResourceKeys = liveKeys;
                foreach (var key in session.Resources.Keys.ToArray())
                {
                    if (liveKeys.Contains(key) || (keepPrevious is not null && keepPrevious.Contains(key))) continue;
                    if (session.Resources.TryRemove(key, out var lazy) && lazy.IsValueCreated)
                        (expiredValues ??= []).Add(lazy.Value);
                }
            }
            if (expiredValues is not null)
                foreach (var expiredUrl in expiredValues) ReleaseAddress(expiredUrl);
        }

        if (trackSegments && segmentIds.Count > 1)
        {
            var ownerId = session.Id ?? _sessions.FirstOrDefault(pair => ReferenceEquals(pair.Value, session)).Key;
            var allLinks = new HlsSegmentLink[segmentIds.Count];
            for (var i = 0; i < segmentIds.Count; i++)
                allLinks[i] = new(segmentIds[i], i < segmentDurations.Count ? segmentDurations[i] : 4, mediaSequence + i);
            session.AllSegments = allLinks;

            for (var i = 0; i < segmentIds.Count; i++)
            {
                if (_sessions.TryGetValue(segmentIds[i], out var segSession))
                {
                    segSession.PlaylistOwnerId = ownerId;
                    segSession.SegmentIndex = mediaSequence + i;
                    if (enableLookahead && i < segmentIds.Count - 1)
                    {
                        var count = Math.Min(isLive ? MaxLiveLookaheadSegments : MaxVodLookaheadSegments, segmentIds.Count - 1 - i);
                        var next = new HlsSegmentLink[count];
                        for (var j = 0; j < count; j++)
                        {
                            var index = i + 1 + j;
                            next[j] = allLinks[index];
                        }
                        segSession.NextSegments = next;
                    }
                }
            }

            // Cold-start VOD fast-start: immediately pre-warm Segment 0 while LibVLC parses the M3U8!
            if (enableLookahead && !isLive && !skipColdStart && !string.IsNullOrEmpty(ownerId) && session.LastRequestedSegmentIndex < 0 &&
                !_segmentPrefetches.ContainsKey(allLinks[0].Id) &&
                _sessions.TryGetValue(allLinks[0].Id, out var firstSeg) && !firstSeg.Result.UnwrapPngHlsSegments)
            {
                CancellationToken prefetchToken = default;
                var canStart = false;
                lock (session.Sync)
                {
                    if (!session.Released)
                    {
                        session.HlsPrefetchCts ??= CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        prefetchToken = session.HlsPrefetchCts.Token;
                        canStart = true;
                    }
                }
                if (canStart)
                {
                    var entry = new SegmentDownload(ownerId, allLinks[0].SegmentIndex, allLinks[0].DurationSeconds, isLive: false);
                    if (_segmentPrefetches.TryAdd(allLinks[0].Id, entry))
                        _ = PrefetchSegmentAsync(allLinks[0].Id, entry, firstSeg, null, session, allLinks, prefetchToken);
                }
            }
        }
        return string.Join('\n', lines);
    }

    private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxRequestHeaderBytes);
        try
        {
            var used = 0;
            while (used < MaxRequestHeaderBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(used, MaxRequestHeaderBytes - used), token).ConfigureAwait(false);
                if (read == 0) break;
                var searchStart = Math.Max(0, used - 3);
                used += read;
                var end = buffer.AsSpan(searchStart, used - searchStart).IndexOf("\r\n\r\n"u8);
                if (end >= 0) return Encoding.Latin1.GetString(buffer, 0, searchStart + end);
            }
            return null;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static Dictionary<string, string> ParseHeaders(string[] lines)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var split = line.IndexOf(':');
            if (split > 0) result[line[..split].Trim()] = line[(split + 1)..].Trim();
        }
        return result;
    }

    private sealed class ClientDisconnectedException : IOException { }

    internal static bool MatchesContinuation(HttpResponseMessage response, long from, long to, long? total, EntityTagHeaderValue? tag)
    {
        return response.StatusCode == HttpStatusCode.PartialContent && from >= 0 && to >= from &&
            response.Content.Headers.ContentRange is { Unit: "bytes" } range && range.From == from && range.To == to &&
            (!total.HasValue || range.Length == total) &&
            (response.Content.Headers.ContentLength is not { } length || length == to - from + 1) &&
            (tag is not { IsWeak: false } || response.Headers.ETag is not { } actual || tag.Equals(actual));
    }

    private async Task<bool> CopyPassThroughWithResumeAsync(
        HttpResponseMessage initialResponse,
        Stream destination,
        Session session,
        Uri origin,
        Uri currentUri,
        IReadOnlyDictionary<string, string> currentHeaders,
        string? agent,
        bool supportsResume,
        long startOffset,
        long expectedLength, bool isPreviewRequest, VodRead? demand = null)
    {
        var token = demand?.Token ?? _cts.Token;
        var current = initialResponse;
        var initialTag = initialResponse.Headers.ETag;
        var clock = !isPreviewRequest && startOffset == 0 && initialResponse.StatusCode == HttpStatusCode.OK &&
            session.TransportTiming is { } timing ? new HlsTransportClock(timing) : null;
        var entityLength = initialResponse.Content.Headers.ContentRange?.Length ??
            (initialResponse.StatusCode == HttpStatusCode.OK ? initialResponse.Content.Headers.ContentLength : null);
        long totalSent = 0;
        var maxConsecutiveResumes = isPreviewRequest ? 1 : 4;
        var maxTotalResumes = isPreviewRequest ? 1 : 40;
        var consecutiveResumes = 0;
        var totalResumes = 0;
        try
        {
            while (true)
            {
                var remaining = expectedLength > 0 ? expectedLength - totalSent : -1L;
                if (expectedLength > 0 && remaining <= 0) break;

                var sentBeforeAttempt = totalSent;
                var upstreamFailed = false;
                try
                {
                    await using var source = await current.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await CopyToClientAsync(source, destination, measureThroughput: !isPreviewRequest, applyReadIdleTimeout: true,
                        maxBytes: remaining, onBytesWritten: written => totalSent += written, clock: clock, demand: demand).ConfigureAwait(false);
                    if (expectedLength <= 0 || totalSent >= expectedLength) break;
                    upstreamFailed = true; // Premature EOF before Content-Length
                }
                catch (ClientDisconnectedException)
                {
                    return false;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException &&
                    !token.IsCancellationRequested &&
                    destination is not NetworkStream { Socket.Connected: false })
                {
                    upstreamFailed = true;
                }

                // Replenish consecutive resume budget when the connection transferred substantial media cleanly
                // (CDNs commonly close long-lived HTTP connections every 5-15 minutes during 1-2 hour playback).
                if (totalSent - sentBeforeAttempt >= 512 * 1024)
                    consecutiveResumes = 0;

                if (!upstreamFailed || !supportsResume || expectedLength <= 0 ||
                    consecutiveResumes >= maxConsecutiveResumes || totalResumes >= maxTotalResumes)
                    break;
                if (destination is NetworkStream net && !net.Socket.Connected)
                    break;

                consecutiveResumes++;
                totalResumes++;
                current.Dispose();
                current = null!;
                await Task.Delay(PrefetchRetryDelay(consecutiveResumes - 1, null), token).ConfigureAwait(false);

                var resumeFrom = startOffset + totalSent;
                var resumeTo = startOffset + expectedLength - 1;
                var rangeHeader = $"bytes={resumeFrom}-{resumeTo}";
                var next = await SendUpstreamAsync(HttpMethod.Get, origin, isPreviewRequest ? currentUri : session.ResolvedUri ?? currentUri,
                    isPreviewRequest ? currentHeaders : session.ResolvedHeaders ?? currentHeaders, rangeHeader, agent, token: token).ConfigureAwait(false);
                if (session.Refresh is not null && (int)next.Response.StatusCode is 401 or 403 or 412)
                {
                    next.Response.Dispose();
                    var refreshed = await session.Refresh(token).ConfigureAwait(false);
                    if (!isPreviewRequest)
                    {
                        lock (session.Sync)
                        {
                            session.Result = refreshed;
                            session.ResolvedUri = null;
                            session.ResolvedHeaders = null;
                        }
                    }
                    origin = new Uri(refreshed.Url);
                    next = await SendUpstreamAsync(HttpMethod.Get, origin, origin, refreshed.Headers, rangeHeader, agent, token: token).ConfigureAwait(false);
                }
                current = next.Response;
                currentUri = next.FinalUri;
                currentHeaders = next.Headers;
                if (!MatchesContinuation(current, resumeFrom, resumeTo, entityLength, initialTag))
                    break;
                if (!isPreviewRequest)
                {
                    session.ResolvedUri = currentUri;
                    session.ResolvedHeaders = currentHeaders;
                }
                Diagnostics.Log($"代理透传流自动断点续传成功: resume={totalResumes}, offset={resumeFrom}/{startOffset + expectedLength}");
            }
            return expectedLength >= 0 && totalSent == expectedLength;
        }
        finally
        {
            current?.Dispose();
        }
    }

    private async Task<long> CopyToClientAsync(Stream source, Stream destination, bool measureThroughput = false,
        bool applyReadIdleTimeout = true, long maxBytes = -1, Action<int>? onBytesWritten = null, HlsTransportClock? clock = null,
        VodRead? demand = null)
    {
        var token = demand?.Token ?? _cts.Token;
        clock?.RestartRead();
        var pending = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        long windowBytes = 0;
        long windowReadTicks = 0;
        long copiedTotal = 0;
        try
        {
            using var readIdle = applyReadIdleTimeout ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            while (true)
            {
                if (maxBytes >= 0 && copiedTotal >= maxBytes) break;
                if (destination is NetworkStream net && !net.Socket.Connected) break;
                var toRead = (maxBytes >= 0 ? (int)Math.Min(buffer.Length, maxBytes - copiedTotal) : buffer.Length) - pending;
                var readToken = token;
                if (readIdle is not null)
                {
                    readIdle.CancelAfter(TimeSpan.FromSeconds(30));
                    readToken = readIdle.Token;
                }
                var started = measureThroughput ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                var read = await source.ReadAsync(buffer.AsMemory(pending, toRead), readToken).ConfigureAwait(false);
                // Critical: disarm read-idle timer before writing to the local loopback socket!
                // Low-bitrate audio tracks (64-192kbps) or paused playback can legitimately apply
                // downstream TCP backpressure for 30s-30m+; canceling WriteAsync truncates the stream
                // and silently kills audio mid-playback.
                demand?.Progress();
                readIdle?.CancelAfter(Timeout.InfiniteTimeSpan);
                if (measureThroughput)
                {
                    windowReadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
                    windowBytes += read;
                    var elapsedSec = (double)windowReadTicks / System.Diagnostics.Stopwatch.Frequency;
                    if (windowBytes >= 256 * 1024 || elapsedSec >= 0.5)
                    {
                        if (elapsedSec > 0) _throughput.Record(windowBytes, TimeSpan.FromSeconds(elapsedSec));
                        windowBytes = 0;
                        windowReadTicks = 0;
                    }
                }
                var eof = read == 0;
                if (clock != null)
                {
                    var available = pending + read;
                    // On early EOF with a known length, resume from the last
                    // complete packet. Never leak a partial, unshifted header.
                    if (eof && maxBytes >= 0 && copiedTotal + available < maxBytes) break;
                    read = clock.Transform(buffer.AsSpan(0, available), eof || copiedTotal + available == maxBytes);
                    pending = available - read;
                    if (read == 0 && !eof) continue;
                }
                if (read == 0) break;
                try
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException && !token.IsCancellationRequested)
                {
                    throw new ClientDisconnectedException();
                }
                copiedTotal += read;
                onBytesWritten?.Invoke(read);
                if (eof) break;
                if (pending > 0) buffer.AsSpan(read, pending).CopyTo(buffer);
            }
            if (measureThroughput && windowBytes > 0 && windowReadTicks > 0)
                _throughput.Record(windowBytes, TimeSpan.FromSeconds((double)windowReadTicks / System.Diagnostics.Stopwatch.Frequency));
            return copiedTotal;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task WriteResponseHeadAsync(Stream stream, int status, string reason, string type, long length,
        Dictionary<string, string>? headers = null, bool keepAlive = false, bool seekable = true)
    {
        var connection = keepAlive && length >= 0 ? "keep-alive\r\nKeep-Alive: timeout=15, max=64" : "close";
        var builder = new StringBuilder($"HTTP/1.1 {status} {Sanitize(reason)}\r\nContent-Type: {Sanitize(type)}\r\nAccept-Ranges: {(seekable ? "bytes" : "none")}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: {connection}\r\n");
        if (length >= 0) builder.Append("Content-Length: ").Append(length).Append("\r\n");
        if (headers is not null) foreach (var pair in headers) builder.Append(pair.Key).Append(": ").Append(Sanitize(pair.Value)).Append("\r\n");
        builder.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString())).ConfigureAwait(false);
    }

    private static string Sanitize(string value) => value.Replace("\r", string.Empty).Replace("\n", string.Empty);

    [GeneratedRegex("URI=\\\"([^\\\"]+)\\\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HlsUriAttrPattern();

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        foreach (var id in _sessions.Keys.ToArray()) ReleaseSession(id);
        _sessions.Clear();
        foreach (var id in _segmentPrefetches.Keys.ToArray()) ReleaseSegmentEntry(id);
        _segmentPrefetches.Clear();
        _http.Dispose();
        _publicHttp.Dispose();
        _mediaRangeGate.Dispose();
        _hlsPrefetchGate.Dispose();
        _previewGate.Dispose();
        foreach (var gate in _gates.Values) gate.Dispose();
        _cts.Dispose();
    }
}
