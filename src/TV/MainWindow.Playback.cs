using System.ComponentModel;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Persistence;
using TV.ViewModels;
using TV.Views;

namespace TV;

public sealed partial class MainWindow
{
    private readonly MainWindow? _owner;
    private MainWindow? _playbackWindow;
    private Task<bool>? _releasingPlayback;
    private long _playIntent;
    internal MainWindow PlaybackWindow => _playbackWindow ?? this;
    internal bool IsPlaybackOnly => _owner!=null || App.PlayerOnly;
    private bool SeparatePlayback => !IsPlaybackOnly && (ViewModel.TryGetSettings()?.WantsSeparatePlayback ??
        App.Services.Database.TryGetCachedSetting("playback.separatePage")=="true");

    private void OnPlayerTitleChanged(object? sender,PropertyChangedEventArgs args)
    {
        if (_closing || args.PropertyName!=nameof(PlayerViewModel.Title)) return;
        var title=ViewModel.Player.Title;
        Title=string.IsNullOrWhiteSpace(title) || title=="尚未播放" ? "流光影院" : $"{title} - 流光影院";
    }

    // Both windows run on the UI dispatcher and share the same PlayerViewModel.
    // Stop one host fully before letting a different XamlRoot bind its surface.
    internal async Task PresentPlaybackAsync(PlaybackRequest request)
    {
        if (_closing) return;
        var intent=++_playIntent;
        try
        {
            if (_releasingPlayback is { IsCompleted:false } release && !await release) return;
            if (_leavingPlayer && _leavePlayerTask!=null) await _leavePlayerTask;
            if (_closing || intent!=_playIntent) return;
            var separate=SeparatePlayback && _currentTag!="player";
            if (separate && _currentTag=="cast") await NavigateAsync("vod",false);
            if (!separate && _playbackWindow!=null && !await ReleasePlaybackWindowAsync()) return;
            if (_closing || intent!=_playIntent) return;
            if (separate && _playbackWindow==null)
            {
                try
                {
                    var host=new MainWindow(this);
                    _playbackWindow=host;
                    host.NavigateCore("player",false);
                    if (host.ContentFrame.Content is not PlayerPage) throw new InvalidOperationException("播放窗口未就绪。");
                    host.Activate();
                }
                catch (Exception error)
                {
                    Diagnostics.Log("无法打开单独播放页，将使用主窗口。"+error.GetType().Name);
                    if (_playbackWindow!=null && !await ReleasePlaybackWindowAsync()) return;
                }
            }
            if (_closing || intent!=_playIntent) return;
            var active=PlaybackWindow;
            if (active._currentTag!="player") await active.NavigateAsync("player",false);
            if (_closing || intent!=_playIntent || active._closing || active._currentTag!="player") return;
            active.RestoreWindow();
            await ViewModel.Player.LoadAsync(request);
        }
        catch (Exception error)
        {
            if (intent==_playIntent && !_closing)
            {
                Diagnostics.Log("打开播放页失败。"+error.GetType().Name);
                ViewModel.Player.StatusMessage="无法打开播放页。"+error.Message;
            }
        }
    }

    private Task<bool> ReleasePlaybackWindowAsync()
    {
        if (_releasingPlayback is { IsCompleted:false } current) return current;
        if (_playbackWindow is not { } host) return Task.FromResult(true);
        return _releasingPlayback=ReleasePlaybackWindowCoreAsync(host);
    }

    private async Task<bool> ReleasePlaybackWindowCoreAsync(MainWindow host)
    {
        host._closing=true;
        // Leave the AppWindow.Closing callback before closing the native window.
        await Task.Yield();
        try
        {
            var page=host.ContentFrame.Content as PlayerPage;
            if (page!=null) await page.FlushPageSettingsAsync();
            if (_closing) await host.StopPlaybackForExitAsync();
            else await ViewModel.Player.PrepareLeaveAsync();
            if (App.Services.HasPlayer && App.Services.Player.HasActiveInput)
            {
                host._closing=false;
                ViewModel.Player.StatusMessage="视频输出仍在停止，请稍后关闭播放页。";
                return false;
            }
            host.CapturePlacement();
            host.SavePlacement();
            if (page!=null)
            {
                ViewModel.Player.Service.ReleaseVideoOutput();
                page.Dispose();
                host.ContentFrame.Content=null;
            }
            host._currentTag="";
            AppTypography.Changed-=host.OnTypographyChanged;
            ViewModel.Player.PropertyChanged-=host.OnPlayerTitleChanged;
            host._tray?.Dispose();
            host._allowClose=true;
            host.Close();
            _playbackWindow=null;
            if (!_closing && _pendingUpdate is { } update)
            {
                _pendingUpdate=null;
                DispatcherQueue.TryEnqueue(async ()=>await ShowUpdateAsync(update));
            }
            return true;
        }
        catch (Exception error)
        {
            host._closing=false;
            Diagnostics.Log("关闭单独播放页失败。"+error.GetType().Name);
            ViewModel.Player.StatusMessage="关闭播放页失败，请重试。";
            return false;
        }
    }
}
