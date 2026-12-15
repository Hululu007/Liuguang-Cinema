using Microsoft.UI.Xaml;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Cloud;
using TV.Services.Playback;
using Windows.Media.Casting;

namespace TV.ViewModels;

public sealed partial class PlayerViewModel
{
    private IPlaybackCast? _outgoingCast;
    private CastPickerPanel? _castPanel;
    private CancellationTokenSource? _castingOperation;
    private bool _followingCast;

    public bool IsCasting => _outgoingCast?.Connected == true;
    public string CastingDeviceName => _outgoingCast?.DeviceName ?? "";
    public bool CanCastToDevice => _request?.IsIncomingCast != true;
    internal bool IsCastPanelOpen => _castPanel?.IsShowing == true;
    internal PlaybackRequest? ResolvedMedia => _resolvedMedia;

    internal Task ShowCastingPickerAsync(FrameworkElement anchor)
    {
        if (_castPanel != null)
        {
            _castPanel.Hide();
            return Task.CompletedTask;
        }
        try
        {
            var panel = new CastPickerPanel(this, anchor);
            _castPanel = panel;
            panel.Dismissed += () => { if (_castPanel == panel) _castPanel = null; };
            panel.Show(_loadCts.Token);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"显示投屏面板失败 (0x{ex.HResult:X8})");
            _castPanel?.Hide();
            _castPanel = null;
            QualityMessage = "投屏面板暂不可用，请重试。";
        }
        return Task.CompletedTask;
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

