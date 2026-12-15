using LibVLCSharp.Platforms.Windows;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Playback;
using TV.ViewModels;

namespace TV.Views;

public sealed partial class CastPage : Page, IDisposable
{
    public void Dispose()
    {
        _music?.Dispose();
        _music = null;
        try { _startCancellation?.Cancel(); _startCancellation?.Dispose(); } catch (ObjectDisposedException) { }
        try { _saveCancellation?.Cancel(); _saveCancellation?.Dispose(); } catch (ObjectDisposedException) { }
    }
    private readonly DispatcherQueueTimer _statusClock;
    private readonly DispatcherQueueTimer _hideClock;
    private readonly Thickness _pagePadding;
    private readonly CornerRadius _stageRadius;
    private readonly string _volumeGlyph;
    private readonly string _muteGlyph;
    private readonly string _fullScreenGlyph;
    private readonly string _exitFullScreenGlyph;
    private CastNetwork? _receiver;
    private CastOffer? _incoming;
    private CastOffer? _playing;
    private VideoView? _video;
    private MusicPlayerSurface? _music;
    private PlayerSnapshot? _snapshot;
    private CastLaunch? _launch;
    private Task? _endTask;
    private CancellationTokenSource? _startCancellation;
    private Task? _startTask;
    private Task? _stopTask;
    private long _lastMove;
    private long _browserSeekSequence;
    private bool _videoAttached;
    private bool _fullScreen;
    private bool _dockShown = true;
    private bool _overDock;
    private bool _showingVolume;
    private bool _volumeOpen;
    private static PlayerViewModel Player => App.Window.ViewModel.Player;

