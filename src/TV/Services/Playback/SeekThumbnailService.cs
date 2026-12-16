using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Playback;

internal sealed record SeekThumbnail(int Width, int Height, byte[] Bgra, long TimestampMs = 0);

internal sealed record HlsPreviewSegment(string Url, long StartMs, Uri? Key = null, byte[]? IV = null);

internal readonly record struct SeekPreviewLayout(
    double TimeMs,
    double PreviewWidth,
    double PreviewHeight,
    double HorizontalOffset,
    double VerticalOffset,
    double CaretOffsetX);

/// <summary>
/// Pure, DPI-safe geometric placement calculator for the seek bar hover preview popup.
/// Accounts for WinUI Slider thumb inset padding, narrow windows, high DPI scaling, and
/// left/right viewport edge clamping while keeping the caret aligned to the hovered time.
/// </summary>
internal static class SeekPreviewPlacement
{
    internal const double DefaultThumbInset = 9.0;
    internal const double FullImageWidth = 208.0;
    internal const double FullImageHeight = 117.0; // exact 16:9
    internal const double TimeFooterHeight = 26.0;
    internal const double CaretSize = 8.0;

    internal static double PositionFromPointer(double pointerX, double trackWidth, double durationMs, double thumbInset = DefaultThumbInset)
    {
        if (trackWidth <= 1 || durationMs <= 0) return 0;
        var inset = Math.Min(Math.Max(0, thumbInset), trackWidth * 0.25);
        var usable = Math.Max(1.0, trackWidth - inset * 2.0);
        var ratio = Math.Clamp((pointerX - inset) / usable, 0.0, 1.0);
        return ratio * durationMs;
    }

    internal static double PointerFromPosition(double positionMs, double trackWidth, double durationMs, double thumbInset = DefaultThumbInset)
    {
        if (trackWidth <= 1 || durationMs <= 0) return 0;
        var inset = Math.Min(Math.Max(0, thumbInset), trackWidth * 0.25);
        var usable = Math.Max(1.0, trackWidth - inset * 2.0);
        return inset + Math.Clamp(positionMs / durationMs, 0.0, 1.0) * usable;
    }

    internal static SeekPreviewLayout Compute(
        double pointerX,
        double trackWidth,
        double durationMs,
        bool hasImage,
        string timeText,
        double leftSlack = 48.0,
        double rightSlack = 48.0,
        double thumbInset = DefaultThumbInset,
        double? explicitTimeMs = null)
    {
        var timeMs = explicitTimeMs.HasValue
            ? Math.Clamp(explicitTimeMs.Value, 0, Math.Max(0, durationMs))
            : PositionFromPointer(pointerX, trackWidth, durationMs, thumbInset);

        var clampedPointer = Math.Clamp(pointerX, 0, Math.Max(0, trackWidth));
        var totalBarWidth = Math.Max(120.0, trackWidth + Math.Max(0, leftSlack) + Math.Max(0, rightSlack));

        double previewWidth;
        double previewHeight;
        if (hasImage)
        {
            // Scale smoothly on narrow windows or 175%-200% DPI so the preview NEVER clips horizontally.
            var maxCardWidth = Math.Clamp(totalBarWidth - 24.0, 136.0, FullImageWidth);
            previewWidth = Math.Round(maxCardWidth);
            var imgHeight = Math.Round(previewWidth * 9.0 / 16.0);
            previewHeight = imgHeight + TimeFooterHeight;
        }
        else
        {
            previewWidth = timeText.Length > 5 ? 76.0 : 58.0;
            previewHeight = TimeFooterHeight;
        }

        // Clamp horizontal offset strictly within the player bar bounds (using left/right time-label slack).
        var minOffset = -Math.Max(0, leftSlack - 6.0);
        var maxOffset = Math.Max(minOffset, trackWidth + Math.Max(0, rightSlack - 6.0) - previewWidth);
        var desiredOffset = clampedPointer - previewWidth / 2.0;
        var horizontalOffset = Math.Clamp(desiredOffset, minOffset, maxOffset);
        var verticalOffset = -(previewHeight + CaretSize + 6.0);
        var caretOffsetX = Math.Clamp(clampedPointer - horizontalOffset - CaretSize / 2.0, 10.0, Math.Max(10.0, previewWidth - CaretSize - 10.0));

        return new SeekPreviewLayout(timeMs, previewWidth, previewHeight, horizontalOffset, verticalOffset, caretOffsetX);
    }

    internal static int ComputeBucketSeconds(long durationMs) => durationMs switch
    {
        <= 300_000 => 1,      // <= 5 min: 1s precision
        <= 1_800_000 => 2,    // <= 30 min: 2s
        <= 5_400_000 => 4,    // <= 90 min: 4s
        _ => 5                // > 90 min: 5s
    };
}

/// <summary>
/// Decodes hover thumbnails with one reusable player and a bounded LRU cache.
/// </summary>
internal sealed class SeekThumbnailService : IDisposable
{
    private const int Width = 288;
    private const int Height = 162;
    private const int Pitch = Width * 4;
    private const int FrameBytes = Pitch * Height;
    private const int MaxCacheEntries = 128; // <= ~23.6 MB, enough for adjacent prefetch and long scrubbing sessions
    private const long MaxFutureFrameMs = 2000;
    private const float CatchUpRate = 6f;
    // High rates can skip the entire preview window between two HLS clock
    // notifications. Reserve CPU for the main player on constrained machines.
    private float PlaylistRate => MainPlaybackActive
        ? Environment.ProcessorCount <= 2 || LimitBackgroundDecoding ? 2f : Environment.ProcessorCount <= 4 ? 3f : 4f
        : CatchUpRate;
    internal const int ThumbnailWidth = Width;
    internal const int ThumbnailHeight = Height;
    private static readonly TimeSpan IdleReleaseDelay = TimeSpan.FromMinutes(2);
    internal const string PreviewUserAgent = "LiuguangSeekPreview/1.0";
    internal const string SegmentPreviewUserAgent = "LiuguangSeekSegment/1.0";
    internal volatile bool SuspendRemoteCapture;
    // PrepareAsync reads the playlist first. Stable, light VOD may also warm
    // two timeline edges in the existing cancellable idle queue.
    // Live hover uses a lightweight preview rendition when available, otherwise a bounded multi-thread decode.
    internal volatile bool MainPlaybackActive;
    internal volatile bool AudioPipelineUnderPressure;
    internal volatile bool LimitBackgroundDecoding;
    internal volatile int ActiveMainVideoHeight;

