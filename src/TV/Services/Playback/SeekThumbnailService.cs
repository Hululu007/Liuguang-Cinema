using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using TV.Models;

namespace TV.Services.Playback;

internal sealed record SeekThumbnail(int Width, int Height, byte[] Bgra, long TimestampMs = 0);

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
    private const int MaxCacheEntries = 32; // <= ~5.9 MB ceiling
    private static readonly TimeSpan IdleReleaseDelay = TimeSpan.FromSeconds(8);
    internal const string PreviewUserAgent = "LiuguangSeekPreview/1.0";
    internal volatile bool SuspendRemoteCapture;

    private sealed class Capture(long targetMs, long toleranceMs, bool warm, long previousMs)
    {
        internal long TargetMs { get; } = targetMs;
        internal long ToleranceMs { get; } = toleranceMs;
        internal bool Warm { get; } = warm;
        internal long PreviousMs { get; } = previousMs;
        internal long StartedTick { get; } = Stopwatch.GetTimestamp();
        internal volatile bool SeekIssued;
        internal int FramesNearTarget = warm ? -1 : 0;
        internal int DecodedAfterSeek;
        internal TaskCompletionSource<SeekThumbnail> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, string Url, SeekThumbnail Frame)> _lru = [];
    private readonly Timer _idleTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private LibVLC? _libVLC;
    private MediaPlayer? _player;
    private Media? _media;
    private string? _activeUrl;
    private volatile Capture? _capture;
    private nint _frame;
    private volatile bool _disposed;
    private int _disposalStarted;
    private long _releaseAfterMs;
    private long _lastSuspendLogMs;
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;

    internal SeekThumbnailService()
    {
        _lock = LockFrame;
        _display = DisplayFrame;
        _lifetimeToken = _lifetime.Token;
        _idleTimer = new Timer(_ => _ = ReleaseWarmDecoderAsync(whenIdle: true), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal static long QuantizeBucketMs(long positionMs, long durationMs)
    {
        var bucketSec = SeekPreviewPlacement.ComputeBucketSeconds(durationMs);
        var lastPreviewMs = Math.Max(0, durationMs - 750);
        var clamped = durationMs > 0 ? Math.Clamp(positionMs, 0, lastPreviewMs) : Math.Max(0, positionMs);
        return (clamped / (bucketSec * 1000L)) * (bucketSec * 1000L);
    }

    internal bool TryPeekCached(PlaybackRequest request, long positionMs, long durationMs, out SeekThumbnail? frame)
    {
        frame = null;
        if (_disposed || !IsSupported(request) || positionMs < 0) return false;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        return TryGetCached(BuildKey(request.Url, bucketMs), out frame);
    }

    internal async Task<SeekThumbnail?> CaptureAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken token)
    {
        if (_disposed || !IsSupported(request) || positionMs < 0) return null;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        var key = BuildKey(request.Url, bucketMs);
        if (TryGetCached(key, out var cached)) return cached;
        if (SuspendRemoteCapture && !(Uri.TryCreate(request.Url, UriKind.Absolute, out var localCheck) && localCheck.IsFile))
        {
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastSuspendLogMs);
            if (now - prev >= 30_000 && Interlocked.CompareExchange(ref _lastSuspendLogMs, now, prev) == prev)
                Diagnostics.Log("缩略图捕获已暂停: 弱网护航中");
            return null;
        }

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        var captureToken = cancellation.Token;
        await _gate.WaitAsync(captureToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            if (TryGetCached(key, out cached)) return cached;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var toleranceMs = Math.Clamp(SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 350L, 600, 1500);
            var frame = await CaptureCoreAsync(request, bucketMs, toleranceMs, captureToken).ConfigureAwait(false);
            if (frame is not null) Cache(key, request.Url, frame);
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
        lock (_cacheSync)
        {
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
            if (!await _gate.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false)) return;
            try
            {
                if (_disposed || _player is null) return;
                if (whenIdle && Environment.TickCount64 < _releaseAfterMs) return;
                if (!string.IsNullOrEmpty(onlyUrl) && !string.Equals(_activeUrl, onlyUrl, StringComparison.Ordinal)) return;
                StopActiveMediaLocked();
            }
            finally { _gate.Release(); }
        }
        catch (ObjectDisposedException) { }
    }

    private static bool IsSupported(PlaybackRequest request) =>
        request.Kind == PlaybackKind.Vod &&
        !request.IsMusic &&
        !request.IsDiscImage &&
        request.Magnet is null &&
        !string.IsNullOrWhiteSpace(request.Url);

    private static string BuildKey(string url, long bucketMs) => $"{url}|{bucketMs}";

    private async Task<SeekThumbnail?> CaptureCoreAsync(PlaybackRequest request, long targetMs, long toleranceMs, CancellationToken token)
    {
        EnsureCore();
        var player = _player!;
        var reuseWarm = string.Equals(_activeUrl, request.Url, StringComparison.Ordinal) &&
            _media is not null &&
            player.State is VLCState.Playing or VLCState.Paused;

        if (!reuseWarm) StopActiveMediaLocked();
        var isLocal = Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) && uri.IsFile;
        var warmTimeoutMs = isLocal ? 2600 : 4500;
        var coldTimeoutMs = isLocal ? 3500 : 6500;
        var previousMs = reuseWarm ? player.Time : -1;
        var capture = new Capture(targetMs, toleranceMs, reuseWarm, previousMs);
        _capture = capture;
        try
        {
            if (reuseWarm)
            {
                player.Time = targetMs;
                capture.SeekIssued = true;
                if (player.State == VLCState.Paused) player.SetPause(false);
                return await capture.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(warmTimeoutMs), token).ConfigureAwait(false);
            }

            _media = new Media(_libVLC!, request.Url, FromType.FromLocation);
            _media.AddOption(":no-audio");
            _media.AddOption(":no-spu");
            _media.AddOption(":no-video-title-show");
            _media.AddOption(":avcodec-threads=4");
            _media.AddOption(":avcodec-fast");
            _media.AddOption(":avcodec-skiploopfilter=all");
            _media.AddOption(":network-caching=450");
            _media.AddOption(":file-caching=250");
            if (targetMs > 0)
                _media.AddOption(":start-time=" + (targetMs / 1000d).ToString("F3", CultureInfo.InvariantCulture));
            var isLoopback = uri is { IsLoopback: true };
            if (isLoopback)
                _media.AddOption($":http-user-agent={PreviewUserAgent}");
            foreach (var (key, value) in request.Headers)
            {
                if (!isLoopback && key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) _media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                    _media.AddOption($":http-referrer={value}");
            }
            _activeUrl = request.Url;
            player.Media = _media;
            capture.SeekIssued = true;
            if (!player.Play())
            {
                StopActiveMediaLocked();
                return null;
            }
            return await capture.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(coldTimeoutMs), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"缩略图捕获失败: {ex.GetType().Name}");
            StopActiveMediaLocked();
            return null;
        }
        finally
        {
            _capture = null;
            try { if (player.IsPlaying) player.SetPause(true); } catch { }
        }
    }

    private void StopActiveMediaLocked()
    {
        try
        {
            if (_player is not null && _player.State is VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening)
                _player.Stop();
        }
        catch (Exception ex) { Diagnostics.Log("缩略图解码器停止: " + ex.GetType().Name); }
        _media?.Dispose();
        _media = null;
        _activeUrl = null;
    }

    private unsafe void EnsureCore()
    {
        if (_libVLC is not null) return;
        PlayerService.EnsureVlcRuntimeInitialized();
        _libVLC = new LibVLC("--no-audio", "--no-spu", "--no-video-title-show", "--no-stats", "--no-lua");
        _player = new MediaPlayer(_libVLC) { EnableHardwareDecoding = false, Mute = true };
        _frame = (nint)NativeMemory.AlignedAlloc(FrameBytes, 32);
        _player.SetVideoFormat("RV32", Width, Height, Pitch);
        _player.SetVideoCallbacks(_lock, null, _display);
        _player.EncounteredError += OnCaptureFailed;
        _player.EndReached += OnCaptureFailed;
    }

    private void OnCaptureFailed(object? sender, EventArgs e)
    {
        _capture?.Result.TrySetException(new IOException("无法读取目标时间的视频帧。"));
    }

    private nint LockFrame(nint opaque, nint planes)
    {
        Marshal.WriteIntPtr(planes, _frame);
        return _frame;
    }

    private void DisplayFrame(nint opaque, nint picture)
    {
        var capture = _capture;
        var player = _player;
        if (capture is null || !capture.SeekIssued || capture.Result.Task.IsCompleted || picture == 0 || player is null) return;

        var decodedMs = player.Time;
        if (decodedMs < 0) return;

        var nearTarget = Math.Abs(decodedMs - capture.TargetMs) <= capture.ToleranceMs;
        if (nearTarget)
        {
            if (Interlocked.Increment(ref capture.FramesNearTarget) <= 0) return;
        }
        else
        {
            // Real-world MP4/MKV/HLS streams frequently have 4-10s keyframe intervals; once the decoder
            // has clearly jumped off the previous frame into the target keyframe neighborhood, accept it
            // promptly instead of timing out while waiting at 1x decode pace.
            if (capture.Warm && capture.PreviousMs >= 0)
            {
                var movedFromPrevious = Math.Abs(decodedMs - capture.PreviousMs) >
                    Math.Min(900, Math.Max(250, Math.Abs(capture.TargetMs - capture.PreviousMs) / 2));
                if (!movedFromPrevious) return;
            }
            else if (capture.TargetMs > 1500 && decodedMs < 500)
            {
                return;
            }
            var withinKeyframeWindow = decodedMs <= capture.TargetMs + 1500 && decodedMs >= capture.TargetMs - 10_000;
            if (!withinKeyframeWindow) return;
            var afterSeekFrames = Interlocked.Increment(ref capture.DecodedAfterSeek);
            if (capture.Warm)
            {
                var waitedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
                if (afterSeekFrames < 2 && waitedMs < 450) return;
            }
        }

        var bytes = new byte[FrameBytes];
        Marshal.Copy(picture, bytes, 0, bytes.Length);
        // RV32 reserves this byte as padding. WinUI interprets it as premultiplied alpha.
        for (var alpha = 3; alpha < bytes.Length; alpha += 4) bytes[alpha] = byte.MaxValue;
        if (capture.Result.TrySetResult(new SeekThumbnail(Width, Height, bytes, decodedMs)))
        {
            var elapsedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
            Diagnostics.Log($"缩略图捕获成功: {Width}x{Height}, target={capture.TargetMs}ms, decoded={decodedMs}ms, elapsed={elapsedMs:0}ms");
        }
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

    private void Cache(string key, string url, SeekThumbnail frame)
    {
        lock (_cacheSync)
        {
            if (_cache.Remove(key, out var existing)) _lru.Remove(existing);
            var node = new LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>((key, url, frame));
            _lru.AddFirst(node);
            _cache[key] = node;
            while (_cache.Count > MaxCacheEntries && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _cache.Remove(last.Value.Key);
            }
        }
    }

    public unsafe void Dispose()
    {
        if (Interlocked.Exchange(ref _disposalStarted, 1) != 0) return;
        _disposed = true;
        _lifetime.Cancel();
        _gate.Wait();
        try
        {
            _idleTimer.Dispose();
            StopActiveMediaLocked();
            if (_player is not null)
            {
                _player.EncounteredError -= OnCaptureFailed;
                _player.EndReached -= OnCaptureFailed;
                _player.Dispose();
            }
            lock (_cacheSync)
            {
                _cache.Clear();
                _lru.Clear();
            }
            if (_frame != 0) NativeMemory.AlignedFree((void*)_frame);
            _frame = 0;
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            if (_libVLC is not null) GC.SuppressFinalize(_libVLC);
#pragma warning restore CA1816
            _libVLC = null;
        }
        finally
        {
            _gate.Release();
            _lifetime.Dispose();
        }
    }
}
