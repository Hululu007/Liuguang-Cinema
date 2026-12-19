using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;
using TV.ViewModels;
using TV.Models;
using TV.Controls;
using TV.Services;
using TV.Services.AI;
using TV.Services.Library;
using TV.Services.Vod.Native;
using TV.Services.Playback;
using LibVLCSharp.Shared;

namespace TV.Views;

public sealed partial class PlayerPage : Page, IDisposable
{
    private readonly DispatcherQueue _uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private bool _hostBound;
    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Closing an AppWindow can defer Unloaded past the next playback request.
        // Drop this page's VM delegates before a new host can request a surface.
        ReleasePage();
        _musicSurface?.Dispose();
        _musicSurface = null;
        try { _danmakuLoad?.Cancel(); _danmakuLoad?.Dispose(); } catch (ObjectDisposedException) { }
        try { _danmakuFiltering?.Cancel(); _danmakuFiltering?.Dispose(); } catch (ObjectDisposedException) { }
    }
    private static readonly double[] Rates = [0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0];

    private readonly DispatcherQueueTimer _hideTimer;
    private readonly DispatcherQueueTimer _singleTapTimer;
    private readonly DispatcherQueueTimer _osdTimer;
    private readonly DispatcherQueueTimer _adaptiveToastTimer;
    private readonly DispatcherQueueTimer _danmakuSaveTimer;
    private bool _controlsVisible = true;
    private PlayerViewModel? _vm;
    internal MainWindow PlaybackHost { get; set; }=App.PlaybackWindow;
    internal Task FlushPageSettingsAsync() => Task.WhenAll(SaveCaptionStyleAsync(),
        _danmakuPrefsLoaded ? PersistDanmakuPreferencesAsync() : Task.CompletedTask);
    private CancellationTokenSource? _danmakuLoad;
    private CancellationTokenSource? _danmakuFiltering;
    private long _danmakuEpisodeRevision;
    private DanmakuEntry[] _rawComments = [];
    private DanmakuPreferences _danmaku = new();
    private DanmakuPreferences _savedDanmaku = new();
    private readonly SemaphoreSlim _danmakuWrites = new(1,1);
    private DanmakuFilter _danmakuFilter = DanmakuFilter.Default;
    private Uri? _danmakuAddress;
    private Uri? _localDanmakuOverride;
    private Flyout? _danmakuFlyout;
    private Flyout? _subtitleFlyout;
    private ContentDialog? _cloudLoginDialog;
    private BilibiliLoginDialog? _bilibiliLoginDialog;
    private ContentDialog? _sourceDialog;
    private ContentDialog? _colorPromptDialog;
    private ContentDialog? _onlineSubtitleDialog;
    private ContentDialog? _danmakuSearchDialog;
    private Flyout? _timingFlyout;
    private long? _manualDanDanPlayEpisodeId;
    private bool _danmakuPrefsLoaded;
    private bool _pointerHandlersWired;
    private readonly PointerEventHandler _pointerMovedHandler;
    private const long HideIdleMs = 3000;
    private const long MoveSampleThrottleMs = 200;

    private readonly HashSet<FlyoutBase> _openMenus = [];
    private bool _cursorHidden;
    private bool _compactLayout;
    private NativePoint _hiddenCursorScreenPos;
    private bool _hasHiddenCursorPos;
    private NativePoint _lastScreenCursorPos;
    private bool _hasLastScreenCursorPos;
    private long _lastPointerActivityTick;
    private long _lastMoveSampleTick;
    private nint _windowHwnd;
    private UIElement? _videoSwapChainPanel;
    private bool _aiBannerVisible;
    private bool _liveCaptionVisible;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint lpPoint);
    [System.Runtime.InteropServices.DllImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] private static extern bool ScreenToClient(nint hWnd, ref NativePoint lpPoint);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    private const uint RootWindow = 2;

    private nint GetCachedWindowHwnd()
    {
        if (_windowHwnd == 0)
        {
            try { _windowHwnd = WinRT.Interop.WindowNative.GetWindowHandle(PlaybackHost); }
            catch { }
        }
        return _windowHwnd;
    }

    private bool IsPlayerWindowForeground()
    {
        var hwnd = GetCachedWindowHwnd();
        return hwnd != 0 && GetForegroundWindow() == hwnd;
    }

    private bool TryGetOwnedScreenCursor(out NativePoint point, bool requireForeground = true)
    {
        point = default;
        var hwnd = GetCachedWindowHwnd();
        if (hwnd == 0 || (requireForeground && !_compactLayout && GetForegroundWindow() != hwnd) || !GetCursorPos(out point)) return false;
        var hit = WindowFromPoint(point);
        return hit == hwnd || (hit != 0 && GetAncestor(hit, RootWindow) == hwnd);
    }

    private bool TryGetClientDipCursor(out Windows.Foundation.Point dipPoint, bool requireForeground = true)
    {
#if WINUI_PLAYBACK_QA
        if (_testHover is { } point) { dipPoint = point; return true; }
#endif
        dipPoint = default;
        return TryGetOwnedScreenCursor(out var screen, requireForeground) && TryConvertToClientDip(screen, out dipPoint);
    }

    private bool TryConvertToClientDip(NativePoint screen, out Windows.Foundation.Point dipPoint)
    {
        dipPoint = default;
        if (XamlRoot is not { RasterizationScale: > 0 } root ||
            !ScreenToClient(GetCachedWindowHwnd(), ref screen)) return false;
        dipPoint = new(screen.X / root.RasterizationScale, screen.Y / root.RasterizationScale);
        return true;
    }

    private static bool IsPointInsideElement(FrameworkElement? element, Windows.Foundation.Point clientDip)
    {
        if (element is null || element.Visibility != Visibility.Visible || !element.IsHitTestVisible) return false;
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            var bounds = element.TransformToVisual(null)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return clientDip.X >= bounds.X && clientDip.X <= bounds.X + bounds.Width
                && clientDip.Y >= bounds.Y && clientDip.Y <= bounds.Y + bounds.Height;
        }
        catch { return false; }
    }

    private bool IsCursorOverControls()
    {
        if (!TryGetClientDipCursor(out var dip, requireForeground: false)) return false;
        if (_compactLayout) return IsPointInsideElement(CompactPlaybackControls, dip);
        var overChrome = _controlsVisible && ControlsLayer.Visibility == Visibility.Visible && ControlsLayer.IsHitTestVisible
            && (IsPointInsideElement(TopGlassSurface, dip)
                || IsPointInsideElement(TopActionsGlassSurface, dip)
                || IsPointInsideElement(BottomGlassSurface, dip));
        return overChrome || IsPointInsideElement(AiSubtitleBanner, dip) || IsPointInsideElement(CenterPlayHost, dip);
    }

    private bool IsCursorInsidePlayerPage()
    {
        return TryGetClientDipCursor(out var dip) && IsPointInsideElement(this, dip);
    }

    private UIElement? ResolveVideoSwapChainPanel()
    {
        _videoSwapChainPanel ??= _enhancedVideo?.VideoPanel ?? (UIElement?)VisualTreeHelpers.FindDescendant<SwapChainPanel>(VideoView);
        return _videoSwapChainPanel;
    }

    private void ApplyCursorToVideoTree(InputCursor? cursor)
    {
        ProtectedCursor = cursor;
        InputCursorHelper.SetElementCursor(RootGrid, cursor);
        InputCursorHelper.SetElementCursor(VideoStageHost, cursor);
        InputCursorHelper.SetElementCursor(VideoView, cursor);
        InputCursorHelper.SetElementCursor(_enhancedVideo, cursor);
        InputCursorHelper.SetElementCursor(ResolveVideoSwapChainPanel(), cursor);
    }

    private void HideCursor()
    {
        if (_cursorHidden) return;
        _cursorHidden = true;
        if (InputCursorHelper.GetBlankCursor() is { } blank)
            ApplyCursorToVideoTree(blank);
        if (IsCursorInsidePlayerPage())
        {
            try
            {
                var hwnd = GetCachedWindowHwnd();
                if (hwnd != 0 && GetForegroundWindow() == hwnd)
                    InputCursorHelper.RefreshStationaryCursor(hide: true, nudgeStationary: true);
            }
            catch { }
        }
    }

    private void RestoreCursor(bool fromPointerMove = false)
    {
        if (!_cursorHidden && ProtectedCursor is null) return;
        _cursorHidden = false;
        ApplyCursorToVideoTree(null);
        if (fromPointerMove && TryGetOwnedScreenCursor(out _))
        {
            // Never call SetCursorPos while the user is actively moving the mouse (causes physical cursor hitch).
            InputCursorHelper.RefreshStationaryCursor(hide: false, nudgeStationary: false);
            return;
        }
        if (IsCursorInsidePlayerPage())
        {
            try
            {
                var hwnd = GetCachedWindowHwnd();
                if (hwnd != 0 && GetForegroundWindow() == hwnd)
                    InputCursorHelper.RefreshStationaryCursor(hide: false, nudgeStationary: true);
            }
            catch { }
        }
    }

    private PlayerViewModel ViewModel => _vm ??= App.Window.ViewModel.Player;

    public PlayerPage()
    {
        InitializeComponent();
        ProgressRow.AttachPreviewLayer(SeekPreviewLayer);
        MotionService.AttachTactile(PlayPauseButton, 1.06f, 0.92f, 0f);
        MotionService.AttachTactile(CenterPlayButton, 1.06f, 0.92f, 0f);
        MotionService.AttachTactile(PlayerBackButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(PlaybackOptionsButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(PreviousEpisodeButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(NextEpisodeButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(PlaylistButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(RateButton, 1.03f, 0.95f, 0f);
        MotionService.AttachTactile(VolumeButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(QualityButton, 1.03f, 0.95f, 0f);
        MotionService.AttachTactile(SkipButton, 1.03f, 0.95f, 0f);
        MotionService.AttachTactile(SubtitleSettingsButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(DanmakuToggleButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(CastButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(FullScreenButton, 1.05f, 0.93f, 0f);
        MotionService.AttachTactile(InlineMute, 1.025f, 0.95f, 0f);
        MotionService.AttachTactile(PiPButton, 1.025f, 0.95f, 0f);
        PlaylistRange.SelectionChanged += (_, _) =>
        {
            if (!_updatingPlaylist && PlaylistRange.SelectedIndex >= 0) ShowPlaylistRange(PlaylistRange.SelectedIndex, false);
        };
        _pointerMovedHandler = OnPointerMoved;
        _hideTimer = DispatcherQueue.CreateTimer();
        _hideTimer.Interval = TimeSpan.FromSeconds(3);
        _hideTimer.IsRepeating = false;
        _singleTapTimer = DispatcherQueue.CreateTimer();
        _singleTapTimer.Interval = TimeSpan.FromMilliseconds(260);
        _singleTapTimer.IsRepeating = false;
        _singleTapTimer.Tick += (_, _) =>
        {
            _singleTapTimer.Stop();
            if (!IsLoaded || ViewModel.IsMusicMode || !IsPlayerWindowForeground()) return;
            ViewModel.TogglePauseCommand.Execute(null);
            ShowControls();
        };
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnVideoPointerPressed), true);
        _hideTimer.Tick += OnHideTimer;
        ControlsLayer.GotFocus += OnChromeGotFocus;
        CompactPlaybackControls.GotFocus += OnChromeGotFocus;
        ControlsLayer.LostFocus += OnChromeLostFocus;
        CompactPlaybackControls.LostFocus += OnChromeLostFocus;

        _osdTimer = DispatcherQueue.CreateTimer();
        _osdTimer.Interval = TimeSpan.FromMilliseconds(1400);
        _osdTimer.IsRepeating = false;
        _osdTimer.Tick += (_, _) => HideOsd();

        _adaptiveToastTimer = DispatcherQueue.CreateTimer();
        _adaptiveToastTimer.Interval = TimeSpan.FromMilliseconds(3200);
        _adaptiveToastTimer.IsRepeating = false;
        _adaptiveToastTimer.Tick += (_, _) => HideAdaptiveToast();

        _danmakuSaveTimer = DispatcherQueue.CreateTimer();
        _danmakuSaveTimer.Interval = TimeSpan.FromMilliseconds(350);
        _danmakuSaveTimer.IsRepeating = false;
        _danmakuSaveTimer.Tick += async (_, _) => await PersistDanmakuPreferencesAsync();
    }

    private LibVLCSharp.Platforms.Windows.VideoView? VideoView { get; set; }
    private EnhancedVideoRenderer? _enhancedVideo;
    private MusicPlayerSurface? _musicSurface;

    private void OnVideoOutputRequested(object? sender, EventArgs e)
    {
        // A stopped receiver can stay on this page for the next item. Its old
        // panel has no active callbacks and must not block native attachment.
        if (_enhancedVideo is not null)
        {
            if (ViewModel.ActiveVideoRenderer is not null) return;
            RemoveCustomVideoOutput();
        }
        if (VideoView is { } current)
        {
            // The same page can outlive a stopped audio/video session. Resetting
            // the ready task does not cause WinUI to initialize its view again.
            if (!current.IsLoaded || current.MediaPlayer == null || ViewModel.Service.BindingVideoOutput) return;
            if (ViewModel.Service.IsCurrentVideoOutput(current.MediaPlayer))
            {
                ViewModel.NotifyVideoReady();
                return;
            }
            DetachVideoOutput();
        }
        // Always create a fresh VideoView whenever attaching to the visual tree so WinUI issues a live SwapChainPanel
        // and OnVideoViewInitialized synchronizes LibVLC before NotifyVideoReady() unblocks playback.
        var view = new LibVLCSharp.Platforms.Windows.VideoView
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0)
        };
        VideoView = view;
        view.Initialized -= OnVideoViewInitialized;
        view.Initialized += OnVideoViewInitialized;
        VideoStageHost.Children.Insert(0, view);
    }

    private void OnMusicPresentationRequested(object? sender, PlaybackRequest? request)
    {
        SyncMusicStage();
        if (request is null) _musicSurface?.ClearTrack();
        else _musicSurface?.LoadTrack(request);
    }

    private void SyncMusicStage()
    {
        var music = ViewModel.IsMusicMode;
        if (music && _musicSurface is null)
        {
            _musicSurface = new MusicPlayerSurface(ViewModel);
            MusicStage.Content = _musicSurface;
        }
        if (!music) _musicSurface?.ClearTrack();
        MusicStage.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
        VideoStageHost.Visibility = music ? Visibility.Collapsed : Visibility.Visible;
        ControlsLayer.Visibility = music ? Visibility.Collapsed : Visibility.Visible;
        if (music)
        {
            _hideTimer.Stop();
            UpdateCenterPlayVisibility();
            RestoreCursor();
            DanmakuLayer.ReleasePool();
        }
        else ShowControls();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed || _hostBound) return;
        _hostBound = true;
        PaintCaption(_savedStyle=SubtitleStyle.Read(App.Services.Database));
        App.Services.Database.PreferencesChanged += OnPreferencesChanged;
        RefreshFullscreenAction();
        AppTypography.Changed -= OnTypographyChanged;
        AppTypography.Changed += OnTypographyChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.DanmakuChanged -= OnDanmakuChanged;
        ViewModel.DanmakuChanged += OnDanmakuChanged;
        ViewModel.DanmakuCleared -= OnDanmakuCleared;
        ViewModel.DanmakuCleared += OnDanmakuCleared;
        ViewModel.SnapshotUpdated -= OnSnapshotUpdated;
        ViewModel.SnapshotUpdated += OnSnapshotUpdated;
        ViewModel.SeekPerformed -= OnSeekPerformed;
        ViewModel.SeekPerformed += OnSeekPerformed;
        ViewModel.PlaybackStateChanged -= OnPlaybackStateChanged;
        ViewModel.PlaybackStateChanged += OnPlaybackStateChanged;
        ViewModel.SourceRecoveryOffered -= OnSourceRecoveryOffered;
        ViewModel.SourceRecoveryOffered += OnSourceRecoveryOffered;
        ViewModel.VideoOutputRequested -= OnVideoOutputRequested;
        ViewModel.VideoOutputRequested += OnVideoOutputRequested;
        ViewModel.MusicPresentationRequested -= OnMusicPresentationRequested;
        ViewModel.MusicPresentationRequested += OnMusicPresentationRequested;
        ViewModel.CustomVideoOutputRequested = EnableCustomVideoOutput;
        ViewModel.NativeVideoOutputRequested = DisableCustomVideoOutput;
        ViewModel.DetachNativeVideoOutput = RemoveNativeVideoView;
        ViewModel.CustomVideoOutputDetached = () => _enhancedVideo?.DetachCallbacks();
        ViewModel.CustomVideoMetrics = ReadCustomVideoMetrics;
        ViewModel.CustomEnhancementScaleChanged = scale => _enhancedVideo?.SetEnhancementScale(scale);
        ViewModel.CustomAspectModeChanged = mode => _enhancedVideo?.SetAspectMode(mode);
        ViewModel.CustomVisibleSizeChanged = (width, height) => _enhancedVideo?.SetVisibleVideoSize(width, height);
        ViewModel.CustomClarityChanged = enabled => _enhancedVideo?.SetClarity(enabled, animate: true);
        ViewModel.CustomClarityBoostChanged = boost => _enhancedVideo?.SetClarityBoost(boost);
        ViewModel.CustomSeamlessTransitionRequested = () => _enhancedVideo?.BeginSeamlessTransition();
        ViewModel.CustomSeamlessTransitionEnded = () => _enhancedVideo?.EndSeamlessTransition();
        ViewModel.CustomTelemetryProvider = () => _enhancedVideo?.TelemetrySummary;
        ViewModel.ColorRestorationPromptRequested = ShowColorRestorationPromptAsync;
        ViewModel.QualityChangeCompleted -= OnQualityChangeCompleted;
        ViewModel.QualityChangeCompleted += OnQualityChangeCompleted;
        ViewModel.HlsCleanupNoticeRaised -= OnHlsCleanupNoticeRaised;
        ViewModel.HlsCleanupNoticeRaised += OnHlsCleanupNoticeRaised;
        ViewModel.AdaptiveNoticeRaised -= OnAdaptiveNoticeRaised;
        ViewModel.AdaptiveNoticeRaised += OnAdaptiveNoticeRaised;
        ViewModel.SeekPreviewResetRequested -= OnSeekPreviewResetRequested;
        ViewModel.SeekPreviewResetRequested += OnSeekPreviewResetRequested;
        ProgressRow.ThumbnailProvider = ViewModel.GetSeekThumbnailAsync;
        ProgressRow.ThumbnailCachePeek = ViewModel.TryPeekSeekThumbnail;
        ProgressRow.ThumbnailDecodeDeferred = ViewModel.IsSeekThumbnailDecodeDeferred;
        ProgressRow.ThumbnailDwellDelayMs = ViewModel.GetSeekThumbnailDwellMs;
        ProgressRow.ThumbnailPrefetchCancel = ViewModel.CancelSeekThumbnailPrefetch;
        ProgressRow.ThumbnailShellEligible = ViewModel.IsSeekThumbnailEligible;

        if (!_pointerHandlersWired)
        {
            AddHandler(UIElement.PointerMovedEvent, _pointerMovedHandler, handledEventsToo: true);
            _pointerHandlersWired = true;
        }
        _windowHwnd = 0;
        _ = GetCachedWindowHwnd();
        PlaybackHost.Activated -= OnWindowActivated;
        PlaybackHost.Activated += OnWindowActivated;
        _hasHiddenCursorPos = false;
        _hasLastScreenCursorPos = false;
        _lastPointerActivityTick = Environment.TickCount64;
        _lastMoveSampleTick = 0;
        _videoSwapChainPanel = null;
        _ = InputCursorHelper.GetBlankCursor();
        SetCompactLayout(PlaybackHost.IsPlayerCompact);
        SyncAnimatedOverlays();
        if (PlaybackHost.IsPlaybackOnly) ToolTipService.SetToolTip(PlayerBackButton, "关闭播放器 (Esc)");

        Diagnostics.Log($"Player page loaded, output ready={ViewModel.Service.IsVideoOutputReady}, appMotion={MotionService.Enabled}, motion={MotionService.CanAnimate}");
        if (RateFlyout.Items.Count == 0) BuildFlyouts();
        SyncMusicStage();
        ViewModel.NotifyOutputHostReady();
        if (ViewModel.NeedsVideoOutput) OnVideoOutputRequested(this, EventArgs.Empty);
        if (ViewModel.MusicRequest is { } musicRequest && ViewModel.IsMusicMode) OnMusicPresentationRequested(this, musicRequest);
        Focus(FocusState.Programmatic);
        _ = RefreshDanmakuToggleAsync();
        ShowControls();
    }

    private async void OnVideoViewInitialized(object? sender, LibVLCSharp.Platforms.Windows.InitializedEventArgs e)
    {
        Diagnostics.Log("VideoView initialization callback");
        try
        {
            if (sender is not LibVLCSharp.Platforms.Windows.VideoView view || !ReferenceEquals(view, VideoView)) return;
            view.MediaPlayer = null;
            // Always route through EnsureInitializedAsync: it fast-paths identical swapchain options,
            // and safely rebinds LibVLC whenever WinUI recreates a retained VideoView's SwapChainPanel.
            await ViewModel.Service.EnsureInitializedAsync(e.SwapChainOptions);
            if (!IsLoaded || !ReferenceEquals(view, VideoView)) return;
            view.MediaPlayer = ViewModel.Service.MediaPlayer;
            ViewModel.Service.SetVolume(ViewModel.Volume);
            ViewModel.NotifyVideoReady();
            Diagnostics.Log("VideoView output attached");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("VideoView initialization failed: " + ex);
            ViewModel.StatusMessage = "播放器初始化失败：" + ex.Message;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => ReleasePage();

    private void ReleasePage()
    {
        if (!_hostBound) return;
        _hostBound = false;
        _ = SaveCaptionStyleAsync();
        App.Services.Database.PreferencesChanged -= OnPreferencesChanged;
        AppTypography.Changed -= OnTypographyChanged;
        _liveGuide?.Hide();
        _bilibiliLoginDialog?.Hide();
        if (_cloudLoginDialog is not null)
        {
            App.Services.CloudLogin.Succeeded -= OnCloudLoginSucceeded;
            App.Services.CloudLogin.Close();
            _cloudLoginDialog.Hide();
            _cloudLoginDialog = null;
        }
        PlaylistFlyout.Hide();
        _danmakuFlyout?.Hide();
        _subtitleFlyout?.Hide();
        _timingFlyout?.Hide();
        _openMenus.Clear();
        _hideTimer.Stop();
        _singleTapTimer.Stop();
        _osdTimer.Stop();
        _adaptiveToastTimer.Stop();
        HideAdaptiveToast();
        if (_danmakuSaveTimer.IsRunning)
        {
            _danmakuSaveTimer.Stop();
            _ = PersistDanmakuPreferencesAsync();
        }
        CancelDanmakuLoad();
        _danmakuEpisodeRevision++;
        _danmakuAddress = null;
        _localDanmakuOverride = null;
        _manualDanDanPlayEpisodeId = null;
        _rawComments = [];
        DanmakuLayer.ReleasePool();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.DanmakuChanged -= OnDanmakuChanged;
        ViewModel.DanmakuCleared -= OnDanmakuCleared;
        ViewModel.SnapshotUpdated -= OnSnapshotUpdated;
        ViewModel.SeekPerformed -= OnSeekPerformed;
        ViewModel.PlaybackStateChanged -= OnPlaybackStateChanged;
        ViewModel.SourceRecoveryOffered -= OnSourceRecoveryOffered;
        ViewModel.VideoOutputRequested -= OnVideoOutputRequested;
        ViewModel.MusicPresentationRequested -= OnMusicPresentationRequested;
        _musicSurface?.ClearTrack();
        if (_pointerHandlersWired)
        {
            RemoveHandler(UIElement.PointerMovedEvent, _pointerMovedHandler);
            _pointerHandlersWired = false;
        }
        ProgressRow.CancelScrub();
        _sourceDialog?.Hide();
        _sourceDialog = null;
        _onlineSubtitleDialog?.Hide();
        _onlineSubtitleDialog = null;
        _danmakuSearchDialog?.Hide();
        _danmakuSearchDialog = null;
        PlaybackHost.Activated -= OnWindowActivated;
        _hasHiddenCursorPos = false;
        _hasLastScreenCursorPos = false;
        if (ViewModel.CustomVideoOutputRequested == EnableCustomVideoOutput)
        {
            ViewModel.CustomVideoOutputRequested = null;
            ViewModel.NativeVideoOutputRequested = null;
            ViewModel.DetachNativeVideoOutput = null;
            ViewModel.CustomVideoOutputDetached = null;
            ViewModel.CustomVideoMetrics = null;
            ViewModel.CustomEnhancementScaleChanged = null;
            ViewModel.CustomAspectModeChanged = null;
            ViewModel.CustomVisibleSizeChanged = null;
            ViewModel.CustomClarityChanged = null;
            ViewModel.CustomClarityBoostChanged = null;
            ViewModel.CustomSeamlessTransitionRequested = null;
            ViewModel.CustomSeamlessTransitionEnded = null;
            ViewModel.CustomTelemetryProvider = null;
            ViewModel.ColorRestorationPromptRequested = null;
        }
        ViewModel.QualityChangeCompleted -= OnQualityChangeCompleted;
        ViewModel.HlsCleanupNoticeRaised -= OnHlsCleanupNoticeRaised;
        ViewModel.AdaptiveNoticeRaised -= OnAdaptiveNoticeRaised;
        ViewModel.SeekPreviewResetRequested -= OnSeekPreviewResetRequested;
        ProgressRow.ResetPreview();
        ProgressRow.ThumbnailProvider = null;
        ProgressRow.ThumbnailCachePeek = null;
        ProgressRow.ThumbnailDecodeDeferred = null;
        ProgressRow.ThumbnailDwellDelayMs = null;
        ProgressRow.ThumbnailPrefetchCancel = null;
        ProgressRow.ThumbnailShellEligible = null;
        _colorPromptDialog?.Hide();
        _colorPromptDialog = null;
        RestoreCursor();
        DetachVideoOutput();
    }

    internal void DetachVideoOutput()
    {
        _videoSwapChainPanel = null;
        RemoveCustomVideoOutput();
        RemoveNativeVideoView();
    }

    private void RemoveNativeVideoView()
    {
        if (VideoView is { } view)
        {
            view.Initialized -= OnVideoViewInitialized;
            view.MediaPlayer = null;
            _videoSwapChainPanel = null;
            VideoStageHost.Children.Remove(view);
            VideoView = null;
            ViewModel.Service.MarkVideoOutputDetached();
        }
    }

    private bool EnableCustomVideoOutput(PlaybackRequest request)
    {
        try
        {
            var clarity = PlaybackFeatures.IsEnabled(App.Services.Database, PlaybackFeatures.ClarityEnhancementKey);
            if (_enhancedVideo is null)
            {
                var renderer = ViewModel.RetainedEnhancedVideo ?? new EnhancedVideoRenderer();
                ViewModel.RetainedEnhancedVideo = renderer;
                _enhancedVideo = renderer;
                renderer.Failed -= OnCustomVideoFailed;
                renderer.Failed += OnCustomVideoFailed;
                VideoStageHost.Children.Insert(0, renderer);
            }
            _enhancedVideo.SetClarity(clarity, animate: false);
            var player = ViewModel.Service.MediaPlayer;
            ViewModel.Service.MarkCustomCallbackRuntime();
            var outputHdr = request.NativeHdrOutput && VideoDisplay.IsHdrActive(PlaybackHost.AppWindow.Id);
            var animateClarity = clarity && ViewModel.ConsumeClarityRevealAnimation();
            _enhancedVideo.Attach(
                player,
                request.ColorKind,
                clarity,
                outputHdr: outputHdr,
                fullColorRange: request.FullColorRange,
                masteringPeakNits: request.MasteringPeakNits,
                aspectModeIndex: ViewModel.AspectModeIndex,
                visibleWidth: 0,
                visibleHeight: 0,
                animateClarityOnFirstFrame: animateClarity);
            _videoSwapChainPanel = _enhancedVideo.VideoPanel;
            ApplyCursorToVideoTree(ProtectedCursor);
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"启用增强视频输出失败: {ex.GetType().Name} {ex.Message} 0x{ex.HResult:X8}");
            RemoveCustomVideoOutput();
            return false;
        }
    }

    private void DisableCustomVideoOutput()
    {
        RemoveCustomVideoOutput();
        OnVideoOutputRequested(this, EventArgs.Empty);
    }

    private void RemoveCustomVideoOutput()
    {
        if (_enhancedVideo is not { } renderer) return;
        _enhancedVideo = null;
        renderer.Failed -= OnCustomVideoFailed;
        VideoStageHost.Children.Remove(renderer);
        renderer.DetachCallbacks();
        _videoSwapChainPanel = null;
    }

    private void OnCustomVideoFailed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded) ViewModel.HandleCustomVideoFailure();
        });
    }

    private (double FrameCostMs, double FrameBudgetMs) ReadCustomVideoMetrics()
    {
        if (_enhancedVideo is not { } renderer) return default;
        var snap = ViewModel.Service.LastSnapshot;
        var baseFps = snap.RawFrameRate > 1.0
            ? snap.RawFrameRate
            : (snap.VideoFormat?.FrameRate is > 0 and var high ? high : 30.0);
        var effectiveRate = snap.Rate is > 1f and <= 4f ? snap.Rate : 1.0;
        var effectiveFps = Math.Clamp(baseFps * effectiveRate, 1.0, 240.0);
        return (renderer.FrameCostMs, 1000d / effectiveFps * 0.9);
    }

    private void OnQualityChangeCompleted(object? sender, string message) => ShowOsd(message);

    private void OnHlsCleanupNoticeRaised(object? sender, string message)
    {
        if (IsLoaded) ShowPlaybackToast(message, positive: true);
    }

    private void OnSeekPreviewResetRequested(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() => ProgressRow.ResetPreview());

    private void OnAdaptiveNoticeRaised(object? sender, (AdaptiveNoticeKind Kind, string Message) notice)
    {
        if (!IsLoaded || ViewModel.IsMusicMode || string.IsNullOrWhiteSpace(notice.Message)) return;
        ShowPlaybackToast(notice.Message, notice.Kind == AdaptiveNoticeKind.QualityRestored);
    }

    private void ShowPlaybackToast(string message, bool positive)
    {
        AdaptiveToastText.Text = message;
        _adaptiveToastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(2000 + 118 * message.Length, 3200, 12000));
        AdaptiveToastDot.Fill = new SolidColorBrush(positive
            ? Windows.UI.Color.FromArgb(255, 74, 222, 128)   // Restrained emerald on quality recovery
            : Windows.UI.Color.FromArgb(255, 245, 185, 66)); // Restrained amber on bitrate/quality step-down
        AdaptiveToast.Opacity = 1;
        _adaptiveToastTimer.Stop();
        _adaptiveToastTimer.Start();
        MotionService.ShowOsdToast(AdaptiveToast);
    }

    private void HideAdaptiveToast()
    {
        if (AdaptiveToast is not null) MotionService.HideOsdToast(AdaptiveToast);
    }

    private async Task<bool> ShowColorRestorationPromptAsync()
    {
        if (XamlRoot is null || _colorPromptDialog is not null) return false;
        _hideTimer.Stop();
        var dialog = DialogKit.CreateConfirm(
            XamlRoot,
            "启用智能色彩还原？",
            "当前片源包含 HDR、帧彩或杜比增强色彩，但本次未能原生输出。开启后会尝试保留原始清晰度并还原色彩；若片源没有兼容基础层，则继续使用普通画质。",
            "开启并继续",
            "暂不开启",
            eyebrow: "COLOR · 色彩引擎",
            theme: ElementTheme.Dark,
            defaultPrimary: true);
        AutomationProperties.SetName(dialog, "启用智能色彩还原");
        _colorPromptDialog = dialog;
        try { return await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary; }
        finally
        {
            _colorPromptDialog = null;
            if (IsLoaded) ShowControls();
        }
    }

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated)
        {
            _hasLastScreenCursorPos = false;
            _hasHiddenCursorPos = false;
            _singleTapTimer.Stop();
            ProgressRow.CancelScrub();
            _musicSurface?.CancelSeekDrag();
            if (!_controlsVisible && !_compactLayout) _hideTimer.Stop();
            RestoreCursor();
        }
        else if (IsLoaded)
        {
            if (_controlsVisible) RestartHideTimerIfEligible();
            else if (!ViewModel.IsPlaying) ShowControls();
            else
            {
                _hasHiddenCursorPos = TryGetOwnedScreenCursor(out _hiddenCursorScreenPos);
                if (IsCursorInsidePlayerPage()) HideCursor();
                ArmHiddenWakeTimer();
            }
            RestorePlayerKeyboardFocus();
        }
    }

    private void BuildFlyouts()
    {
        foreach (var rate in Rates)
        {
            var item = new MenuFlyoutItem { Text = $"{rate:0.##}x", Tag = rate };
            item.Click += (_, _) =>
            {
                _ = ViewModel.ChooseRateAsync(rate);
                ShowOsd($"倍速 {rate:0.##}x");
            };
            RateFlyout.Items.Add(item);
        }
    }

    private void OnSnapshotUpdated(object? sender, PlayerSnapshot snapshot)
    {
        if (ViewModel.HasTextOverlay) ShowCaptionAt(snapshot.PositionPending ? (long)ViewModel.PositionMs : snapshot.TimeMs);
        if (ViewModel.IsMusicMode)
            _musicSurface?.UpdateClock(snapshot);
        else
        {
            DanmakuLayer.SetCastingSuspended(ViewModel.IsCasting);
            DanmakuLayer.SyncPlayback(snapshot, ViewModel.IsBuffering, snapshot.PositionPending);
            // Tier 1 zero-overhead passive harvesting: capture watched buckets directly from custom renderer RAM.
            if (_enhancedVideo is { } renderer && snapshot.State == VLCState.Playing && !snapshot.PositionPending && snapshot.LengthMs > 0)
                ViewModel.TryHarvestPassiveThumbnail(snapshot.TimeMs, snapshot.LengthMs, renderer.TryCaptureCurrentFrameBgra);
            // Swap-chain input can swallow the routed mouse event. Sample the owned pointer with the playback clock.
            if (_controlsVisible && !_compactLayout && !ProgressRow.IsScrubbing)
            {
                Windows.Foundation.Point? hit = !AnyFlyoutOpen() && TryGetClientDipCursor(out var pointer, requireForeground: false)
                    ? pointer : null;
                PlaybackHost.PointerFeedback.CheckPosition(hit);
                ProgressRow.SyncMousePreview(hit);
            }
        }
        if (ViewModel.ShowMediaInfo) UpdateMediaInfoDetails(snapshot);
    }

    private void UpdateMediaInfoDetails(PlayerSnapshot snapshot)
    {
        var rate = snapshot.Rate > 0 ? snapshot.Rate : ViewModel.Rate;
        var detail = $"倍速 {rate:0.##}x";
        if (!ViewModel.IsMusicMode)
        {
            var danmakuText = !_danmaku.Enabled ? "弹幕关闭"
                : DanmakuLayer.LoadedCount > 0 ? $"弹幕 {DanmakuLayer.ActiveCount}/{DanmakuLayer.LoadedCount}"
                : _danmakuLoad is not null ? "弹幕加载中" : "暂无弹幕";
            detail += $" · 比例 {ViewModel.AspectModeName} · {danmakuText}";
            if (ViewModel.AdaptiveTelemetrySummary is { Length: > 0 } adaptive)
                detail += "\n" + adaptive;
            if (ViewModel.CustomTelemetryProvider?.Invoke() is { Length: > 0 } renderer)
                detail += "\n" + renderer;
        }
        if (MediaInfoExtra.Text != detail) MediaInfoExtra.Text = detail;
    }

    private void OnSeekPerformed(object? sender, long targetMs)
    {
        if (ViewModel.HasTextOverlay) ShowCaptionAt(targetMs);
        DanmakuLayer.NotifySeek();
    }

    private void OnPlaybackStateChanged(object? sender, bool isPlaying)
    {
        DanmakuLayer.SetPlayingImmediate(isPlaying);
        UpdateCenterPlayVisibility();
        if (!isPlaying)
        {
            ProgressRow.NotifyPlaybackPaused();
            _hideTimer.Stop();
            RestoreCursor();
            if (!_controlsVisible)
            {
                _controlsVisible = true;
                SetChromeVisible(true);
            }
        }
        else if (_controlsVisible)
        {
            RestartHideTimerIfEligible();
        }
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        MotionService.PulseElement(PlayPauseButton, 0.88f);
        ViewModel.TogglePauseCommand.Execute(null);
        ShowControls();
    }

    private void OnCompactPlayPauseClick(object sender, RoutedEventArgs e)
    {
        ViewModel.TogglePauseCommand.Execute(null);
        ShowControls();
    }

    internal void SetCompactLayout(bool enabled)
    {
        if (_compactLayout == enabled) return;
        _compactLayout = enabled;
        PaintCaption(_subtitleStyle);
        _singleTapTimer.Stop();
        ProgressRow.CancelScrub();
        HideOsd();
        if (enabled)
        {
            MotionService.SetPlayerChromeVisible(ControlsLayer, TopChromeBar, BottomChromeBar, false);
            ControlsLayer.Visibility = Visibility.Collapsed;
            ControlsLayer.IsHitTestVisible = false;
        }
        else
        {
            CompactPlaybackControls.Visibility = Visibility.Collapsed;
        }
        _controlsVisible = false;
        ShowControls();
    }

    private void OnCenterPlayClick(object sender, RoutedEventArgs e)
    {
        MotionService.PulseElement(CenterPlayButton, 0.90f);
        ViewModel.TogglePauseCommand.Execute(null);
        ShowControls();
    }

    private void ShowOsd(string message)
    {
        if (_compactLayout || string.IsNullOrWhiteSpace(message)) return;
        OsdText.Text = message;
        OsdBadge.Opacity = 1;
        _osdTimer.Stop();
        _osdTimer.Start();
        MotionService.ShowOsdToast(OsdBadge);
    }

    private void HideOsd()
    {
        MotionService.HideOsdToast(OsdBadge);
    }

    private void OnQualityMenuOpening(object? sender, object args)
    {
        OnMenuFlyoutOpening(sender, args);
        QualityFlyout.Items.Clear();
        foreach (var quality in ViewModel.QualityOptions)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = !quality.IsSpecific && !quality.RequestsOriginal && quality==ViewModel.SelectedQuality &&
                    ViewModel.ResolvedQualityName is { Length:>0 } name && name!=quality.Name ? $"自动 · {name}" : quality.Name,
                Tag = quality, IsChecked = quality == ViewModel.SelectedQuality,
                IsEnabled = ViewModel.CanSelectQuality(quality)
            };
            item.Click += async (_, _) => await ViewModel.ChangeQualityAsync(quality);
            QualityFlyout.Items.Add(item);
        }
        if (ViewModel.IsBilibiliPlayback)
        {
            QualityFlyout.Items.Add(new MenuFlyoutSeparator());
            if (ViewModel.BiliAudioChoices is { Count:>0 } tracks)
            {
                var audio=new MenuFlyoutSubItem { Text="音质 · "+BilibiliPlayback.Label(tracks[0]) };
                var preferred=App.Services.BilibiliAccount.AudioPreference ?? "auto";
                foreach (var key in BilibiliPlayback.Audio.Where(option=>option=="auto" || tracks.Contains(option)))
                {
                    var option=new ToggleMenuFlyoutItem { Text=BilibiliPlayback.Label(key),
                        IsChecked=preferred==key || key=="auto" && !tracks.Contains(preferred) };
                    option.Click+=async (_,_)=>await ViewModel.ChangeBiliAudioAsync(key);
                    audio.Items.Add(option);
                }
                QualityFlyout.Items.Add(audio);
            }
            var account = new MenuFlyoutItem { Text = App.Services.BilibiliAccount.HasLogin
                ? "B 站账号与会员权益" : "登录 B 站，获取更多画质和音质" };
            account.Click += async (_, _) => await ShowBilibiliLoginAsync();
            QualityFlyout.Items.Add(account);
        }
    }

    private async Task ShowBilibiliLoginAsync()
    {
        if (XamlRoot is null || _bilibiliLoginDialog is not null) return;
        _hideTimer.Stop();
        using var dialog = new BilibiliLoginDialog(App.Services.BilibiliAccount, XamlRoot);
        _bilibiliLoginDialog = dialog;
        try
        {
            await DialogKit.ShowAsync(dialog);
            if (dialog.AccountChanged && IsLoaded) await ViewModel.RefreshBilibiliQualityAsync();
        }
        catch (Exception) { ViewModel.QualityMessage = "B 站账号面板无法打开，请重试。"; }
        finally
        {
            _bilibiliLoginDialog = null;
            if (IsLoaded) ShowControls();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (IsLoaded && e.PropertyName == nameof(PlayerViewModel.QualityMessage) && !ViewModel.IsMusicMode)
        {
            var notice = ViewModel.QualityMessage;
            if (!string.IsNullOrWhiteSpace(notice))
            {
                // Keep the seek track stationary when the notice comes and goes.
                ShowPlaybackToast(notice, positive: false);
                ToolTipService.SetToolTip(PlaybackOptionsButton, notice);
            }
            else
            {
                _adaptiveToastTimer.Stop();
                HideAdaptiveToast();
                ToolTipService.SetToolTip(PlaybackOptionsButton, "更多播放选项");
            }
        }
        if (PlaylistFlyout.IsOpen && e.PropertyName is nameof(PlayerViewModel.SelectedLine) or nameof(PlayerViewModel.SelectedEpisode) or nameof(PlayerViewModel.PlaylistOrder))
            UpdatePlaylist(followCurrent: true);
        if (e.PropertyName == nameof(PlayerViewModel.ShowMediaInfo) && ViewModel.ShowMediaInfo)
            UpdateMediaInfoDetails(ViewModel.Service.LastSnapshot);
        if (e.PropertyName == nameof(PlayerViewModel.IsMusicMode)) SyncMusicStage();
        if (_compactLayout && (ViewModel.IsMusicMode || ViewModel.IsCasting))
            ViewModel.CompactOverlayCommand.Execute(null);
        if (e.PropertyName == nameof(PlayerViewModel.RequiredLoginProvider) && ViewModel.RequiredLoginProvider is not null && IsLoaded)
            _ = ShowCloudLoginAsync();
        if (ViewModel.IsMusicMode) return;
        if (e.PropertyName is nameof(PlayerViewModel.IsRealtimeSubtitleActive) or nameof(PlayerViewModel.SubtitleDelayMs)
            or nameof(PlayerViewModel.SubtitleSpeed) or nameof(PlayerViewModel.HasTextOverlay) or nameof(PlayerViewModel.HasLiveCaption))
        {
            UpdateSubtitleIndicator();
            ShowCaptionAt((long)ViewModel.PositionMs);
        }
        if (e.PropertyName is nameof(PlayerViewModel.IsPlaying) or nameof(PlayerViewModel.IsBuffering)
            or nameof(PlayerViewModel.HasMedia) or nameof(PlayerViewModel.ShowStatusPanel))
        {
            UpdateCenterPlayVisibility();
            if (e.PropertyName == nameof(PlayerViewModel.IsPlaying) && IsLoaded)
            {
                if (ViewModel.IsPlaying)
                {
                    if (_controlsVisible && !_hideTimer.IsRunning)
                        RestartHideTimerIfEligible();
                }
                else if (IsPlayerWindowForeground())
                {
                    _hideTimer.Stop();
                    RestoreCursor();
                    if (!_controlsVisible)
                    {
                        _controlsVisible = true;
                        SetChromeVisible(true);
                    }
                }
            }
            if (e.PropertyName == nameof(PlayerViewModel.ShowStatusPanel) && ViewModel.ShowStatusPanel && IsLoaded && IsPlayerWindowForeground())
                ShowControls();
        }
        if (e.PropertyName is nameof(PlayerViewModel.IsAiSubtitleBusy) or nameof(PlayerViewModel.HasLiveCaption))
            SyncAnimatedOverlays();
    }

    private void SyncAnimatedOverlays()
    {
        var showAi = ViewModel.IsAiSubtitleBusy;
        if (showAi != _aiBannerVisible)
        {
            _aiBannerVisible = showAi;
            if (!showAi) RestartHideTimerIfEligible();
            MotionService.SetFloatingVisible(AiSubtitleBanner, showAi, offsetY: -10, hiddenScale: 0.94f);
        }
        var showLive = ViewModel.HasLiveCaption;
        if (showLive != _liveCaptionVisible)
        {
            _liveCaptionVisible = showLive;
            MotionService.SetFloatingVisible(LiveSubtitleOverlay, showLive, offsetY: 10, hiddenScale: 0.96f);
        }
    }

    private bool _updatingPlaylist;
    private bool _playlistReversed;
    private IReadOnlyList<Episode> _playlistRows = [];
    private const int PlaylistBlockSize = 50;

    private void OnPlaylistOpening(object? sender, object args)
    {
        OnMenuFlyoutOpening(sender, args);
        PlaylistSourceMenu.Items.Clear();
        foreach (var source in ViewModel.KnownSources)
        {
            var choice = new MenuFlyoutItem { Text = source.Site.Name };
            choice.Click += async (_, _) =>
            {
                PlaylistFlyout.Hide();
                await ViewModel.SwitchKnownSourceAsync(source);
            };
            PlaylistSourceMenu.Items.Add(choice);
        }
        PlaylistSource.Visibility = PlaylistSourceMenu.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _updatingPlaylist = true;
        PlaylistQuery.Text = "";
        _updatingPlaylist = false;
        UpdatePlaylist(followCurrent: true);
    }

    private void OnPlaylistOpened(object? sender, object args)
    {
        // Opening can run before WinUI attaches the presenter.
        SizePlaylist(ActualWidth);
        if (PlaylistEpisodes.SelectedItem is Episode playing)
            PlaylistEpisodes.ScrollIntoView(playing, ScrollIntoViewAlignment.Leading);
    }

    private void OnPlaylistClosed(object? sender, object args)
    {
        _playlistRows = [];
        PlaylistEpisodes.ItemsSource = null;
        OnMenuFlyoutClosed(sender, args);
    }

    private void OnPlaylistFilter(object sender, TextChangedEventArgs args)
    {
        if (!_updatingPlaylist && PlaylistFlyout?.IsOpen == true) UpdatePlaylist(followCurrent: string.IsNullOrWhiteSpace(PlaylistQuery.Text));
    }

    private void OnPlaylistKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || PlaylistEpisodes.Items.Count == 0) return;
        e.Handled = true;
        if (PlaylistEpisodes.Items[0] is Episode episode) PlayFromPlaylist(episode);
    }

    private async void OnPlaylistOrder(object sender,RoutedEventArgs e)
    {
        if (ViewModel.OrderTarget is not { } target) return;
        PlaylistFlyout.Hide();
        try
        {
            if (await EpisodeOrderDialog.ShowAsync(this,target,()=>IsLoaded && ReferenceEquals(ViewModel.OrderTarget,target)))
            {
                _playlistReversed=false;
                PlaylistSort.Content="倒序";
                ShowOsd("已保存分集顺序");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"分集重排失败 {ex.GetType().Name}");
            if (IsLoaded) ShowOsd(ex is InvalidDataException ? ex.Message : "暂时无法保存选集顺序");
        }
    }

    private void OnPlaylistSort(object sender, RoutedEventArgs e)
    {
        _playlistReversed = !_playlistReversed;
        PlaylistSort.Content = _playlistReversed ? "正序" : "倒序";
        UpdatePlaylist(followCurrent: false);
    }

    private void OnPlaylistItem(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Episode episode) PlayFromPlaylist(episode);
    }

    private void PlayFromPlaylist(Episode episode)
    {
        if (ViewModel.SelectedLine?.Episodes.Contains(episode) != true) return;
        PlaylistFlyout.Hide();
        ViewModel.SelectedEpisode = episode;
    }

    private void SizePlaylist(double viewportWidth)
    {
        // Only the outer presenter requests a width. A constrained popup (or a resize
        // during filtering) must be able to reflow all star columns and its list together.
        var rootWidth = Math.Min(ActualWidth, XamlRoot?.Size.Width ?? ActualWidth);
        var rootHeight = Math.Min(ActualHeight, XamlRoot?.Size.Height ?? ActualHeight);
        PlayerPlaylistPanel.MaxHeight = Math.Max(0, rootHeight - 48);
        for (var parent = VisualTreeHelper.GetParent(PlayerPlaylistPanel); parent != null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not FlyoutPresenter host) continue;
            var frame = host.Padding.Left + host.Padding.Right + host.BorderThickness.Left + host.BorderThickness.Right;
            var contentWidth = Math.Clamp(viewportWidth * .29, 320, PlayerPlaylistPanel.MaxWidth);
            host.Width = Math.Max(0, Math.Min(contentWidth + frame, rootWidth - 18));
            break;
        }
    }

    private void UpdatePlaylist(bool followCurrent)
    {
        if (_updatingPlaylist || !IsLoaded) return;
        _updatingPlaylist = true;
        try
        {
            var line = ViewModel.SelectedLine;
            var tools = line is { Episodes.Count: >= 6 } || ViewModel.OrderTarget!=null;
            PlaylistOrderButton.Visibility=ViewModel.OrderTarget==null ? Visibility.Collapsed : Visibility.Visible;
            if (!tools) PlaylistQuery.Text = "";
            _playlistRows = EpisodeCollection.Filter(ViewModel.PlaylistOrder?.Rows ?? line?.Episodes ?? [],PlaylistQuery.Text,_playlistReversed);
            SizePlaylist(ActualWidth);
            PlaylistLineChoice.Visibility = ViewModel.Lines.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            var showSources = ViewModel.Lines.Count > 1 || PlaylistSource.Visibility == Visibility.Visible;
            PlaylistSourceRow.Visibility = showSources ? Visibility.Visible : Visibility.Collapsed;
            PlaylistTools.Visibility = tools ? Visibility.Visible : Visibility.Collapsed;
            var rangeCount = (_playlistRows.Count + PlaylistBlockSize - 1) / PlaylistBlockSize;
            var longLine = line is { Episodes.Count: > PlaylistBlockSize };
            PlaylistRangeSlot.Visibility = longLine ? Visibility.Visible : Visibility.Collapsed;
            PlaylistRange.Visibility = rangeCount > 1 ? Visibility.Visible : Visibility.Collapsed;
            PlaylistMatches.Text = rangeCount <= 1 ? $"匹配 {_playlistRows.Count} 集" : "";
            PlaylistEmpty.Visibility = rangeCount == 0 ? Visibility.Visible : Visibility.Collapsed;
            var listHeight = Math.Clamp(ActualHeight - 210 - (tools ? 56 : 0)
                - (longLine ? 54 : 0) - (showSources ? 54 : 0), 86, 446);
            PlaylistListSlot.Height = tools ? Math.Min(listHeight, line!.Episodes.Count * 46 * Math.Max(1, AppTypography.Scale)) : double.NaN;
            PlaylistEpisodes.MaxHeight = listHeight;
            var current = 0;
            if (followCurrent && ViewModel.SelectedEpisode is { } episode)
                for (var i = 0; i < _playlistRows.Count; i++)
                    if (ReferenceEquals(_playlistRows[i], episode)) { current = i / PlaylistBlockSize; break; }
            PlaylistRange.ItemsSource = rangeCount > 1 ? Enumerable.Range(0, rangeCount).Select(i =>
            {
                var start = i * PlaylistBlockSize;
                var last = Math.Min(start + PlaylistBlockSize, _playlistRows.Count);
                return _playlistReversed ? $"{_playlistRows.Count - start} – {_playlistRows.Count - last + 1}" : $"{start + 1} – {last}";
            }).ToArray() : Array.Empty<string>();
            PlaylistRange.SelectedIndex = rangeCount > 1 ? current : -1;
            ShowPlaylistRange(current, followCurrent);
        }
        finally { _updatingPlaylist = false; }
    }

    private void ShowPlaylistRange(int index, bool followCurrent)
    {
        var episodes = _playlistRows.Skip(index * PlaylistBlockSize).Take(PlaylistBlockSize).ToArray();
        PlaylistEpisodes.ItemsSource = episodes;
        var selected = ViewModel.SelectedEpisode is { } current && episodes.Contains(current) ? current : null;
        PlaylistEpisodes.SelectedItem = selected;
        if (episodes.Length == 0) return;
        var anchor = followCurrent && selected is not null ? selected : episodes[0];
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && PlaylistFlyout.IsOpen && PlaylistEpisodes.Items.Contains(anchor))
                PlaylistEpisodes.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        });
    }

    private async void OnOpenMagnetClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        await PlaybackHost.OpenMagnetDialogAsync();
    }

    private async void OnOpenLocalFilesClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        await OpenLocalFilesInteractiveAsync();
    }

    private async Task OpenLocalFilesInteractiveAsync()
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(PlaybackHost.AppWindow.Id);
            foreach (var ext in LocalMediaService.Extensions) picker.FileTypeFilter.Add(ext);
            picker.FileTypeFilter.Add(".m3u8");
            picker.FileTypeFilter.Add(".m3u");
            var picked = await picker.PickMultipleFilesAsync();
            if (picked is not { Count: > 0 }) return;
            var paths = picked.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            if (paths.Length > 0) App.OpenLocal(paths);
        }
        catch (Exception ex) { ViewModel.QualityMessage = "打开本地文件失败：" + ex.Message; }
    }

    private void OnPlayerDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "拖放以播放媒体 / 加载字幕或弹幕";
        e.DragUIOverride.IsCaptionVisible = true;
    }

    private async void OnPlayerDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var mediaPaths = new List<string>();
            string? subtitlePath = null;
            string? danmakuPath = null;
            foreach (var item in items)
            {
                if (item is not Windows.Storage.StorageFile file || string.IsNullOrWhiteSpace(file.Path)) continue;
                var ext = Path.GetExtension(file.Path);
                if (LocalMediaService.IsLocalLaunchMedia(file.Path))
                    mediaPaths.Add(file.Path);
                else if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".ssa", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".lrc", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".bcc", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".sub", StringComparison.OrdinalIgnoreCase))
                    subtitlePath ??= file.Path;
                else if (ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                    danmakuPath ??= file.Path;
            }

            if (mediaPaths.Count > 0)
            {
                App.OpenLocal(mediaPaths);
                ShowOsd($"正在打开 {mediaPaths.Count} 个本地媒体");
            }
            if (!string.IsNullOrWhiteSpace(subtitlePath))
            {
                if (await ViewModel.AddSubtitleAsync(new Uri(subtitlePath)))
                    ShowOsd($"已加载字幕：{Path.GetFileName(subtitlePath)}");
                else
                    ViewModel.QualityMessage = "无法加载拖放的字幕文件。";
            }
            if (!string.IsNullOrWhiteSpace(danmakuPath))
                await LoadLocalDanmakuFileAsync(danmakuPath);
        }
        catch (Exception ex) { ViewModel.QualityMessage = "拖放加载失败：" + ex.Message; }
    }

    private async Task LoadLocalDanmakuFileAsync(string filePath)
    {
        var revision = _danmakuEpisodeRevision;
        if (!_danmakuPrefsLoaded) await ReadDanmakuPreferencesAsync();
        if (!IsLoaded || revision != _danmakuEpisodeRevision) return;
        var chosen = new Uri(filePath);
        _localDanmakuOverride = chosen;
        _manualDanDanPlayEpisodeId = null;
        _danmaku = _danmaku with { Enabled = true };
        await PersistDanmakuPreferencesAsync();
        if (!IsLoaded || revision != _danmakuEpisodeRevision) return;
        UpdateDanmakuToggle();
        await ReloadDanmakuAsync(false);
        if (IsLoaded && _localDanmakuOverride == chosen && _rawComments.Length > 0)
            ShowOsd($"已加载本地弹幕：{Path.GetFileName(filePath)}");
    }

    private async void OnOpenMainAppClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        await App.Window.LaunchMainAppFromPlayerOnlyAsync();
    }

    private async void OnOpenPlayerOnlySettingsClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        if (XamlRoot is not { } root) return;
        _hideTimer.Stop();
        try
        {
            var db = App.Services.Database;
            var hwSwitch = new ToggleSwitch { Header = "硬件解码加速", IsOn = !string.Equals(await db.GetSettingAsync("playback.hardware"), "false", StringComparison.OrdinalIgnoreCase) };
            var resumeSwitch = new ToggleSwitch { Header = "记住播放进度并自动续播", IsOn = !string.Equals(await db.GetSettingAsync("playback.resume"), "false", StringComparison.OrdinalIgnoreCase) };
            var autoNextSwitch = new ToggleSwitch { Header = "剧集/同目录自动连播下一集", IsOn = !string.Equals(await db.GetSettingAsync("playback.autoNext"), "false", StringComparison.OrdinalIgnoreCase) };
            var nativeHdrSwitch = new ToggleSwitch { Header = "原生 HDR / 杜比色彩输出", IsOn = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.NativeAdvancedColorKey, CancellationToken.None) };
            var colorRestoreSwitch = new ToggleSwitch { Header = "智能色彩还原（SDR 自动色调映射）", IsOn = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.ColorRestorationKey, CancellationToken.None) };
            var claritySwitch = new ToggleSwitch { Header = "清晰度增强（1080P 及以下）", IsOn = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.ClarityEnhancementKey, CancellationToken.None) };
            var prefetchSwitch = new ToggleSwitch { Header = "智能预读加速", IsOn = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.SmartPrefetchKey, CancellationToken.None) };
            var adaptiveSwitch = new ToggleSwitch { Header = "智能自适应画质", IsOn = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.AdaptiveQualityKey, CancellationToken.None) };

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(hwSwitch);
            panel.Children.Add(resumeSwitch);
            panel.Children.Add(autoNextSwitch);
            panel.Children.Add(nativeHdrSwitch);
            panel.Children.Add(colorRestoreSwitch);
            panel.Children.Add(claritySwitch);
            panel.Children.Add(prefetchSwitch);
            panel.Children.Add(adaptiveSwitch);

            var dialog = DialogKit.Configure(new ContentDialog
            {
                Title = DialogKit.BuildHeader("播放器偏好设置", "PLAYER · 本地播放配置"),
                Content = panel,
                PrimaryButtonText = "保存并应用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            }, root, ElementTheme.Dark, maxWidth: 460);

            if (await DialogKit.ShowAsync(dialog) != ContentDialogResult.Primary) return;

            var prevClarity = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.ClarityEnhancementKey, CancellationToken.None);
            var prevRestore = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.ColorRestorationKey, CancellationToken.None);
            var prevHdr = await PlaybackFeatures.IsEnabledAsync(db, PlaybackFeatures.NativeAdvancedColorKey, CancellationToken.None);
            var prevHw = !string.Equals(await db.GetSettingAsync("playback.hardware"), "false", StringComparison.OrdinalIgnoreCase);

            await db.SetSettingsAsync([
                ("playback.hardware", hwSwitch.IsOn ? "true" : "false"),
                ("playback.resume", resumeSwitch.IsOn ? "true" : "false"),
                ("playback.autoNext", autoNextSwitch.IsOn ? "true" : "false"),
                (PlaybackFeatures.NativeAdvancedColorKey, nativeHdrSwitch.IsOn ? "true" : "false"),
                (PlaybackFeatures.ColorRestorationKey, colorRestoreSwitch.IsOn ? "true" : "false"),
                (PlaybackFeatures.ClarityEnhancementKey, claritySwitch.IsOn ? "true" : "false"),
                (PlaybackFeatures.SmartPrefetchKey, prefetchSwitch.IsOn ? "true" : "false"),
                (PlaybackFeatures.AdaptiveQualityKey, adaptiveSwitch.IsOn ? "true" : "false")
            ], CancellationToken.None);

            if (claritySwitch.IsOn != prevClarity)
                await ViewModel.SetClarityEnhancementAsync(claritySwitch.IsOn);
            if (prevHw != hwSwitch.IsOn || prevRestore != colorRestoreSwitch.IsOn || prevHdr != nativeHdrSwitch.IsOn)
            {
                var resume = ViewModel.GetResumeRequest();
                if (resume is not null) await ViewModel.LoadAsync(resume);
            }
            ShowOsd("播放器设置已保存");
        }
        catch (Exception ex) { ViewModel.QualityMessage = "保存播放器设置失败：" + ex.Message; }
        finally { if (IsLoaded) ShowControls(); }
    }

    private void OnPlaybackOptionsOpening(object? sender, object e)
    {
        OnMenuFlyoutOpening(sender, e);
        var player = ViewModel.Service.LastSnapshot;
        BuildTracks(AudioTracks, ViewModel.AudioTracks, player.AudioTrack, id => _ = ViewModel.SelectTrackAsync(false, id));
        var selectedCloud = ViewModel.SelectedCloudSubtitle;
        var cloudTracks = ViewModel.CloudSubtitleTracks;
        var sidecars = ViewModel.Sidecars;
        BuildTracks(SubtitleTracks, ViewModel.SubtitleTracks, player.SubtitleTrack, id => _ = ViewModel.SelectTrackAsync(true, id),
            selectedCloud is not null || ViewModel.SelectedSidecar != null, cloudTracks.Count > 0 || sidecars.Count>0);
        BuildSidecars(sidecars);
        if (cloudTracks.Count > 0)
        {
            SubtitleTracks.Items.Add(new MenuFlyoutSeparator());
            foreach (var track in cloudTracks)
            {
                var item = new ToggleMenuFlyoutItem { Text = track.Name, IsChecked = track == selectedCloud };
                item.Click += async (_, _) => await ViewModel.SelectCloudSubtitleAsync(track);
                SubtitleTracks.Items.Add(item);
            }
        }

        // Aspect ratio menu
        AspectRatioMenu.Items.Clear();
        for (var i = 0; i < PlayerViewModel.AspectModeNames.Length; i++)
        {
            var index = i;
            var modeItem = new ToggleMenuFlyoutItem
            {
                Text = PlayerViewModel.AspectModeNames[i],
                IsChecked = ViewModel.AspectModeIndex == i
            };
            modeItem.Click += (_, _) =>
            {
                ViewModel.SetAspectMode(index);
                ShowOsd($"画面比例：{ViewModel.AspectModeName}");
            };
            AspectRatioMenu.Items.Add(modeItem);
        }

        // Keep the menu compact even at the minimum window width and large text sizes.
        ColorEnhancementMenu.Items.Clear();
        var hardwareItem = new ToggleMenuFlyoutItem
        {
            Text = "优先硬件解码",
            IsChecked = PlaybackFeatures.IsEnabled(App.Services.Database, PlaybackFeatures.HardwareKey),
            IsEnabled = ViewModel.CanChooseDecoder
        };
        ToolTipService.SetToolTip(hardwareItem, "关闭后使用软件解码。遇到不支持的格式时会自动回退。");
        hardwareItem.Click += async (_, _) =>
        {
            if (await ViewModel.SetHardwareDecodingAsync(hardwareItem.IsChecked) is { } message && IsLoaded)
                ShowOsd(message);
        };
        ColorEnhancementMenu.Items.Add(hardwareItem);
        ColorEnhancementMenu.Items.Add(new MenuFlyoutSeparator());
        ColorEnhancementMenu.Items.Add(new MenuFlyoutItem { Text = $"当前渲染 · {ViewModel.RendererName}", IsEnabled = false });
        var colorRestoreOn = PlaybackFeatures.IsEnabled(App.Services.Database, PlaybackFeatures.ColorRestorationKey);
        var colorRestoreItem = new ToggleMenuFlyoutItem { Text = "智能色彩还原", IsChecked = colorRestoreOn };
        colorRestoreItem.Click += async (_, _) =>
        {
            var enabled = await ViewModel.ToggleColorRestorationAsync();
            ShowOsd(enabled ? "智能色彩还原：开启" : "智能色彩还原：关闭");
        };
        var clarityOn = PlaybackFeatures.IsEnabled(App.Services.Database, PlaybackFeatures.ClarityEnhancementKey);
        var clarityItem = new ToggleMenuFlyoutItem { Text = "清晰度增强（1080P 及以下）", IsChecked = clarityOn };
        clarityItem.Click += async (_, _) =>
        {
            var enabled = await ViewModel.ToggleClarityEnhancementAsync();
            ShowOsd(enabled ? ViewModel.ClarityAboveLimit ? "已开启，当前视频超过 1080P" : "已开启清晰度增强"
                : "已关闭清晰度增强");
        };
        var nativeColorOn = PlaybackFeatures.IsEnabled(App.Services.Database, PlaybackFeatures.NativeAdvancedColorKey);
        var nativeColorItem = new ToggleMenuFlyoutItem { Text = "原生 HDR 与杜比色彩", IsChecked = nativeColorOn };
        nativeColorItem.Click += async (_, _) =>
        {
            var enabled = await ViewModel.ToggleNativeAdvancedColorAsync();
            ShowOsd(enabled ? "原生 HDR 与杜比色彩：开启" : "原生 HDR 与杜比色彩：关闭");
        };
        ColorEnhancementMenu.Items.Add(colorRestoreItem);
        ColorEnhancementMenu.Items.Add(clarityItem);
        ColorEnhancementMenu.Items.Add(nativeColorItem);

        // Subtitle & Audio sync delay menu
        SyncDelayMenu.Items.Clear();
        var subEarlier = new MenuFlyoutItem { Text = $"字幕提前 0.5 秒（当前 {ViewModel.SubtitleDelayMs / 1000.0:+0.###;-0.###;0}s）" };
        subEarlier.Click += (_, _) => { ViewModel.AdjustSubtitleDelay(-500); ShowOsd($"字幕延迟 {ViewModel.SubtitleDelayMs / 1000.0:+0.###;-0.###;0}s"); };
        var subLater = new MenuFlyoutItem { Text = "字幕延后 0.5 秒" };
        subLater.Click += (_, _) => { ViewModel.AdjustSubtitleDelay(500); ShowOsd($"字幕延迟 {ViewModel.SubtitleDelayMs / 1000.0:+0.###;-0.###;0}s"); };
        var subReset = new MenuFlyoutItem { Text = "重置字幕延迟", IsEnabled = ViewModel.SubtitleDelayMs != 0 };
        subReset.Click += (_, _) => { ViewModel.ResetSubtitleDelay(); ShowOsd("字幕延迟已重置"); };
        var audEarlier = new MenuFlyoutItem { Text = $"音频提前 0.1 秒（当前 {ViewModel.AudioDelayMs:+0;-0;0} 毫秒）" };
        audEarlier.Click += (_, _) => AdjustAudioSync(-100);
        var audLater = new MenuFlyoutItem { Text = "音频延后 0.1 秒" };
        audLater.Click += (_, _) => AdjustAudioSync(100);
        var audFineEarlier = new MenuFlyoutItem { Text = "音频提前 20 毫秒" };
        var audFineLater = new MenuFlyoutItem { Text = "音频延后 20 毫秒" };
        audFineEarlier.Click += (_, _) => AdjustAudioSync(-20);
        audFineLater.Click += (_, _) => AdjustAudioSync(20);
        var audReset = new MenuFlyoutItem { Text = "重置音频延迟", IsEnabled = ViewModel.AudioDelayMs != 0 };
        audReset.Click += (_, _) => { ViewModel.ResetAudioDelay(); ShowOsd("音频延迟已重置"); };
        foreach (var item in new[] { audEarlier, audLater, audFineEarlier, audFineLater, audReset })
            item.IsEnabled &= !ViewModel.IsCasting;
        SyncDelayMenu.Items.Add(subEarlier);
        SyncDelayMenu.Items.Add(subLater);
        SyncDelayMenu.Items.Add(subReset);
        SyncDelayMenu.Items.Add(new MenuFlyoutSeparator());
        SyncDelayMenu.Items.Add(audEarlier);
        SyncDelayMenu.Items.Add(audLater);
        SyncDelayMenu.Items.Add(audFineEarlier);
        SyncDelayMenu.Items.Add(audFineLater);
        SyncDelayMenu.Items.Add(audReset);

        PreventSleepItem.IsChecked = ViewModel.PreventSleepWhilePlaying;
        LoopEpisodeItem.IsChecked = ViewModel.LoopCurrentEpisode;
        MediaInfoToggleItem.IsChecked = ViewModel.ShowMediaInfo;
        RealtimeSubtitleToggleItem.IsChecked = ViewModel.IsRealtimeSubtitleActive;
        var playerOnlyVis = App.PlayerOnly ? Visibility.Visible : Visibility.Collapsed;
        PlayerOnlySeparator.Visibility = playerOnlyVis;
        PlayerOnlySettingsItem.Visibility = playerOnlyVis;
        OpenMainAppItem.Visibility = playerOnlyVis;
    }

    private void AdjustAudioSync(long deltaMs)
    {
        ViewModel.AdjustAudioDelay(deltaMs);
        ShowOsd($"音频延迟 {ViewModel.AudioDelayMs:+0;-0;0} 毫秒");
    }

    private void UpdateSubtitleIndicator()
    {
        if (SubtitleActiveIndicator is null) return;
        var active = ViewModel.HasTextOverlay || ViewModel.IsRealtimeSubtitleActive || ViewModel.SubtitleDelayMs != 0 || Math.Abs(ViewModel.SubtitleSpeed - 1.0) > 0.001;
        SubtitleActiveIndicator.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSubtitleSettingsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLivePlayback) { ShowLiveSubtitleMenu(sender as FrameworkElement ?? SubtitleSettingsButton); return; }
        PlaybackOptionsFlyout.Hide();
        var anchor = sender is MenuFlyoutItem ? PlaybackOptionsButton : sender as FrameworkElement ?? SubtitleSettingsButton;
        _ = OpenSubtitleSettingsAsync(anchor);
    }

    private async void OnAiGenerateSubtitleClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        if (!await EnsureBailianConfiguredAsync()) return;
        ShowOsd("开始 AI 字幕生成…");
        await ViewModel.GenerateAiSubtitleAsync(translateAfter: false);
    }

    private async void OnAiGenerateAndTranslateClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        if (!await EnsureBailianConfiguredAsync()) return;
        ShowOsd("开始 AI 生成并翻译字幕…");
        await ViewModel.GenerateAiSubtitleAsync(translateAfter: true);
    }

    private async void OnAiTranslateSubtitleClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        if (!await EnsureBailianConfiguredAsync()) return;
        string? filePath = ViewModel.ActiveExternalSubtitlePath ?? ViewModel.LastGeneratedAiSubtitlePath;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(PlaybackHost.AppWindow.Id);
            foreach (var ext in new[] { ".srt", ".vtt", ".ass", ".ssa", ".lrc", ".json", ".bcc" }) picker.FileTypeFilter.Add(ext);
            var picked = await picker.PickSingleFileAsync();
            if (picked is null) return;
            filePath = picked.Path;
        }
        ShowOsd("开始 AI 字幕翻译…");
        await ViewModel.TranslateSubtitleAsync(filePath);
    }

    private async void OnRealtimeSubtitleToggleClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsLivePlayback) { await ChangeLiveCaptionAsync(false); return; }
        PlaybackOptionsFlyout.Hide();
        if (!ViewModel.IsRealtimeSubtitleActive && !await EnsureBailianConfiguredAsync()) return;
        await ViewModel.ToggleRealtimeSubtitleAsync();
        ShowOsd(ViewModel.IsRealtimeSubtitleActive ? "实时字幕已开启" : "实时字幕已关闭");
    }

    private async Task<bool> EnsureBailianConfiguredAsync()
    {
        var config = await App.Services.BailianSubtitle.GetConfigAsync();
        if (config.HasApiKey) return true;
        if (XamlRoot is null) return false;
        _hideTimer.Stop();
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("需要配置阿里云百炼 API Key", "AI · 字幕与翻译"),
            Content = new TextBlock
            {
                Text = "AI 自动生成字幕、字幕翻译和实时字幕依赖阿里云百炼平台密钥。\n点击下方按钮可前往设置页面一键跳转百炼平台生成并填入密钥。",
                Style = (Style)Application.Current.Resources["BodyText"],
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 22
            },
            PrimaryButtonText = "前往设置配置",
            SecondaryButtonText = "直接打开百炼平台",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary
        }, XamlRoot, ElementTheme.Dark, maxWidth: 480);
        try
        {
            var result = await DialogKit.ShowAsync(dialog);
            if (result == ContentDialogResult.Primary)
            {
                if (!App.PlayerOnly) App.Window.OpenAiSettings();
                else return await ShowInlineBailianConfigDialogAsync();
            }
            else if (result == ContentDialogResult.Secondary)
            {
                await Windows.System.Launcher.LaunchUriAsync(new Uri(AiSubtitleModels.BailianApiKeyConsoleUrl));
            }
        }
        finally { if (IsLoaded) ShowControls(); }
        return false;
    }

    private async Task<bool> ShowInlineBailianConfigDialogAsync()
    {
        if (XamlRoot is not { } root) return false;
        var cfg = await App.Services.BailianSubtitle.GetConfigAsync();
        var keyBox = new PasswordBox
        {
            Header = "阿里云百炼 (DashScope) API Key",
            PlaceholderText = cfg.HasApiKey ? "已保存密钥（留空保留原密钥）" : "sk-…",
            Password = string.Empty
        };
        var asrBox = new ComboBox
        {
            Header = "语音识别模型",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "qwen3-asr-flash-filetrans（高精度）", "paraformer-v2（极速）" },
            SelectedIndex = cfg.AsrModel == AiSubtitleModels.ParaformerV2 ? 1 : 0
        };
        var mtBox = new ComboBox
        {
            Header = "字幕翻译模型",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "qwen-mt-flash（轻快）", "qwen-mt-plus（高质）" },
            SelectedIndex = cfg.MtModel == AiSubtitleModels.QwenMtPlus ? 1 : 0
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(keyBox);
        panel.Children.Add(asrBox);
        panel.Children.Add(mtBox);

        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("AI 智能字幕配置", "AI · 阿里云百炼密钥与模型"),
            Content = panel,
            PrimaryButtonText = "保存并应用",
            SecondaryButtonText = "前往百炼获取密钥",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        }, root, ElementTheme.Dark, maxWidth: 460);

        var res = await DialogKit.ShowAsync(dialog);
        if (res == ContentDialogResult.Secondary)
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(AiSubtitleModels.BailianApiKeyConsoleUrl));
            return false;
        }
        if (res != ContentDialogResult.Primary) return false;

        var db = App.Services.Database;
        await db.SetSettingsAsync([
            (AiSubtitleModels.SettingAsrModel, asrBox.SelectedIndex == 1 ? AiSubtitleModels.ParaformerV2 : AiSubtitleModels.Qwen3AsrFlashFiletrans),
            (AiSubtitleModels.SettingMtModel, mtBox.SelectedIndex == 1 ? AiSubtitleModels.QwenMtPlus : AiSubtitleModels.QwenMtFlash)
        ], CancellationToken.None);

        var rawKey = keyBox.Password.Trim();
        if (!string.IsNullOrEmpty(rawKey))
        {
            await App.Services.BailianSubtitle.SaveApiKeyAsync(rawKey);
            ShowOsd("百炼 API Key 与模型设置已保存");
            return true;
        }
        return cfg.HasApiKey;
    }

    private async Task OpenSubtitleSettingsAsync(FrameworkElement target)
    {
        if (_subtitleFlyout is not null)
        {
            _subtitleFlyout.Hide();
            return;
        }
        _hideTimer.Stop();
        try
        {
            var aiConfig = await App.Services.BailianSubtitle.GetConfigAsync();
            if (!IsLoaded) return;

            var root = new StackPanel { Width = Math.Clamp(ActualWidth-72,250,372), Spacing = 10 };

            // --- 1. 字幕时间轴微调（前移 / 后移 / 字幕速度）---
            var timing = new StackPanel { Spacing=8 };

            var delayLabel = new TextBlock { Text = FormatDelayLabel(ViewModel.SubtitleDelayMs) };
            var delayBox = new NumberBox
            {
                Header = "字幕偏移（秒，负数前移 / 正数后移）",
                Minimum = -60, Maximum = 60, SmallChange = 0.1, LargeChange = 1.0,
                Value = ViewModel.SubtitleDelayMs / 1000.0,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
            };

            Button MakeShiftBtn(string text, long deltaMs)
            {
                var btn = new Button { Content = text, Padding = new Thickness(8, 4, 8, 4), MinWidth = 0, MinHeight = 32 };
                btn.Click += (_, _) =>
                {
                    ViewModel.AdjustSubtitleDelay(deltaMs);
                    delayBox.Value = ViewModel.SubtitleDelayMs / 1000.0;
                    delayLabel.Text = FormatDelayLabel(ViewModel.SubtitleDelayMs);
                    ShowOsd($"字幕{(ViewModel.SubtitleDelayMs < 0 ? "前移" : "后移")} {Math.Abs(ViewModel.SubtitleDelayMs) / 1000.0:0.###}s");
                };
                return btn;
            }

            var shiftRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    MakeShiftBtn("-2s", -2000),
                    MakeShiftBtn("-0.5s", -500),
                    MakeShiftBtn("-0.1s", -100),
                    MakeShiftBtn("+0.1s", 100),
                    MakeShiftBtn("+0.5s", 500),
                    MakeShiftBtn("+2s", 2000)
                }
            };

            delayBox.ValueChanged += (_, args) =>
            {
                if (!double.IsFinite(args.NewValue)) return;
                var ms = (long)Math.Round(args.NewValue * 1000.0);
                if (ms == ViewModel.SubtitleDelayMs) return;
                ViewModel.SetSubtitleDelay(ms);
                delayLabel.Text = FormatDelayLabel(ViewModel.SubtitleDelayMs);
            };

            // 字幕速度 (0.80x ~ 1.25x)
            var speedLabel = new TextBlock { Text = $"字幕速度 {ViewModel.SubtitleSpeed:0.00#}×" };
            var speedSlider = new Slider
            {
                Minimum = 80, Maximum = 125, StepFrequency = .1,
                Value = ViewModel.SubtitleSpeed * 100
            };

            Button MakeSpeedPreset(string text, double spd)
            {
                var btn = new Button { Content = text, Padding = new Thickness(8, 4, 8, 4), MinWidth = 0, MinHeight = 32 };
                btn.Click += async (_, _) =>
                {
                    speedSlider.Value = Math.Round(spd * 100);
                    await ViewModel.SetSubtitleSpeedAsync(spd);
                    speedLabel.Text = $"字幕速度 {ViewModel.SubtitleSpeed:0.00#}×";
                    ShowOsd($"字幕速度 {ViewModel.SubtitleSpeed:0.00#}×");
                };
                return btn;
            }

            var speedPresets = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    MakeSpeedPreset("0.95x", 0.95),
                    MakeSpeedPreset("0.96x", 0.96),
                    MakeSpeedPreset("1.00x", 1.00),
                    MakeSpeedPreset("1.04x", 1.04),
                    MakeSpeedPreset("1.05x", 1.05)
                }
            };

            speedSlider.ValueChanged += (_, args) =>
            {
                var spd = Math.Round(args.NewValue / 100.0,3);
                speedLabel.Text = $"字幕速度 {spd:0.00#}×";
                ViewModel.SetSubtitleSpeedLive(spd);
            };

            var resetTimingBtn = new Button { Content = "重置偏移与速度", HorizontalAlignment = HorizontalAlignment.Left };
            resetTimingBtn.Click += async (_, _) =>
            {
                await ViewModel.ResetSubtitleTimingAsync();
                delayBox.Value = 0;
                speedSlider.Value = 100;
                delayLabel.Text = FormatDelayLabel(0);
                speedLabel.Text = "字幕速度 1.00×";
                ShowOsd("字幕时间轴已重置");
            };

            foreach (var row in new UIElement[] { delayLabel,shiftRow,delayBox,speedLabel,speedSlider,speedPresets,resetTimingBtn })
                timing.Children.Add(row);
            var intelligent = new StackPanel { Spacing=8 };
            var langName = AiSubtitleModels.TargetLanguages.FirstOrDefault(l => l.ApiName == aiConfig.TargetLanguage)?.DisplayName ?? aiConfig.TargetLanguage;
            var aiSummary = new TextBlock
            {
                Text = aiConfig.HasApiKey
                    ? $"生成模型：{aiConfig.AsrModel} · 翻译模型：{aiConfig.MtModel}（目标：{langName}）"
                    : "尚未配置阿里云百炼 API Key，点击下方按钮前往配置。",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8,
                FontSize = 13
            };
            intelligent.Children.Add(aiSummary);

            var genBtn = new Button
            {
                Content = "AI 生成字幕（自动对齐时间轴）",
                Style = Application.Current.Resources["PrimaryButtonStyle"] as Style,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = !ViewModel.IsAiSubtitleBusy
            };
            var genTransBtn = new Button
            {
                Content = $"AI 生成并翻译为{langName}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = !ViewModel.IsAiSubtitleBusy
            };
            var translateBtn = new Button
            {
                Content = ViewModel.ActiveExternalSubtitlePath is not null ? $"AI 翻译当前字幕 → {langName}" : $"选择本地字幕 AI 翻译 → {langName}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = !ViewModel.IsAiSubtitleBusy
            };
            var realtimeBtn = new Button
            {
                Content = ViewModel.IsRealtimeSubtitleActive ? "关闭实时字幕 (Qwen3-ASR)" : "开启实时字幕 (Qwen3-ASR)",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            var fileRow = new Grid { ColumnSpacing = 8 };
            fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var loadLocalBtn = new Button { Content = "加载本地字幕", HorizontalAlignment = HorizontalAlignment.Stretch };
            var matchOnlineBtn = new Button { Content = "匹配在线字幕", HorizontalAlignment = HorizontalAlignment.Stretch };
            Grid.SetColumn(loadLocalBtn, 0);
            Grid.SetColumn(matchOnlineBtn, 1);
            fileRow.Children.Add(loadLocalBtn);
            fileRow.Children.Add(matchOnlineBtn);

            var utilRow = new Grid { ColumnSpacing = 8 };
            utilRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            utilRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var exportBtn = new Button { Content = "导出字幕 (.srt)", HorizontalAlignment = HorizontalAlignment.Stretch };
            var openSettingsBtn = new Button { Content = aiConfig.HasApiKey ? "AI 模型设置" : "配置百炼密钥", HorizontalAlignment = HorizontalAlignment.Stretch };
            Grid.SetColumn(exportBtn, 0);
            Grid.SetColumn(openSettingsBtn, 1);
            utilRow.Children.Add(exportBtn);
            utilRow.Children.Add(openSettingsBtn);

            intelligent.Children.Add(genBtn);
            intelligent.Children.Add(genTransBtn);
            intelligent.Children.Add(translateBtn);
            intelligent.Children.Add(realtimeBtn);
            root.Children.Add(fileRow);
            root.Children.Add(PlayerSettingsEditor.Section("时间轴与速度",timing,true));
            root.Children.Add(PlayerSettingsEditor.Section("字幕样式与加载",SubtitleStyleEditor.Create(()=>_subtitleStyle,PaintCaption)));
            root.Children.Add(PlayerSettingsEditor.Section("AI 生成与翻译",intelligent));
            root.Children.Add(utilRow);

            root.Padding = new Thickness(0, 0, 12, 0);
            var flyout = new Flyout
            {
                Placement = ReferenceEquals(target, PlaybackOptionsButton)
                    ? FlyoutPlacementMode.BottomEdgeAlignedRight
                    : FlyoutPlacementMode.TopEdgeAlignedRight,
                FlyoutPresenterStyle = CreatePlayerScrollableFlyoutStyle(Math.Max(220, ActualHeight - 130)),
                Content = root
            };
            flyout.Opened += (_, _) => AttachFlyoutNumberBoxGuard(root);
            flyout.Closed += (_, _) =>
            {
                _subtitleFlyout = null;
                _ = SaveCaptionStyleAsync();
                if (IsLoaded) ShowControls();
            };

            genBtn.Click += async (_, _) =>
            {
                flyout.Hide();
                if (!await EnsureBailianConfiguredAsync()) return;
                ShowOsd("开始 AI 字幕生成…");
                await ViewModel.GenerateAiSubtitleAsync(translateAfter: false);
            };
            genTransBtn.Click += async (_, _) =>
            {
                flyout.Hide();
                if (!await EnsureBailianConfiguredAsync()) return;
                ShowOsd("开始 AI 生成并翻译字幕…");
                await ViewModel.GenerateAiSubtitleAsync(translateAfter: true);
            };
            translateBtn.Click += async (_, _) =>
            {
                flyout.Hide();
                OnAiTranslateSubtitleClick(translateBtn, new RoutedEventArgs());
            };
            realtimeBtn.Click += async (_, _) =>
            {
                flyout.Hide();
                if (!ViewModel.IsRealtimeSubtitleActive && !await EnsureBailianConfiguredAsync()) return;
                await ViewModel.ToggleRealtimeSubtitleAsync();
                ShowOsd(ViewModel.IsRealtimeSubtitleActive ? "实时字幕已开启" : "实时字幕已关闭");
            };
            loadLocalBtn.Click += (_, _) =>
            {
                flyout.Hide();
                OnLoadSubtitleClick(loadLocalBtn, new RoutedEventArgs());
            };
            matchOnlineBtn.Click += (_, _) =>
            {
                flyout.Hide();
                OnMatchSubtitleClick(matchOnlineBtn, new RoutedEventArgs());
            };
            exportBtn.Click += async (_, _) =>
            {
                flyout.Hide();
                await ExportSubtitleInteractiveAsync();
            };
            openSettingsBtn.Click += async (_, _) =>
            {
                flyout.Hide();
                if (!App.PlayerOnly) App.Window.OpenAiSettings();
                else await ShowInlineBailianConfigDialogAsync();
            };

            _subtitleFlyout = flyout;
            if (IsLoaded) flyout.ShowAt(target);
        }
        catch (Exception ex) { ViewModel.QualityMessage = "字幕面板打开失败：" + ex.Message; }
    }

    private async Task ExportSubtitleInteractiveAsync()
    {
        try
        {
            var safeTitle = string.Concat(ViewModel.Title.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            if (safeTitle.Length > 60) safeTitle = safeTitle[..60];
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(PlaybackHost.AppWindow.Id)
            {
                SuggestedFileName = string.IsNullOrWhiteSpace(safeTitle) ? "ai-subtitle" : safeTitle,
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.VideosLibrary
            };
            picker.FileTypeChoices.Add("SRT 字幕文件", [".srt"]);
            var dest = await picker.PickSaveFileAsync();
            if (dest is null) return;
            if (await ViewModel.ExportSubtitleToAsync(dest.Path))
            {
                ShowOsd("字幕已导出");
                ViewModel.QualityMessage = $"字幕已导出至：{dest.Path}";
            }
            else
            {
                ViewModel.QualityMessage = "当前没有可导出的 AI 或外部字幕文件。";
            }
        }
        catch (Exception ex) { ViewModel.QualityMessage = "字幕导出失败：" + ex.Message; }
    }

    private static string FormatDelayLabel(long delayMs)
    {
        if (delayMs == 0) return "已与原视频同步";
        var dir = delayMs < 0 ? "前移" : "后移";
        return $"当前{dir} {Math.Abs(delayMs)} 毫秒";
    }

    private void OnPreventSleepClick(object sender, RoutedEventArgs e)
    {
        ViewModel.PreventSleepWhilePlaying = PreventSleepItem.IsChecked;
        ShowOsd(ViewModel.PreventSleepWhilePlaying ? "已开启防息屏与休眠" : "已关闭防息屏与休眠");
    }

    private void OnLoopEpisodeClick(object sender, RoutedEventArgs e)
    {
        ViewModel.LoopCurrentEpisode = LoopEpisodeItem.IsChecked;
        ShowOsd(ViewModel.LoopCurrentEpisode ? "已开启单集循环" : "已关闭单集循环");
    }

    private async void OnSnapshotClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await ViewModel.TakeSnapshotAsync();
            if (path is not null)
            {
                ShowOsd("截图已保存");
                ViewModel.QualityMessage = $"截图已保存至：{path}";
            }
            else ShowOsd("当前无法截图");
        }
        catch (Exception ex) { ViewModel.QualityMessage = "截图失败：" + ex.Message; }
    }

    private void OnMediaInfoToggleClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowMediaInfo = MediaInfoToggleItem.IsChecked;
    }

    private static void BuildTracks(MenuFlyoutSubItem menu, IEnumerable<PlaybackTrack> tracks, int selected, Action<int> select,
        bool externalSelected = false, bool hasExternalTracks = false)
    {
        menu.Items.Clear();
        var available = tracks.Where(track => track.Id >= 0).ToArray();
        var off = new ToggleMenuFlyoutItem { Text = "关闭", IsChecked = selected < 0 && !externalSelected, IsEnabled = available.Length > 0 || hasExternalTracks };
        off.Click += (_, _) => select(-1);
        menu.Items.Add(off);
        for (var index = 0; index < available.Length; index++)
        {
            var track = available[index];
            var item = new ToggleMenuFlyoutItem { Text = string.IsNullOrWhiteSpace(track.Name) ? $"轨道 {index + 1}" : track.Name, IsChecked = track.Id == selected && !externalSelected };
            item.Click += (_, _) => select(track.Id);
            menu.Items.Add(item);
        }
    }

    private async void OnLoadSubtitleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(PlaybackHost.AppWindow.Id);
            foreach (var extension in new[] { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".lrc", ".json", ".bcc" }) picker.FileTypeFilter.Add(extension);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && !await ViewModel.AddSubtitleAsync(new Uri(file.Path)))
                ViewModel.QualityMessage = "无法加载字幕。";
            else if (file is not null) ShowOsd("已加载本地字幕");
        }
        catch (Exception ex) { ViewModel.QualityMessage = ex.Message; }
    }

    private async void OnMatchSubtitleClick(object sender, RoutedEventArgs e)
    {
        if (_onlineSubtitleDialog is not null || XamlRoot is null) return;
        _hideTimer.Stop();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var tracks = await ViewModel.GetOnlineSubtitlesAsync(timeout.Token);
            if (!IsLoaded || XamlRoot is null) return;
            if (tracks.Count == 0) { ViewModel.QualityMessage = "匹配节目没有提供在线字幕，可使用本地字幕。"; return; }
            var choices = new ComboBox
            {
                ItemsSource = tracks, DisplayMemberPath = "Name", SelectedIndex = 0,
                Header = "字幕语言", HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var dialog = DialogKit.Configure(new ContentDialog
            {
                Title = DialogKit.BuildHeader("在线字幕", "SUBTITLE · 字幕匹配"),
                Content = choices,
                PrimaryButtonText = "加载字幕",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            }, XamlRoot, ElementTheme.Dark, maxWidth: 440);
            _onlineSubtitleDialog = dialog;
            try
            {
                if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && choices.SelectedItem is OnlineSubtitleTrack track)
                    await ViewModel.SelectOnlineSubtitleAsync(track);
            }
            finally { _onlineSubtitleDialog = null; }
        }
        catch (OperationCanceledException) { ViewModel.QualityMessage = "在线字幕匹配超时，请重试。"; }
        catch (Exception ex) { ViewModel.QualityMessage = "在线字幕匹配失败：" + ex.Message; }
        finally { if (IsLoaded) ShowControls(); }
    }

    private void OnDanmakuRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        _ = OpenDanmakuSettingsAsync(DanmakuToggleButton);
    }

    private void OnDanmakuSettingsClick(object sender, RoutedEventArgs e)
    {
        PlaybackOptionsFlyout.Hide();
        _ = OpenDanmakuSettingsAsync(PlaybackOptionsButton);
    }

    private async Task OpenDanmakuSettingsAsync(FrameworkElement target)
    {
        if (_danmakuFlyout is not null)
        {
            _danmakuFlyout.Hide();
            return;
        }
        _hideTimer.Stop();
        try
        {
            if (!_danmakuPrefsLoaded) await ReadDanmakuPreferencesAsync();
            if (!IsLoaded) return;

            var enabled = new ToggleSwitch { Header = "显示弹幕", IsOn = _danmaku.Enabled };

            var source = new AnchoredChoice
            {
                Header = "弹幕来源",
                Options = "智能匹配（推荐）|弹弹play 开放弹幕库|哔哩哔哩|腾讯视频、爱奇艺等聚合来源|来源自带 / 本地文件",
                SelectedIndex = _danmaku.Source switch { "dandanplay" => 1, "bilibili" => 2, "aggregate" => 3, "origin" => 4, _ => 0 },
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var sourceHint = new TextBlock
            {
                Text = "智能匹配顺序：读取中…",
                Style = (Style)Application.Current.Resources["MetaText"],
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8
            };
            _ = FillDanmakuOrderHintAsync(sourceHint);
            var filter = new ToggleSwitch { Header = "基础广告屏蔽规则", IsOn = _danmaku.BasicFilter };
            var manage = new Button { Content = "列表管理与导入导出", HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(manage, "管理屏蔽词");
            var words = new TextBox { Header = "自定义屏蔽词", Text = _danmaku.BlockedWords, PlaceholderText = "空格或逗号分隔", MaxLength = 400 };
            var patterns = new TextBox
            {
                Header = "正则表达式屏蔽",
                Text = _danmaku.BlockedPatterns,
                PlaceholderText = "每行一条，例如 ^跳过[0-9]{2,4}$",
                AcceptsReturn = true,
                MinHeight = 82,
                MaxHeight = 142,
                MaxLength = DanmakuFilter.MaxPatternTextLength,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false
            };
            var filterError = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(filterError, AutomationLiveSetting.Polite);
            AutomationProperties.SetHelpText(patterns, "每行一条 .NET 正则。点击应用并关闭后生效。");
            patterns.TextChanged += (_, _) => filterError.Visibility = Visibility.Collapsed;

            void ApplyLiveVisual(DanmakuPreferences next)
            {
                _danmaku=next;
                UpdateDanmakuToggle();
                DanmakuLayer.SetPreferences(next);
                QueueSaveDanmakuPreferences();
            }
            var advanced=PlayerSettingsEditor.Danmaku(()=>_danmaku,ApplyLiveVisual,false);
            advanced.Visibility=enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
            enabled.Toggled += (_, _) =>
            {
                advanced.Visibility=enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
                ApplyLiveVisual(_danmaku with { Enabled=enabled.IsOn });
                if (enabled.IsOn && _rawComments.Length==0) _=ReloadDanmakuAsync(false);
                if (!enabled.IsOn) CancelDanmakuLoad();
            };
            filter.Toggled += (_, _) =>
            {
                _danmaku = _danmaku with { BasicFilter = filter.IsOn };
                _danmakuFilter = _danmakuFilter.WithBasicFilter(filter.IsOn);
                QueueSaveDanmakuPreferences();
                _ = ApplyFilteredCommentsAsync();
            };
            source.SelectionChanged += (_, _) =>
            {
                _localDanmakuOverride = null;
                _manualDanDanPlayEpisodeId = null;
                ApplyLiveVisual(_danmaku with
                {
                    Source=source.SelectedIndex switch { 1=>"dandanplay",2=>"bilibili",3=>"aggregate",4=>"origin",_=>"auto" }
                });
                if (enabled.IsOn) _ = ReloadDanmakuAsync(false);
            };

            var loadLocal = new Button { Content = "加载本地弹幕 (.xml / .json)", HorizontalAlignment = HorizontalAlignment.Stretch };
            var matchSmart = new Button { Content = "立即智能匹配弹幕", HorizontalAlignment = HorizontalAlignment.Stretch };
            var matchDanDan = new Button { Content = "立即匹配弹弹play 弹幕", Style = Application.Current.Resources["PrimaryButtonStyle"] as Style, HorizontalAlignment = HorizontalAlignment.Stretch };
            var searchDanDan = new Button { Content = "手动搜索弹弹play 剧集…", HorizontalAlignment = HorizontalAlignment.Stretch };
            var matchBili = new Button { Content = "匹配哔哩哔哩弹幕", HorizontalAlignment = HorizontalAlignment.Stretch };
            var save = new Button
            {
                Content = "应用并关闭",
                Style = Application.Current.Resources["SecondaryButtonStyle"] as Style,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var options = new StackPanel
            {
                Width=Math.Clamp(ActualWidth-72,250,372),
                Padding=new Thickness(0,0,12,0), Spacing=10,
                Children={ enabled,source,sourceHint,matchSmart,advanced,
                    PlayerSettingsEditor.Section("手动匹配与本地文件",new StackPanel
                        { Spacing=8,Children={ searchDanDan,matchDanDan,matchBili,loadLocal } }),
                    PlayerSettingsEditor.Section("过滤与屏蔽规则",new StackPanel
                        { Spacing=8,Children={ filter,manage,words,patterns,filterError } }),save }
            };
            var flyout = new Flyout
            {
                Placement = ReferenceEquals(target, PlaybackOptionsButton)
                    ? FlyoutPlacementMode.BottomEdgeAlignedRight
                    : FlyoutPlacementMode.TopEdgeAlignedRight,
                FlyoutPresenterStyle = CreatePlayerScrollableFlyoutStyle(Math.Max(220, ActualHeight - 130)),
                Content = options
            };
            flyout.Opened += (_, _) => AttachFlyoutNumberBoxGuard(options);
            flyout.Closed += (_, _) => { _danmakuFlyout = null; if (IsLoaded) ShowControls(); };

            manage.Click += async (_, _) =>
            {
                flyout.Hide();
                await OpenBlockRulesDialogAsync();
            };

            loadLocal.Click += async (_, _) =>
            {
                flyout.Hide();
                try
                {
                    var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(PlaybackHost.AppWindow.Id);
                    picker.FileTypeFilter.Add(".xml");
                    picker.FileTypeFilter.Add(".json");
                    var revision = _danmakuEpisodeRevision;
                    var file = await picker.PickSingleFileAsync();
                    if (file is null || revision != _danmakuEpisodeRevision) return;
                    await LoadLocalDanmakuFileAsync(file.Path);
                }
                catch (Exception ex) { ViewModel.QualityMessage = "本地弹幕加载失败：" + ex.Message; }
            };

            matchSmart.Click += async (_, _) =>
            {
                flyout.Hide();
                _localDanmakuOverride = null;
                _manualDanDanPlayEpisodeId = null;
                _danmaku = _danmaku with { Enabled = true, Source = "auto" };
                await PersistDanmakuPreferencesAsync();
                UpdateDanmakuToggle();
                await ReloadDanmakuAsync(true);
            };

            matchDanDan.Click += async (_, _) =>
            {
                flyout.Hide();
                try
                {
                    _localDanmakuOverride = null;
                    _manualDanDanPlayEpisodeId = null;
                    _danmaku = _danmaku with { Enabled = true, Source = "dandanplay" };
                    await PersistDanmakuPreferencesAsync();
                    UpdateDanmakuToggle();
                    await ReloadDanmakuAsync(true);
                }
                catch (Exception ex) { ViewModel.QualityMessage = "弹弹play 匹配失败：" + ex.Message; }
            };

            searchDanDan.Click += async (_, _) =>
            {
                flyout.Hide();
                await OpenDanDanPlaySearchDialogAsync();
            };

            matchBili.Click += async (_, _) =>
            {
                flyout.Hide();
                try
                {
                    _localDanmakuOverride = null;
                    _manualDanDanPlayEpisodeId = null;
                    _danmaku = _danmaku with { Enabled = true, Source = "bilibili" };
                    await PersistDanmakuPreferencesAsync();
                    UpdateDanmakuToggle();
                    await ReloadDanmakuAsync(true);
                }
                catch (Exception ex) { ViewModel.QualityMessage = "B 站在线匹配失败：" + ex.Message; }
            };

            save.Click += async (_, _) =>
            {
                var revised = _danmaku with { BlockedWords = words.Text, BlockedPatterns = patterns.Text };
                if (revised != _danmaku)
                {
                    if (!DanmakuFilter.TryCreate(revised, out var configured, out var error))
                    {
                        filterError.Text = error;
                        filterError.Visibility = Visibility.Visible;
                        patterns.Focus(FocusState.Programmatic);
                        filterError.StartBringIntoView();
                        return;
                    }
                    _danmaku = revised;
                    _danmakuFilter = configured;
                    _ = ApplyFilteredCommentsAsync();
                }
                flyout.Hide();
                await PersistDanmakuPreferencesAsync();
            };

            _danmakuFlyout = flyout;
            if (IsLoaded) flyout.ShowAt(target);
        }
        catch (Exception ex) { ViewModel.QualityMessage = ex.Message; }
    }

    private async Task OpenBlockRulesDialogAsync()
    {
        if (XamlRoot is not { } root) return;
        if (!_danmakuPrefsLoaded) await ReadDanmakuPreferencesAsync();
        var rules = new ObservableCollection<DanmakuBlockRule>(DanmakuBlockList.FromPreferences(_danmaku));
        var input = new TextBox { Header = "新增屏蔽词", PlaceholderText = "输入文字或表达式", MaxLength = 256 };
        var regex = new ToggleSwitch { Header = "作为正则表达式（高级）", IsOn = false };
        AutomationProperties.SetName(regex, "正则屏蔽词");
        var error = new TextBlock { Style = (Style)Application.Current.Resources["MetaText"], TextWrapping = TextWrapping.Wrap };
        var list = new ListView { ItemsSource = rules, Height = 280, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(list, "屏蔽词列表");
        list.SelectedIndex = rules.Count > 0 ? 0 : -1;
        var remove = new Button { Content = "删除选中" };
        AutomationProperties.SetName(remove, "删除屏蔽词");
        remove.Click += (_, _) =>
        {
            if (list.SelectedItem is not DanmakuBlockRule selected)
            {
                error.Text = "请先选择一条屏蔽规则。";
                return;
            }
            var index = list.SelectedIndex;
            rules.Remove(selected);
            list.SelectedIndex = rules.Count == 0 ? -1 : Math.Min(index, rules.Count - 1);
        };

        void Add()
        {
            if (string.IsNullOrWhiteSpace(input.Text)) { error.Text = "请输入要屏蔽的内容。"; return; }
            if (!DanmakuBlockList.TryNormalize(rules.Append(new DanmakuBlockRule(input.Text.Trim(), regex.IsOn)), out _, out var message))
            {
                error.Text = message;
                return;
            }
            rules.Add(new DanmakuBlockRule(input.Text.Trim(), regex.IsOn));
            input.Text = string.Empty;
            error.Text = string.Empty;
        }
        var add = new Button { Content = "添加", Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        AutomationProperties.SetName(add, "添加屏蔽词");
        add.Click += (_, _) => Add();
        var import = new Button { Content = "导入 JSON" };
        AutomationProperties.SetName(import, "导入屏蔽词");
        var export = new Button { Content = "导出 JSON" };
        AutomationProperties.SetName(export, "导出屏蔽词");
        import.Click += async (_, _) =>
        {
            try
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(PlaybackHost.AppWindow.Id);
                picker.FileTypeFilter.Add(".json");
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                if (new FileInfo(file.Path).Length > DanmakuBlockList.MaxImportBytes) throw new InvalidDataException("导入文件不能超过 256 KB。");
                var imported = DanmakuBlockList.Deserialize(await File.ReadAllTextAsync(file.Path));
                if (!DanmakuBlockList.TryNormalize(imported, out var normalized, out var message)) throw new InvalidDataException(message);
                rules.Clear();
                foreach (var rule in normalized) rules.Add(rule);
                error.Text = string.Empty;
            }
            catch (Exception ex) { error.Text = "导入失败：" + ex.Message; }
        };
        export.Click += async (_, _) =>
        {
            try
            {
                if (rules.Count == 0) { error.Text = "当前没有可导出的规则。"; return; }
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(PlaybackHost.AppWindow.Id);
                picker.FileTypeChoices.Add("JSON", [".json"]);
                picker.SuggestedFileName = "danmaku-block-rules.json";
                var file = await picker.PickSaveFileAsync();
                if (file is null) return;
                await File.WriteAllTextAsync(file.Path, DanmakuBlockList.Serialize(rules), new System.Text.UTF8Encoding(false));
                error.Text = string.Empty;
            }
            catch (Exception ex) { error.Text = "导出失败：" + ex.Message; }
        };
        var panelWidth = DialogKit.ComputeResponsiveWidth(root, preferred: 440, min: 300, max: 460);
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("屏蔽词管理", "DANMAKU · 弹幕过滤"),
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new StackPanel
            {
                Spacing = 10, Width = panelWidth,
                Children = { list, input, regex, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, remove } }, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { import, export } }, error }
            }
        }, root, ElementTheme.Dark, maxWidth: 500);
        if (await DialogKit.ShowAsync(dialog) != ContentDialogResult.Primary) return;
        var revised = _danmaku with { BlockedWords = DanmakuBlockList.Words(rules), BlockedPatterns = DanmakuBlockList.Patterns(rules) };
        if (!DanmakuFilter.TryCreate(revised, out var configured, out _)) return;
        _danmaku = revised;
        _danmakuFilter = configured;
        await PersistDanmakuPreferencesAsync();
        _ = ApplyFilteredCommentsAsync();
        ShowOsd("屏蔽规则已保存");
    }

    private void QueueSaveDanmakuPreferences()
    {
        _danmakuSaveTimer.Stop();
        _danmakuSaveTimer.Start();
    }

    private async Task PersistDanmakuPreferencesAsync()
    {
        _danmakuSaveTimer.Stop();
        try
        {
            await _danmakuWrites.WaitAsync();
            try
            {
                var snapshot=_danmaku;
                await DanmakuSettings.SaveAsync(App.Services.Database,_savedDanmaku,snapshot);
                _savedDanmaku=snapshot;
            }
            finally { _danmakuWrites.Release(); }
        }
        catch (Exception ex) { Diagnostics.Log($"弹幕设置保存失败: {ex.Message}"); }
    }

    private async Task ReadDanmakuPreferencesAsync()
    {
        if (_danmakuPrefsLoaded) return;
        await App.Services.Database.InitializeAsync();
        if (_danmakuPrefsLoaded) return;
        ApplyDanmakuPreferences(DanmakuSettings.Read(App.Services.Database));
    }

    private void OnPreferencesChanged(IReadOnlyList<string> keys)
    {
        _uiQueue.TryEnqueue(async () =>
        {
            if (!_hostBound) return;
            try
            {
                ViewModel.RefreshPlaybackSettings(keys);
                if (keys.Any(k=>k.StartsWith("sub",StringComparison.Ordinal))) await RefreshCaptionStyleAsync();
                if (!_hostBound) return;
                if (!_danmakuPrefsLoaded || !keys.Any(key => key is "danmaku" or "filter" or "playback.danmakuOrder"
                    || key.StartsWith("dm.",StringComparison.Ordinal))) return;
                // A pending slider owns only its dirty fields. Commit those before
                // reading the new snapshot so a remote edit cannot revert a drag.
                if (_danmakuSaveTimer.IsRunning || _danmakuWrites.CurrentCount == 0)
                    await PersistDanmakuPreferencesAsync();
                if (!_hostBound || _danmakuSaveTimer.IsRunning) return;
                var previous = _danmaku;
                var current = DanmakuSettings.Read(App.Services.Database);
                var priorityChanged = keys.Any(key => key is "playback.danmakuOrder" or "dm.aggregate.order" ||
                    key.StartsWith("dm.provider.", StringComparison.Ordinal));
                if (current == previous && !priorityChanged) return;
                if (current != previous)
                {
                    ApplyDanmakuPreferences(current);
                    UpdateDanmakuToggle();
                }
                if (!current.Enabled) CancelDanmakuLoad();
                else if (!previous.Enabled || previous.Source != current.Source ||
                    priorityChanged && current.Source is "auto" or "aggregate")
                {
                    if (previous.Source != current.Source)
                    {
                        _localDanmakuOverride = null;
                        _manualDanDanPlayEpisodeId = null;
                    }
                    await ReloadDanmakuAsync(false);
                }
                else if (previous.BasicFilter != current.BasicFilter || previous.BlockedWords != current.BlockedWords ||
                    previous.BlockedPatterns != current.BlockedPatterns) await ApplyFilteredCommentsAsync();
            }
            catch (Exception ex) { Diagnostics.Log("更新播放偏好失败 " + ex.GetType().Name); }
        });
    }

    private void ApplyDanmakuPreferences(DanmakuPreferences preferences)
    {
        _savedDanmaku = _danmaku = preferences;

        if (!DanmakuFilter.TryCreate(_danmaku, out var configured, out var error))
        {
            // Keep the saved expression editable and retain the other filters.
            Diagnostics.Log($"已跳过已存储的弹幕正则规则。{error}");
            DanmakuFilter.TryCreate(_danmaku with { BlockedPatterns = "" }, out configured, out _);
        }
        _danmakuFilter = configured ?? DanmakuFilter.Default;
        _danmakuPrefsLoaded = true;
        DanmakuLayer.SetPreferences(_danmaku);
    }

    private void OnDanmakuCleared(object? sender, EventArgs e)
    {
        CancelDanmakuLoad();
        _danmakuEpisodeRevision++;
        _danmakuAddress = null;
        _localDanmakuOverride = null;
        _manualDanDanPlayEpisodeId = null;
        _rawComments = [];
        DanmakuLayer.Clear();
    }

    private void OnDanmakuChanged(object? sender, Uri? uri)
    {
        var unchanged = _danmakuAddress == uri;
        _danmakuAddress = uri;
        // Quality changes and stream refreshes keep the same episode and its explicit selection.
        if (_localDanmakuOverride is not null || _manualDanDanPlayEpisodeId is not null ||
            unchanged && (_rawComments.Length > 0 || _danmakuLoad is not null))
            return;
        _ = ReloadDanmakuAsync(false);
    }

    private async Task OpenDanDanPlaySearchDialogAsync()
    {
        if (_danmakuSearchDialog is not null || XamlRoot is null) return;
        var revision = _danmakuEpisodeRevision;
        _hideTimer.Stop();
        var queryBox = new TextBox
        {
            Header = "搜索番剧 / 影视名称",
            Text = MediaMatching.Title(ViewModel.Title),
            PlaceholderText = "输入作品名称…"
        };
        var searchBtn = new Button { Content = "搜索", Style = Application.Current.Resources["SecondaryButtonStyle"] as Style, VerticalAlignment = VerticalAlignment.Bottom };
        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(queryBox, 0);
        Grid.SetColumn(searchBtn, 1);
        searchRow.Children.Add(queryBox);
        searchRow.Children.Add(searchBtn);

        var statusText = new TextBlock { Text = "输入名称后点击搜索，在下方选择对应分集加载弹幕。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        var resultList = new ListView
        {
            Height = 280,
            SelectionMode = ListViewSelectionMode.Single,
            DisplayMemberPath = nameof(DanDanPlayEpisode.DisplayName)
        };

        CancellationTokenSource? activeSearchCts = null;
        var dialogClosed = false;

        async Task DoSearchAsync()
        {
            if (dialogClosed || _danmakuSearchDialog is not { } activeDialog) return;
            activeSearchCts?.Cancel();
            resultList.ItemsSource = null;
            activeDialog.IsPrimaryButtonEnabled = false;
            var q = DanDanPlayService.SanitizeSearchKeyword(queryBox.Text);
            if (q.Length < 2)
            {
                activeSearchCts = null;
                searchBtn.IsEnabled = true;
                statusText.Text = "请输入至少 2 个字符进行搜索。";
                return;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            activeSearchCts = cts;
            searchBtn.IsEnabled = false;
            statusText.Text = "正在搜索弹弹play 开放弹幕库…";
            try
            {
                var groups = await App.Services.DanDanPlay.SearchEpisodesAsync(q, null, cts.Token);
                if (dialogClosed || !ReferenceEquals(activeSearchCts, cts)) return;
                var flat = groups.SelectMany(g => g.Episodes).Take(120).ToArray();
                resultList.ItemsSource = flat;
                if (flat.Length > 0) resultList.SelectedIndex = 0;
                activeDialog.IsPrimaryButtonEnabled = flat.Length > 0;
                statusText.Text = flat.Length > 0 ? $"找到 {flat.Length} 个分集，选中后点击确定加载弹幕。" : "未找到匹配分集，请尝试缩短关键词。";
            }
            catch (OperationCanceledException) when (dialogClosed || !ReferenceEquals(activeSearchCts, cts)) { }
            catch (OperationCanceledException)
            {
                if (!dialogClosed && ReferenceEquals(activeSearchCts, cts))
                    statusText.Text = "搜索超时，弹弹play 服务响应较慢，请稍后重试。";
            }
            catch (Exception ex)
            {
                if (!dialogClosed && ReferenceEquals(activeSearchCts, cts))
                    statusText.Text = "搜索失败：" + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(activeSearchCts, cts))
                {
                    activeSearchCts = null;
                    searchBtn.IsEnabled = true;
                }
            }
        }

        searchBtn.Click += async (_, _) => await DoSearchAsync();
        queryBox.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter) { args.Handled = true; await DoSearchAsync(); }
        };

        var searchWidth = DialogKit.ComputeResponsiveWidth(XamlRoot, preferred: 440, min: 300, max: 460);
        var panel = new StackPanel { Width = searchWidth, Spacing = 10, Children = { searchRow, statusText, resultList } };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("搜索弹弹play 弹幕剧集", "DANMAKU · 手动匹配"),
            Content = panel,
            PrimaryButtonText = "加载所选弹幕",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        }, XamlRoot, ElementTheme.Dark, maxWidth: 500);
        _danmakuSearchDialog = dialog;
        dialog.IsPrimaryButtonEnabled = false;
        _ = DoSearchAsync();
        try
        {
            if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && IsLoaded && revision == _danmakuEpisodeRevision &&
                resultList.SelectedItem is DanDanPlayEpisode picked)
            {
                _localDanmakuOverride = null;
                _manualDanDanPlayEpisodeId = picked.EpisodeId;
                _danmaku = _danmaku with { Enabled = true };
                await PersistDanmakuPreferencesAsync();
                if (!IsLoaded || revision != _danmakuEpisodeRevision) return;
                UpdateDanmakuToggle();
                ViewModel.QualityMessage = $"弹弹play 已切换：{picked.DisplayName}";
                await ReloadDanmakuAsync(true);
            }
        }
        finally
        {
            dialogClosed = true;
            activeSearchCts?.Cancel();
            _danmakuSearchDialog = null;
            if (IsLoaded) ShowControls();
        }
    }

    private async Task ReloadDanmakuAsync(bool forceMatch)
    {
        CancelDanmakuLoad();
        _rawComments = [];
        DanmakuLayer.SetComments([]);
        using var cts = new CancellationTokenSource();
        _danmakuLoad = cts;
        var token = cts.Token;
        try
        {
            await ReadDanmakuPreferencesAsync();
            if (!IsLoaded || token.IsCancellationRequested) return;
            UpdateDanmakuToggle();
            DanmakuLayer.SetPreferences(_danmaku);
            if (!_danmaku.Enabled) return;

            var source = _manualDanDanPlayEpisodeId is not null ? "dandanplay" : _danmaku.Source;
            var origin = _danmakuAddress;
            var isLive = ViewModel.IsLivePlayback && !forceMatch;
            if (source == "auto" && (origin is { IsFile: true } || ViewModel.IsPersonalBilibili && !forceMatch))
                source = "origin";
            var order = source == "auto" && !isLive && _localDanmakuOverride is null
                ? DanmakuSourceOrder.Parse(await ReadDanmakuOrderAsync(token))
                : null;
            token.ThrowIfCancellationRequested();
            var cacheKey = _danmaku.Cache && _localDanmakuOverride is null && _manualDanDanPlayEpisodeId is null
                ? ViewModel.DanmakuCacheKey(isLive ? "origin" : source, origin, order) : null;
            var result = await DanmakuCache.GetOrLoadAsync(cacheKey, forceMatch,
                () => FetchDanmakuAsync(source, origin, order, forceMatch, token), token);
            if (token.IsCancellationRequested || result is null) return;
            if (result.NotMatched is { Length: > 0 } missing)
            {
                ViewModel.QualityMessage = missing;
                return;
            }
            _rawComments = result.Comments ?? [];
            if (_rawComments.Length == 0) ViewModel.QualityMessage = "当前来源没有可显示的弹幕。";
            await ApplyFilteredCommentsAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            ViewModel.QualityMessage = "弹幕匹配超时，请稍后重试或切换弹幕源。";
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) ViewModel.QualityMessage = "弹幕加载失败：" + ex.Message; }
        finally
        {
            if (ReferenceEquals(_danmakuLoad, cts)) _danmakuLoad = null;
        }
    }

    private async Task<IReadOnlyList<DanmakuEntry>?> FetchDanmakuAsync(
        string source, Uri? origin, IReadOnlyList<string>? order, bool forceMatch, CancellationToken token)
    {
        if (_localDanmakuOverride is { } local) return await App.Services.Danmaku.LoadAsync(local, token);
        if (ViewModel.IsLivePlayback && !forceMatch)
            return origin is not null ? await App.Services.Danmaku.LoadAsync(origin, token) : null;
        if (order is not null)
        {
            var (comments, message, hadTransientFailure) = await DanmakuSourceOrder.MatchDetailedAsync(order,
                (category, cancellation) => FetchOnlineDanmakuAsync(category, origin, forceMatch, cancellation), token);
            if (comments is null && origin is not null && !ViewModel.IsBilibiliPlayback)
            {
                var supplied = await App.Services.Danmaku.LoadAsync(origin, token);
                token.ThrowIfCancellationRequested();
                if (supplied.Count > 0)
                {
                    ViewModel.QualityMessage = "已加载播放来源自带的弹幕。";
                    return supplied;
                }
            }
            ViewModel.QualityMessage = message;
            if (comments is null && !hadTransientFailure)
                throw new DanmakuNotMatchedException(message);
            return comments;
        }
        if (source != "origin")
        {
            var found=await FetchOnlineDanmakuAsync(source,origin,forceMatch,token);
            token.ThrowIfCancellationRequested();
            ViewModel.QualityMessage=$"已匹配弹幕 · {found.Summary}";
            return found.Comments;
        }
        if (origin is not null) return await App.Services.Danmaku.LoadAsync(origin, token);

        ViewModel.QualityMessage = "当前来源没有弹幕，可在弹幕设置中加载本地文件或选择在线来源。";
        return null;
    }

    private async Task<(IReadOnlyList<DanmakuEntry> Comments, string Summary)> FetchOnlineDanmakuAsync(
        string category, Uri? origin, bool bypassCache, CancellationToken token)
    {
        if (category == "dandanplay")
        {
            if (_manualDanDanPlayEpisodeId is { } selected)
                return (await App.Services.DanDanPlay.GetCommentsAsync(selected, withRelated: true, chConvert: 1, bypassCache: bypassCache, token: token), "手动选择的剧集");
            var match = await ViewModel.MatchDanDanPlayAsync(token, bypassCache);
            return (await App.Services.DanDanPlay.GetCommentsAsync(match.EpisodeId, withRelated: true, chConvert: 1, bypassCache: bypassCache, token: token), match.DisplayName);
        }
        if (category == "aggregate")
        {
            var result = await ViewModel.MatchAggregateAsync(token, bypassCache);
            return (result.Comments, $"{result.SourceName} · {result.Title} · {result.EpisodeTitle}");
        }
        if (origin is not null && ViewModel.IsBilibiliPlayback)
            return (await App.Services.Danmaku.LoadAsync(origin, token), "哔哩哔哩播放页弹幕");
        var bili = await ViewModel.MatchOnlineMediaAsync(token, bypassCache);
        return (await App.Services.Danmaku.LoadAsync(bili.Danmaku, token), $"{bili.Title} · {bili.EpisodeTitle}");
    }

    private async Task ApplyFilteredCommentsAsync()
    {
        _danmakuFiltering?.Cancel();
        var comments = _rawComments;
        if (comments.Length == 0) return;
        var rules = _danmakuFilter;
        using var work = new CancellationTokenSource();
        _danmakuFiltering = work;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = rules.HasRules
                ? await Task.Run(() => rules.Apply(comments, work.Token), work.Token)
                : new DanmakuFilter.Result(comments);
            if (!IsLoaded || work.IsCancellationRequested) return;

            DanmakuLayer.SetComments(result.Comments);
            Diagnostics.Log($"Danmaku loaded: {result.Comments.Length}/{comments.Length} entries (source={_danmaku.Source}, filter={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}ms)");
            if (result.Warning is { } warning) ViewModel.QualityMessage = warning;
            else if (result.Comments.Length == 0) ViewModel.QualityMessage = "当前弹幕均已被屏蔽规则过滤。";
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsLoaded && !work.IsCancellationRequested)
            {
                ViewModel.QualityMessage = "弹幕筛选失败，请重新应用屏蔽规则。";
                Diagnostics.Log($"弹幕筛选失败: {ex.GetType().Name}");
            }
        }
        finally
        {
            if (ReferenceEquals(_danmakuFiltering, work)) _danmakuFiltering = null;
        }
    }

    private async Task FillDanmakuOrderHintAsync(TextBlock hint)
    {
        try
        {
            var raw = await ReadDanmakuOrderAsync();
            if (!IsLoaded) return;
            hint.Text = $"智能匹配顺序：{DanmakuSourceOrder.Describe(raw)}（可在 设置 → 弹幕与 AI 中调整）";
        }
        catch (Exception)
        {
            if (IsLoaded) hint.Text = $"智能匹配顺序：{DanmakuSourceOrder.DefaultLabel}";
        }
    }

    private static async Task<string?> ReadDanmakuOrderAsync(CancellationToken token = default) =>
        App.Window.ViewModel.TryGetSettings()?.SelectedDanmakuOrder ??
        await App.Services.Database.GetSettingAsync(DanmakuSourceOrder.SettingKey, token);

    private void CancelDanmakuLoad()
    {
        _danmakuFiltering?.Cancel();
        var load = _danmakuLoad;
        _danmakuLoad = null;
        try { load?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnControlPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
            (_controlsVisible ? !TryGetOwnedScreenCursor(out _) : !HasPhysicalWakeMovement())) return;
        _lastPointerActivityTick = Environment.TickCount64;
        RestoreCursor(fromPointerMove: true);
        if (!_controlsVisible)
        {
            _controlsVisible = true;
            SetChromeVisible(true, fromPointerMove: true);
            UpdateCenterPlayVisibility();
        }
        EnsureHideTimerArmed();
    }

    private void OnControlPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _lastPointerActivityTick = Environment.TickCount64;
        RestartHideTimerIfEligible();
    }

    private bool _resizeQueued;
    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshFullscreenAction();
        if (_resizeQueued) return;
        _resizeQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _resizeQueued = false;
            if (!IsLoaded) return;
            PositionCaption(_controlsVisible);
            if (PlaylistFlyout.IsOpen) UpdatePlaylist(followCurrent: false);
            if (_controlsVisible) RestartHideTimerIfEligible();
        });
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel.IsMusicMode) return;
        var now = Environment.TickCount64;

        // 高频移动快路径：控制条已显示时严禁执行 TransformToVisual / VisualTree 遍历 / Stop+Start 计时器，
        // 仅按 200ms 节流采样物理位移，确保 1000Hz–8000Hz 高回报率鼠标在播放器内移动 0 卡顿。
        if (_controlsVisible)
        {
            if (now - _lastMoveSampleTick < MoveSampleThrottleMs)
                return;
            _lastMoveSampleTick = now;

            if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            {
                _lastPointerActivityTick = now;
                EnsureHideTimerArmed();
                return;
            }

            if (!TryGetOwnedScreenCursor(out var pt)) return;
            if (_hasLastScreenCursorPos &&
                Math.Abs(pt.X - _lastScreenCursorPos.X) < 2 && Math.Abs(pt.Y - _lastScreenCursorPos.Y) < 2) return;
            _lastScreenCursorPos = pt;
            _hasLastScreenCursorPos = true;

            _lastPointerActivityTick = now;
            EnsureHideTimerArmed();
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !HasPhysicalWakeMovement()) return;

        _lastPointerActivityTick = now;
        _lastMoveSampleTick = now;
        ShowControls(fromPointerMove: true);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (TryGetClientDipCursor(out var dip) && IsPointInsideElement(this, dip)) return;
        RestoreCursor();
        RestartHideTimerIfEligible();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (AnyFlyoutOpen()) return;
        if (e.OriginalSource is FrameworkElement element && IsInsideControls(element)) return;
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0) return;
        var next = Math.Clamp(ViewModel.Volume + (delta > 0 ? 5 : -5), 0, 100);
        ViewModel.Volume = next;
        ShowOsd(next == 0 ? "已静音" : $"音量 {next}%");
        e.Handled = true;
    }

    private void RefreshFullscreenAction()
    {
        var full = PlaybackHost.IsPlayerFullScreen;
        FullScreenGlyph.PathData = (string)Application.Current.Resources[full ? "IconExitFullscreen" : "IconFullscreen"];
        var caption = full ? "退出全屏" : "全屏";
        ToolTipService.SetToolTip(FullScreenButton, caption + " (F)");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FullScreenButton, caption);
    }

    private void OnTypographyChanged(object? sender, EventArgs args)
    {
        if (!IsLoaded) return;
        AppTypography.RefreshResources(this);
        if (BottomChrome.ActualWidth > 0) ArrangeTransport(BottomChrome.ActualWidth);
    }

    private void OnBottomChromeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < .1) return;
        ArrangeTransport(e.NewSize.Width);
    }

    private void ArrangeTransport(double width)
    {
        var labelSpace = Math.Max(0, AppTypography.Scale - 1) * 220;
        var wide = width >= 976 + labelSpace;
        var stacked = width < 754 + labelSpace;
        InlineSound.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        InlineVolume.Width = Math.Clamp((width - labelSpace - 794) * .36, 80, 166);
        VolumeButton.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        BottomChromeExtraRow.Height = stacked ? GridLength.Auto : new GridLength(0);
        Grid.SetColumn(TransportControls, stacked ? 0 : 1);
        Grid.SetColumnSpan(TransportControls, stacked ? 3 : 1);
        Grid.SetRow(SoundControls, stacked ? 1 : 0);
        Grid.SetColumnSpan(SoundControls, stacked ? 2 : 1);
        Grid.SetRow(MediaControls, stacked ? 1 : 0);
        Grid.SetColumn(MediaControls, stacked ? 0 : 2);
        Grid.SetColumnSpan(MediaControls, stacked ? 3 : 1);
        SoundControls.HorizontalAlignment = HorizontalAlignment.Left;
        // In a compact window keep the time controls on their own row.
        if (stacked && width < 550 + labelSpace)
        {
            Grid.SetRow(SoundControls, 0);
            TransportControls.HorizontalAlignment = HorizontalAlignment.Right;
            MediaControls.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            TransportControls.HorizontalAlignment = HorizontalAlignment.Center;
            MediaControls.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private void OnVideoPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled || ViewModel.IsMusicMode) return;
        if (e.OriginalSource is FrameworkElement element && IsInsideControls(element)) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _singleTapTimer.Stop();
        _singleTapTimer.Start();
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.Handled || ViewModel.IsMusicMode || _singleTapTimer.IsRunning) return;
        if (e.OriginalSource is FrameworkElement element && IsInsideControls(element)) return;
        _singleTapTimer.Stop();
        _singleTapTimer.Start();
        e.Handled = true;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ViewModel.IsMusicMode) return;
        _singleTapTimer.Stop();
        if (e.Handled) return;
        if (e.OriginalSource is FrameworkElement element && IsInsideControls(element)) return;
        if (_compactLayout)
        {
            ViewModel.CompactOverlayCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (_controlsVisible) HideControlsNow(); else ShowControls();
        e.Handled = true;
    }

    private bool IsInsideControls(FrameworkElement element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (ReferenceEquals(current, TopChromeBar) || ReferenceEquals(current, TopGlassSurface) ||
                ReferenceEquals(current, TopActionsGlassSurface) ||
                ReferenceEquals(current, BottomChromeBar) || ReferenceEquals(current, BottomGlassSurface) ||
                ReferenceEquals(current, CompactPlaybackControls) ||
                ReferenceEquals(current, AiSubtitleBanner) || ReferenceEquals(current, CenterPlayHost) ||
                ReferenceEquals(current, CenterPlayButton) ||
                current is ButtonBase or Slider or Selector or TextBox or NumberBox or ToggleSwitch)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private bool _centerPlayVisible;

    private void ShowControls(bool fromPointerMove = false)
    {
        if (ViewModel.IsMusicMode) return;
        _lastPointerActivityTick = Environment.TickCount64;
        RestoreCursor(fromPointerMove);
        if (!_controlsVisible)
        {
            _controlsVisible = true;
            SetChromeVisible(true, fromPointerMove);
        }
        RestartHideTimerIfEligible();
        UpdateCenterPlayVisibility();
        if (IsLoaded) DispatcherQueue.TryEnqueue(RestorePlayerKeyboardFocus);
    }

    private void EnsureHideTimerArmed()
    {
        if (_hideTimer.IsRunning) return;
        if (_controlsVisible && ViewModel.IsPlaying && !ViewModel.IsMusicMode)
        {
            _hideTimer.Interval = TimeSpan.FromMilliseconds(HideIdleMs);
            _hideTimer.Start();
        }
    }

    private void RestartHideTimerIfEligible()
    {
        _hideTimer.Stop();
        EnsureHideTimerArmed();
    }

    private void HideControlsNow()
    {
        _hideTimer.Stop();
        _hasHiddenCursorPos = TryGetOwnedScreenCursor(out _hiddenCursorScreenPos);
        if (!ProgressRow.IsScrubbing) ProgressRow.HidePreview();
        _controlsVisible = false;
        if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is FrameworkElement focused && IsInsideControls(focused))
            Focus(FocusState.Programmatic);
        SetChromeVisible(false, fromPointerMove: false);
        UpdateCenterPlayVisibility();
        ArmHiddenWakeTimer();
    }

    private void ArmHiddenWakeTimer()
    {
        if (IsLoaded && (_compactLayout || IsPlayerWindowForeground()) && ViewModel.IsPlaying && !ViewModel.IsMusicMode)
        {
            _hideTimer.Interval = TimeSpan.FromMilliseconds(400);
            _hideTimer.Start();
        }
    }

    private bool HasPhysicalWakeMovement()
    {
        if (!TryGetOwnedScreenCursor(out var current) || !TryConvertToClientDip(current, out var client) ||
            !IsPointInsideElement(this, client)) return false;
        var moved = !_hasHiddenCursorPos || Math.Abs(current.X - _hiddenCursorScreenPos.X) >= 3 ||
            Math.Abs(current.Y - _hiddenCursorScreenPos.Y) >= 3;
        _lastScreenCursorPos = current;
        _hasLastScreenCursorPos = true;
        return moved;
    }

    private void SetChromeVisible(bool visible, bool fromPointerMove = false)
    {
        PositionCaption(visible);
        if (!visible)
        {
            PlaybackHost.PointerFeedback.Clear();
            ProgressRow.SyncMousePreview(null);
        }
        if (_compactLayout)
        {
            CompactPlaybackControls.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) RestoreCursor(fromPointerMove);
            else HideCursor();
            return;
        }
        if (visible)
        {
            _hasHiddenCursorPos = false;
            RestoreCursor(fromPointerMove);
            MotionService.SetPlayerChromeVisible(ControlsLayer, TopChromeBar, BottomChromeBar, true);
        }
        else
        {
            MotionService.SetPlayerChromeVisible(ControlsLayer, TopChromeBar, BottomChromeBar, false);
            HideCursor();
        }
    }

    private void UpdateCenterPlayVisibility()
    {
        var show = !_compactLayout && !ViewModel.IsMusicMode && _controlsVisible && ViewModel.HasMedia && !ViewModel.IsPlaying
            && !ViewModel.IsBuffering && !ViewModel.ShowStatusPanel;
        if (show == _centerPlayVisible) return;
        _centerPlayVisible = show;
        if (!show) RestartHideTimerIfEligible();
        MotionService.SetFloatingVisible(CenterPlayHost, show, offsetY: 0, hiddenScale: 0.86f);
    }

    private bool AnyFlyoutOpen() => ViewModel.IsCastPanelOpen || DialogKit.HasActiveDialog || _openMenus.Any(menu => menu.IsOpen) ||
        _danmakuFlyout is { IsOpen: true } || _subtitleFlyout is { IsOpen: true } || _timingFlyout is { IsOpen: true } ||
        _sourceDialog is not null || _onlineSubtitleDialog is not null || _danmakuSearchDialog is not null ||
        _bilibiliLoginDialog is not null || _cloudLoginDialog is not null || _colorPromptDialog is not null || _liveGuide is not null;

    private void OnChromeGotFocus(object sender, RoutedEventArgs args)
    {
        // A keyboard user can reach a button while composition is still hiding
        // it. Reverse that hide now, before its completion collapses the layer.
        if (IsLoaded && !_controlsVisible && args.OriginalSource is FrameworkElement { FocusState: FocusState.Keyboard })
            ShowControls();
    }

    private void OnChromeLostFocus(object sender, RoutedEventArgs args)
    {
        if (IsLoaded && _controlsVisible) EnsureHideTimerArmed();
    }

    private void OnHideTimer(DispatcherQueueTimer sender, object args)
    {
        if (IsLoaded && XamlRoot is { } root && FocusManager.GetFocusedElement(root) is
            FrameworkElement { FocusState: FocusState.Keyboard } focused && IsInsideControls(focused) &&
            ReferenceEquals(VisualTreeHelpers.FindAncestor<PlayerPage>(focused), this))
        {
            if (!_controlsVisible) ShowControls();
            return;
        }
        if (!_controlsVisible)
        {
            if (HasPhysicalWakeMovement()) ShowControls(fromPointerMove: true);
            else ArmHiddenWakeTimer();
            return;
        }
        if (!ViewModel.IsPlaying || ViewModel.IsMusicMode) return;
        if (AnyFlyoutOpen() || ProgressRow.IsScrubbing || IsCursorOverControls())
        {
            // Capture, flyout dismissal and layout changes can suppress a routed PointerExited.
            _lastPointerActivityTick = Environment.TickCount64;
            _hideTimer.Interval = TimeSpan.FromMilliseconds(350);
            _hideTimer.Start();
            return;
        }
        var elapsed = Environment.TickCount64 - _lastPointerActivityTick;
        if (elapsed < HideIdleMs - 80)
        {
            // 光标近期仍有移动：按剩余空闲时长顺延一次定时，避免移动期反复 Stop/Start 计时器
            _hideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(120, HideIdleMs - elapsed));
            _hideTimer.Start();
            return;
        }
        HideControlsNow();
        Diagnostics.Log($"Player chrome & cursor auto-hidden after 3s idle (blankCursor={ProtectedCursor is not null}, swapChain={_videoSwapChainPanel is not null})");
    }

    private static Style CreatePlayerScrollableFlyoutStyle(double maxHeight)
    {
        var style = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = Application.Current.Resources["PlayerGlassFlyoutPresenterStyle"] as Style
        };
        style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, maxHeight));
        return style;
    }

    private static void AttachFlyoutNumberBoxGuard(FrameworkElement content)
    {
        DependencyObject? current = VisualTreeHelper.GetParent(content);
        while (current is not null)
        {
            if (current is ScrollViewer scroller)
            {
                ScrollWheelBehavior.SetGuardNumberBoxWheel(scroller, true);
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    private void OnMenuFlyoutOpening(object? sender, object e)
    {
        if (sender is FlyoutBase menu) _openMenus.Add(menu);
        EnsureHideTimerArmed();
    }

    private void OnMenuFlyoutClosed(object? sender, object e)
    {
        if (sender is FlyoutBase menu) _openMenus.Remove(menu);
        if (!IsLoaded) return;
        ShowControls();
        DispatcherQueue.TryEnqueue(RestorePlayerKeyboardFocus);
    }

    private void RestorePlayerKeyboardFocus()
    {
        if (!IsLoaded || AnyFlyoutOpen() || XamlRoot is not { } root) return;
        var focusedPage = VisualTreeHelpers.FindAncestor<PlayerPage>(FocusManager.GetFocusedElement(root) as DependencyObject);
        if (!ReferenceEquals(focusedPage, this)) Focus(FocusState.Programmatic);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => PlaybackHost.GoBack();

    private void OnCloudLoginClick(object sender, RoutedEventArgs e) => _ = ShowCloudLoginAsync();

    private async Task ShowCloudLoginAsync()
    {
        if (_cloudLoginDialog is not null || ViewModel.RequiredLoginProvider is not { } provider || XamlRoot is null) return;
        _hideTimer.Stop();
        var coordinator = App.Services.CloudLogin;
        var panel = new CloudLoginPanel { DataContext = coordinator };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader($"{CloudAccountInfo.DisplayName(provider)}登录", "CLOUD · 账号认证"),
            Content = panel,
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Close
        }, XamlRoot, ElementTheme.Dark, maxWidth: 420);
        _cloudLoginDialog = dialog;
        coordinator.Succeeded += OnCloudLoginSucceeded;
        panel.CloseRequested += (_, _) => dialog.Hide();
        dialog.Opened += async (_, _) =>
        {
            try { await coordinator.StartAsync(provider); }
            catch (Exception ex)
            {
                ViewModel.QualityMessage = "登录面板无法打开：" + ex.Message;
                dialog.Hide();
            }
        };
        dialog.Closing += (_, _) => coordinator.Close();
        try { await DialogKit.ShowAsync(dialog); }
        catch (Exception ex) { ViewModel.QualityMessage = "登录面板无法打开：" + ex.Message; }
        finally
        {
            coordinator.Succeeded -= OnCloudLoginSucceeded;
            coordinator.Close();
            _cloudLoginDialog = null;
            if (IsLoaded) ShowControls();
        }
    }

    private async void OnCloudLoginSucceeded(object? sender, Models.CloudProviderKind provider)
    {
        if (ViewModel.RequiredLoginProvider != provider) return;
        _cloudLoginDialog?.Hide();
        await ViewModel.ResumeAfterCloudLoginAsync();
    }

    private async void OnSourceRecoveryOffered(object? sender, IReadOnlyList<VodItem> sources)
    {
        if (!IsLoaded || XamlRoot is null || _sourceDialog is not null || sources.Count == 0) return;
        var owner = ViewModel;
        var generation = owner.SourceDialogGeneration;
        _hideTimer.Stop();
        var choices = new ComboBox
        {
            ItemsSource = sources, DisplayMemberPath = "SiteName", SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, Header = "可用来源"
        };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("当前站点资源可能已失效", "RECOVERY · 智能换源"),
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "请选择已匹配的来源。确认是同一集后，会从当前进度继续播放。", Style = (Style)Application.Current.Resources["BodyText"], TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
                    choices
                }
            },
            PrimaryButtonText = "切换并播放", CloseButtonText = "暂不切换", DefaultButton = ContentDialogButton.Primary
        }, XamlRoot, ElementTheme.Dark, maxWidth: 480);
        _sourceDialog = dialog;
        try
        {
            if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && choices.SelectedItem is VodItem source &&
                IsLoaded && ReferenceEquals(owner, ViewModel) && generation == owner.SourceDialogGeneration)
                await owner.SwitchSourceAsync(source);
        }
        catch (Exception ex) { ViewModel.StatusMessage = "来源切换失败：" + ex.Message; }
        finally
        {
            _sourceDialog = null;
            if (IsLoaded) ShowControls();
        }
    }

    private void OnTimingSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_timingFlyout is not null) return;
        _hideTimer.Stop();

        var initialTiming = ViewModel.Timing;
        var enabled = new ToggleSwitch { Header = "自动跳过片头片尾", IsOn = ViewModel.SkipEnabled };
        AutomationProperties.SetName(enabled, "自动跳过片头片尾");

        static TextBlock CreateErrorText() => new()
        {
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 118, 108)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var skipIntroToggle = new ToggleSwitch { Header = "跳过片头", IsOn = initialTiming.SkipIntroEnabled };
        AutomationProperties.SetName(skipIntroToggle, "跳过片头");
        var intro = new TextBox
        {
            Header = "片头结束时间（分:秒，如 01:30）",
            PlaceholderText = "00:00",
            Text = EpisodeTiming.FormatMinutesSeconds(initialTiming.IntroEndMs),
            MaxLength = 12, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        AutomationProperties.SetName(intro, "片头结束时间");
        var introError = CreateErrorText();
        var markIntro = new Button { Content = "当前位置设为片头结束", HorizontalAlignment = HorizontalAlignment.Stretch };
        var preserveIntro = new ToggleSwitch { Header = "保留片头前彩蛋", IsOn = initialTiming.PreserveIntroBonus };
        AutomationProperties.SetName(preserveIntro, "保留片头前彩蛋");
        var introBonus = new TextBox
        {
            Header = "片头前保留长度（分:秒）",
            PlaceholderText = "00:00",
            Text = EpisodeTiming.FormatMinutesSeconds(initialTiming.IntroPreserveMs),
            MaxLength = 12, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        AutomationProperties.SetName(introBonus, "片头前保留长度");
        var introBonusError = CreateErrorText();
        var introBonusPanel = new StackPanel { Spacing = 4, Children = { introBonus, introBonusError } };
        var introGroupPanel = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { intro, introError, markIntro, preserveIntro, introBonusPanel }
        };

        var skipOutroToggle = new ToggleSwitch { Header = "跳过片尾", IsOn = initialTiming.SkipOutroEnabled };
        var tailLength=new CheckBox { Content="从片尾倒数", IsChecked=initialTiming.TailMs>0 };
        var globalDefaults=new CheckBox { Content="同时设为通用设置" };
        AutomationProperties.SetName(skipOutroToggle, "跳过片尾");
        var outro = new TextBox
        {
            Header = initialTiming.TailMs>0 ? "片尾长度（分:秒）" : "片尾开始位置（分:秒或百分比）",
            PlaceholderText = "00:00 或 90%",
            Text = initialTiming.FormatOutroInput(),
            MaxLength = 14, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        AutomationProperties.SetName(outro, "片尾开始位置或长度");
        tailLength.Click +=(_,_) =>
        {
            var reverse=tailLength.IsChecked==true;
            outro.Header=reverse ? "片尾长度（分:秒）" : "片尾开始位置（分:秒或百分比）";
            outro.PlaceholderText=reverse ? "01:30" : "42:00 或 90%";
            if (EpisodeTiming.TryNormalizeOutroInput(outro.Text,out var parsed,out _,out _))
            {
                var length=ViewModel.Service.LastSnapshot.LengthMs;
                var mark=parsed.IsPercent ? EpisodeTiming.OutroFromPercent(parsed.Percent,length) : parsed.Seconds*1000L;
                outro.Text=mark>0 && mark<length ? EpisodeTiming.FormatMinutesSeconds(length-mark) : "00:00";
            }
        };
        var outroError = CreateErrorText();
        var markOutro = new Button { Content = "当前位置设为片尾开始", HorizontalAlignment = HorizontalAlignment.Stretch };
        var preserveOutro = new ToggleSwitch { Header = "保留片尾彩蛋", IsOn = initialTiming.PreserveOutroBonus };
        AutomationProperties.SetName(preserveOutro, "保留片尾彩蛋");
        var outroBonus = new TextBox
        {
            Header = "片尾彩蛋长度（分:秒）",
            PlaceholderText = "00:00",
            Text = EpisodeTiming.FormatMinutesSeconds(initialTiming.OutroBonusMs),
            MaxLength = 12, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        AutomationProperties.SetName(outroBonus, "片尾彩蛋长度");
        var outroBonusError = CreateErrorText();
        var outroBonusPanel = new StackPanel { Spacing = 4, Children = { outroBonus, outroBonusError } };
        var outroGroupPanel = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { tailLength, outro, outroError, markOutro, preserveOutro, outroBonusPanel }
        };

        var groupsPanel = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                skipIntroToggle, introGroupPanel,
                new Border { Height = 1, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255)) },
                skipOutroToggle, outroGroupPanel
            }
        };

        void SyncGroupVisibility()
        {
            groupsPanel.Visibility = enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
            introGroupPanel.Visibility = skipIntroToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            introBonusPanel.Visibility = preserveIntro.IsOn ? Visibility.Visible : Visibility.Collapsed;
            outroGroupPanel.Visibility = skipOutroToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            outroBonusPanel.Visibility = preserveOutro.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }
        SyncGroupVisibility();
        enabled.Toggled += (_, _) => SyncGroupVisibility();
        skipIntroToggle.Toggled += (_, _) => SyncGroupVisibility();
        preserveIntro.Toggled += (_, _) => SyncGroupVisibility();
        skipOutroToggle.Toggled += (_, _) => SyncGroupVisibility();
        preserveOutro.Toggled += (_, _) => SyncGroupVisibility();

        static void ShowFieldError(TextBlock target, string? err)
        {
            target.Text = err ?? string.Empty;
            target.Visibility = string.IsNullOrEmpty(err) ? Visibility.Collapsed : Visibility.Visible;
        }

        void AttachTimeValidation(TextBox box, TextBlock errText, string defaultText)
        {
            box.TextChanged += (_, _) => ShowFieldError(errText, null);
            box.LostFocus += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(box.Text))
                {
                    box.Text = defaultText;
                    ShowFieldError(errText, null);
                    return;
                }
                if (EpisodeTiming.TryNormalizeTimeInput(box.Text, out _, out var normalized, out var err))
                {
                    if (!string.Equals(box.Text, normalized, StringComparison.Ordinal)) box.Text = normalized;
                    ShowFieldError(errText, null);
                }
                else
                {
                    ShowFieldError(errText, err);
                }
            };
        }

        AttachTimeValidation(intro, introError, "00:00");
        AttachTimeValidation(introBonus, introBonusError, "00:00");
        AttachTimeValidation(outroBonus, outroBonusError, "00:00");
        outro.TextChanged += (_, _) => ShowFieldError(outroError, null);
        outro.LostFocus += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(outro.Text))
            {
                outro.Text = "00:00";
                ShowFieldError(outroError, null);
                return;
            }
            if (EpisodeTiming.TryNormalizeOutroInput(outro.Text, out _, out var normalized, out var err))
            {
                if (!string.Equals(outro.Text, normalized, StringComparison.Ordinal)) outro.Text = normalized;
                ShowFieldError(outroError, null);
            }
            else
            {
                ShowFieldError(outroError, err);
            }
        };

        var message = new TextBlock { Text = "本节目各集共用。设为通用后，其他没有单独设置的节目也会使用。", TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "保存", Style = Application.Current.Resources["PrimaryButtonStyle"] as Style, HorizontalAlignment = HorizontalAlignment.Stretch };
        var clear = new Button { Content = "跟随通用设置", HorizontalAlignment = HorizontalAlignment.Stretch };

        async Task MarkAsync(bool isIntro)
        {
            try
            {
                await ViewModel.SetTimingFromPositionAsync(isIntro);
                tailLength.IsChecked=ViewModel.Timing.TailMs>0;
                intro.Text = EpisodeTiming.FormatMinutesSeconds(ViewModel.Timing.IntroEndMs);
                outro.Text = ViewModel.Timing.FormatOutroInput();
                skipIntroToggle.IsOn = ViewModel.Timing.SkipIntroEnabled;
                skipOutroToggle.IsOn = ViewModel.Timing.SkipOutroEnabled;
                enabled.IsOn = ViewModel.SkipEnabled;
                ShowFieldError(introError, null);
                ShowFieldError(outroError, null);
                SyncGroupVisibility();
                message.Text = ViewModel.TimingMessage;
            }
            catch (Exception ex) { message.Text = ex.Message; }
        }

        markIntro.Click += async (_, _) => await MarkAsync(true);
        markOutro.Click += async (_, _) => await MarkAsync(false);
        clear.Click += async (_, _) =>
        {
            try
            {
                await ViewModel.RestoreGlobalTimingAsync();
                var restored=ViewModel.Timing;
                skipIntroToggle.IsOn=restored.SkipIntroEnabled;
                skipOutroToggle.IsOn=restored.SkipOutroEnabled;
                preserveIntro.IsOn=restored.PreserveIntroBonus;
                preserveOutro.IsOn=restored.PreserveOutroBonus;
                tailLength.IsChecked=restored.TailMs>0;
                intro.Text=EpisodeTiming.FormatMinutesSeconds(restored.IntroEndMs);
                outro.Text=restored.FormatOutroInput();
                introBonus.Text=EpisodeTiming.FormatMinutesSeconds(restored.IntroPreserveMs);
                outroBonus.Text=EpisodeTiming.FormatMinutesSeconds(restored.OutroBonusMs);
                globalDefaults.IsChecked=false;
                ShowFieldError(introError, null);
                ShowFieldError(introBonusError, null);
                ShowFieldError(outroError, null);
                ShowFieldError(outroBonusError, null);
                SyncGroupVisibility();
                message.Text = ViewModel.TimingMessage;
            }
            catch (Exception ex) { message.Text = ex.Message; }
        };

        save.Click += async (_, _) =>
        {
            var timing = ViewModel.Timing;
            var introSeconds = (int)(timing.IntroEndMs / 1000);
            var introBonusSeconds = (int)(timing.IntroPreserveMs / 1000);
            var outroSeconds = (int)((timing.TailMs>0 ? timing.TailMs : timing.OutroStartMs) / 1000);
            var outroPercent = timing.OutroStartPercent;
            var outroBonusSeconds = (int)(timing.OutroBonusMs / 1000);

            TextBox? firstInvalid = null;
            if (enabled.IsOn && skipIntroToggle.IsOn)
            {
                if (string.IsNullOrWhiteSpace(intro.Text)) intro.Text = "00:00";
                if (EpisodeTiming.TryNormalizeTimeInput(intro.Text, out var parsedIntro, out var fmtIntro, out var errIntro))
                {
                    intro.Text = fmtIntro;
                    introSeconds = parsedIntro;
                    ShowFieldError(introError, null);
                }
                else
                {
                    ShowFieldError(introError, errIntro);
                    firstInvalid ??= intro;
                }

                if (preserveIntro.IsOn)
                {
                    if (string.IsNullOrWhiteSpace(introBonus.Text)) introBonus.Text = "00:00";
                    if (EpisodeTiming.TryNormalizeTimeInput(introBonus.Text, out var parsedIntroBonus, out var fmtIntroBonus, out var errIntroBonus))
                    {
                        introBonus.Text = fmtIntroBonus;
                        introBonusSeconds = parsedIntroBonus;
                        ShowFieldError(introBonusError, null);
                    }
                    else
                    {
                        ShowFieldError(introBonusError, errIntroBonus);
                        firstInvalid ??= introBonus;
                    }
                }
            }

            if (enabled.IsOn && skipOutroToggle.IsOn)
            {
                if (string.IsNullOrWhiteSpace(outro.Text)) outro.Text = "00:00";
                if (EpisodeTiming.TryNormalizeOutroInput(outro.Text, out var parsedOutro, out var fmtOutro, out var errOutro))
                {
                    outro.Text = fmtOutro;
                    outroSeconds = parsedOutro.IsPercent ? 0 : parsedOutro.Seconds;
                    outroPercent = parsedOutro.IsPercent ? parsedOutro.Percent : 0;
                    if (parsedOutro.IsPercent && tailLength.IsChecked==true)
                    {
                        ShowFieldError(outroError,"倒数模式请填写时长。");
                        firstInvalid ??= outro;
                    }
                    else ShowFieldError(outroError, null);
                }
                else
                {
                    ShowFieldError(outroError, errOutro);
                    firstInvalid ??= outro;
                }

                if (preserveOutro.IsOn)
                {
                    if (string.IsNullOrWhiteSpace(outroBonus.Text)) outroBonus.Text = "00:00";
                    if (EpisodeTiming.TryNormalizeTimeInput(outroBonus.Text, out var parsedOutroBonus, out var fmtOutroBonus, out var errOutroBonus))
                    {
                        outroBonus.Text = fmtOutroBonus;
                        outroBonusSeconds = parsedOutroBonus;
                        ShowFieldError(outroBonusError, null);
                    }
                    else
                    {
                        ShowFieldError(outroBonusError, errOutroBonus);
                        firstInvalid ??= outroBonus;
                    }
                }
            }

            if (firstInvalid is not null)
            {
                message.Text = "请先修正标红字段后再保存。";
                firstInvalid.Focus(FocusState.Programmatic);
                return;
            }

            try
            {
                static double PreservePrecision(int seconds, long existingMs) =>
                    seconds > 0 && seconds == existingMs / 1000 ? existingMs / 1000d : seconds;
                var updated = new EpisodeTiming
                {
                    TailMs=tailLength.IsChecked==true && outroPercent<=0 ?
                        (long)Math.Round(PreservePrecision(outroSeconds,timing.TailMs)*1000) : 0,
                    IntroPreserveMs = (long)Math.Round(PreservePrecision(introBonusSeconds,timing.IntroPreserveMs)*1000),
                    OutroBonusMs = (long)Math.Round(PreservePrecision(outroBonusSeconds,timing.OutroBonusMs)*1000),
                    PreserveIntroBonus = preserveIntro.IsOn,
                    PreserveOutroBonus = preserveOutro.IsOn,
                    SkipIntroEnabled = skipIntroToggle.IsOn,
                    SkipOutroEnabled = skipOutroToggle.IsOn,
                    OutroStartPercent = outroPercent
                };
                await ViewModel.SaveTimingAsync(
                    PreservePrecision(introSeconds, timing.IntroEndMs),
                    outroPercent > 0 || updated.TailMs>0 ? 0 : PreservePrecision(outroSeconds, timing.OutroStartMs),
                    enabled.IsOn, updated,globalDefaults.IsChecked==true);
                intro.Text = EpisodeTiming.FormatMinutesSeconds(ViewModel.Timing.IntroEndMs);
                outro.Text = ViewModel.Timing.FormatOutroInput();
                message.Text = ViewModel.TimingMessage;
            }
            catch (Exception ex) { message.Text = ex.Message; }
        };

        var actionRow = new Grid { ColumnSpacing = 8 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(clear, 0);
        Grid.SetColumn(save, 1);
        actionRow.Children.Add(clear);
        actionRow.Children.Add(save);
        var content = new StackPanel
        {
            Width = 340,
            Padding = new Thickness(0, 0, 12, 0),
            Spacing = 12,
            Children = { enabled, groupsPanel, globalDefaults, message, actionRow }
        };
        var flyout = new Flyout
        {
            FlyoutPresenterStyle = CreatePlayerScrollableFlyoutStyle(Math.Max(260, ActualHeight - 120)),
            Content = content
        };
        flyout.Closed += (_, _) => { _timingFlyout = null; if (IsLoaded) ShowControls(); };
        _timingFlyout = flyout;
        var fromBottomBar = sender is MenuFlyoutItem item && string.Equals(item.Text, "设置片头片尾", StringComparison.Ordinal);
        PlaybackOptionsFlyout.Hide();
        SkipButton.Flyout?.Hide();
        if (fromBottomBar && SkipButton.Visibility == Visibility.Visible)
            flyout.ShowAt(SkipButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
        else
            flyout.ShowAt(PlaybackOptionsButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private async void OnCastClick(object sender, RoutedEventArgs e) => await ViewModel.ShowCastingPickerAsync(CastButton);

    private async void OnStopCastingClick(object sender, RoutedEventArgs e)
    {
        try { await ViewModel.StopCastingAsync(resume: true); }
        catch (Exception ex)
        {
            Diagnostics.Log($"接回播放失败 (0x{ex.HResult:X8})");
            if (IsLoaded) ShowPlaybackToast("请在本机重新打开此媒体", positive: false);
        }
    }

    private void OnDanmakuToggleClick(object sender, RoutedEventArgs e)
    {
        MotionService.PulseElement(DanmakuToggleButton, 0.88f);
        _ = ToggleDanmakuAsync();
    }

    private async Task ToggleDanmakuAsync()
    {
        try
        {
            if (!_danmakuPrefsLoaded) await ReadDanmakuPreferencesAsync();
            // Instant 0ms visual toggle — persist asynchronously via debounced timer
            _danmaku = _danmaku with { Enabled = !_danmaku.Enabled };
            UpdateDanmakuToggle();
            DanmakuLayer.SetPreferences(_danmaku);
            ShowOsd(_danmaku.Enabled ? "弹幕已开启" : "弹幕已关闭");
            QueueSaveDanmakuPreferences();
            ShowControls();
            if (IsLoaded && _danmaku.Enabled && _rawComments.Length == 0)
                await ReloadDanmakuAsync(false);
        }
        catch (Exception ex) { ViewModel.QualityMessage = ex.Message; }
    }

    private async Task RefreshDanmakuToggleAsync()
    {
        try
        {
            await ReadDanmakuPreferencesAsync();
            UpdateDanmakuToggle();
        }
        catch (Exception) { }
    }

    private void UpdateDanmakuToggle()
    {
        if (DanmakuOnIndicator is null) return;
        DanmakuOnIndicator.Visibility = _danmaku.Enabled ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(DanmakuToggleButton, _danmaku.Enabled ? "关闭弹幕 (D · 右键设置)" : "显示弹幕 (D · 右键设置)");
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        var anchor = sender as ButtonBase ?? (InlineSound.Visibility == Visibility.Visible ? InlineMute : VolumeButton);
        if (anchor.IsLoaded && !ViewModel.IsMusicMode) MotionService.PulseElement(anchor, 0.88f);
        ViewModel.SetMuted(!ViewModel.IsMuted);
        ShowOsd(ViewModel.Volume == 0 ? "已静音" : $"音量 {ViewModel.Volume}%");
    }

    private void OnScrubStarted(object? sender, EventArgs e)
    {
        _hideTimer.Stop();
        ViewModel.BeginSeek();
    }

    private void OnScrubMoved(object? sender, double milliseconds) => ViewModel.PreviewSeek(milliseconds);

    private void OnScrubCanceled(object? sender, EventArgs e) => ViewModel.CancelSeek();

    private void OnSeekRequested(object? sender, double milliseconds)
    {
        ViewModel.EndSeek(milliseconds);
        ShowControls();
    }

    private void StepRate(int delta)
    {
        var idx = Array.IndexOf(Rates, Rates.MinBy(r => Math.Abs(r - ViewModel.Rate)));
        var nextIdx = Math.Clamp(idx + delta, 0, Rates.Length - 1);
        _ = ViewModel.ChooseRateAsync(Rates[nextIdx]);
        ShowOsd($"倍速 {ViewModel.Rate:0.##}x");
    }

    private void OnPlayerPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (AnyFlyoutOpen() || XamlRoot is not { } root) return;
        var focused = FocusManager.GetFocusedElement(root);
        if (focused is TextBox or NumberBox or PasswordBox or RichEditBox) return;
        if ((focused is Slider or Selector) && e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down) return;
        var ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        var alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;
        if (ctrl && !alt && e.Key == VirtualKey.O)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) _ = OpenLocalFilesInteractiveAsync();
            return;
        }
        if (ctrl || alt) return;
        if (e.Key == VirtualKey.Tab)
        {
            if (!_controlsVisible) ShowControls();
            return;
        }
        // Space belongs to the keyboard-focused control. A pointer click must
        // still leave the familiar space-to-pause shortcut available.
        if (e.Key == VirtualKey.Space && focused is Control { FocusState: FocusState.Keyboard } &&
            focused is ButtonBase or ToggleSwitch or Selector or ComboBoxItem) return;
        if (e.KeyStatus.WasKeyDown && e.Key is VirtualKey.M or VirtualKey.F or VirtualKey.P or
            VirtualKey.D or VirtualKey.N or VirtualKey.A)
        {
            e.Handled = true;
            return;
        }
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.Space:
                e.Handled = true;
                if (e.KeyStatus.WasKeyDown || !ViewModel.HasMedia || ViewModel.ShowStatusPanel) break;
                MotionService.PulseElement(PlayPauseButton, 0.88f);
                ViewModel.TogglePauseCommand.Execute(null);
                ShowOsd(ViewModel.IsPlaying ? "继续播放" : "已暂停");
                ShowControls();
                break;
            case VirtualKey.F:
                ViewModel.FullScreenCommand.Execute(null);
                e.Handled = true;
                break;
            case VirtualKey.M:
                OnMuteClick(this, e);
                ShowControls();
                e.Handled = true;
                break;
            case VirtualKey.P:
                if (shift)
                {
                    if (!e.KeyStatus.WasKeyDown) ViewModel.CompactOverlayCommand.Execute(null);
                }
                else if (_compactLayout) break;
                else if (PlaylistFlyout.IsOpen) PlaylistFlyout.Hide();
                else if (ViewModel.HasPlaylist)
                {
                    ShowControls();
                    PlaylistFlyout.ShowAt(PlaylistButton);
                }
                e.Handled = true;
                break;
            case VirtualKey.D:
                _ = ToggleDanmakuAsync();
                e.Handled = true;
                break;
            case VirtualKey.A:
                ViewModel.SetAspectMode((ViewModel.AspectModeIndex + 1) % PlayerViewModel.AspectModeNames.Length);
                ShowOsd($"画面比例：{ViewModel.AspectModeName}");
                e.Handled = true;
                break;
            case VirtualKey.I:
                if (!e.KeyStatus.WasKeyDown) ViewModel.ShowMediaInfo = !ViewModel.ShowMediaInfo;
                e.Handled = true;
                break;
            case VirtualKey.N:
                if (ViewModel.CanNext)
                {
                    ViewModel.NextEpisodeCommand.Execute(null);
                    ShowOsd("下一集");
                }
                e.Handled = true;
                break;
            case VirtualKey.J:
                ViewModel.SeekBy(-15);
                ShowOsd("后退 15 秒");
                ShowControls();
                e.Handled = true;
                break;
            case VirtualKey.L:
                ViewModel.SeekBy(15);
                ShowOsd("前进 15 秒");
                ShowControls();
                e.Handled = true;
                break;
            case VirtualKey.Z:
                ViewModel.AdjustSubtitleDelay(-500);
                ShowOsd($"字幕前移（当前 {ViewModel.SubtitleDelayMs / 1000.0:+0.###;-0.###;0}s）");
                e.Handled = true;
                break;
            case VirtualKey.X:
                ViewModel.AdjustSubtitleDelay(500);
                ShowOsd($"字幕后移（当前 {ViewModel.SubtitleDelayMs / 1000.0:+0.###;-0.###;0}s）");
                e.Handled = true;
                break;
            case (VirtualKey)190: // '.' frame step
                ViewModel.StepFrame();
                ShowOsd("下一帧");
                e.Handled = true;
                break;
            case (VirtualKey)219: // '[' slower
                StepRate(-1);
                e.Handled = true;
                break;
            case (VirtualKey)221: // ']' faster
                StepRate(1);
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                if (_compactLayout) ViewModel.CompactOverlayCommand.Execute(null);
                else if (PlaybackHost.IsPlayerFullScreen)
                {
                    ViewModel.FullScreenCommand.Execute(null);
                    ShowControls();
                }
                else OnBackClick(this, e);
                e.Handled = true;
                break;
            case VirtualKey.Left:
                var backStep = shift ? -15 : -ViewModel.SeekStepSeconds;
                ViewModel.SeekBy(backStep);
                ShowOsd($"后退 {-backStep} 秒");
                ShowControls();
                e.Handled = true;
                break;
            case VirtualKey.Right:
                var fwdStep = shift ? 15 : ViewModel.SeekStepSeconds;
                ViewModel.SeekBy(fwdStep);
                ShowOsd($"前进 {fwdStep} 秒");
                ShowControls();
                e.Handled = true;
                break;
            case VirtualKey.Up:
                ViewModel.Volume = Math.Min(100, ViewModel.Volume + 5);
                ShowOsd($"音量 {ViewModel.Volume}%");
                ShowControls();
                e.Handled = true;
                break;
            case VirtualKey.Down:
                ViewModel.Volume = Math.Max(0, ViewModel.Volume - 5);
                ShowOsd(ViewModel.Volume == 0 ? "已静音" : $"音量 {ViewModel.Volume}%");
                ShowControls();
                e.Handled = true;
                break;
        }
    }
}