    private sealed class Capture(long targetMs, long toleranceMs, int mediaEpoch, long fallbackSegmentStartMs = -1)
    {
        internal long TargetMs { get; } = targetMs;
        internal long ToleranceMs { get; } = toleranceMs;
        internal int MediaEpoch { get; } = mediaEpoch;
        internal long FallbackSegmentStartMs { get; } = fallbackSegmentStartMs;
        internal long StartedTick { get; } = Stopwatch.GetTimestamp();
        internal long FirstDecodedMs = -1;
        internal long LastDecodedMs = -1;
        internal string? ScanUrl;
        internal int ScanCacheVersion;
        internal long LastScanBucket = -1;
        internal long OvershootSinceMs;
        internal bool TrackPlaylistClock;
        internal int DecodedFrames;
        internal volatile bool SeekIssued;
        internal TaskCompletionSource<SeekThumbnail> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One native decoder instance, kept as a unit so that a stalled core can be detached whole:
    // its active Media, frame buffer and video callbacks stay alive with it while the service starts a fresh one.
    private sealed class DecoderCore(LibVLC vlc, MediaPlayer player, nint frame)
    {
        internal LibVLC Vlc { get; } = vlc;
        internal MediaPlayer Player { get; } = player;
        internal nint Frame { get; } = frame;
        internal Media? ActiveMedia { get; set; }
        internal StreamMediaInput? SegmentInput { get; set; }
        internal void ReleaseInput()
        {
            ActiveMedia?.Dispose();
            ActiveMedia = null;
            SegmentInput?.Dispose();
            SegmentInput = null;
        }
        // Referenced for as long as libvlc may still invoke the video callbacks.
        internal MediaPlayer.LibVLCVideoLockCb? Lock { get; set; }
        internal MediaPlayer.LibVLCVideoDisplayCb? Display { get; set; }
        // Media position reported through TimeChanged. The player must never be queried from a video
        // callback: libvlc_media_player_get_time needs the player lock that Stop() holds while it waits
        // for the video output thread to join, and that thread is the one running the callback.
        internal long TimeMs = -1;
        internal long TimelineOffsetMs;
        internal int MediaEpoch;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SourceHttpClient _http;
    private readonly bool _ownsHttp;
    private sealed record PreviewPlaylist(string CaptureUrl, string Text, Uri FinalUri);
    private volatile PreviewPlaylist? _previewPlaylist;
    private string? _primedPlaylist;
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, string Url, SeekThumbnail Frame)> _lru = [];
    private readonly ConcurrentStack<byte[]> _framePool = new();
    private readonly Timer _idleTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private DecoderCore? _core;
    private MediaPlayer? Player => _core?.Player;
    private string? _activeCaptureUrl;
    private string? _activeSessionUrl;
    private volatile Capture? _capture;
    private volatile bool _disposed;
    private volatile bool _disabled;
    private int _disposalStarted;
    private long _releaseAfterMs;
    private long _lastPlaybackGateLogMs;
    private int _cacheVersion;
    private readonly object _neighborPrefetchSync = new();
    private CancellationTokenSource? _neighborPrefetch;
    private int _neighborGeneration;
    // Cores whose native stop exceeded NativeStopTimeout. Kept rooted until their background stop finishes,
    // at which point ReclaimStalledCore disposes them and restores stalled budget cleanly.
    private static readonly List<DecoderCore> StalledCores = new();
    private static int _stalledCount;
    private const int MaxStalledCores = 3;
    private static readonly TimeSpan NativeStopTimeout = TimeSpan.FromSeconds(3);

    internal SeekThumbnailService(SourceHttpClient? http = null)
    {
        _http = http ?? new SourceHttpClient();
        _ownsHttp = http is null;
        _lifetimeToken = _lifetime.Token;
        _idleTimer = new Timer(_ => _ = ReleaseWarmDecoderAsync(whenIdle: true), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal static long QuantizeBucketMs(long positionMs, long durationMs)
    {
        // Keep the UI label and frame within the same second even on long
        // movies. Duration-based spacing is only for speculative neighbors.
        var lastPreviewMs = Math.Max(0, durationMs - 750);
        var clamped = durationMs > 0 ? Math.Clamp(positionMs, 0, lastPreviewMs) : Math.Max(0, positionMs);
        return clamped / 1000 * 1000;
    }

    internal static bool IsFrameTimestampUsable(long decodedMs, long targetMs, long toleranceMs) =>
        decodedMs >= targetMs - Math.Min(toleranceMs, 500) && decodedMs <= targetMs + MaxFutureFrameMs;

    internal static bool ReopenForRemoteRewind(long lastMs, long targetMs) =>
        lastMs < 0 || lastMs - targetMs > 60_000;

    private static long ToleranceMs(long durationMs) =>
        Math.Clamp(SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 350L, 600, 1500);

    internal bool TryPeekCached(PlaybackRequest request, long positionMs, long durationMs, out SeekThumbnail? frame)
    {
        frame = null;
        if (_disposed || !IsSupported(request) || positionMs < 0) return false;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        if (TryGetCached(BuildKey(request.Url, bucketMs), out frame) &&
            (IsFrameTimestampUsable(frame!.TimestampMs, positionMs, ToleranceMs(durationMs)) ||
             QuantizeBucketMs(frame.TimestampMs, durationMs) == bucketMs)) return true;
        // Different targets near a segment boundary can resolve to the very
        // same frame. Reuse only when its actual timestamp passes both checks.
        var tolerance = ToleranceMs(durationMs);
        lock (_cacheSync)
        {
            SeekThumbnail? best = null;
            for (var node = _lru.First; node is not null; node = node.Next)
            {
                var candidate = node.Value.Frame;
                if (node.Value.Url == request.Url &&
                    IsFrameTimestampUsable(candidate.TimestampMs, positionMs, tolerance) &&
                    IsFrameTimestampUsable(candidate.TimestampMs, bucketMs, tolerance) &&
                    (best is null || Math.Abs(candidate.TimestampMs - positionMs) < Math.Abs(best.TimestampMs - positionMs)))
                    best = candidate;
            }
            if (best is not null) { frame = best; return true; }
        }
        frame = null;
        return false;
    }

    /// <summary>
    /// Tier 1 zero-overhead passive harvesting: copies an already-decoded frame from the main renderer
    /// when playback enters an uncached seek bucket, avoiding any second decoder or network I/O.
    /// </summary>
    internal bool TryIngestPassiveFrame(PlaybackRequest request, long positionMs, long durationMs,
        Func<byte[], int, int, bool> copyBgra)
    {
        if (_disposed || !IsSupported(request) || positionMs < 0 || durationMs <= 0) return false;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        var key = BuildKey(request.Url, bucketMs);
        if (TryGetCached(key, out _)) return false;
        var version = Volatile.Read(ref _cacheVersion);
        var buffer = RentFrameBuffer();
        if (!copyBgra(buffer, Width, Height))
        {
            ReturnFrameBuffer(buffer);
            return false;
        }
        if (!Cache(key, request.Url, new SeekThumbnail(Width, Height, buffer, positionMs), version))
        {
            ReturnFrameBuffer(buffer);
            return false;
        }
        return true;
    }

    internal bool IsHeavySingleRendition(PlaybackRequest request) =>
        string.IsNullOrWhiteSpace(request.PreviewUrl) &&
        (Math.Max(request.MainVideoHeight, ActiveMainVideoHeight) >= 1440 ||
         request.CurrentStreamBandwidthBps >= 12_000_000);

    internal bool IsLiveDecodeAllowed(PlaybackRequest request, bool userInitiated = false)
    {
        if (_disposed || _disabled || !IsSupported(request)) return false;
        var captureUrl = ResolveCaptureUrl(request);
        var isLocal = Uri.TryCreate(captureUrl, UriKind.Absolute, out var uri) && uri.IsFile;
        if (SuspendRemoteCapture && !isLocal && !userInitiated) return false;
        if (!MainPlaybackActive) return true;
        if (LimitBackgroundDecoding && !userInitiated) return false;
        return !AudioPipelineUnderPressure || !string.IsNullOrWhiteSpace(request.PreviewUrl) || !IsHeavySingleRendition(request);
    }

    // During playback, prewarm only the lightweight playlist. While paused, decode one target-time frame.
    // Never queue background work ahead of a hover already waiting for the decoder.
    internal async Task PrepareAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken token)
    {
        if (_disposed || _disabled || SuspendRemoteCapture || !IsSupported(request) || durationMs <= 0) return;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        if (!await _gate.WaitAsync(0, cancellation.Token).ConfigureAwait(false)) return;
        try
        {
            if (_disposed || _disabled || SuspendRemoteCapture) return;
            var captureUrl = ResolveCaptureUrl(request);
            if (MainPlaybackActive)
            {
                var generation = Volatile.Read(ref _neighborGeneration);
                await ResolveHlsPreviewSegmentAsync(request, captureUrl, ResolveCaptureHeaders(request), positionMs, cancellation.Token).ConfigureAwait(false);
                if (_previewPlaylist?.CaptureUrl == captureUrl && durationMs > 30_000 &&
                    !AudioPipelineUnderPressure && !LimitBackgroundDecoding && !IsHeavySingleRendition(request) &&
                    _primedPlaylist != captureUrl && generation == Volatile.Read(ref _neighborGeneration))
                {
                    _primedPlaylist = captureUrl;
                    ScheduleNeighborPrefetch(request, 0, durationMs, generation, edges: true);
                }
                return;
            }
            if (string.Equals(_activeCaptureUrl, captureUrl, StringComparison.Ordinal) &&
                Player?.State is VLCState.Playing or VLCState.Paused) return;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var version = Volatile.Read(ref _cacheVersion);
            var bucket = QuantizeBucketMs(positionMs, durationMs);
            var tolerance = Math.Clamp(SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 350L, 600, 1500);
            var frame = await CaptureCoreAsync(request, bucket, tolerance, cancellation.Token).ConfigureAwait(false);
            if (frame is not null && !cancellation.IsCancellationRequested &&
                !Cache(BuildKey(request.Url, bucket), request.Url, frame, version))
                ReturnFrameBuffer(frame.Bgra);
        }
        finally
        {
            if (!_disposed)
            {
                _releaseAfterMs = Environment.TickCount64 + (long)IdleReleaseDelay.TotalMilliseconds;
                _idleTimer.Change(IdleReleaseDelay, Timeout.InfiniteTimeSpan);
            }
            _gate.Release();
        }
    }

    internal async Task<SeekThumbnail?> CaptureAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken token)
    {
        if (_disposed || !IsSupported(request) || positionMs < 0) return null;
        var neighborGeneration = CancelNeighborPrefetch();
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        var key = BuildKey(request.Url, bucketMs);
        if (TryGetCached(key, out var cached) &&
            (IsFrameTimestampUsable(cached!.TimestampMs, positionMs, ToleranceMs(durationMs)) ||
             QuantizeBucketMs(cached.TimestampMs, durationMs) == bucketMs))
        {
            ScheduleNeighborPrefetch(request, bucketMs, durationMs, neighborGeneration);
            return cached;
        }
        if (_disabled) return null;
        if (!IsLiveDecodeAllowed(request, userInitiated: true))
        {
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastPlaybackGateLogMs);
            if (now - prev >= 30_000 && Interlocked.CompareExchange(ref _lastPlaybackGateLogMs, now, prev) == prev)
                Diagnostics.Log("高负载单路视频：音频压力解除后继续当前悬停帧解码");
            return null;
        }

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        var captureToken = cancellation.Token;
        var completed = false;
        await _gate.WaitAsync(captureToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            if (TryGetCached(key, out cached) &&
                (IsFrameTimestampUsable(cached!.TimestampMs, positionMs, ToleranceMs(durationMs)) ||
                 QuantizeBucketMs(cached.TimestampMs, durationMs) == bucketMs))
            {
                completed = true;
                return cached;
            }
            if (_disabled) return null;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var cacheVersion = Volatile.Read(ref _cacheVersion);
            var frame = await CaptureCoreAsync(request, positionMs, ToleranceMs(durationMs), captureToken).ConfigureAwait(false);
            if (frame is not null)
            {
                if (captureToken.IsCancellationRequested || !Cache(key, request.Url, frame, cacheVersion))
                {
                    ReturnFrameBuffer(frame.Bgra);
                    return null;
                }
                completed = true;
            }
            return frame;
        }
        finally
        {
            if (!_disposed)
            {
                _releaseAfterMs = Environment.TickCount64 + (long)IdleReleaseDelay.TotalMilliseconds;
                _idleTimer.Change(IdleReleaseDelay, Timeout.InfiniteTimeSpan);
            }
            _gate.Release();
            if (completed && !captureToken.IsCancellationRequested)
                ScheduleNeighborPrefetch(request, bucketMs, durationMs, neighborGeneration);
        }
    }