    internal async Task<string?> ConnectToDeviceAsync(string? id, CastInterface? network, Func<Uri, Task> onListening,
        Action<string> report, CancellationToken token)
    {
        if (!CanCastToDevice) return "接收中的媒体不能再次投送";
        if (_resolvedMedia is not { } media) return "媒体打开后即可连接";
        if (IsCasting || _castingOperation is { IsCancellationRequested: false }) return "正在连接其他设备";
        if (_outgoingCast != null) await StopCastingAsync(resume: false);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(media, _resolvedMedia)) return "媒体已切换，请重新选择";
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token, token);
        var generation = _loadGeneration;
        _castingOperation = operation;
        IPlaybackCast cast = network != null
            ? new BrowserCast(item => PairedMedia.Create(item, PrepareOutgoingCastMedia, _services.Cloud),
                () => _services.Player.LastSnapshot)
            : new OutgoingCast(_dispatcher, PrepareOutgoingCastMedia, _services.Cloud.ReleaseMedia);
        _outgoingCast = cast;
        cast.Disconnected += () => _dispatcher.TryEnqueue(() =>
        {
            if (_outgoingCast == cast && !_followingCast) _ = ReturnFromDisconnectedCastAsync();
        });
        var heldLocal = false;
        var accepted = false;
        try
        {
            if (cast is BrowserCast browser && network != null)
            {
                browser.DeviceChanged += name => _dispatcher.TryEnqueue(() =>
                {
                    if (_outgoingCast != cast) return;
                    if (_castingOperation == operation) report($"已连接 {name}，请在设备上播放");
                    OnPropertyChanged(nameof(CastingDeviceName));
                });
                var local = _services.Player.LastSnapshot;
                await browser.StartAsync(network, media, local.TimeMs, Volume, !IsPlaying, onListening, operation.Token);
            }
            else if (cast is OutgoingCast windows && !string.IsNullOrEmpty(id))
            {
                report("正在连接…");
                var device = await CastingDevice.FromIdAsync(id).AsTask(operation.Token).WaitAsync(TimeSpan.FromSeconds(8), operation.Token);
                if (device == null) return "设备已离线，请重新搜索";
                var local = _services.Player.LastSnapshot;
                var playing = IsPlaying;
                if (media.Magnet != null && playing)
                {
                    heldLocal = true;
                    _services.Player.SetPause(true);
                }
                var progress = new Progress<double>(fraction =>
                {
                    if (_outgoingCast == cast && _castingOperation == operation) report($"正在准备文件 · {fraction:0}%");
                });
                await windows.StartAsync(device, media, local.TimeMs, Volume, !playing, progress, operation.Token);
            }
            else return "请选择接收设备";
            operation.Token.ThrowIfCancellationRequested();
            if (_outgoingCast != cast || !ReferenceEquals(media, _resolvedMedia)) return "媒体已切换";
            var remote = cast.Snapshot();
            heldLocal |= IsPlaying;
            _services.Player.SetPause(true);
            await StopRealtimeSubtitleAsync();
            operation.Token.ThrowIfCancellationRequested();
            if (_outgoingCast != cast || !ReferenceEquals(media, _resolvedMedia)) return "媒体已切换";
            _clockEpoch++;
            _seek.Reset(PlaybackSeekCoordinator.NowMs(), remote.TimeMs, paused: remote.State == LibVLCSharp.Shared.VLCState.Paused,
                currentSeekGeneration: remote.SeekGeneration);
            NotifyCastChanged();
            QualityMessage = "";
            accepted = true;
            return null;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            Diagnostics.Log($"连接投屏设备失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            return ex switch
            {
                TimeoutException => network != null ? "二维码已过期，请重新扫码" : "连接超时，请检查设备",
                NotSupportedException => ex.Message,
                _ => "设备未能连接，请检查网络或格式"
            };
        }
        finally
        {
            if (_castingOperation == operation) _castingOperation = null;
            if (!accepted && _outgoingCast == cast)
            {
                await StopCastingAsync(resume: false);
                if (heldLocal && generation == _loadGeneration && _outgoingCast == null && !_seek.ManualPaused)
                    _services.Player.SetPause(false);
            }
        }
    }

    private async Task ReturnFromDisconnectedCastAsync()
    {
        try
        {
            await StopCastingAsync(resume: true);
            QualityMessage = "投屏已断开，已回到本机。";
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏断开后恢复播放失败 (0x{ex.HResult:X8})");
            QualityMessage = "投屏已断开，请重新打开媒体。";
        }
    }

    private Progress<double> CastProgress(IPlaybackCast cast) =>
        new Progress<double>(progress =>
        {
            if (_outgoingCast == cast && (_castingOperation is not null || _followingCast))
                QualityMessage = $"正在准备磁力文件 · {progress:0}%";
        });

    private async Task<bool> FollowCastAsync(PlaybackRequest media, CancellationToken token)
    {
        if (_outgoingCast is not { Connected: true } cast) return false;
        if (!CanCastToDevice || media.IsIncomingCast)
        {
            // Accepting a new sender never gives the previous receiver a copy.
            await StopCastingAsync(resume: false);
            return false;
        }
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
        var snapshot = resume && active ? cast.Snapshot() : null;
        var position = snapshot?.TimeMs ?? 0;
        var paused = snapshot?.State switch
        {
            LibVLCSharp.Shared.VLCState.Paused => true,
            LibVLCSharp.Shared.VLCState.Playing => false,
            _ => _seek.ManualPaused
        };
        _clockEpoch++;
        var generation = _loadGeneration;
        _outgoingCast = null;
        _castingOperation?.Cancel();
        _castingOperation = null;
        NotifyCastChanged();
        await cast.DisposeAsync();
        if (!resume || !active || _followingCast || generation != _loadGeneration || _request is not { } current ||
            _outgoingCast != null || _disposed) return;
        if (_services.Player.CurrentRequest is { } loaded &&
            string.Equals(loaded.Url, _resolvedMedia?.Url, StringComparison.Ordinal))
        {
            var now = PlaybackSeekCoordinator.NowMs();
            var gen = _services.Player.LastSnapshot.SeekGeneration;
            _seek.Reset(now, position, paused: paused, currentSeekGeneration: gen);
            if (snapshot?.CanSeek == true && !IsLivePlayback)
            {
                var seek = _services.Player.Seek(position);
                _seek.CommitSeek(position, (long)DurationMs, seek, now);
            }
            _services.Player.SetVolume(Volume);
            _services.Player.SetPause(paused);
            return;
        }
        var request = current.Copy();
        request.StartPositionMs = position;
        request.PreserveRequestedPosition = true;
        if (_resolvedMedia?.Magnet is not null) request.MagnetApproved = true;
        await LoadWithIntentAsync(request, paused);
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

    internal void SetReceivedCastPause(bool paused)
    {
        _seek.SyncPauseIntent(paused);
        SetTransportPause(paused);
    }
}