    public CastPage()
    {
        InitializeComponent();
        _pagePadding = PageLayout.Padding;
        _stageRadius = StageFrame.CornerRadius;
        _volumeGlyph = VolumeIcon.PathData;
        _muteGlyph = (string)Application.Current.Resources["IconVolumeMute"];
        _fullScreenGlyph = FullScreenIcon.PathData;
        _exitFullScreenGlyph = (string)Application.Current.Resources["IconExitFullscreen"];
        _statusClock = DispatcherQueue.CreateTimer();
        _statusClock.Interval = TimeSpan.FromMilliseconds(300);
        _statusClock.Tick += (_, _) => Refresh();
        _hideClock = DispatcherQueue.CreateTimer();
        _hideClock.Interval = TimeSpan.FromSeconds(3);
        _hideClock.IsRepeating = false;
        _hideClock.Tick += (_, _) => HideDock();
        PointerFeedback.OnLeave(PreviewDock, ReleaseDock);
        PreviewDock.LostFocus += (_, _) =>
        {
            if (IsLoaded && _dockShown && _fullScreen && CanHideDock()) _hideClock.Start();
        };
        PreviewFrame.AddHandler(PointerMovedEvent, new PointerEventHandler(OnStageMoved), true);

        MotionService.AttachTactile(StartButton, 1.03f, 0.96f, -1.5f);
        MotionService.AttachTactile(SenderButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(StopReceiverButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(PreviewToggle, 1.06f, 0.92f, 0);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        MotionService.Changed -= OnMotionPreferenceChanged;
        MotionService.Changed += OnMotionPreferenceChanged;
        Player.VideoOutputRequested += OnVideoOutputRequested;
        Player.NotifyOutputHostReady();
        Player.SnapshotUpdated += OnSnapshotUpdated;
        Player.MusicPresentationRequested += OnMusicRequested;
        UpdateLayoutForSize(ActualWidth);
    }

    private async void OnUnloaded(object sender, RoutedEventArgs args)
    {
        try
        {
            MotionService.Changed -= OnMotionPreferenceChanged;
            Player.VideoOutputRequested -= OnVideoOutputRequested;
            Player.SnapshotUpdated -= OnSnapshotUpdated;
            Player.MusicPresentationRequested -= OnMusicRequested;
            _statusClock.Stop();
            _hideClock.Stop();
            await StopAsync();
            if (_video is { } video)
            {
                video.Initialized -= OnVideoInitialized;
                if (Player.Service.IsCurrentVideoOutput(video.MediaPlayer)) Player.Service.MarkVideoOutputDetached();
                video.MediaPlayer = null;
                VideoStage.Children.Clear();
                _video = null;
                _videoAttached = false;
            }
            Dispose();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏页卸载清理失败: {ex.GetType().Name}");
        }
    }

    private void OnMotionPreferenceChanged(object? sender, EventArgs e) => UpdateBeacon();

    private void UpdateBeacon()
    {
        var receiving = _receiver is not null;
        var waiting = receiving && _playing is null && _incoming is null;
        StatusDot.Fill = ThemeResources.ResolveThemeBrush(StatusDot, receiving ? "PositiveBrush" : "SecondaryTextBrush");
        StatusDot.Opacity = receiving ? 1 : .55;
        MotionService.SetBeaconPulsing(StatusDot, receiving);
        MotionService.SetRadarRingPulsing(RadarRingOuter, waiting, delayMs: 0);
        MotionService.SetRadarRingPulsing(RadarRingInner, waiting, delayMs: 1100);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args) => UpdateLayoutForSize(args.NewSize.Width);

    private void UpdateLayoutForSize(double width)
    {
        var narrow = width < 860 * Math.Max(1, AppTypography.Scale) && !_fullScreen;
        BodyLeftColumn.Width = new GridLength(1, GridUnitType.Star);
        BodyStageColumn.Width = narrow || _fullScreen ? new GridLength(0) :
            new GridLength(Math.Clamp(width * .27, 304, 420));
        BodyTopRow.Height = new GridLength(1, GridUnitType.Star);
        BodyBottomRow.Height = narrow ? new GridLength(Math.Clamp(ActualHeight * .37, 130, 264)) : new GridLength(0);
        BodyGrid.ColumnSpacing = narrow || _fullScreen ? 0 : 20;
        BodyGrid.RowSpacing = narrow ? 12 : 0;
        Grid.SetRow(CastScroll, narrow ? 1 : 0);
        Grid.SetColumn(CastScroll, narrow ? 0 : 1);
        if (!_fullScreen) PageLayout.Padding = DesktopSpacing.Body(width, ActualHeight);
        Radar.Visibility = narrow && ActualHeight < 480 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void SetFullScreenLayout(bool enabled)
    {
        if (_fullScreen == enabled) return;
        _fullScreen = enabled;
        CastHeader.Visibility = CastScroll.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        PageLayout.Padding = enabled ? new Thickness(0) : _pagePadding;
        StageFrame.CornerRadius = enabled ? new CornerRadius(0) : _stageRadius;
        FullScreenIcon.PathData = enabled ? _exitFullScreenGlyph : _fullScreenGlyph;
        var label = enabled ? "退出全屏 (Esc)" : "全屏 (F)";
        ToolTipService.SetToolTip(FullScreenButton, label);
        AutomationProperties.SetName(FullScreenButton, enabled ? "退出全屏" : "全屏");
        UpdateLayoutForSize(ActualWidth);
        ShowDock();
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs args) => ToggleFullScreen();

    private void OnFullScreenKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_playing is null || _dialog is not null) return;
        ToggleFullScreen();
        args.Handled = true;
    }

    private void OnEscapeKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_fullScreen || _dialog is not null || _volumeOpen) return;
        App.Window.SetCastFullScreen(false);
        args.Handled = true;
    }

    private void ToggleFullScreen()
    {
        if (_playing is not null) App.Window.SetCastFullScreen(!_fullScreen);
    }

    private async void OnRefreshDiscovery(object sender, RoutedEventArgs args)
    {
        if (_receiver is not { } receiver) return;
        receiver.RefreshDiscovery();
        RefreshDiscovery.Content = "正在刷新…";
        RefreshDiscovery.IsEnabled = false;
        await Task.Delay(900);
        RefreshDiscovery.Content = "刷新设备发现";
        RefreshDiscovery.IsEnabled = true;
        if (receiver == _receiver && IsLoaded) Refresh();
    }

    private void OnStartClick(object sender, RoutedEventArgs args)
    {
        if (_receiver is null && _startTask is not { IsCompleted: false } && _stopTask is not { IsCompleted: false })
            _startTask = StartAsync();
    }

    private async Task StartAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _startCancellation = cancellation;
        StartButton.IsEnabled = false;
        Feedback.IsOpen = false;
        StatusText.Text = "正在开启";
        CastNetwork? receiver = null;
        try
        {
#if WINUI_PLAYBACK_QA
            receiver = await Task.Run(() => new CastNetwork(loopbackOnly: WindowPlaybackAudio.ToMemory), cancellation.Token);
#else
            receiver = await Task.Run(() => new CastNetwork(), cancellation.Token);
#endif
            receiver.Offered += OnOffered;
            receiver.Controlled += OnControlled;
            await receiver.StartAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _receiver = receiver;
            ReceiverName.Text = receiver.DeviceName;
            ReceiverActions.Visibility = Visibility.Visible;
            StartButton.Visibility = Visibility.Collapsed;
            SenderButton.Focus(FocusState.Programmatic);
            _statusClock.Start();
            UpdateBeacon();
            Refresh();
            Diagnostics.Log("Cast receiver ready");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (receiver is not null) await DisposeReceiverAsync(receiver);
        }
        catch (Exception ex)
        {
            if (receiver is not null) await DisposeReceiverAsync(receiver);
            _receiver = null;
            Diagnostics.Log($"开启投屏失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            ResetPage();
            ShowFeedback("无法开启投屏", "请检查电脑的网络连接，再重新开启接收。", InfoBarSeverity.Error);
        }
        finally
        {
            _startCancellation = null;
            StartButton.IsEnabled = true;
        }
    }

    private void OnOffered(CastOffer offer) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_receiver?.Pending?.Id == offer.Id) PresentIncoming(offer);
    });

    private void PresentIncoming(CastOffer? offer)
    {
        if (offer?.Id == _incoming?.Id) return;
        _incoming = offer;
        Incoming.Visibility = offer is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateBeacon();
        if (offer is null) return;
        _dialog?.Hide();
        IncomingTitle.Text = offer.Title;
        IncomingAnnouncement.Text = offer.LocalMedia is null ? "收到投屏请求" : offer.IsMusic ? "收到手机音乐" : "收到手机视频";
        StatusText.Text = "待接收";
#if WINUI_PLAYBACK_QA
        if (WindowPlaybackAudio.ToMemory) return; // Never beep or speak during a silent window test.
#endif
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            FrameworkElementAutomationPeer.CreatePeerForElement(IncomingAnnouncement)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        App.Window.NotifyCastOffer();
    }

    private void OnRejectClick(object sender, RoutedEventArgs args)
    {
        if (_incoming is { } incoming) _receiver?.Reject(incoming.Id);
        Refresh();
    }

    private async void OnAcceptClick(object sender, RoutedEventArgs args)
    {
        if (_incoming is not { } incoming || _receiver is not { } receiver) return;
        if (_endTask is { IsCompleted: false } ending) await ending;
        if (_receiver != receiver || !IsLoaded) return;
        if (receiver.Accept(incoming.Id) is not { } launch)
        {
            Refresh();
            return;
        }
        PresentIncoming(null);
        await PlayOfferAsync(receiver, launch);
    }

    private async Task PlayOfferAsync(CastNetwork receiver, CastLaunch launch)
    {
        var previous = _playing;
        CancelSave();
        PreviewPosition.CancelScrub();
        var approved = launch.Offer;
#if WINUI_PLAYBACK_QA
        Diagnostics.Log($"QA receive accepted music={approved.IsMusic}");
#endif
        _snapshot = null;
        _launch = launch;
        if (previous?.Id != approved.Id) _browserSeekSequence = 0;
        _playing = approved;
        VideoNoticeText.Text = "正在打开";
        Feedback.IsOpen = false;
        SessionTitle.Text = approved.Title;
        SessionSource.Text = approved.LocalMedia is null ? "来自投屏链接" : "来自手机相册或文件";
        SessionCard.Visibility = PreviewFrame.Visibility = Visibility.Visible;
        StageIdle.Visibility = Visibility.Collapsed;
        SetMusicStage(approved.IsMusic);
        ShowDock();
        UpdateBeacon();
        try
        {
#if WINUI_PLAYBACK_QA
            Diagnostics.Log("QA receive begin media");
#endif
            var address = approved.InternetMedia ?? new Uri(approved.LocalMedia!, UriKind.Absolute);
            var applied = launch;
            await Player.LoadReceivedAsync(new PlaybackRequest
            {
                Kind = PlaybackKind.Vod, Url = address.AbsoluteUri, SiteKey = address.IsFile ? "local" : "cast",
                Title = approved.Title, IsMusic = approved.IsMusic, IsIncomingCast = true, Subtitle = "投屏接收",
                StartPositionMs = (long)(launch.Position?.TotalMilliseconds ?? 0)
            }, () => _launch is { } latest && latest.Offer.Id == approved.Id ? applied = latest : null);
            if (_playing?.Id != approved.Id || _launch is not { } requested) return;
            _launch = null;
            if (Player.ResolvedMedia is null)
            {
                await EndPlaybackAsync();
                ShowPlaybackError();
                return;
            }
            if (requested.Volume is { } volume && volume != applied.Volume) SetReceiverVolume(volume);
            if (requested.Muted is { } muted && (muted != applied.Muted || requested.Volume != applied.Volume))
                SetMute(muted);
            if (requested.Position is { } position && position != applied.Position) Player.EndSeek(position.TotalMilliseconds);
            if (requested.Paused != applied.Paused) Player.SetReceivedCastPause(requested.Paused);
            Refresh();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏播放失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            if (_playing?.Id == approved.Id) { await EndPlaybackAsync(); ShowPlaybackError(); }
        }
        finally
        {
            if (previous is not null && previous.Id != approved.Id) receiver.Release(previous);
        }
    }

    private void OnVideoOutputRequested(object? sender, EventArgs args)
    {
        if (_video is { } current)
        {
            if (!_videoAttached || Player.Service.BindingVideoOutput) return;
            if (Player.Service.IsCurrentVideoOutput(current.MediaPlayer))
            {
                Player.NotifyVideoReady();
                return;
            }
            current.Initialized -= OnVideoInitialized;
            current.MediaPlayer = null;
            VideoStage.Children.Remove(current);
            _video = null;
            _videoAttached = false;
        }
        var view = new VideoView();
        _video = view;
        view.Initialized += OnVideoInitialized;
        VideoStage.Children.Add(view);
    }

    private async void OnVideoInitialized(object? sender, InitializedEventArgs args)
    {
        if (sender is not VideoView view || view != _video) return;
        try
        {
            _videoAttached = false;
            view.MediaPlayer = null;
            await Player.Service.EnsureInitializedAsync(args.SwapChainOptions);
            if (view != _video || !IsLoaded) return;
            view.MediaPlayer = Player.Service.MediaPlayer;
            Player.Service.SetVolume(Player.Volume);
            _videoAttached = true;
            Player.NotifyVideoReady();
        }
        catch (Exception ex) { Diagnostics.Log($"投屏画面初始化失败 (0x{ex.HResult:X8})"); }
    }

    private void OnSnapshotUpdated(object? sender, PlayerSnapshot snapshot)
    {
        if (_playing is null) return;
        _snapshot = snapshot;
        if (Player.IsMusicMode) _music?.UpdateClock(snapshot);
        if (snapshot.State == VLCState.Error) ShowPlaybackError();
    }

    private void OnMusicRequested(object? sender, PlaybackRequest? request)
    {
        if (_playing is null) return;
        SetMusicStage(Player.IsMusicMode);
        if (request is null) _music?.ClearTrack();
        else _music?.LoadTrack(request);
    }

    private void SetMusicStage(bool music)
    {
        if (music && _fullScreen) App.Window.SetCastFullScreen(false);
        if (music && _music is null)
        {
            _music = new MusicPlayerSurface(Player);
            MusicStage.Content = _music;
        }
        MusicStage.Visibility = SaveMusicButton.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
        PreviewDock.Visibility = VideoStage.Visibility = music ? Visibility.Collapsed : Visibility.Visible;
        if (!music) _music?.ClearTrack();
    }

    private void ShowPlaybackError() =>
        ShowFeedback("无法播放投屏媒体", "请检查格式或链接是否有效，也可以通过手机扫码重发。", InfoBarSeverity.Error);

    private void OnControlled(CastControl command) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_playing?.Id != command.Id) return;
        // Two requests can reach the dispatcher in the opposite order to the
        // sender's gestures. The sequence belongs to this accepted item only.
        if (command is { Operation: CastOperation.Seek, Sequence: > 0 })
        {
            if (command.Sequence <= _browserSeekSequence) return;
            _browserSeekSequence = command.Sequence;
        }
        if (_launch is { } launch && command.Operation != CastOperation.Stop)
        {
            _launch = command.Operation switch
            {
                CastOperation.Play => launch with { Paused = false },
                CastOperation.Pause => launch with { Paused = true },
                CastOperation.Seek => launch with { Position = TimeSpan.FromSeconds(command.Value) },
                CastOperation.Volume => launch with { Volume = (int)command.Value },
                CastOperation.Mute => launch with { Muted = command.Value != 0 },
                _ => launch
            };
            return;
        }
        try
        {
            switch (command.Operation)
            {
                case CastOperation.Play: Play(); break;
                case CastOperation.Pause: Player.SetReceivedCastPause(true); break;
                case CastOperation.Stop: _ = EndPlaybackAsync(); break;
                case CastOperation.Seek: if (_snapshot?.CanSeek == true) Player.EndSeek(command.Value * 1000); break;
                case CastOperation.Volume: SetReceiverVolume((int)command.Value); break;
                case CastOperation.Mute: SetMute(command.Value != 0); break;
            }
            Refresh();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏控制失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            ShowFeedback("投屏控制暂不可用", "请等待视频打开后重试。", InfoBarSeverity.Warning);
        }
    });

    private void Refresh()
    {
        if (_receiver is not { } receiver) return;
        PresentIncoming(receiver.Pending);
        var discovery = receiver.Discovery;
        var hasNetwork = discovery.Interfaces.Length > 0;
        SenderButton.IsEnabled = hasNetwork;
        var searches = receiver.SearchCount;
        var discoveryNote = !hasNetwork ? "等待连接局域网。连接后会自动恢复接收。"
            : discovery.IsDiscoverable ? $"DLNA 正在接收 · 已应答 {searches} 次设备搜索"
            : "DLNA 发现暂不可用，仍可扫码投屏。";
        DiscoveryText.Visibility = Visibility.Visible;
        if (DiscoveryText.Text != discoveryNote) DiscoveryText.Text = discoveryNote;
        if (_playing is not { } offer)
        {
            StatusText.Text = _incoming is not null ? "待接收" : hasNetwork ? "等待投送" : "等待联网";
            StageTitle.Text = StatusText.Text;
            StageHint.Text = !hasNetwork ? "手机和电脑连接同一 Wi-Fi"
                : discovery.IsDiscoverable ? "在手机视频应用中选择这台电脑，或扫码发送" : "请用手机扫码发送";
            return;
        }
        var snapshot = _snapshot;
        var state = snapshot?.State switch
        {
            VLCState.Playing => "PLAYING",
            VLCState.Paused => "PAUSED_PLAYBACK",
            VLCState.Ended or VLCState.Stopped or VLCState.Error => "STOPPED",
            _ => "TRANSITIONING"
        };
        var isPlaying = state == "PLAYING";
        var duration = TimeSpan.FromMilliseconds(Math.Max(0, snapshot?.LengthMs ?? 0));
        var canSeek = snapshot?.CanSeek == true && duration > TimeSpan.Zero;
        var position = TimeSpan.FromMilliseconds(Math.Max(0, Player.PositionMs));
        var volume = Player.Volume;
        VideoNotice.Visibility = MusicStage.Visibility != Visibility.Visible && state is "STOPPED" or "TRANSITIONING"
            ? Visibility.Visible : Visibility.Collapsed;
        VideoNoticeText.Text = snapshot?.State == VLCState.Ended ? "播放结束" : state == "STOPPED" ? "已停止" : "正在打开";
        receiver.Publish(offer.Id, new CastStatus(state, position, duration, volume, Player.IsMuted, canSeek));
        if (PreviewToggle.Content is not bool prior || prior != isPlaying)
        {
            PreviewToggle.Content = isPlaying;
            ShowDock();
            if (isPlaying) Diagnostics.Log(Player.IsMusicMode ? "Cast music playing" : "Cast video playing");
        }
        PreviewToggle.IsEnabled = Player.ResolvedMedia is not null;
        PreviewPosition.CanSeek = canSeek;
        PreviewPosition.Duration = duration.TotalMilliseconds;
        PreviewPosition.Position = position.TotalMilliseconds;
        _showingVolume = true;
        VolumeSlider.Value = volume;
        _showingVolume = false;
        VolumeIcon.PathData = Player.IsMuted ? _muteGlyph : _volumeGlyph;
        if (CastMute.DataContext != Player) CastMute.DataContext = Player;
        CastMuteIcon.PathData = Player.IsMuted ? _volumeGlyph : _muteGlyph;
        StatusText.Text = _incoming is not null ? "待接收" : state switch
        {
            "PLAYING" => "正在播放",
            "PAUSED_PLAYBACK" => "已暂停",
            "STOPPED" => "播放结束",
            _ => "正在打开"
        };
    }

    private void OnPreviewToggle(object sender, RoutedEventArgs args)
    {
        if (_snapshot?.IsPlaying == true) Player.SetReceivedCastPause(true);
        else Play();
        ShowDock();
    }

    private void Play()
    {
        if (_playing is not { } offer || _receiver is not { } receiver) return;
        if (_snapshot?.State is VLCState.Ended or VLCState.Stopped or VLCState.Error)
            _ = PlayOfferAsync(receiver, new CastLaunch(offer, false, null, Player.Volume, Player.IsMuted));
        else Player.SetReceivedCastPause(false);
    }

    private void OnCastScrubStarted(object? sender, EventArgs args) => Player.BeginSeek();
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler requires instance binding")]
    private void OnCastScrubMoved(object? sender, double milliseconds) => Player.PreviewSeek(milliseconds);
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler requires instance binding")]
    private void OnSeekRequested(object? sender, double milliseconds) => Player.EndSeek(milliseconds);

    private void OnVolumeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        if (!_showingVolume && _playing is not null) SetReceiverVolume((int)args.NewValue);
    }

    private void OnMuteClick(object sender, RoutedEventArgs args)
    {
        if (_playing is null) return;
        SetMute(!Player.IsMuted);
        Refresh();
    }

    private static void SetReceiverVolume(int volume) => Player.Volume = Math.Clamp(volume, 0, 100);

    private static void SetMute(bool muted) => Player.SetMuted(muted);

    private void OnVolumeOpening(object? sender, object args) { _volumeOpen = true; ShowDock(); }
    private void OnVolumeClosed(object? sender, object args) { _volumeOpen = false; ShowDock(); }
    private void OnDockEntered(object sender, PointerRoutedEventArgs args) { _overDock = true; _hideClock.Stop(); }
    private void OnDockExited(object sender, PointerRoutedEventArgs args) => ReleaseDock();

    private void ReleaseDock()
    {
        if (!_overDock) return;
        _overDock = false;
        if (IsLoaded && _dockShown && _playing != null) ShowDock();
    }

    private void OnStageMoved(object sender, PointerRoutedEventArgs args)
    {
        var now = Environment.TickCount64;
        if (!_fullScreen || now - _lastMove < 180) return;
        _lastMove = now;
        ShowDock();
    }

    private void OnStageTapped(object sender, TappedRoutedEventArgs args)
    {
        if (VisualTreeHelpers.FindAncestor<GlassSurface>(args.OriginalSource as DependencyObject) != PreviewDock) ShowDock();
    }

    private void ShowDock()
    {
        if (MusicStage.Visibility == Visibility.Visible) return;
        if (!_dockShown)
        {
            _dockShown = true;
            MotionService.SetFloatingVisible(PreviewDock, true);
        }
        _hideClock.Stop();
        if (_fullScreen && CanHideDock()) _hideClock.Start();
    }

    private bool CanHideDock() => !_overDock && !_volumeOpen && !PreviewPosition.IsScrubbing && _incoming is null &&
        _snapshot?.IsPlaying == true;

    private void HideDock()
    {
        if (!_fullScreen || !CanHideDock() || FocusManager.GetFocusedElement(XamlRoot) is FrameworkElement { FocusState: FocusState.Keyboard } focused
            && VisualTreeHelpers.FindAncestor<GlassSurface>(focused) == PreviewDock) return;
        _dockShown = false;
        MotionService.SetFloatingVisible(PreviewDock, false, offsetY: 14, hiddenScale: 1);
    }

    private async void OnEndClick(object sender, RoutedEventArgs args) => await EndPlaybackAsync();

    private Task EndPlaybackAsync() => _endTask is { IsCompleted: false } ending ? ending : _endTask = EndCoreAsync();

    private async Task EndCoreAsync()
    {
        if (_fullScreen) App.Window.SetCastFullScreen(false);
        CancelSave();
        _hideClock.Stop();
        VolumeFlyout.Hide();
        _overDock = false;
        _launch = null;
        _snapshot = null;
        PreviewPosition.CancelScrub();
        var previous = _playing;
        var receiver = _receiver;
        _playing = null;
        _music?.ClearTrack();
        UpdateBeacon();
        if (previous is not null)
        {
            try { await Player.PrepareLeaveAsync(); }
            catch (Exception ex) { Diagnostics.Log($"结束投屏播放失败 (0x{ex.HResult:X8})"); }
            finally { receiver?.Release(previous); }
        }
        PreviewFrame.Visibility = SessionCard.Visibility = Visibility.Collapsed;
        StageIdle.Visibility = Visibility.Visible;
        Refresh();
    }

    private async void OnStopClick(object sender, RoutedEventArgs args) => await StopAsync();

    public Task StopAsync() => _stopTask is { IsCompleted: false } stopping ? stopping : _stopTask = StopCoreAsync();

    private async Task StopCoreAsync()
    {
        _startCancellation?.Cancel();
        if (_startTask is { IsCompleted: false } starting) await starting;
        _dialog?.Hide();
        _statusClock.Stop();
        await EndPlaybackAsync();
        var receiver = _receiver;
        _receiver = null;
        PresentIncoming(null);
        ResetPage();
        if (receiver is not null) await DisposeReceiverAsync(receiver);
    }

    private async Task DisposeReceiverAsync(CastNetwork receiver)
    {
        receiver.Offered -= OnOffered;
        receiver.Controlled -= OnControlled;
        try { await receiver.DisposeAsync(); }
        catch (Exception ex) { Diagnostics.Log($"关闭投屏接收失败 ({ex.GetType().Name} 0x{ex.HResult:X8})"); }
    }

    private void ResetPage()
    {
        StartButton.Visibility = Visibility.Visible;
        ReceiverActions.Visibility = Visibility.Collapsed;
        StatusText.Text = "未开启";
        StageTitle.Text = "手机投屏";
        StageHint.Text = "连接同一局域网";
        DiscoveryText.Visibility = Visibility.Collapsed;
        DiscoveryText.Text = string.Empty;
        Feedback.IsOpen = false;
        UpdateBeacon();
    }

    private void ShowFeedback(string title, string message, InfoBarSeverity severity)
    {
        Feedback.Title = title;
        Feedback.Message = message;
        Feedback.Severity = severity;
        Feedback.IsOpen = true;
    }
}
