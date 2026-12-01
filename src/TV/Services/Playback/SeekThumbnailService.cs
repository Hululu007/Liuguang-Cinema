using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using TV.Models;

namespace TV.Services.Playback;

internal sealed record SeekThumbnail(int Width, int Height, byte[] Bgra);

internal sealed class SeekThumbnailService : IDisposable
{
    private const int Width = 320;
    private const int Height = 180;
    private const int Pitch = Width * 4;
    private const int FrameBytes = Pitch * Height;

    private sealed class Capture(long targetMs)
    {
        internal long TargetMs { get; } = targetMs;
        internal bool SeekCompleted;
        internal TaskCompletionSource<SeekThumbnail> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, SeekThumbnail Frame)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, SeekThumbnail Frame)> _lru = [];
    private LibVLC? _libVLC;
    private MediaPlayer? _player;
    private Media? _media;
    private Capture? _capture;
    private nint _frame;
    private bool _disposed;
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;

    internal SeekThumbnailService()
    {
        _lock = LockFrame;
        _display = DisplayFrame;
    }

    internal async Task<SeekThumbnail?> CaptureAsync(PlaybackRequest request, long positionMs, CancellationToken token)
    {
        if (_disposed || request.Kind != PlaybackKind.Vod || request.IsMusic || request.Magnet is not null ||
            string.IsNullOrWhiteSpace(request.Url) || positionMs < 0) return null;
        var key = $"{request.Url}|{positionMs / 1000}";
        if (TryGetCached(key, out var cached)) return cached;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (TryGetCached(key, out cached)) return cached;
            var frame = await CaptureCoreAsync(request, Math.Max(0, positionMs), token).ConfigureAwait(false);
            if (frame is not null) Cache(key, frame);
            return frame;
        }
        finally { _gate.Release(); }
    }

    private async Task<SeekThumbnail?> CaptureCoreAsync(PlaybackRequest request, long positionMs, CancellationToken token)
    {
        Diagnostics.Log($"缩略图捕获器初始化: target={positionMs}ms");
        EnsureCore();
        var capture = new Capture(positionMs);
        _capture = capture;
        try
        {
            _media = new Media(_libVLC!, request.Url, FromType.FromLocation);
            _media.AddOption(":no-audio");
            _media.AddOption(":no-video-title-show");
            foreach (var (key, value) in request.Headers)
            {
                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) _media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                    _media.AddOption($":http-referrer={value}");
            }
            _player!.Media = _media;
            if (!_player.Play()) return null;
            return await capture.Result.Task.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            Diagnostics.Log($"缩略图捕获失败: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            try { if (_player!.IsPlaying) _player.Stop(); } catch (Exception ex) { Diagnostics.Log("缩略图停止: " + ex.GetType().Name); }
            _media?.Dispose();
            _media = null;
            _capture = null;
        }
    }

    private unsafe void EnsureCore()
    {
        if (_libVLC is not null) return;
        PlayerService.EnsureVlcRuntimeInitialized();
        _libVLC = new LibVLC("--no-audio", "--no-video-title-show", "--no-stats", "--no-lua");
        _player = new MediaPlayer(_libVLC) { EnableHardwareDecoding = false, Mute = true };
        _frame = (nint)NativeMemory.AlignedAlloc(FrameBytes, 32);
        _player.SetVideoFormat("RV32", Width, Height, Pitch);
        _player.SetVideoCallbacks(_lock, null, _display);
        _player.Playing += OnPlaying;
        _player.EncounteredError += OnCaptureFailed;
        _player.EndReached += OnCaptureFailed;
    }

    private void OnPlaying(object? sender, EventArgs e)
    {
        var capture = _capture;
        var player = _player;
        if (capture is null || player is null || capture.SeekCompleted) return;
        if (capture.TargetMs == 0)
        {
            capture.SeekCompleted = true;
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                if (player.Length > 0) player.Time = Math.Min(capture.TargetMs, Math.Max(0, player.Length - 1000));
                else player.Time = capture.TargetMs;
                capture.SeekCompleted = true;
            }
            catch (Exception ex) { capture.Result.TrySetException(ex); }
        });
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
        if (capture is null || !capture.SeekCompleted || capture.Result.Task.IsCompleted || picture == 0 || _player is null) return;
        var bytes = new byte[FrameBytes];
        Marshal.Copy(picture, bytes, 0, bytes.Length);
        if (capture.Result.TrySetResult(new SeekThumbnail(Width, Height, bytes)))
            Diagnostics.Log($"缩略图捕获成功: {Width}x{Height}, target={capture.TargetMs}ms, decoded={_player.Time}ms");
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

    private void Cache(string key, SeekThumbnail frame)
    {
        lock (_cacheSync)
        {
            if (_cache.Remove(key, out var existing)) _lru.Remove(existing);
            var node = new LinkedListNode<(string Key, SeekThumbnail Frame)>((key, frame));
            _lru.AddFirst(node);
            _cache[key] = node;
            if (_cache.Count <= 16) return;
            var last = _lru.Last!;
            _lru.RemoveLast();
            _cache.Remove(last.Value.Key);
        }
    }

    public unsafe void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _player?.Stop(); } catch (Exception ex) { Diagnostics.Log("缩略图服务停止: " + ex.GetType().Name); }
        if (_player is not null)
        {
            _player.Playing -= OnPlaying;
            _player.EncounteredError -= OnCaptureFailed;
            _player.EndReached -= OnCaptureFailed;
            _player.Dispose();
        }
        _media?.Dispose();
        if (_frame != 0) NativeMemory.AlignedFree((void*)_frame);
        _frame = 0;
        if (_libVLC is not null) GC.SuppressFinalize(_libVLC);
        _libVLC = null;
        _gate.Dispose();
    }
}
