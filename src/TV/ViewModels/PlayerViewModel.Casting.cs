using Microsoft.UI.Xaml;
using TV.Models;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Cloud;
using TV.Services.Playback;
using Windows.Foundation;
using Windows.Media.Casting;

namespace TV.ViewModels;

public sealed partial class PlayerViewModel
{
    private OutgoingCast? _outgoingCast;
    private CancellationTokenSource? _castingOperation;
    private bool _followingCast;

    public bool IsCasting => _outgoingCast?.Connected == true;
    public string CastingDeviceName => _outgoingCast?.DeviceName ?? "";
    public bool CanCastToDevice => _request?.IsIncomingCast != true;
    internal PlaybackRequest? ResolvedMedia => _resolvedMedia;

    internal async Task ShowCastingPickerAsync(FrameworkElement anchor)
    {
        if (!CanCastToDevice) return;
        if (IsCasting || _castingOperation is not null)
        {
            await StopCastingAsync(resume: true);
            return;
        }
        if (_resolvedMedia is not { } media)
        {
            QualityMessage = "待媒体打开后再选择投送设备。";
            return;
        }
        await StopCastingAsync(resume: false);
        var cast = new OutgoingCast(_dispatcher, PrepareOutgoingCastMedia, _services.Cloud.ReleaseMedia);
        _outgoingCast = cast;
        cast.Selected += device => _ = ConnectCastAsync(cast, device);
        cast.Dismissed += () => { if (_outgoingCast == cast && _castingOperation is null) _ = StopCastingAsync(resume: false); };
        cast.Disconnected += () =>
        {
            if (_outgoingCast != cast || _followingCast) return;
            _ = StopCastingAsync(resume: true);
        };
        try
        {
            var bounds = anchor.TransformToVisual(null).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
            cast.ShowPicker(WinRT.Interop.WindowNative.GetWindowHandle(App.Window), bounds, media.IsMusic);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"Windows 投送设备列表无法打开 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            QualityMessage = "Windows 投送设备列表暂不可用。";
            await StopCastingAsync(resume: false);
        }
    }

    private PlaybackRequest PrepareOutgoingCastMedia(PlaybackRequest media)
    {
        if (media.Magnet is not null || !Uri.TryCreate(media.Url, UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.IsLoopback) return media;
        var prepared = media.Copy();
        prepared.Url = _services.Cloud.ProxyMedia(new CloudPlayResult(media.Url, new Dictionary<string, string>(media.Headers),
            HlsManifest.RecognizeResponse(media.Url, null))
        {
            UnwrapPngHlsSegments = media.UnwrapPngHlsSegments
        }, isLive: media.Kind == PlaybackKind.Live && media.LiveReplayFrom is null);
        prepared.Headers.Clear();
        return prepared;
    }

    private async Task ConnectCastAsync(OutgoingCast cast, CastingDevice device)
    {
        if (_outgoingCast != cast || _castingOperation is not null || _resolvedMedia is not { } media) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        _castingOperation = operation;
        var snapshot = _services.Player.LastSnapshot;
        QualityMessage = media.Magnet is null ? "正在连接投送设备…" : "正在准备磁力文件，完成后投送…";
        try
        {
            var wasPlaying = IsPlaying;
            if (media.Magnet is not null && wasPlaying) _services.Player.SetPause(true);
            await cast.StartAsync(device, media, snapshot.TimeMs, Volume, !wasPlaying, CastProgress(cast), operation.Token);
            if (_outgoingCast != cast || operation.IsCancellationRequested)
            {
                if (_outgoingCast == cast) await StopCastingAsync(resume: false);
                return;
            }
            _services.Player.SetPause(true);
            await StopRealtimeSubtitleAsync();
            _seek.Reset(PlaybackSeekCoordinator.NowMs(), snapshot.TimeMs);
            NotifyCastChanged();
            QualityMessage = "";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (_outgoingCast == cast) await StopCastingAsync(resume: false);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"连接投送设备失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            if (_outgoingCast == cast)
            {
                await StopCastingAsync(resume: false);
                QualityMessage = ex is NotSupportedException ? ex.Message : "设备未接受投送，请检查网络或格式。";
            }
        }
        finally { if (_castingOperation == operation) _castingOperation = null; }
    }

    private Progress<double> CastProgress(OutgoingCast cast) =>
        new Progress<double>(progress =>
        {
            if (_outgoingCast == cast && (_castingOperation is not null || _followingCast))
                QualityMessage = $"正在准备磁力文件 · {progress:0}%";
        });

    private async Task<bool> FollowCastAsync(PlaybackRequest media, CancellationToken token)
    {
        if (_outgoingCast is not { Connected: true } cast) return false;
        _followingCast = true;
        try
        {
            await cast.FollowAsync(media, media.StartPositionMs, Volume, CastProgress(cast), token);
            return _outgoingCast == cast;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Diagnostics.Log($"切换投送媒体失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            if (_outgoingCast == cast) await StopCastingAsync(resume: false);
            QualityMessage = "接收设备无法打开新媒体，已恢复本机播放。";
            return false;
        }
        finally { _followingCast = false; }
    }

    internal async Task StopCastingAsync(bool resume)
    {
        if (_outgoingCast is not { } cast) return;
        var active = cast.Connected;
        var position = active ? cast.Snapshot().TimeMs : 0;
        var generation = _loadGeneration;
        _outgoingCast = null;
        _castingOperation?.Cancel();
        NotifyCastChanged();
        await cast.DisposeAsync();
        if (!resume || !active || _followingCast || generation != _loadGeneration || _request is not { } current) return;
        if (_services.Player.CurrentRequest is not null)
        {
            var now = PlaybackSeekCoordinator.NowMs();
            _seek.Reset(now, position);
            var seek = _services.Player.Seek(position);
            _seek.CommitSeek(position, (long)DurationMs, seek, now);
            _services.Player.SetVolume(Volume);
            _services.Player.SetPause(false);
            return;
        }
        var request = current.Copy();
        request.StartPositionMs = position;
        if (_resolvedMedia?.Magnet is not null) request.MagnetApproved = true;
        await LoadAsync(request);
    }

    private void NotifyCastChanged()
    {
        OnPropertyChanged(nameof(IsCasting));
        OnPropertyChanged(nameof(CastingDeviceName));
    }

    private void SetTransportPause(bool paused)
    {
        if (_outgoingCast is { Connected: true } cast) cast.SetPaused(paused);
        else _services.Player.SetPause(paused);
    }

    private long SeekTransport(long target) =>
        _outgoingCast is { Connected: true } cast ? cast.Seek(target) : _services.Player.Seek(target);

    private PlayerSnapshot CurrentTransportSnapshot() =>
        _outgoingCast is { Connected: true } cast ? cast.Snapshot() : _services.Player.LastSnapshot;

    internal void SetReceivedCastPause(bool paused) => SetTransportPause(paused);
}
