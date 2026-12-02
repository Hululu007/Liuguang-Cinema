using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Http;
using TV.Services.Playback;

namespace TV.Services.Cloud;

internal readonly record struct ProxyPlaybackTelemetry(
    double BytesPerSecond,
    double Stability,
    double BufferedSeconds,
    double AverageRttMs = 0,
    double StreamBitrateBytesPerSec = 0);

public sealed partial class CloudMediaProxy : IDisposable
{
    private sealed class CleanupState
    {
        public HlsCleanupReport? Report;
        public HlsVodTimeline? Timeline;
    }

    private sealed record CachedCleanup(string Original, HlsCleanupResult Result);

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
        public HlsSegmentLink[]? NextSegments { get; set; }
        public HlsSegmentLink[]? AllSegments { get; set; }
        public string? PlaylistOwnerId { get; set; }
        public bool PreserveTimeline { get; init; }
        public bool IsLive { get; set; }
        public int SegmentIndex { get; set; } = -1;
        public int LastRequestedSegmentIndex { get; set; } = -1;
        public CancellationTokenSource? HlsPrefetchCts { get; set; }
        public int InflightPrefetches;
        public readonly object Sync = new();
    }

    private sealed record HlsSegmentLink(string Id, double DurationSeconds);

    private sealed class SegmentDownload(string ownerId, int segmentIndex, double durationSeconds, bool isLive)
    {
        internal string OwnerId { get; } = ownerId;
        internal int SegmentIndex { get; } = segmentIndex;
        internal double DurationSeconds { get; } = durationSeconds;
        internal bool IsLive { get; } = isLive;
        internal ProgressiveSegmentBuffer Buffer { get; } = new();
        internal long ReservedBytes;
        internal long CreatedAtTick { get; } = Environment.TickCount64;
    }

    private const long MaxHlsSegmentCacheBytes = 256L * 1024 * 1024;
    private const long MaxOwnerHlsSegmentCacheBytes = 128L * 1024 * 1024;
    private const long MaxLiveHlsSegmentCacheBytes = 64L * 1024 * 1024;
    private const int MaxLiveLookaheadSegments = 2;
    private const int MaxVodLookaheadSegments = 16;
    private const int MaxProxySessions = 16384;
    private const int MaxRequestHeaderBytes = 32 * 1024;

    private long _dynamicMaxGlobalCacheBytes = MaxHlsSegmentCacheBytes;
    private long _dynamicMaxOwnerCacheBytes = MaxOwnerHlsSegmentCacheBytes;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<CloudProviderKind, SemaphoreSlim> _gates = new();
    private readonly SemaphoreSlim _mediaRangeGate = new(10);
    private readonly SemaphoreSlim _hlsPrefetchGate = new(4);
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
        _listener.Start();
        _authority = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        BaseUrl = $"http://{_authority}/";
        _ = AcceptLoopAsync();
    }

    public string BaseUrl { get; }
    public event EventHandler<CloudProviderKind>? AuthenticationRequired;

    internal ProxyPlaybackTelemetry GetPlaybackTelemetry()
    {
        var throughput = _throughput.Snapshot();
        var owner = Volatile.Read(ref _activeHlsOwner);
        double buffered = 0;
        double streamRate = Volatile.Read(ref _streamBitrateHintBytesPerSec);

        if (!string.IsNullOrEmpty(owner))
        {
            foreach (var entry in _segmentPrefetches.Values)
            {
                if (entry.OwnerId != owner || entry.Buffer.Error is not null) continue;
                if (entry.Buffer.IsCompleted)
                {
                    buffered += entry.DurationSeconds;
                }
                else if (entry.Buffer.ContentLength > 0 && entry.Buffer.Length > 0)
                {
                    // Count real fractional in-progress download progress so weak-network telemetry stays accurate.
                    buffered += entry.DurationSeconds * Math.Clamp((double)entry.Buffer.Length / entry.Buffer.ContentLength, 0, 0.95);
                }
            }
            var hlsRate = Volatile.Read(ref _observedHlsBitrateBytesPerSec);
            if (hlsRate > 0) streamRate = hlsRate;
        }

        if (buffered <= 0.01 && Volatile.Read(ref _activeBlockCache) is { IsDisposed: false } blockCache)
        {
            buffered = blockCache.GetBufferedSeconds(streamRate);
            var blockRate = blockCache.EstimatedBitrateBytesPerSec;
            if (blockRate > 0) streamRate = blockRate;
        }

        return new(throughput.BytesPerSecond, throughput.Stability, buffered, throughput.AverageRttMs, streamRate);
    }

    internal void SetTargetBufferSeconds(double seconds) =>
        SetAdaptiveProfile(seconds, Volatile.Read(ref _recommendedConcurrency), Volatile.Read(ref _streamBitrateHintBytesPerSec));

    internal void SetAdaptiveProfile(double targetBufferSeconds, int recommendedConcurrency, double streamBitrateBytesPerSec = 0)
    {
        var clampedBuffer = double.IsFinite(targetBufferSeconds) ? Math.Clamp(targetBufferSeconds, 6, 36) : 12;
        var clampedConc = Math.Clamp(recommendedConcurrency, 1, 4);
        Volatile.Write(ref _targetBufferSeconds, clampedBuffer);
        Volatile.Write(ref _recommendedConcurrency, clampedConc);
        if (double.IsFinite(streamBitrateBytesPerSec) && streamBitrateBytesPerSec > 0)
            Volatile.Write(ref _streamBitrateHintBytesPerSec, streamBitrateBytesPerSec);
        if (Volatile.Read(ref _activeBlockCache) is { IsDisposed: false } cache)
            cache.SetAdaptiveProfile(clampedBuffer, clampedConc, streamBitrateBytesPerSec);
    }

    internal void ApplyMemoryBudget(long globalMaxBytes, long ownerMaxBytes)
    {
        var global = Math.Clamp(globalMaxBytes, 32L * 1024 * 1024, MaxHlsSegmentCacheBytes);
        var owner = Math.Clamp(ownerMaxBytes, 24L * 1024 * 1024, global);
        Volatile.Write(ref _dynamicMaxGlobalCacheBytes, global);
        Volatile.Write(ref _dynamicMaxOwnerCacheBytes, owner);

        if (Volatile.Read(ref _activeBlockCache) is { IsDisposed: false } cache)
        {
            var isAudio = cache.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
            cache.SetMaxBytes(isAudio ? Math.Min(owner, CloudBlockCache.DefaultAudioMaxCacheBytes) : owner);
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
                    session.ResolvedHeaders ?? session.Result.Headers, null, null, token).ConfigureAwait(false);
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
                    session.ResolvedHeaders ?? session.Result.Headers, planned.InitialRange, null, token).ConfigureAwait(false);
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

    private async Task PrewarmHlsSegmentAtAsync(string ownerId, Session playlistSession, HlsSegmentLink[] segments, long startPositionMs, CancellationToken token)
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
        var targetLink = segments[idx];
        if (!_sessions.TryGetValue(targetLink.Id, out var segSession) || segSession.Result.UnwrapPngHlsSegments) return;
        CancellationToken prefetchToken;
        lock (playlistSession.Sync)
        {
            playlistSession.HlsPrefetchCts ??= CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            prefetchToken = playlistSession.HlsPrefetchCts.Token;
        }
        var entry = new SegmentDownload(ownerId, idx, targetLink.DurationSeconds, isLive: false);
        if (_segmentPrefetches.TryAdd(targetLink.Id, entry))
        {
            _ = PrefetchSegmentAsync(targetLink.Id, entry, segSession, null, playlistSession, null, prefetchToken);
        }
        if (_segmentPrefetches.TryGetValue(targetLink.Id, out var active))
        {
            try { await active.Buffer.Ready.WaitAsync(token).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }

    public string Register(CloudPlayResult result, CloudProviderKind? provider, int threads, int chunkSize, string? manifest = null,
        Func<CancellationToken, Task<CloudPlayResult>>? refresh = null, bool preserveTimeline = false, bool isLive = false) =>
        RegisterCore(result, provider, threads, chunkSize, manifest, refresh, preserveTimeline, isLive, new CleanupState());

    private string RegisterCore(CloudPlayResult result, CloudProviderKind? provider, int threads, int chunkSize, string? manifest,
        Func<CancellationToken, Task<CloudPlayResult>>? refresh, bool preserveTimeline, bool isLive, CleanupState cleanup)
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
            IsLive = isLive
        };
        var extension = DashManifest.IsPlaylist(result.Url, result.ContentType) ? ".mpd" :
            manifest is not null || HlsManifest.IsPlaylist(result.Url, result.ContentType)
                ? ".m3u8" : result.FileExtension ?? Path.GetExtension(origin.AbsolutePath);
        if (extension.Length > 8 || extension.Any(ch => ch != '.' && !char.IsAsciiLetterOrDigit(ch))) extension = string.Empty;
        return BaseUrl + "media/" + id + extension;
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
        if (ReferenceEquals(Volatile.Read(ref _activeBlockCache), session.BlockCache))
            Volatile.Write(ref _activeBlockCache, null);
        if (string.Equals(Volatile.Read(ref _activeHlsOwner), id, StringComparison.Ordinal))
            Volatile.Write(ref _activeHlsOwner, null);
        session.BlockCache?.Dispose();
        session.BlockCache = null;
        if (session.HlsPrefetchCts is { } hlsCts)
        {
            session.HlsPrefetchCts = null;
            try { hlsCts.Cancel(); } catch { }
            hlsCts.Dispose();
        }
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
                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var header = await ReadHeaderAsync(stream, headerTimeout.Token).ConfigureAwait(false);
                if (header is null) return;
                var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;
                var requestParts = lines[0].Split(' ');
                if (requestParts.Length != 3 || requestParts[0] is not ("GET" or "HEAD") ||
                    !requestParts[1].StartsWith("/media/", StringComparison.Ordinal)) return;
                var incoming = ParseHeaders(lines);
                if (!string.Equals(incoming.GetValueOrDefault("Host"), _authority, StringComparison.Ordinal))
                {
                    await WriteResponseHeadAsync(stream, 403, "Forbidden", "text/plain", 0).ConfigureAwait(false);
                    return;
                }
                var id = requestParts[1][7..].Split('.', 2)[0];
                if (!_sessions.TryGetValue(id, out var session))
                {
                    await WriteResponseHeadAsync(stream, 404, "Not Found", "text/plain", 0).ConfigureAwait(false);
                    return;
                }
                session.ExpiresAt = DateTimeOffset.UtcNow.AddHours(4);
                if (session.Manifest is { } master)
                {
                    var dash = DashManifest.IsPlaylist(session.Result.Url, session.Result.ContentType);
                    HlsCleanupReport? cleanup = null;
                    var bytes = Encoding.UTF8.GetBytes(dash ? master : RewritePlaylist(master, new Uri(session.Result.Url),
                        session, out cleanup, skipColdStart: requestParts[0] == "HEAD"));
                    await WriteResponseHeadAsync(stream, 200, "OK", dash ? DashManifest.ContentType : "application/vnd.apple.mpegurl", bytes.Length).ConfigureAwait(false);
                    if (requestParts[0] != "HEAD")
                    {
                        await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                        if (cleanup is not null) Interlocked.CompareExchange(ref session.Cleanup.Report, cleanup, null);
                    }
                    return;
                }

                var head = requestParts[0] == "HEAD";
                var isPngWrappedSegment = session.Result.UnwrapPngHlsSegments && session.Result.FileExtension == ".ts";
                var range = isPngWrappedSegment || HlsManifest.IsPlaylist(session.Result.Url, session.Result.ContentType)
                    ? null : incoming.GetValueOrDefault("Range");
                var agent = incoming.GetValueOrDefault("User-Agent");
                var isPreviewRequest = string.Equals(agent, SeekThumbnailService.PreviewUserAgent, StringComparison.Ordinal);

                if (!isPreviewRequest && !head && range is null && session.PlaylistOwnerId is { } ownerId &&
                    _sessions.TryGetValue(ownerId, out var playlistSession) && session.SegmentIndex >= 0)
                {
                    playlistSession.ExpiresAt = DateTimeOffset.UtcNow.AddHours(4);
                    Volatile.Write(ref _activeHlsOwner, ownerId);
                    CancellationToken prefetchToken = _cts.Token;
                    lock (playlistSession.Sync)
                    {
                        var jumped = playlistSession.LastRequestedSegmentIndex >= 0 &&
                            (session.SegmentIndex < playlistSession.LastRequestedSegmentIndex ||
                             session.SegmentIndex > playlistSession.LastRequestedSegmentIndex + 3);
                        playlistSession.LastRequestedSegmentIndex = session.SegmentIndex;
                        if (jumped || playlistSession.HlsPrefetchCts is null)
                        {
                            if (playlistSession.HlsPrefetchCts is { } oldCts)
                            {
                                try { oldCts.Cancel(); } catch { }
                                oldCts.Dispose();
                            }
                            playlistSession.HlsPrefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        }
                        prefetchToken = playlistSession.HlsPrefetchCts.Token;
                    }
                    var isLiveSeg = session.IsLive || playlistSession.IsLive;
                    var allSegments = playlistSession.AllSegments ?? session.NextSegments;
                    if (_smartPrefetch() && !isPngWrappedSegment)
                    {
                        // Ensure even on-demand HLS segments (e.g. cold seek targets) flow through ProgressiveSegmentBuffer
                        // so they gain 3x retry + HTTP Range 206 mid-segment drop recovery with zero extra latency.
                        var alreadyPrefetched = _segmentPrefetches.TryGetValue(id, out var existingDownload);
                        if (!alreadyPrefetched)
                        {
                            var dur = playlistSession.AllSegments is { } all && session.SegmentIndex < all.Length
                                ? all[session.SegmentIndex].DurationSeconds : 4;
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
                if (!isPreviewRequest && !head && range is null && await TryServePrefetchedSegmentAsync(id, stream).ConfigureAwait(false)) return;

                // 2. Fast-path: Serve directly from already-warmed shared CloudBlockCache (zero upstream RTT on seeks & reconnects!)
                //    For preview thumbnail requests, use RAM cache ONLY when the target block is already cached (e.g. moov/header),
                //    so uncached future seeks never pull full 6-8 MB blocks into main playback RAM.
                if (!head && session.BlockCache is { } existingCache &&
                    TryResolveClientRange(range, existingCache.TotalLength, out var rStart, out var rEnd, out var clientHasRange) &&
                    (!isPreviewRequest || existingCache.HasCachedBlockAt(rStart)))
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
                    await WriteResponseHeadAsync(stream, clientHasRange ? 206 : 200, clientHasRange ? "Partial Content" : "OK",
                        existingCache.ContentType, replyLen, cacheHeaders).ConfigureAwait(false);
                    await using var cachedStream = existingCache.OpenRangeStream(rStart, rEnd, isPreview: isPreviewRequest);
                    await CopyToClientAsync(cachedStream, stream, applyReadIdleTimeout: false).ConfigureAwait(false);
                    return;
                }

                // 3. Issue upstream request (reusing cached resolved CDN URI if valid)
                var upstreamAgent = isPreviewRequest ? null : agent;
                var origin = new Uri(session.Result.Url);
                var upstreamUri = session.ResolvedUri ?? origin;
                var upstreamHeaders = session.ResolvedHeaders ?? session.Result.Headers;
                var planned = head || isPreviewRequest ? null : PlanBlockFetch(session, range);
                var upstream = await SendUpstreamAsync(head ? HttpMethod.Head : HttpMethod.Get, origin, upstreamUri, upstreamHeaders,
                    planned?.InitialRange ?? range, upstreamAgent).ConfigureAwait(false);

                if (planned is not null && !AcceptInitialRange(upstream.Response, planned))
                {
                    if (upstream.Response.StatusCode != HttpStatusCode.OK)
                    {
                        upstream.Response.Dispose();
                        upstream = await SendUpstreamAsync(HttpMethod.Get, origin, upstreamUri, upstreamHeaders, range, upstreamAgent).ConfigureAwait(false);
                    }
                    planned = null;
                }

                if (session.Refresh is not null &&
                    (session.Result.ExpiresAt <= DateTimeOffset.UtcNow || (int)upstream.Response.StatusCode is 401 or 403 or 412))
                {
                    upstream.Response.Dispose();
                    var refreshed = await session.Refresh(_cts.Token).ConfigureAwait(false);
                    lock (session.Sync)
                    {
                        session.Result = refreshed;
                        session.ResolvedUri = null;
                        session.ResolvedHeaders = null;
                        session.BlockCache?.Dispose();
                        session.BlockCache = null;
                    }
                    origin = new Uri(refreshed.Url);
                    planned = head || isPreviewRequest ? null : PlanBlockFetch(session, range);
                    upstream = await SendUpstreamAsync(head ? HttpMethod.Head : HttpMethod.Get, origin, origin, refreshed.Headers,
                        planned?.InitialRange ?? range, upstreamAgent).ConfigureAwait(false);
                    if (planned is not null && !AcceptInitialRange(upstream.Response, planned))
                    {
                        if (upstream.Response.StatusCode != HttpStatusCode.OK)
                        {
                            upstream.Response.Dispose();
                            upstream = await SendUpstreamAsync(HttpMethod.Get, origin, origin, refreshed.Headers, range, upstreamAgent).ConfigureAwait(false);
                        }
                        planned = null;
                    }
                }

                // Cache resolved redirect target so future seeks/blocks skip 302 hops
                if (upstream.Response.IsSuccessStatusCode)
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
                            await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, head ? -1 : 0).ConfigureAwait(false);
                            return;
                        }
                        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, _cts.Token).ConfigureAwait(false);
                        var text = await response.Content.ReadAsStringAsync(_cts.Token).ConfigureAwait(false);
                        if (!HlsManifest.IsManifest(text))
                        {
                            await WriteResponseHeadAsync(stream, 502, "Bad Gateway", "text/plain", 0).ConfigureAwait(false);
                            return;
                        }
                        var bytes = Encoding.UTF8.GetBytes(RewritePlaylist(text, upstream.FinalUri, session, out var cleanup));
                        await WriteResponseHeadAsync(stream, 200, "OK", "application/vnd.apple.mpegurl", bytes.Length).ConfigureAwait(false);
                        await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                        if (cleanup is not null) Interlocked.CompareExchange(ref session.Cleanup.Report, cleanup, null);
                        return;
                    }

                    if (head)
                    {
                        await WriteResponseHeadAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", contentType, length, sessionHeaders).ConfigureAwait(false);
                        return;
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
                    if (planned is not null && response.Content.Headers.ContentRange is { Length: { } totalLength } received && totalLength > planned.BlockSize)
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

                        await WriteResponseHeadAsync(stream, statusCode, reason, contentType, length, sessionHeaders).ConfigureAwait(false);
                        await using var rangeStream = cache.OpenRangeStream(planned.Start, end);
                        await CopyToClientAsync(rangeStream, stream, applyReadIdleTimeout: false).ConfigureAwait(false);
                        return;
                    }

                    if (isPngWrappedSegment && statusCode == 200 && contentType == "image/png")
                    {
                        await using var pngSource = await response.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                        await SendPngWrappedSegmentAsync(stream, pngSource, length, sessionHeaders).ConfigureAwait(false);
                        return;
                    }
                    await WriteResponseHeadAsync(stream, statusCode, reason, contentType, length, sessionHeaders).ConfigureAwait(false);
                    var supportsResume = response.StatusCode == HttpStatusCode.PartialContent ||
                        response.Headers.AcceptRanges.Any(v => v.Equals("bytes", StringComparison.OrdinalIgnoreCase));
                    var resumeBaseOffset = response.Content.Headers.ContentRange?.From ?? 0L;
                    await CopyPassThroughWithResumeAsync(
                        response, stream, session, origin, upstream.FinalUri, upstream.Headers, upstreamAgent,
                        supportsResume, resumeBaseOffset, length).ConfigureAwait(false);
                    disposeResponseHere = false;
                }
                finally
                {
                    if (disposeResponseHere) response.Dispose();
                }
            }
            catch (CloudAuthenticationException ex)
            {
                Diagnostics.Log($"Cloud authentication expired: {ex.Provider}");
                AuthenticationRequired?.Invoke(this, ex.Provider);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex) { Diagnostics.Log($"Cloud proxy failed: {ex.GetType().Name}"); }
            finally { _connections.Release(); }
        }
    }

    private CloudBlockCache EnsureBlockCache(Session session, Uri origin, Uri resolved, IReadOnlyDictionary<string, string> headers,
        long totalLength, string contentType, EntityTagHeaderValue? entityTag, int blockSize)
    {
        lock (session.Sync)
        {
            if (session.BlockCache is not null) return session.BlockCache;
            var gate = session.Provider is { } provider ? _gates.GetOrAdd(provider, _ => new SemaphoreSlim(6)) : _mediaRangeGate;
            var isAudioTrack = contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
            var maxCacheBytes = isAudioTrack
                ? CloudBlockCache.DefaultAudioMaxCacheBytes
                : (int)Math.Clamp(Volatile.Read(ref _dynamicMaxOwnerCacheBytes), 24L * 1024 * 1024, MaxOwnerHlsSegmentCacheBytes);
            session.BlockCache = new CloudBlockCache(_http, origin, resolved, headers, totalLength, contentType, entityTag,
                blockSize, session.Threads, gate, session.Refresh,
                (nextUri, nextHeaders, refreshedResult) =>
                {
                    lock (session.Sync)
                    {
                        if (refreshedResult is not null) session.Result = refreshedResult;
                        session.ResolvedUri = nextUri;
                        session.ResolvedHeaders = nextHeaders;
                    }
                }, _cts.Token, _throughput, maxCacheBytes);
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
        TrimSegmentCache(ownerId);
        var lastRequested = playlistSession.LastRequestedSegmentIndex;
        var targetSeconds = isLive ? Math.Min(8, Volatile.Read(ref _targetBufferSeconds)) : Volatile.Read(ref _targetBufferSeconds);
        // Priority-ordered bounded concurrency: weak links use 1 sequential lane so segment N+1 gets 100% bandwidth!
        var maxConcurrent = isLive ? Math.Min(2, Volatile.Read(ref _recommendedConcurrency)) : Math.Clamp(Volatile.Read(ref _recommendedConcurrency), 1, 4);
        var maxSegments = isLive ? MaxLiveLookaheadSegments : MaxVodLookaheadSegments;
        var scheduledSeconds = 0d;
        var scheduledSegments = 0;

        foreach (var link in segments)
        {
            if (scheduledSeconds >= targetSeconds || scheduledSegments >= maxSegments ||
                prefetchToken.IsCancellationRequested ||
                Volatile.Read(ref _segmentCacheBytes) >= Volatile.Read(ref _dynamicMaxGlobalCacheBytes)) break;
            if (!_sessions.TryGetValue(link.Id, out var segSession) || segSession.Result.UnwrapPngHlsSegments) continue;
            // Never re-prefetch segments at or behind the active playback cursor (they were already served & popped!).
            if (lastRequested >= 0 && segSession.SegmentIndex <= lastRequested) continue;
            var duration = double.IsFinite(link.DurationSeconds) ? Math.Clamp(link.DurationSeconds, 0.1, 120) : 4;
            scheduledSeconds += duration;
            scheduledSegments++;
            if (_segmentPrefetches.ContainsKey(link.Id)) continue;
            if (Volatile.Read(ref playlistSession.InflightPrefetches) >= maxConcurrent) break;
            var entry = new SegmentDownload(ownerId, segSession.SegmentIndex, duration, isLive);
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
                        session.ResolvedHeaders ?? session.Result.Headers, rangeHeader, agent, prefetchToken).ConfigureAwait(false);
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
                    if (!response.IsSuccessStatusCode) throw new IOException($"媒体分片返回 {(int)response.StatusCode}。");

                    long skipBytes = 0;
                    if (resumeOffset > 0)
                    {
                        // Verify partial-content continuation matches exact already-buffered offset.
                        // If a CDN ignores Range on .ts segments and returns 200 OK, skip the already-buffered prefix seamlessly.
                        var cr = response.Content.Headers.ContentRange;
                        if (response.StatusCode == HttpStatusCode.PartialContent && cr?.From == resumeOffset)
                        {
                            skipBytes = 0;
                        }
                        else if (response.StatusCode == HttpStatusCode.OK &&
                            (entry.Buffer.ContentLength <= 0 || response.Content.Headers.ContentLength == entry.Buffer.ContentLength))
                        {
                            skipBytes = resumeOffset;
                        }
                        else
                        {
                            throw new IOException("上游不支持分片断点续传。");
                        }
                    }
                    else
                    {
                        var contentLength = response.Content.Headers.ContentLength ?? -1;
                        if (contentLength > (entry.IsLive ? MaxLiveHlsSegmentCacheBytes : MaxOwnerHlsSegmentCacheBytes))
                            throw new IOException("媒体分片超过单节目预取预算。");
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
                                var discard = (int)Math.Min(skipBytes, read);
                                skipBytes -= discard;
                                offset = discard;
                                if (offset >= read) continue;
                            }
                            var payloadCount = read - offset;
                            if (!TryReserveSegmentBytes(entry, payloadCount)) throw new IOException("媒体预取已达到有界缓存预算。");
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
                    ex is IOException or HttpRequestException or OperationCanceledException &&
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
            if (acquired) gate.Release();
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

    private async Task<bool> TryServePrefetchedSegmentAsync(string id, Stream stream)
    {
        if (!_segmentPrefetches.TryRemove(id, out var entry)) return false;
        Volatile.Write(ref _activeHlsOwner, entry.OwnerId);
        try
        {
            await entry.Buffer.Ready.WaitAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            ReleaseSegmentBudget(entry);
            entry.Buffer.Dispose();
            return false;
        }
        if (entry.Buffer.Error is not null)
        {
            ReleaseSegmentBudget(entry);
            entry.Buffer.Dispose();
            return false;
        }
        try
        {
            await WriteResponseHeadAsync(stream, 200, "OK", entry.Buffer.ContentType, entry.Buffer.ContentLength).ConfigureAwait(false);
            await using var reader = entry.Buffer.OpenStream();
            await CopyToClientAsync(reader, stream, applyReadIdleTimeout: false).ConfigureAwait(false);
            return true;
        }
        finally
        {
            ReleaseSegmentBudget(entry);
            entry.Buffer.Dispose();
        }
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
        var bytes = Interlocked.Exchange(ref entry.ReservedBytes, 0);
        if (bytes <= 0) return;
        lock (_segmentBudgetSync)
        {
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

    private void TrimSegmentCache(string ownerId)
    {
        var current = _sessions.TryGetValue(ownerId, out var owner) ? owner.LastRequestedSegmentIndex : -1;
        var stale = _segmentPrefetches.Where(pair => pair.Value.OwnerId == ownerId && pair.Value.Buffer.IsCompleted &&
            pair.Value.Buffer.Error is null && current >= 0 && pair.Value.SegmentIndex < current - (pair.Value.IsLive ? 0 : 2))
            .Select(pair => pair.Key).ToArray();
        foreach (var id in stale) ReleaseSegmentEntry(id);
        var globalLimit = Volatile.Read(ref _dynamicMaxGlobalCacheBytes);
        if (Volatile.Read(ref _segmentCacheBytes) < globalLimit * 0.85) return;
        var oldest = _segmentPrefetches.Where(pair => pair.Value.Buffer.IsCompleted && pair.Value.Buffer.Error is null)
            .OrderBy(pair => pair.Value.CreatedAtTick).Select(pair => pair.Key).ToArray();
        foreach (var id in oldest)
        {
            ReleaseSegmentEntry(id);
            if (Volatile.Read(ref _segmentCacheBytes) < globalLimit * 0.75) break;
        }
    }

    private async Task SendPngWrappedSegmentAsync(Stream downstream, Stream upstream, long length, Dictionary<string, string> headers)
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
        await WriteResponseHeadAsync(downstream, 200, "OK", offset > 0 ? "video/mp2t" : "image/png", length, headers).ConfigureAwait(false);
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
            from == blockStart && to >= from && to < total &&
            plan.Start < total &&
            response.Content.Headers.ContentLength == to - from + 1;
    }

    private async Task<(HttpResponseMessage Response, Uri FinalUri, IReadOnlyDictionary<string, string> Headers)> SendUpstreamAsync(
        HttpMethod method, Uri origin, Uri currentUri, IReadOnlyDictionary<string, string> headers, string? range, string? agent, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, token);
        deadline.CancelAfter(TimeSpan.FromSeconds(18));
        var uri = currentUri;
        for (var count = 0; ; count++)
        {
            var scoped = new Dictionary<string, string>(MediaRequestHeaders.ForTarget(headers, origin, uri), StringComparer.OrdinalIgnoreCase);
            if (agent is not null) scoped.TryAdd("User-Agent", agent);
            using var request = new HttpRequestMessage(method, uri);
            foreach (var (name, value) in scoped)
                if (!name.Equals("Host", StringComparison.OrdinalIgnoreCase) && !name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(name, value);
            if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is null)
                return (response, uri, scoped);
            using (response)
            {
                if (count >= 7 || !Uri.TryCreate(uri, response.Headers.Location, out var target) || target.Scheme is not ("http" or "https") ||
                    target.UserInfo.Length > 0)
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

    private string RewritePlaylist(string text, Uri baseUri, Session session, out HlsCleanupReport? cleanup, bool skipColdStart = false)
    {
        var preserveTimeline = session.PreserveTimeline || HlsPlaylistCleaner.HasSeparateRenditions(text);
        cleanup = null;
        if (!session.IsLive && !preserveTimeline && _cleanHls())
        {
            var cached = Volatile.Read(ref session.CleanedPlaylist);
            var cleaned = cached is not null && cached.Original == text ? cached.Result : HlsPlaylistCleaner.Analyze(text);
            if (cleaned.Report is not null && text.Length <= 256 * 1024 && cached?.Original != text)
                Volatile.Write(ref session.CleanedPlaylist, new CachedCleanup(text, cleaned));
            text = cleaned.Playlist;
            cleanup = cleaned.Report;
        }
        var segmentIds = new List<string>();
        var segmentDurations = new List<double>();
        var original = new Uri(session.Result.Url);
        string Resolve(string value, bool isPngWrappedSegment = false, bool trackSegment = false)
        {
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
            if (!Uri.TryCreate(baseUri, value, out var uri) || !MediaRequestHeaders.IsHttpAddress(uri))
                throw new InvalidDataException("播放列表中包含无效的媒体地址。");
            if (!Uri.TryCreate(value, UriKind.Absolute, out _) && MediaRequestHeaders.SameOrigin(baseUri, uri) &&
                string.IsNullOrEmpty(uri.Query) && !string.IsNullOrEmpty(baseUri.Query))
                uri = new UriBuilder(uri) { Query = baseUri.Query }.Uri;
            var scoped = MediaRequestHeaders.ForTarget(session.Result.Headers, original, uri);
            var cacheKey = (preserveTimeline ? "original:" : "") + (isPngWrappedSegment ? ".ts:" : "") + uri.AbsoluteUri;
            var proxied = session.Resources.GetOrAdd(cacheKey, _ => new Lazy<string>(() =>
                RegisterCore(new CloudPlayResult(uri.AbsoluteUri, scoped, FileExtension: isPngWrappedSegment ? ".ts" : null)
                {
                    UnwrapPngHlsSegments = session.Result.UnwrapPngHlsSegments
                }, session.Provider, session.Threads, Math.Max(1, session.ChunkSize / (1024 * 1024)),
                    null, null, preserveTimeline, session.IsLive, session.Cleanup))).Value;
            if (trackSegment && Uri.TryCreate(proxied, UriKind.Absolute, out var proxiedUri))
            {
                var segId = proxiedUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('.', 2)[0];
                if (!string.IsNullOrEmpty(segId)) segmentIds.Add(segId);
            }
            return proxied;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var isMediaPlaylist = Array.Exists(lines, static line => line.TrimStart().StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase));
        var isLive = session.IsLive || isMediaPlaylist && !Array.Exists(lines, static line => line.Trim().Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase));
        if (isLive) session.IsLive = true;
        if (!preserveTimeline && !isLive && isMediaPlaylist &&
            Volatile.Read(ref session.Cleanup.Timeline) is not { DiscontinuitiesMs.Length: > 0 } &&
            HlsVodTimeline.Read(text) is { } timeline)
            Volatile.Write(ref session.Cleanup.Timeline, timeline);
        var hasWrappedSegments = session.Result.UnwrapPngHlsSegments && isMediaPlaylist &&
            !Array.Exists(lines, static line => line.TrimStart().StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase));
        var enableLookahead = isMediaPlaylist && _smartPrefetch();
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
                lines[i] = Resolve(line, hasWrappedSegments, trackSegment: enableLookahead);
                if (segmentIds.Count > before) segmentDurations.Add(pendingDuration);
                pendingDuration = 0;
            }
            else if (line.Contains("URI=", StringComparison.OrdinalIgnoreCase))
                lines[i] = HlsUriAttrPattern().Replace(lines[i], match => "URI=\"" + Resolve(match.Groups[1].Value) + "\"");
        }

        if (enableLookahead && segmentIds.Count > 1)
        {
            var ownerId = _sessions.FirstOrDefault(pair => ReferenceEquals(pair.Value, session)).Key;
            var allLinks = new HlsSegmentLink[segmentIds.Count];
            for (var i = 0; i < segmentIds.Count; i++)
                allLinks[i] = new(segmentIds[i], i < segmentDurations.Count ? segmentDurations[i] : 4);
            session.AllSegments = allLinks;

            for (var i = 0; i < segmentIds.Count; i++)
            {
                if (_sessions.TryGetValue(segmentIds[i], out var segSession))
                {
                    segSession.PlaylistOwnerId = ownerId;
                    segSession.SegmentIndex = i;
                    if (i < segmentIds.Count - 1)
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
            if (!isLive && !skipColdStart && !string.IsNullOrEmpty(ownerId) && session.LastRequestedSegmentIndex < 0 &&
                !_segmentPrefetches.ContainsKey(allLinks[0].Id) &&
                _sessions.TryGetValue(allLinks[0].Id, out var firstSeg) && !firstSeg.Result.UnwrapPngHlsSegments)
            {
                CancellationToken prefetchToken;
                lock (session.Sync)
                {
                    session.HlsPrefetchCts ??= CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    prefetchToken = session.HlsPrefetchCts.Token;
                }
                var entry = new SegmentDownload(ownerId, 0, allLinks[0].DurationSeconds, isLive: false);
                if (_segmentPrefetches.TryAdd(allLinks[0].Id, entry))
                    _ = PrefetchSegmentAsync(allLinks[0].Id, entry, firstSeg, null, session, allLinks, prefetchToken);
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

    private async Task CopyPassThroughWithResumeAsync(
        HttpResponseMessage initialResponse,
        Stream destination,
        Session session,
        Uri origin,
        Uri currentUri,
        IReadOnlyDictionary<string, string> currentHeaders,
        string? agent,
        bool supportsResume,
        long startOffset,
        long expectedLength)
    {
        var current = initialResponse;
        long totalSent = 0;
        const int maxConsecutiveResumes = 4;
        const int maxTotalResumes = 40;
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
                    await using var source = await current.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                    await CopyToClientAsync(source, destination, measureThroughput: true, applyReadIdleTimeout: true,
                        maxBytes: remaining, onBytesWritten: written => totalSent += written).ConfigureAwait(false);
                    if (expectedLength <= 0 || totalSent >= expectedLength) break;
                    upstreamFailed = true; // Premature EOF before Content-Length
                }
                catch (ClientDisconnectedException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException &&
                    !_cts.IsCancellationRequested &&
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
                await Task.Delay(PrefetchRetryDelay(consecutiveResumes - 1, null), _cts.Token).ConfigureAwait(false);

                var resumeFrom = startOffset + totalSent;
                var resumeTo = startOffset + expectedLength - 1;
                var rangeHeader = $"bytes={resumeFrom}-{resumeTo}";
                var next = await SendUpstreamAsync(HttpMethod.Get, origin, session.ResolvedUri ?? currentUri,
                    session.ResolvedHeaders ?? currentHeaders, rangeHeader, agent, _cts.Token).ConfigureAwait(false);
                if (session.Refresh is not null && (int)next.Response.StatusCode is 401 or 403 or 412)
                {
                    next.Response.Dispose();
                    var refreshed = await session.Refresh(_cts.Token).ConfigureAwait(false);
                    lock (session.Sync)
                    {
                        session.Result = refreshed;
                        session.ResolvedUri = null;
                        session.ResolvedHeaders = null;
                    }
                    origin = new Uri(refreshed.Url);
                    next = await SendUpstreamAsync(HttpMethod.Get, origin, origin, refreshed.Headers, rangeHeader, agent, _cts.Token).ConfigureAwait(false);
                }
                current = next.Response;
                currentUri = next.FinalUri;
                currentHeaders = next.Headers;
                var cr = current.Content.Headers.ContentRange;
                if (current.StatusCode != HttpStatusCode.PartialContent || cr?.From != resumeFrom)
                    break;
                session.ResolvedUri = currentUri;
                session.ResolvedHeaders = currentHeaders;
                Diagnostics.Log($"代理透传流自动断点续传成功: resume={totalResumes}, offset={resumeFrom}/{startOffset + expectedLength}");
            }
        }
        finally
        {
            current?.Dispose();
        }
    }

    private async Task<long> CopyToClientAsync(Stream source, Stream destination, bool measureThroughput = false,
        bool applyReadIdleTimeout = true, long maxBytes = -1, Action<int>? onBytesWritten = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        long windowBytes = 0;
        long windowReadTicks = 0;
        long copiedTotal = 0;
        try
        {
            using var readIdle = applyReadIdleTimeout ? CancellationTokenSource.CreateLinkedTokenSource(_cts.Token) : null;
            while (true)
            {
                if (maxBytes >= 0 && copiedTotal >= maxBytes) break;
                if (destination is NetworkStream net && !net.Socket.Connected) break;
                var toRead = maxBytes >= 0 ? (int)Math.Min(buffer.Length, maxBytes - copiedTotal) : buffer.Length;
                var readToken = _cts.Token;
                if (readIdle is not null)
                {
                    readIdle.CancelAfter(TimeSpan.FromSeconds(30));
                    readToken = readIdle.Token;
                }
                var started = measureThroughput ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                var read = await source.ReadAsync(buffer.AsMemory(0, toRead), readToken).ConfigureAwait(false);
                // Critical: disarm read-idle timer before writing to the local loopback socket!
                // Low-bitrate audio tracks (64-192kbps) or paused playback can legitimately apply
                // downstream TCP backpressure for 30s-30m+; canceling WriteAsync truncates the stream
                // and silently kills audio mid-playback.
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
                if (read == 0) break;
                try
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException && !_cts.IsCancellationRequested)
                {
                    throw new ClientDisconnectedException();
                }
                copiedTotal += read;
                onBytesWritten?.Invoke(read);
            }
            if (measureThroughput && windowBytes > 0 && windowReadTicks > 0)
                _throughput.Record(windowBytes, TimeSpan.FromSeconds((double)windowReadTicks / System.Diagnostics.Stopwatch.Frequency));
            return copiedTotal;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task WriteResponseHeadAsync(Stream stream, int status, string reason, string type, long length, Dictionary<string, string>? headers = null)
    {
        var builder = new StringBuilder($"HTTP/1.1 {status} {Sanitize(reason)}\r\nContent-Type: {Sanitize(type)}\r\nAccept-Ranges: bytes\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n");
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
        foreach (var session in _sessions.Values) session.BlockCache?.Dispose();
        _sessions.Clear();
        foreach (var id in _segmentPrefetches.Keys.ToArray()) ReleaseSegmentEntry(id);
        _segmentPrefetches.Clear();
        _http.Dispose();
        _mediaRangeGate.Dispose();
        _hlsPrefetchGate.Dispose();
        foreach (var gate in _gates.Values) gate.Dispose();
        _cts.Dispose();
    }
}