    internal void CancelPrefetch() => CancelNeighborPrefetch();

    private int CancelNeighborPrefetch()
    {
        var generation = Interlocked.Increment(ref _neighborGeneration);
        CancellationTokenSource? pending;
        lock (_neighborPrefetchSync)
        {
            pending = _neighborPrefetch;
            _neighborPrefetch = null;
        }
        if (pending is not null)
        {
            try { pending.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return generation;
    }

    private void ScheduleNeighborPrefetch(PlaybackRequest request, long bucketMs, long durationMs, int generation, bool edges = false)
    {
        if (_disposed || _disabled || durationMs <= 0 || generation != Volatile.Read(ref _neighborGeneration) ||
            !IsLiveDecodeAllowed(request)) return;
        // Avoid background neighbor downloads on heavy single-rendition online streams during active playback.
        var captureUrl = ResolveCaptureUrl(request);
        var isLocal = Uri.TryCreate(captureUrl, UriKind.Absolute, out var uri) && uri.IsFile;
        // Avoid fetching two speculative remote inputs after every pointer stop.
        if (!isLocal && MainPlaybackActive && !edges) return;
        if (!isLocal && MainPlaybackActive && IsHeavySingleRendition(request)) return;
        var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        CancellationTokenSource? previous;
        lock (_neighborPrefetchSync)
        {
            if (generation != Volatile.Read(ref _neighborGeneration))
            {
                owner.Dispose();
                return;
            }
            previous = _neighborPrefetch;
            _neighborPrefetch = owner;
        }
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _ = PrefetchNeighborsAsync(request, bucketMs, durationMs, generation, owner, edges);
    }

    private async Task PrefetchNeighborsAsync(PlaybackRequest request, long bucketMs, long durationMs,
        int generation, CancellationTokenSource owner, bool edges)
    {
        using (owner)
        {
            var token = owner.Token;
            try
            {
                await Task.Delay(edges ? 650 : 90, token).ConfigureAwait(false);
                var stepMs = SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 1000L;
                var toleranceMs = Math.Clamp(stepMs * 350L / 1000L, 600, 1500);
                for (var direction = 1; direction >= -1; direction -= 2)
                {
                    token.ThrowIfCancellationRequested();
                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (generation != Volatile.Read(ref _neighborGeneration) || !IsLiveDecodeAllowed(request)) return;
                        if (edges && (!MainPlaybackActive || AudioPipelineUnderPressure || LimitBackgroundDecoding)) return;
                        var adjacent = edges ? (direction == 1 ? 0 : durationMs - 1) : bucketMs + direction * stepMs;
                        if (adjacent < 0 || adjacent >= durationMs) continue;
                        adjacent = QuantizeBucketMs(adjacent, durationMs);
                        if ((!edges && adjacent == bucketMs) || TryGetCached(BuildKey(request.Url, adjacent), out _)) continue;
                        var cacheVersion = Volatile.Read(ref _cacheVersion);
                        var frame = await CaptureCoreAsync(request, adjacent, toleranceMs, token).ConfigureAwait(false);
                        if (frame is not null && !token.IsCancellationRequested &&
                            !Cache(BuildKey(request.Url, adjacent), request.Url, frame, cacheVersion))
                            ReturnFrameBuffer(frame.Bgra);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Diagnostics.Log("相邻缩略图预取结束: " + ex.GetType().Name); }
            finally
            {
                lock (_neighborPrefetchSync)
                    if (ReferenceEquals(_neighborPrefetch, owner)) _neighborPrefetch = null;
            }
        }
    }

    internal (long Bytes, int Count) GetMemoryCacheStats()
    {
        if (_disposed) return default;
        lock (_cacheSync)
        {
            long bytes = 0;
            foreach (var node in _lru) bytes += node.Frame.Bgra.Length;
            return (bytes, _cache.Count);
        }
    }

    internal (long FreedBytes, int ClearedItems) ClearCache()
    {
        if (_disposed) return default;
        long bytes = 0;
        var count = 0;
        lock (_cacheSync)
        {
            _cacheVersion++;
            count = _cache.Count;
            foreach (var node in _lru) bytes += node.Frame.Bgra.Length;
            _cache.Clear();
            _lru.Clear();
        }
        _ = ReleaseWarmDecoderAsync();
        return (bytes, count);
    }

    internal void ReleaseSession(string? url = null)
    {
        if (_disposed) return;
        CancelNeighborPrefetch();
        _previewPlaylist = null;
        _primedPlaylist = null;
        lock (_cacheSync)
        {
            _cacheVersion++;
            if (string.IsNullOrEmpty(url))
            {
                _cache.Clear();
                _lru.Clear();
            }
            else
            {
                var node = _lru.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (string.Equals(node.Value.Url, url, StringComparison.Ordinal))
                    {
                        _lru.Remove(node);
                        _cache.Remove(node.Value.Key);
                    }
                    node = next;
                }
            }
        }
        _ = ReleaseWarmDecoderAsync(url);
    }

    private async Task ReleaseWarmDecoderAsync(string? onlyUrl = null, bool whenIdle = false)
    {
        if (_disposed) return;
        try
        {
            // Stop() can wait on native decoder threads, including when the gate is already free.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await _gate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                if (_disposed || _core is null) return;
                if (whenIdle && Environment.TickCount64 < _releaseAfterMs) return;
                if (!string.IsNullOrEmpty(onlyUrl) &&
                    !string.Equals(_activeSessionUrl, onlyUrl, StringComparison.Ordinal) &&
                    !string.Equals(_activeCaptureUrl, onlyUrl, StringComparison.Ordinal)) return;
                await StopActiveMediaAsync().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private static bool IsSupported(PlaybackRequest request) =>
        request.Kind == PlaybackKind.Vod &&
        !request.IsMusic &&
        !request.IsDiscImage &&
        request.Magnet is null &&
        !string.IsNullOrWhiteSpace(request.Url);

    private static string BuildKey(string url, long bucketMs) => $"{url}|{bucketMs}";

    private static string ResolveCaptureUrl(PlaybackRequest request) =>
        !string.IsNullOrWhiteSpace(request.PreviewUrl) ? request.PreviewUrl : request.Url;

    private static readonly Dictionary<string, string> EmptyHeaders = new(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string> ResolveCaptureHeaders(PlaybackRequest request) =>
        !string.IsNullOrWhiteSpace(request.PreviewUrl) ? (request.PreviewHeaders ?? EmptyHeaders) : request.Headers;

    private async Task<HlsPreviewSegment?> ResolveHlsPreviewSegmentAsync(PlaybackRequest request, string captureUrl,
        IReadOnlyDictionary<string, string> headers, long targetMs, CancellationToken token)
    {
        if (!Uri.TryCreate(captureUrl, UriKind.Absolute, out var playlistUri) || playlistUri.Scheme is not ("http" or "https")) return null;
        var mayBeHls = !string.IsNullOrWhiteSpace(request.PreviewUrl) ||
            HlsManifest.IsPlaylist(captureUrl, null) ||
            request.HlsVodTimelineProvider is not null;
        if (!mayBeHls) return null;
        try
        {
            var preview = _previewPlaylist;
            if (preview is null || !string.Equals(preview.CaptureUrl, captureUrl, StringComparison.Ordinal))
            {
                async Task<HttpPayload?> ReadPlaylistAsync(string url, IReadOnlyDictionary<string, string> requestHeaders)
                {
                    IReadOnlyDictionary<string, string> effectiveHeaders = requestHeaders;
                    if (Uri.TryCreate(url, UriKind.Absolute, out var targetUri) && targetUri.IsLoopback)
                    {
                        var copy = new Dictionary<string, string>(requestHeaders, StringComparer.OrdinalIgnoreCase)
                        {
                            ["User-Agent"] = PreviewUserAgent
                        };
                        effectiveHeaders = copy;
                    }
                    var payload = await _http.GetBytesAsync(url, effectiveHeaders, maxBytes: 1024 * 1024,
                        cancellationToken: token, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromMilliseconds(2000)).ConfigureAwait(false);
                    var text = Encoding.UTF8.GetString(payload.Content);
                    return HlsManifest.IsManifest(text) ? payload : null;
                }
                var payload = await ReadPlaylistAsync(captureUrl, headers).ConfigureAwait(false);
                if (payload is null) return null;
                var text = Encoding.UTF8.GetString(payload.Content);
#if WINUI_PLAYBACK_QA
                Diagnostics.Log($"QA playlist media={HlsManifest.IsMediaPlaylist(text)} closed={HlsPlaylistCleaner.IsClosedVod(text)} key={text.Contains("#EXT-X-KEY:")} map={text.Contains("#EXT-X-MAP:")} range={text.Contains("#EXT-X-BYTERANGE:")} bytes={text.Length}");
#endif
                if (!HlsManifest.IsMediaPlaylist(text))
                {
                    var selection = HlsManifest.SelectQualities(text, new QualityOption("自动", 0), null);
                    if ((selection?.PreviewVariantUri ?? selection?.SingleVideoVariantUri) is not { } reference ||
                        !Uri.TryCreate(payload.FinalUri, reference, out var variant) || !MediaRequestHeaders.IsHttpAddress(variant)) return null;
                    payload = await ReadPlaylistAsync(variant.AbsoluteUri,
                        MediaRequestHeaders.ForTarget(headers, playlistUri, variant)).ConfigureAwait(false);
                    if (payload is null) return null;
                    text = Encoding.UTF8.GetString(payload.Content);
#if WINUI_PLAYBACK_QA
                    Diagnostics.Log($"QA variant closed={HlsPlaylistCleaner.IsClosedVod(text)} key={text.Contains("#EXT-X-KEY:")} map={text.Contains("#EXT-X-MAP:")} bytes={text.Length}");
#endif
                }
                // A closed playlist may require the complete demuxer (e.g. map
                // or byte ranges). Do not fetch it again on every pointer move.
                preview = new PreviewPlaylist(captureUrl, text, payload.FinalUri);
                if (HlsPlaylistCleaner.IsClosedVod(text)) _previewPlaylist = preview;
            }
            return preview is null ? null : HlsManifest.FindPreviewSegment(preview.Text, preview.FinalUri, targetMs);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
            TimeoutException or InvalidDataException or ObjectDisposedException)
        {
#if WINUI_PLAYBACK_QA
            Diagnostics.Log($"QA preview manifest failed: {ex.GetType().Name}");
#endif
            return null;
        }
    }

    private async Task<byte[]?> ReadPreviewSegmentAsync(HlsPreviewSegment segment, long offsetMs, CancellationToken token)
    {
        var headers = new Dictionary<string, string> { ["User-Agent"] = SegmentPreviewUserAgent };
        if (segment.Key is null && offsetMs <= 2000)
        {
            // Fetch a packet-aligned prefix for early frames. An insufficient
            // prefix falls back to the playlist rather than returning a stale image.
            var prefix = await _http.ReadHeadBytesAsync(new Uri(segment.Url), headers, 8192 * 188,
                TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return prefix is { Length: >= 376 } && prefix[0] == 0x47 && prefix[188] == 0x47 ? prefix : null;
        }
        Task<HttpPayload> ReadAsync(string url, int limit) =>
            _http.GetBytesAsync(url, headers, limit, token, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromSeconds(3));
        var key = segment.Key is null ? null : ReadAsync(segment.Key.AbsoluteUri, 16);
        var data = ReadAsync(segment.Url, 4 * 1024 * 1024);
        try
        {
            if (key is null) await data.ConfigureAwait(false);
            else await Task.WhenAll(key, data).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var ts = data.Result.Content;
            if (key is not null)
            {
                if (key.Result.Content.Length != 16 || segment.IV is null) return null;
                using var aes = Aes.Create();
                aes.Key = key.Result.Content;
                ts = aes.DecryptCbc(ts, segment.IV);
            }
            return ts.Length >= 376 && ts[0] == 0x47 && ts[188] == 0x47 ? ts : null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or
            CryptographicException or InvalidDataException or OperationCanceledException or TimeoutException)
        {
            return null;
        }
        finally
        {
            if (key?.IsCompletedSuccessfully == true) CryptographicOperations.ZeroMemory(key.Result.Content);
        }
    }

    internal async Task<byte[]?> CaptureLocalArtworkAsync(string path, string demux, CancellationToken token)
    {
        if (_disposed || _disabled || MainPlaybackActive || demux is not ("mp4" or "mkv" or "avi") ||
            !Uri.TryCreate(path, UriKind.Absolute, out var input) || !input.IsFile || input.IsUnc) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(2300));
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            // Never displace a paused or primed hover decoder, or schedule neighbouring frames.
            if (_disposed || _disabled || MainPlaybackActive || _activeSessionUrl is not null) return null;
            SeekThumbnail? frame = null;
            try
            {
                var request = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "local", Url = input.AbsoluteUri };
                frame = await CaptureCoreAsync(request, 1200, 1500, timeout.Token,
                    allowWarmRetry: false, allowSegment: false, posterDemux: demux).ConfigureAwait(false);
                if (frame is null || timeout.IsCancellationRequested) return null;
                using var bitmap = new SkiaSharp.SKBitmap(frame.Width, frame.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
                Marshal.Copy(frame.Bgra, 0, bitmap.GetPixels(), frame.Width * frame.Height * 4);
                using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 88);
                return encoded?.ToArray();
            }
            finally
            {
                if (frame is not null) ReturnFrameBuffer(frame.Bgra);
                await StopActiveMediaAsync().ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<SeekThumbnail?> CaptureCoreAsync(
        PlaybackRequest request,
        long targetMs,
        long toleranceMs,
        CancellationToken token,
        bool allowWarmRetry = true, bool allowSegment = true, string? posterDemux = null)
    {
        EnsureCore();
        var core = _core;
        if (core is null) return null;
        var player = core.Player;
        var captureUrl = ResolveCaptureUrl(request);
        IReadOnlyDictionary<string, string> captureHeaders = ResolveCaptureHeaders(request);
        var scanCacheVersion = Volatile.Read(ref _cacheVersion);
        var isLocal = Uri.TryCreate(captureUrl, UriKind.Absolute, out var uri) && uri.IsFile;
        HlsPreviewSegment? segment = null;
        byte[]? segmentBytes = null;
        if (!isLocal && allowSegment)
        {
            segment = await ResolveHlsPreviewSegmentAsync(request, captureUrl, captureHeaders, targetMs, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Read only to the selected presentation timestamp on an ordinary local TS.
            // Do not feed an encrypted payload or remote URI into the video transform.
            if (segment is { Key: null } && targetMs - segment.StartMs <= 10_000 &&
                uri is { IsLoopback: true } && !IsHeavySingleRendition(request) && !AudioPipelineUnderPressure &&
                !LimitBackgroundDecoding && MediaRequestHeaders.SameOrigin(uri, new Uri(segment.Url)))
            {
                try
                {
                    using var preview = new HlsAvcPreview(segment.StartMs, targetMs - segment.StartMs,
                        MainPlaybackActive && Environment.ProcessorCount <= 4 ? 1 : 2);
                    var result = await _http.ReadLocalMediaAsync(new Uri(segment.Url), SegmentPreviewUserAgent,
                        preview.ReadAsync, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (result.Frame is { } frame && IsFrameTimestampUsable(frame.TimestampMs, targetMs, toleranceMs))
                    {
                        foreach (var neighbor in preview.Neighbors)
                        {
                            token.ThrowIfCancellationRequested();
                            var bucket = neighbor.TimestampMs / 1000 * 1000;
                            if (bucket == targetMs / 1000 * 1000) continue;
                            var key = BuildKey(request.Url, bucket);
                            if (!TryGetCached(key, out _)) Cache(key, request.Url, neighbor, scanCacheVersion);
                        }
                        return frame;
                    }
                    segmentBytes = result.Data;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or
                    InvalidDataException or OperationCanceledException or TimeoutException)
                {
                    Diagnostics.Log($"缩略图分片读取未完成: {ex.GetType().Name}");
                }
            }
            else if (segment is not null && (segment.Key is not null ||
                targetMs - segment.StartMs is > 500 and <= 10_000 && uri is { IsLoopback: true } &&
                !IsHeavySingleRendition(request) && MediaRequestHeaders.SameOrigin(uri, new Uri(segment.Url))))
            {
                segmentBytes = await ReadPreviewSegmentAsync(segment, targetMs - segment.StartMs, token).ConfigureAwait(false);
                if (segmentBytes is null && segment.Key is not null) segment = null;
            }
            if (segment is not null && Uri.TryCreate(segment.Url, UriKind.Absolute, out var segmentUri))
            {
                captureHeaders = MediaRequestHeaders.ForTarget(captureHeaders, uri!, segmentUri);
                captureUrl = segment.Url;
            }
        }
        // On long progressive cloud videos the paused decoder can accept a
        // distant reverse seek but never produce a frame. Reopen the input
        // on the same core instead of blocking the hover on its old range.
        var heavyCloudFile = !isLocal && uri is { IsLoopback: true } && segment is null &&
            request.HlsVodTimelineProvider is null && !HlsManifest.IsPlaylist(captureUrl, null) &&
            IsHeavySingleRendition(request);
        // Let indexed MP4 inputs open at the target instead of decoding the
        // beginning first. Keep the seek-after-open path for the retry.
        // Split-track MP4 is indexed but its independent, paused preview demuxer can
        // spend several seconds draining the previous GOP without a usable timestamp.
        // Reopen the cached video input on the same core. Seek once the index is ready.
        var splitPreview = heavyCloudFile && request.AudioTracks.Count != 0 &&
            uri!.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        var startAtTarget = heavyCloudFile && !splitPreview && allowWarmRetry && targetMs > 0 &&
            uri!.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        var reuseWarm = !splitPreview && allowWarmRetry && segment is null &&
            !(heavyCloudFile && ReopenForRemoteRewind(Volatile.Read(ref core.TimeMs), targetMs)) &&
            string.Equals(_activeCaptureUrl, captureUrl, StringComparison.Ordinal) &&
            core.ActiveMedia is not null &&
            player.State is VLCState.Playing or VLCState.Paused &&
            (isLocal || player.IsSeekable);

        if (!reuseWarm && !await StopActiveMediaAsync().ConfigureAwait(false)) return null;
        token.ThrowIfCancellationRequested();
        if (_core is not { } active) return null;
        core = active;
        player = core.Player;
        var warmTimeoutMs = isLocal ? 2600 : 6500;
        var coldTimeoutMs = isLocal ? 3500 : 9000;
        var mediaEpoch = reuseWarm ? Volatile.Read(ref core.MediaEpoch) : Interlocked.Increment(ref core.MediaEpoch);
        var localTargetMs = Math.Max(0, targetMs - (segment?.StartMs ?? 0));
        Volatile.Write(ref core.TimelineOffsetMs, segment?.StartMs ?? 0);
        if (!reuseWarm) Volatile.Write(ref core.TimeMs, -1);
        var fallbackSegStart = segment is not null && IsFrameTimestampUsable(segment.StartMs, targetMs, toleranceMs) ? segment.StartMs : -1L;
        var capture = new Capture(targetMs, toleranceMs, mediaEpoch, fallbackSegStart);
        if (segmentBytes is not null && localTargetMs is > 1000 and <= 10_000)
        {
            capture.ScanUrl = request.Url;
            capture.ScanCacheVersion = scanCacheVersion;
        }
        var playlist = segment is null && !isLocal &&
            (HlsManifest.IsPlaylist(captureUrl, null) || request.HlsVodTimelineProvider is not null);
#if WINUI_PLAYBACK_QA
        Diagnostics.Log($"QA preview target={targetMs} warm={reuseWarm} playlist={playlist} segment={segment?.StartMs} local={isLocal} bytes={segmentBytes?.Length}");
#endif
        capture.TrackPlaylistClock = playlist;
        _capture = capture;
        var retryColdAfterWarmFailure = false;
        try
        {
            if (reuseWarm)
            {
                Volatile.Write(ref core.TimeMs, -1);
                // Accelerating the initial preroll can skip the entire target window.
                SetCaptureRate(player, 1f);
                player.Time = targetMs;
                capture.SeekIssued = true;
                // A paused MP4 demux can publish its first post-seek timestamp
                // with the first frame. Give it a short head start before the
                // display clock starts running again. Never infer a timestamp.
                if (!isLocal && !heavyCloudFile && !playlist && uri is { IsLoopback: true } &&
                    player.State == VLCState.Paused)
                {
                    var grace = Task.Delay(165, token);
                    if (await Task.WhenAny(capture.Result.Task, grace).ConfigureAwait(false) == capture.Result.Task)
                        return await capture.Result.Task.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                // A prior SetPause(true) can still be queued while State says
                // Playing. Always enqueue resume after seek, so that pending
                // pause cannot strand the first hover waiting for a frame.
                player.SetPause(false);
                var noFrameMs = heavyCloudFile ? 700 : isLocal ? 1000 : 2200;
                return await WaitForWarmCaptureAsync(capture, warmTimeoutMs, noFrameMs, token).ConfigureAwait(false);
            }

            if (segmentBytes is not null)
                core.SegmentInput = new StreamMediaInput(new MemoryStream(segmentBytes, writable: false));
            var media = core.SegmentInput is { } input
                ? new Media(core.Vlc, input) : new Media(core.Vlc, captureUrl, FromType.FromLocation);
            core.ActiveMedia = media;
            if (isLocal && posterDemux is not null)
            {
                media.AddOption(":demux=" + posterDemux);
                media.AddOption(":no-sub-autodetect-file");
                media.AddOption(":no-metadata-network-access");
            }
            if (segmentBytes is not null) media.AddOption(":demux=ts");
            if (startAtTarget) media.AddOption(":demux=avformat");
            media.AddOption(":no-audio");
            media.AddOption(":no-spu");
            media.AddOption(":no-osd");
            media.AddOption(":no-video-title-show");
            var isHlsPlaylist = HlsManifest.IsPlaylist(captureUrl, null) || (segment is null && request.HlsVodTimelineProvider is not null);
            var useHardware = !splitPreview && posterDemux is null && Math.Max(request.MainVideoHeight, ActiveMainVideoHeight) >= 1440 && segment is null &&
                !isHlsPlaylist && !VideoColorCompatibility.IsTenBitColor(request.ColorKind) &&
                (Path.GetExtension(uri?.AbsolutePath) ?? string.Empty).ToLowerInvariant() is not ".ts" and not ".m2ts";
            player.EnableHardwareDecoding = useHardware;
            media.AddOption(useHardware ? ":avcodec-hw=any" : ":avcodec-hw=none");
            // A 288px preview needs one stable light rendition, not ABR ramp-up
            // and repeated decoder/segment switches toward the main video's quality.
            media.AddOption(":adaptive-logic=lowest");
            media.AddOption(":adaptive-maxwidth=480");
            media.AddOption(":adaptive-maxheight=360");
            media.AddOption(MainPlaybackActive && (splitPreview || LimitBackgroundDecoding || Environment.ProcessorCount <= 4)
                ? ":avcodec-threads=1" : ":avcodec-threads=2");
            media.AddOption(":avcodec-fast");
            media.AddOption(":avcodec-skiploopfilter=all");
            // Short TS inputs often have no seek index. A second seek inside
            // the selected segment can reach EOF before the first usable clock.
            var scanSegment = segment is not null && localTargetMs <= 10_000;
            // At high rates a short input may end before VLC's first clock
            // update. Keep a slower scan near the beginning of a segment.
            var scanRate = segment is not null && localTargetMs > 500
                ? (localTargetMs <= 2000 ? 5f : scanSegment ? 8f : CatchUpRate) : 1f;
            media.AddOption(":rate=" + scanRate.ToString(CultureInfo.InvariantCulture));
            media.AddOption(":swscale-mode=0");
            media.AddOption(segment is not null ? ":network-caching=60" :
                playlist || uri is { IsLoopback: true } ? ":network-caching=160" : ":network-caching=350");
            media.AddOption(":file-caching=250");
            var deferSeek = !isLocal && segment is null && (splitPreview || localTargetMs > 0) && !isHlsPlaylist && !startAtTarget;
            if (localTargetMs > 0 && !deferSeek && !scanSegment)
                media.AddOption(":start-time=" + (localTargetMs / 1000d).ToString("F3", CultureInfo.InvariantCulture));
            var isLoopback = Uri.TryCreate(captureUrl, UriKind.Absolute, out var playbackUri) && playbackUri.IsLoopback;
            if (isLoopback)
                media.AddOption($":http-user-agent={(scanSegment ? SegmentPreviewUserAgent : PreviewUserAgent)}");
            foreach (var (key, value) in captureHeaders)
            {
                if (!isLoopback && key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                    media.AddOption($":http-referrer={value}");
            }
            _activeCaptureUrl = captureUrl;
            _activeSessionUrl = request.Url;
            player.Media = media;
            capture.SeekIssued = !deferSeek;
            if (!player.Play())
            {
                await StopActiveMediaAsync().ConfigureAwait(false);
                return null;
            }
            if (segment is null) SetCaptureRate(player, 1f);
            player.SetPause(false);
            if (deferSeek)
            {
                var started = Environment.TickCount64;
                while (player.State != VLCState.Playing || !player.IsSeekable)
                {
                    if (player.State is VLCState.Error or VLCState.Ended || Environment.TickCount64 - started >= coldTimeoutMs)
                        throw new TimeoutException("预览输入未能进入可定位状态。");
                    await Task.Delay(15, token).ConfigureAwait(false);
                }
                Volatile.Write(ref core.TimeMs, -1);
                SetCaptureRate(player, 1f);
                player.Time = targetMs;
                capture.SeekIssued = true;
            }
            if (playlist) return await WaitForWarmCaptureAsync(capture, coldTimeoutMs, coldTimeoutMs, token).ConfigureAwait(false);
            var remainingMs = Math.Max(1, coldTimeoutMs - Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds);
            return await capture.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(remainingMs), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // An interrupted seek can complete after the next player.Time assignment.
            // Force a fresh input for the next target instead of trusting that clock.
            _activeCaptureUrl = null;
            if (ReferenceEquals(_core, core) && player.State is VLCState.Opening or VLCState.Buffering)
                await StopActiveMediaAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"缩略图捕获失败: {ex.GetType().Name} (warm={reuseWarm}, target={targetMs}ms, frames={capture.DecodedFrames}, first={capture.FirstDecodedMs}, last={capture.LastDecodedMs})");
            if (ReferenceEquals(_core, core)) await StopActiveMediaAsync().ConfigureAwait(false);
            if ((reuseWarm || startAtTarget || segmentBytes is not null) && allowWarmRetry && !token.IsCancellationRequested && !_disposed && !_disabled)
                retryColdAfterWarmFailure = true;
            else
                return null;
        }
        finally
        {
            _capture = null;
            capture.Result.TrySetCanceled();
            // Display callbacks can precede IsPlaying becoming true. Pausing
            // unconditionally also prevents the warm decoder running unseen.
            if (!retryColdAfterWarmFailure && ReferenceEquals(_core, core))
            {
                SetCaptureRate(player, 1f);
                try { player.SetPause(true); } catch { }
            }
        }

        if (retryColdAfterWarmFailure)
            return await CaptureCoreAsync(request, targetMs, toleranceMs, token, allowWarmRetry: false, allowSegment: false).ConfigureAwait(false);
        return null;
    }

    private async Task<SeekThumbnail> WaitForWarmCaptureAsync(Capture capture, int timeoutMs,
        int noFrameTimeoutMs, CancellationToken token)
    {
        var started = Environment.TickCount64;
        while (true)
        {
            var limit = capture.DecodedFrames == 0 ? noFrameTimeoutMs : timeoutMs;
            var remaining = limit - (Environment.TickCount64 - started);
            if (remaining <= 0) throw new TimeoutException("缩略图暖解码器未能及时输出目标帧。");
            if (capture.TrackPlaylistClock && capture.FirstDecodedMs >= 0 && _core is { } core)
            {
                var clock = Volatile.Read(ref core.TimeMs);
                if (clock >= 0 && Math.Abs(capture.TargetMs - clock) > 16000 && Environment.TickCount64 - started > 600)
                    throw new TimeoutException("预览解码器仍在输出旧位置。");
                var rate = clock >= 0 && capture.TargetMs - clock is > 1700 and <= 16000 ? PlaylistRate : 1f;
                if (core.Player.Rate != rate) SetCaptureRate(core.Player, rate);
            }
            var delay = Task.Delay((int)Math.Min(120, remaining), token);
            var completed = await Task.WhenAny(capture.Result.Task, delay).ConfigureAwait(false);
            if (ReferenceEquals(completed, capture.Result.Task))
                return await capture.Result.Task.ConfigureAwait(false);
            await delay.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the active media within a bounded wait. Returns false when the native input thread did not
    /// finish: the stalled core is then detached whole (keeping ActiveMedia alive) and reclaimed automatically
    /// once its background stop completes.
    /// </summary>
    private async Task<bool> StopActiveMediaAsync()
    {
        var core = _core;
        _activeCaptureUrl = null;
        _activeSessionUrl = null;
        if (core is null) return true;
        Volatile.Write(ref core.TimeMs, -1);
        Interlocked.Increment(ref core.MediaEpoch);
        try
        {
            var busy = core.Player.State is VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening;
            if (busy)
            {
                var (completed, stopTask) = await StopNativeAsync(core.Player).ConfigureAwait(false);
                if (!completed)
                {
                    DetachCore(core, stopTask);
                    return false;
                }
            }
            core.ReleaseInput();
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("缩略图解码器未确认停止，保留回调: " + ex.GetType().Name);
            DetachCore(core);
            return false;
        }
    }

    // libvlc's Stop() joins the input thread. When that thread is stuck in a read that cannot be
    // interrupted the call never returns promptly, so it is isolated on a worker and bounded by a timeout.
    private static async Task<(bool Completed, Task StopTask)> StopNativeAsync(MediaPlayer player)
    {
        var stop = Task.Run(player.Stop);
        var finished = await Task.WhenAny(stop, Task.Delay(NativeStopTimeout)).ConfigureAwait(false);
        if (ReferenceEquals(finished, stop)) return (stop.IsCompletedSuccessfully, stop);
        Diagnostics.Log($"缩略图解码器停止超过 {NativeStopTimeout.TotalSeconds:0} 秒无响应");
        return (false, stop);
    }

    private void DetachCore(DecoderCore core, Task? pendingStop = null)
    {
        // Dispose may race the last active capture. Only one owner may put a
        // decoder in quarantine, and the callbacks must remain rooted during Stop.
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _core, null, core), core)) return;
        lock (StalledCores) StalledCores.Add(core);
        var count = Interlocked.Increment(ref _stalledCount);
        if (count >= MaxStalledCores)
        {
            _disabled = true;
            Diagnostics.Log("缩略图解码器反复无响应，暂时停用进度条预览直至卡死线程恢复");
        }
        if (pendingStop is not null)
        {
            _ = pendingStop.ContinueWith(stop =>
            {
                if (stop.IsCompletedSuccessfully) ReclaimStalledCore(core);
                else Diagnostics.Log("缩略图解码器停止失败，保留回调: " + (stop.Exception?.GetBaseException().GetType().Name ?? "Canceled"));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private unsafe void ReclaimStalledCore(DecoderCore core)
    {
        bool removed;
        lock (StalledCores) removed = StalledCores.Remove(core);
        if (!removed) return;
        try
        {
            core.ReleaseInput();
            core.Player.Dispose();
#if WINUI_PLAYBACK_QA
            if (Environment.GetEnvironmentVariable("TV_QA_NATIVE_LOG") == "1")
                core.Vlc.Log -= TracePreview;
#endif
            NativeMemory.AlignedFree((void*)core.Frame);
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            GC.SuppressFinalize(core.Vlc);
#pragma warning restore CA1816
        }
        catch (Exception ex)
        {
            Diagnostics.Log("缩略图卡死实例回收异常: " + ex.GetType().Name);
        }
        var remaining = Interlocked.Decrement(ref _stalledCount);
        if (remaining < MaxStalledCores && !_disposed)
            _disabled = false;
    }

#if WINUI_PLAYBACK_QA
    // The CRT may flush stderr only at process exit. Date preview warnings inside
    // libvlc's callback as well. Never copy URLs, headers or untrusted media text.
    private static void TracePreview(object? sender, LogEventArgs e)
    {
        if (e.Level < LogLevel.Warning) return;
        var kind = e.Message switch
        {
            var s when s.Contains("reading while paused", StringComparison.Ordinal) => "prefetch while paused",
            var s when s.Contains("Failed to create video converter", StringComparison.Ordinal) => "converter",
            var s when s.Contains("Failed to set on top", StringComparison.Ordinal) => "window ordering",
            var s when s.Contains("get_buffer()", StringComparison.Ordinal) => "frame buffer",
            var s when s.Contains("no frame!", StringComparison.Ordinal) => "no frame",
            var s when s.Contains("too late", StringComparison.Ordinal) => "late",
            _ => "other"
        };
        Diagnostics.Log($"QA preview native {e.Level}: {kind}");
    }
#endif

    private unsafe void EnsureCore()
    {
        if (_core is not null || _disabled) return;
        PlayerService.EnsureVlcRuntimeInitialized();
        // Muting a second MMDevice player can mute the shared Windows audio
        // session of the main video. Keep the preview off the audio device.
        var vlc = new LibVLC(PlayerService.PlaybackClockOption, "--no-audio", "--aout=dummy", "--no-spu", "--no-osd", "--no-video-title-show", "--no-stats", "--no-lua");
#if WINUI_PLAYBACK_QA
        if (Environment.GetEnvironmentVariable("TV_QA_NATIVE_LOG") == "1")
            vlc.Log += TracePreview;
#endif
        var player = new MediaPlayer(vlc) { EnableHardwareDecoding = false };
        var core = new DecoderCore(vlc, player, (nint)NativeMemory.AlignedAlloc(FrameBytes, 32));
        core.Lock = (_, planes) => { Marshal.WriteIntPtr(planes, core.Frame); return core.Frame; };
        core.Display = (_, picture) => DisplayFrame(core, picture);
        player.SetVideoFormat("RV32", Width, Height, Pitch);
        player.SetVideoCallbacks(core.Lock, null, core.Display);
        player.TimeChanged += (_, e) =>
        {
            var offset = Volatile.Read(ref core.TimelineOffsetMs);
            if (Volatile.Read(ref core.TimeMs) < 0)
                Diagnostics.Log($"缩略图首个时钟: native={e.Time}ms, offset={offset}ms");
            // Some standalone MPEG-TS segments preserve original stream PTS instead of rebasing to 0.
            // Avoid double-adding TimelineOffsetMs when e.Time is already in absolute timeline coordinates.
            var effectiveMs = offset > 0 && e.Time >= Math.Max(30_000, offset - 30_000) ? e.Time : offset + e.Time;
            Volatile.Write(ref core.TimeMs, effectiveMs);
        };
        player.EncounteredError += (_, _) => FailCapture(core);
        player.EndReached += (_, _) => FailCapture(core);
        _core = core;
    }

    private void FailCapture(DecoderCore core)
    {
        if (!ReferenceEquals(_core, core) || _capture is not { } capture ||
            capture.MediaEpoch != Volatile.Read(ref core.MediaEpoch)) return;
        capture.Result.TrySetException(new IOException("无法读取目标时间的视频帧。"));
    }

    private byte[] RentFrameBuffer() => _framePool.TryPop(out var buffer) ? buffer : new byte[FrameBytes];

    private void ReturnFrameBuffer(byte[]? buffer)
    {
        if (buffer is { Length: FrameBytes } && _framePool.Count < 4)
            _framePool.Push(buffer);
    }

    private static void SetCaptureRate(MediaPlayer player, float rate)
    {
        try { player.SetRate(rate); }
        catch (VLCException ex) { Diagnostics.Log("缩略图追赶倍率设置失败: " + ex.Message); }
        catch (ObjectDisposedException) { }
    }

    private unsafe void DisplayFrame(DecoderCore core, nint picture)
    {
        var capture = _capture;
        if (capture is null || !ReferenceEquals(core, _core) || !capture.SeekIssued || capture.Result.Task.IsCompleted || picture == 0) return;
        if (Volatile.Read(ref core.MediaEpoch) != capture.MediaEpoch) return;

        capture.DecodedFrames++;
        // A standalone segment opened at its beginning has a known first frame
        // on the playlist timeline. Deliver it immediately when already in range.
        var decodedMs = capture.DecodedFrames == 1 && capture.FallbackSegmentStartMs >= 0
            ? capture.FallbackSegmentStartMs
            : Volatile.Read(ref core.TimeMs);
        if (decodedMs < 0) return;
        if (capture.FirstDecodedMs < 0) capture.FirstDecodedMs = decodedMs;
        capture.LastDecodedMs = decodedMs;

        // Ignore brief stale callbacks from the preceding seek. Once well past
        // the window, continuing to decode the rest of the playlist cannot help.
        if (capture.TrackPlaylistClock && decodedMs > capture.TargetMs + MaxFutureFrameMs)
        {
            var now = Environment.TickCount64;
            if (capture.OvershootSinceMs == 0) capture.OvershootSinceMs = now;
            else if (now - capture.OvershootSinceMs >= 900)
                capture.Result.TrySetException(new TimeoutException("缩略图时钟已持续越过目标范围。"));
            return;
        }
        capture.OvershootSinceMs = 0;
        if (!IsFrameTimestampUsable(decodedMs, capture.TargetMs, capture.ToleranceMs))
        {
            // Reuse frames already decoded on the way through a buffered TS.
            // Only the first frame on a new clock tick is eligible; never
            // extrapolate timestamps from the scan rate or the frame count.
            if (capture.ScanUrl is { } url && capture.TargetMs - decodedMs is > 500 and <= 5000)
            {
                var bucket = decodedMs / 1000 * 1000;
                if (bucket <= capture.LastScanBucket) return;
                capture.LastScanBucket = bucket;
                var key = BuildKey(url, bucket);
                if (TryGetCached(key, out _)) return;
                var sample = RentFrameBuffer();
                Marshal.Copy(picture, sample, 0, sample.Length);
                SetOpaqueAlpha(sample);
                if (!Cache(key, url, new SeekThumbnail(Width, Height, sample, decodedMs), capture.ScanCacheVersion))
                    ReturnFrameBuffer(sample);
            }
            return;
        }

        var bytes = RentFrameBuffer();
        Marshal.Copy(picture, bytes, 0, bytes.Length);
        SetOpaqueAlpha(bytes);
        if (capture.Result.TrySetResult(new SeekThumbnail(Width, Height, bytes, decodedMs)))
        {
            var elapsedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
            Diagnostics.Log($"缩略图捕获成功: {Width}x{Height}, target={capture.TargetMs}ms, decoded={decodedMs}ms, elapsed={elapsedMs:0}ms, frames={capture.DecodedFrames}, first={capture.FirstDecodedMs}, last={capture.LastDecodedMs}");
        }
        else
        {
            ReturnFrameBuffer(bytes);
        }
    }

    private static void SetOpaqueAlpha(byte[] bgra)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        for (var i = 0; i < pixels.Length; i++) pixels[i] |= 0xFF000000u;
    }

    private bool TryGetCached(string key, out SeekThumbnail? frame)
    {
        lock (_cacheSync)
        {
            if (!_cache.TryGetValue(key, out var node))
            {
                frame = null;
                return false;
            }
            _lru.Remove(node);
            _lru.AddFirst(node);
            frame = node.Value.Frame;
            return true;
        }
    }

    private bool Cache(string key, string url, SeekThumbnail frame, int version)
    {
        lock (_cacheSync)
        {
            if (version != _cacheVersion) return false;
            if (_cache.Remove(key, out var existing)) _lru.Remove(existing);
            var node = new LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>((key, url, frame));
            _lru.AddFirst(node);
            _cache[key] = node;
            while (_cache.Count > MaxCacheEntries && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _cache.Remove(last.Value.Key);
            }
            return true;
        }
    }

    public unsafe void Dispose()
    {
        if (Interlocked.Exchange(ref _disposalStarted, 1) != 0) return;
        _disposed = true;
        CancelNeighborPrefetch();
        _lifetime.Cancel();
        _idleTimer.Dispose();
        if (_ownsHttp) _http.Dispose();
        // A capture parked inside a stalled native call must never keep the application from exiting.
        if (!_gate.Wait(TimeSpan.FromSeconds(2)))
        {
            Diagnostics.Log("缩略图解码器忙，退出时保留其原生实例");
            if (_core is { } busy) DetachCore(busy);
            _lifetime.Dispose();
            return;
        }
        try
        {
            var core = _core;
            _activeCaptureUrl = null;
            _activeSessionUrl = null;
            lock (_cacheSync)
            {
                _cache.Clear();
                _lru.Clear();
            }
            while (_framePool.TryPop(out _)) { }
            if (core is null) return;
            // State itself can wait on the native player lock. At exit use our
            // ownership of ActiveMedia, then bound the single native Stop call.
            if (core.ActiveMedia is not null)
            {
#if WINUI_PLAYBACK_QA
                Diagnostics.Log("QA preview disposal begin");
#endif
                var (completed, stopTask) = StopNativeAsync(core.Player).GetAwaiter().GetResult();
                if (!completed)
                {
                    Diagnostics.Log("缩略图解码器未确认停止，退出时保留其原生实例");
                    DetachCore(core, stopTask);
                    return;
                }
            }
            _core = null;
            core.ReleaseInput();
            core.Player.Dispose();
#if WINUI_PLAYBACK_QA
            if (Environment.GetEnvironmentVariable("TV_QA_NATIVE_LOG") == "1")
                core.Vlc.Log -= TracePreview;
#endif
            NativeMemory.AlignedFree((void*)core.Frame);
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            GC.SuppressFinalize(core.Vlc);
#pragma warning restore CA1816
        }
        finally
        {
            _gate.Release();
            _lifetime.Dispose();
        }
    }
}
