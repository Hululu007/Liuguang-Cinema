using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using TV.Services;
using TV.Controls;
using TV.Models;
using TV.ViewModels;
using TV.Views;
using TV.Services.Library;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Updates;

namespace TV;

public sealed partial class MainWindow : Window, IDisposable
{
    internal PointerFeedback PointerFeedback { get; }
    private string _currentTag = string.Empty;
    private int _pageDirection;
    private PageTransitionKind _pendingTransition = PageTransitionKind.TopLevel;
    private readonly record struct PageAppearance(ElementTheme Theme, bool Summer, bool HighContrast, TypePreferences Typography);
    private readonly Dictionary<Type, PageAppearance> _detachedPages = [];
    private PageAppearance Appearance => new(ShellRoot.ActualTheme, ThemeResources.IsSummer, ThemeResources.IsHighContrast, AppTypography.Current);
    private readonly NavigationRailController? _navRail;
    private bool _fullScreen;
    private bool _compact;
    private OverlappedPresenter? _playerOverlappedPresenter;
    private OverlappedPresenterState? _overlappedState;
    private SystemBackdrop? _defaultSystemBackdrop;
    private bool _leavingPlayer;
    private Task? _leavePlayerTask;
    private readonly WindowTray? _tray;
    private WindowCloseBehavior _closeBehavior;
    private bool _titleInputQueued;
    private RectInt32[]? _titleInputRegions;
    private long _lastCastAlert;
    private static readonly SolidColorBrush PlayerBlackBrush = new(Colors.Black);
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;
    private const int DwmCornerDefault = 0;
    private const int DwmCornerDoNotRound = 1;
    private const int DwmColorDefault = -1;
    private const int DwmColorNone = -2;
    private sealed record NavigationEntry(string Tag, VodCardViewModel? Detail = null, PlaybackRequest? Playback = null);
    private readonly Stack<NavigationEntry> _back = new();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowFlash
    {
        public uint Size;
        public nint Window;
        public uint Flags, Count, Timeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref WindowFlash flash);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint type);

    public MainWindow() : this(null) { }

    private MainWindow(MainWindow? owner)
    {
        _owner=owner;
        InitializeComponent();
        PointerFeedback = new(ShellRoot);
        if (IsPlaybackOnly)
        {
            AppTitleBar.Children.Remove(NavPane);
            AppBackdrop.Visibility = Visibility.Collapsed;
        }
        else
        {
            try
            {
                if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
                    SystemBackdrop = new MicaBackdrop();
            }
            catch (Exception ex) { Diagnostics.Log($"Mica 背景不可用，已降级纯色背景: {ex.GetType().Name}"); }
        }
        _defaultSystemBackdrop = SystemBackdrop;
        ExtendsContentIntoTitleBar = true;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        catch (Exception ex) { Diagnostics.Log($"标题栏高度定制不可用: {ex.GetType().Name}"); }
        RestorePlacement();
        AppWindow.Changed += (_, args) =>
        {
            CapturePlacement();
            var overlappedState = (AppWindow.Presenter as OverlappedPresenter)?.State;
            var stateChanged = overlappedState != _overlappedState;
            _overlappedState = overlappedState;
            var minimized = overlappedState == OverlappedPresenterState.Minimized;
            if (_owner==null) MotionService.SetWindowMinimized(minimized);
            if (minimized && stateChanged) App.Services.TrimIdleMemory(24);
            if (args.DidPresenterChange || stateChanged)
            {
                UpdateWindowChrome();
                UpdatePaneLayout();
            }
            else if (args.DidSizeChange || args.DidPositionChange)
            {
                ScheduleTitleBarInput();
            }
        };
        Title = "流光影院";
        TryApplyWindowIcon();
        Diagnostics.Log("MainWindow initialized");
        MotionService.AttachTactile(BackButton, 1.04f, 0.94f, 0f);
        if (!IsPlaybackOnly)
        {
            _navRail = NavigationMotion.AttachHorizontalList(NavList, NavPaneContent, FloatingNavIndicator,
                HorizontalIndicatorMode.BottomAccentBar, TopNavigation);
            TopNavigation.SizeChanged += OnTitleBarSizeChanged;
            NavSearchButton.SizeChanged += OnTitleBarSizeChanged;
            MotionService.AttachTactile(NavSearchButton, 1.015f, 0.975f, 0f);
            App.Services.AttachSnifferHost(BackgroundBrowserHost);
        }
        ViewModel=owner?.ViewModel ?? new MainViewModel(App.Services,DispatcherQueue);
        if (!IsPlaybackOnly) App.Services.SiteLink.Synced += LinkedDataChanged;
        if (IsPlaybackOnly) ViewModel.Player.PropertyChanged+=OnPlayerTitleChanged;
        Diagnostics.Log("ViewModel initialized");
        ShellRoot.DataContext = ViewModel;
        ContentFrame.Navigated += (_, args) =>
        {
            PointerFeedback.Clear();
            if (args.Content is FrameworkElement page)
            {
                if (page is PlayerPage player) player.PlaybackHost=this;
                page.DataContext = _currentTag switch
                {
                    "live" => ViewModel.Live, "library" => ViewModel.Library, "bilibili" => ViewModel.Bilibili, "settings" => ViewModel.Settings,
                    "boards" or "widgets" => null, "player" => ViewModel.Player, "search" => ViewModel.Search, "cloud" => ViewModel.CloudDrive, _ => ViewModel.Vod
                };
                if (page is Page { NavigationCacheMode: not Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled } cached &&
                    _detachedPages.Remove(page.GetType(), out var previousAppearance) && previousAppearance != Appearance)
                {
                    if (cached.IsLoaded) RefreshPageResources(cached);
                    else cached.Loaded += OnCachedPageAttached;
                }
                MotionService.EnterPage(page, _pendingTransition, _pageDirection);
            }
        };
        if (owner==null)
        {
            ViewModel.PresentPlayback=PresentPlaybackAsync;
            ViewModel.NavigationRequested+=OnNavigationRequested;
            ViewModel.Player.FullScreenRequested+=OnFullScreenRequested;
            ViewModel.Player.CompactOverlayRequested+=OnCompactOverlayRequested;
        }
        ShellRoot.ActualThemeChanged += (_, _) =>
        {
            UpdateWindowChrome();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (_closing) return;
                if (_palette==2 && ThemeResources.IsSummer!=SummerNow) ApplyPalette();
                if (!string.IsNullOrEmpty(_currentTag)) UpdateNavVisuals(_currentTag);
            });
        };
        ShellRoot.SizeChanged += (_, _) => UpdatePaneLayout();
        AppTypography.Changed += OnTypographyChanged;
        var backShortcut = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.Left,
            Modifiers = Windows.System.VirtualKeyModifiers.Menu
        };
        backShortcut.Invoked += (_, args) => { GoBack(); args.Handled = true; };
        ShellRoot.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        ShellRoot.KeyboardAccelerators.Add(backShortcut);
        if (!IsPlaybackOnly)
        {
            var searchShortcut = new KeyboardAccelerator
            {
                Key = Windows.System.VirtualKey.F,
                Modifiers = Windows.System.VirtualKeyModifiers.Control
            };
            searchShortcut.Invoked += (_, args) => { if (!DialogKit.HasActiveDialog) OpenSearch(); args.Handled = true; };
            ShellRoot.KeyboardAccelerators.Add(searchShortcut);
            var quickSearch = new KeyboardAccelerator { Key = Windows.System.VirtualKey.K, Modifiers = Windows.System.VirtualKeyModifiers.Control };
            quickSearch.Invoked += (_, args) => { if (!DialogKit.HasActiveDialog) OpenSearch(); args.Handled = true; };
            ShellRoot.KeyboardAccelerators.Add(quickSearch);

            var refreshShortcut = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
            refreshShortcut.Invoked += (_, args) => { RefreshCurrentPage(); args.Handled = true; };
            ShellRoot.KeyboardAccelerators.Add(refreshShortcut);
        }
        _tray = new WindowTray(WinRT.Interop.WindowNative.GetWindowHandle(this), DispatcherQueue, Title, Activate,
            () => _ = ShutdownAsync(), allowTrayIcon: !IsPlaybackOnly);
        _tray.PreferencesChanged += () =>
        {
            if (_closing) return;
            MotionService.RefreshSystemPreferences();
            UpdateWindowChrome();
        };
        Activated += (_, args) =>
        {
            if (!_closing && args.WindowActivationState == WindowActivationState.Deactivated)
            {
                PointerFeedback.Clear();
                AppBackdrop.SuspendPointer();
                GlassOpticsEngine.ReleasePointer(ShellRoot.XamlRoot);
                MotionService.ReleasePointer(ShellRoot.XamlRoot);
            }
        };
        _tray.VisibilityChanged += (_, _) =>
        {
            var hidden = _tray.IsHidden;
            if (_owner==null) MotionService.SetWindowMinimized(hidden);
            if (hidden) App.Services.TrimIdleMemory(16);
        };
        _tray.EndingSession += () =>
        {
            try
            {
                if (_currentTag == "player") ViewModel.Player.FlushHistoryOnExit();
                App.Services.Database.CheckpointWalSynchronously();
                Diagnostics.Shutdown();
            }
            catch { }
        };
        AppWindow.Closing += OnClosing;
        if (owner!=null) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closing) return;
            if (App.PlayerOnly && (App.StartupVideoPaths.Count > 0 || App.StartupVideoPath is not null))
            {
                Navigate("player");
                try
                {
                    var paths = App.StartupVideoPaths.Count > 0 ? App.StartupVideoPaths : [App.StartupVideoPath!];
                    _ = ViewModel.Player.LoadAsync(LocalMediaService.CreateRequest(paths[0], paths));
                }
                catch (Exception ex) { ViewModel.Player.StatusMessage = ex.Message; }
            }
            else Navigate("vod");
            _ = LoadPreferencesAsync();
            if (!IsPlaybackOnly) _ = RunDeferredStartupTasksAsync();
#if WINUI_PLAYBACK_QA
            if (!IsPlaybackOnly) _ = ExerciseWindowPlaybackAsync();
#endif
        });
    }

    private void RefreshCurrentPage()
    {
        if (_closing || IsPlaybackOnly) return;
        switch (_currentTag)
        {
            case "vod": ViewModel.Vod.ReloadCommand.Execute(null); break;
            case "widgets" when ContentFrame.Content is WidgetsPage widgets: widgets.Refresh(); break;
            case "library" when ContentFrame.Content is LibraryPage library: library.Refresh(); break;
            case "live": ViewModel.Live.ReloadCommand.Execute(null); break;
            case "cloud": _ = ViewModel.CloudDrive.RefreshCurrentAsync(); break;
            case "bilibili" when ContentFrame.Content is BilibiliLibraryPage bili: bili.Refresh(); break;
        }
    }

    private async Task RunDeferredStartupTasksAsync()
    {
        try
        {
            // Automatically upgrade legacy/outdated adapter packs after an app upgrade without blocking first frame.
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (_closing) return;
            try
            {
                var packSummary = await App.Services.RepoPacks.AutoUpgradeOnAppUpdateAsync(
                    App.Services.Database, App.Services.Updates.CurrentDisplayVersion).ConfigureAwait(false);
                if (packSummary.UpgradedCount > 0)
                    Diagnostics.Log($"[RepoPack] Startup auto-upgrade updated {packSummary.UpgradedCount} pack(s): {string.Join(", ", packSummary.UpgradedNames)}");
            }
            catch (Exception ex) { Diagnostics.Log($"[RepoPack] Startup auto-upgrade skipped: {ex.GetType().Name} {ex.Message}"); }

            // Defer background update check so it never competes with first-frame render or Vod home loading.
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (_closing) return;
            var autoCheck = await App.Services.Database.GetSettingAsync("updates.autoCheck").ConfigureAwait(false);
            if (autoCheck != "false")
            {
                var lastCheck = await App.Services.Database.GetSettingAsync("updates.lastCheck").ConfigureAwait(false);
                var due = !DateTimeOffset.TryParse(lastCheck, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var checkedAt)
                    || DateTimeOffset.UtcNow - checkedAt >= TimeSpan.FromHours(12);
                if (due && !_closing)
                    DispatcherQueue.TryEnqueue(() => { if (!_closing) _ = ViewModel.Settings.CheckUpdatesOnStartupAsync(); });
            }

            // Low-priority throttled idle maintenance (at most once per 24h) to keep SQLite & cache lean.
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            if (_closing) return;
            var lastMaint = await App.Services.Database.GetSettingAsync("maintenance.lastRun").ConfigureAwait(false);
            var maintDue = !DateTimeOffset.TryParse(lastMaint, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var ranAt)
                || DateTimeOffset.UtcNow - ranAt >= TimeSpan.FromHours(24);
            if (!maintDue || _closing) return;

            await TV.Services.Spider.ExternalSpiderPolicy.RemoveLegacyCredentialFilesAsync(App.Services.Database).ConfigureAwait(false);
            await App.Services.Database.PruneExpiredMetadataAsync().ConfigureAwait(false);
            await Task.Run(TV.Services.Imaging.ImageCacheService.CleanupDisk).ConfigureAwait(false);
            if (!_closing)
            {
                await App.Services.Database.SetSettingAsync("maintenance.lastRun",
                    DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
            }
        }
        catch (Exception) { }
    }

    private int _palette;
    private bool _summerLight;
    private bool _summerDark;
    private bool SummerNow => ShellRoot.ActualTheme==ElementTheme.Light ? _summerLight : _summerDark;

    public void SetTheme(int theme,bool? summerLight=null,bool? summerDark=null)
    {
        _palette=theme;
        _summerLight=summerLight ?? (App.Services.Database.TryGetCachedSetting("theme.light")=="summerLight");
        _summerDark=summerDark ?? (App.Services.Database.TryGetCachedSetting("theme.dark")=="summerNight");
        ApplyPalette();
    }

    private void ApplyPalette()
    {
        if (Content is not FrameworkElement root) return;
        if (_palette==2) root.RequestedTheme=ElementTheme.Default;
        ThemeResources.Apply(root,_palette,SummerNow);
    }

    private void TryApplyWindowIcon()
    {
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "App.ico");
            if (File.Exists(iconPath))
                AppWindow.SetIcon(iconPath);
        }
        catch (Exception ex) { Diagnostics.Log($"窗口图标设置跳过: {ex.GetType().Name}"); }
    }

    private void LinkedDataChanged(bool preferences)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_closing) return;
            try
            {
                if (preferences)
                {
                    ViewModel.TryGetSettings()?.ApplyLinkedPreferences();
                    await LoadPreferencesAsync();
                    ViewModel.TryGetSettings()?.ApplyPalette();
                }
                if (!_closing && ViewModel.LoadedLibrary is { } library && !library.LoadCommand.IsRunning)
                    await library.LoadCommand.ExecuteAsync(null);
            }
            catch (Exception ex) { Diagnostics.Log($"联动后刷新失败: {ex.GetType().Name}"); }
        });
    }

    private async Task LoadPreferencesAsync()
    {
        try
        {
            var settings = App.Services.Database;
            var theme = await settings.GetSettingAsync("ui.theme");
            if (_closing) return;
            SetTheme(int.TryParse(theme, out var style) ? style : 4);
            await AppTypography.RestoreAsync(ShellRoot);
            if (_closing) return;
            MotionService.Enabled = await settings.GetSettingAsync("ui.animations") != "false";
            App.Services.KeepAwake.Enabled = await settings.GetSettingAsync(TV.Services.Playback.PlaybackKeepAwakeService.SettingKey) != "false";
            if (_tray is not null) _tray.Enabled = await settings.GetSettingAsync("ui.minimizeToTray") != "false";
            if (int.TryParse(await settings.GetSettingAsync("ui.closeBehavior"), out var closeBehavior) &&
                Enum.IsDefined((WindowCloseBehavior)closeBehavior))
                _closeBehavior = (WindowCloseBehavior)closeBehavior;
            else _closeBehavior=default;
        }
        catch (Exception ex) { Diagnostics.Log($"窗口设置读取失败: {ex.Message}"); }
    }

    internal void SetMinimizeToTray(bool enabled) { if (_tray is not null) _tray.Enabled = enabled; }
    internal void SetCloseBehavior(WindowCloseBehavior behavior) => _closeBehavior = behavior;
    internal void RestoreWindow()
    {
        if (_closing) return;
        if (_tray is not null) _tray.Restore();
        else Activate();
    }

    public MainViewModel ViewModel { get; }

    public void Navigate(string tag)
    {
        if (IsPlaybackOnly && tag != "player") return;
        if (tag=="player" && _playbackWindow!=null) { _playbackWindow.RestoreWindow(); return; }
        if (_currentTag == tag || _leavingPlayer || _closing) return;
        _ = NavigateAsync(tag, false);
    }

    public void GoBack()
    {
        if (IsPlaybackOnly)
        {
            if (_fullScreen || _compact)
            {
                SetPlayerPresenter(AppWindowPresenterKind.Overlapped);
                return;
            }
            _ = ShutdownAsync();
            return;
        }
        if (_leavingPlayer || _closing) return;
        if (_fullScreen || _compact)
        {
            SetPlayerPresenter(AppWindowPresenterKind.Overlapped);
            return;
        }
        if (ContentFrame.Content is WidgetsPage widgets && widgets.ReturnToCategories()) return;
        if (_back.TryPop(out var previous)) _ = NavigateAsync(previous.Tag, true, previous);
    }

    private async Task NavigateAsync(string tag, bool goingBack, NavigationEntry? restoring = null)
    {
        if (tag=="cast" && !await ReleasePlaybackWindowAsync()) return;
        if (_closing) return;
        var previous = _currentTag;
        var resume = previous == "player" && tag == "search" ? ViewModel.Player.GetResumeRequest() : null;
        if (previous == "player")
        {
            _leavingPlayer = true;
            try { await (_leavePlayerTask = ViewModel.Player.PrepareLeaveAsync()); }
            finally { _leavingPlayer = false; }
            if (_closing) return;
            SetPlayerPresenter(AppWindowPresenterKind.Overlapped);
        }
        if (previous == "cast" && ContentFrame.Content is CastPage cast)
        {
            _leavingPlayer = true;
            try { await cast.StopAsync(); }
            finally { _leavingPlayer = false; }
            if (_closing) return;
        }
        if (previous == "search" && tag != "detail") ViewModel.Search.CancelPending();
        if (!goingBack && previous.Length > 0)
        {
            if (tag is "player" or "detail" or "search" or "bilibili")
                _back.Push(new NavigationEntry(previous, previous == "detail" ? ViewModel.Vod.SelectedCard : null, resume));
            else
            {
                while (previous is "player" or "detail" or "search" or "bilibili" && _back.TryPop(out var parent))
                {
                    if (previous == "search") ViewModel.Search.CancelPending();
                    previous = parent.Tag;
                }
                if (previous != tag && previous is not ("player" or "detail" or "search" or "bilibili")) _back.Push(new NavigationEntry(previous));
                ViewModel.Vod.SelectedCard = null;
            }
        }
        if (_currentTag == "detail" && tag != "player") ViewModel.Vod.SelectedCard = null;
        NavigateCore(tag, goingBack);
        if (tag == "detail" && restoring?.Detail is { } detail) ViewModel.Vod.SelectedCard = detail;
        if (tag == "player" && restoring?.Playback is { } playback) _ = ViewModel.Player.LoadAsync(playback);
        if (tag != "player" && _pendingUpdate is { } update)
        {
            _pendingUpdate = null;
            DispatcherQueue.TryEnqueue(async () => await ShowUpdateAsync(update));
        }
    }

    private void OnCachedPageAttached(object sender, RoutedEventArgs e)
    {
        if (sender is not Page cached) return;
        cached.Loaded -= OnCachedPageAttached;
        if (ReferenceEquals(ContentFrame.Content, cached)) RefreshPageResources(cached);
    }

    private void RefreshPageResources(Page page)
    {
        // Detached pages miss theme-resource invalidation, including changes that keep the
        // same light/dark mode. Refresh only the returning page and restore inheritance.
        if (page.RequestedTheme != ElementTheme.Default) return;
        page.RequestedTheme = ShellRoot.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        page.ClearValue(FrameworkElement.RequestedThemeProperty);
    }

    private void NavigateCore(string tag, bool goingBack)
    {
        Diagnostics.Log($"NavigateCore tag={tag} prev={_currentTag}");
        var previous = _currentTag;
        _currentTag = tag;
        if (tag == "player") App.Services.TrimIdleMemory(24);
        var oldTab = Array.IndexOf(PrimaryTags, previous);
        var newTab = Array.IndexOf(PrimaryTags, tag);
        _pageDirection = oldTab >= 0 && newTab >= 0 ? Math.Sign(newTab - oldTab) : 0;
        _pendingTransition = tag == "player" || tag == previous || string.IsNullOrEmpty(previous)
            ? PageTransitionKind.Immersive
            : goingBack
                ? PageTransitionKind.DrillOut
                : tag is "detail" or "search" or "bilibili"
                    ? PageTransitionKind.DrillIn
                    : PageTransitionKind.TopLevel;
        Type? pageType = tag switch
        {
            "live" => typeof(LivePage),
            "cast" => typeof(CastPage),
            "boards" => typeof(WidgetBoardPage),
            "widgets" => typeof(WidgetsPage),
            "library" => typeof(LibraryPage),
            "bilibili" => typeof(BilibiliLibraryPage),
            "settings" => typeof(SettingsPage),
            "cloud" => typeof(CloudDrivePage),
            "player" => typeof(PlayerPage),
            "detail" => typeof(DetailPage),
            "search" => typeof(SearchPage),
            _ => typeof(VodPage)
        };
        var navigated = false;
        try
        {
            // 进入全画面沉浸播放时隐藏底层环境底纹，把全部合成帧预算留给视频解码与磨砂玻璃控件
            AppBackdrop.Visibility = tag == "player" ? Visibility.Collapsed : Visibility.Visible;
            // Keep the native player and the outgoing page lifecycle independent of motion.
            if (ContentFrame.Content is Page { NavigationCacheMode: not Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled } leaving)
                _detachedPages[leaving.GetType()] = Appearance;
            navigated = ContentFrame.Navigate(pageType, null, new SuppressNavigationTransitionInfo());
            UpdatePaneLayout();
            if (ContentFrame.BackStack.Count > 0) ContentFrame.BackStack.Clear();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"页面导航失败 ({tag}): {ex}");
            navigated = false;
        }
        if (!navigated)
        {
            _currentTag = previous;
            AppBackdrop.Visibility = previous == "player" ? Visibility.Collapsed : Visibility.Visible;
            UpdateWindowChrome();
            SyncNavSelection(previous);
            UpdateBackButton();
            return;
        }
        UpdateWindowChrome();
        SyncNavSelection(tag);
        UpdateBackButton();
    }

    private bool _syncingNav;
    private static readonly string[] PrimaryTags = { "vod", "live", "boards", "library", "cloud", "cast", "widgets" };
    private int _railLayout = -1;

    private void SyncNavSelection(string tag)
    {
        if (IsPlaybackOnly) return;
        if (tag == "bilibili") tag = "library";
        var isSettings = tag == "settings";
        MotionService.FadeOpacity(SettingsSelectionPlate, isSettings ? 1f : 0f, 160);
        UpdateSettingsButtonForeground(isSettings);
        if (tag == "detail") return;
        if (!isSettings && tag != "search" && !PrimaryTags.Contains(tag)) return;
        _syncingNav = true;
        try
        {
            var tabs = NavList.Items.OfType<ListViewItem>();
            var focusInTabs = SettingsButton.FocusState == FocusState.Keyboard ||
                NavSearchButton.FocusState == FocusState.Keyboard || tabs.Any(item => item.FocusState == FocusState.Keyboard);
            var current = tabs.FirstOrDefault(item => item.Tag as string == tag);
            NavList.SelectedItem = current;
            // Programmatic navigation can leave keyboard focus on the previous tab.
            // Follow only an existing keyboard focus so text input keeps its caret.
            if (focusInTabs)
            {
                Control target = current is not null ? current : isSettings ? SettingsButton : NavSearchButton;
                if (target.FocusState != FocusState.Keyboard) target.Focus(FocusState.Keyboard);
            }
        }
        finally { _syncingNav = false; }
        UpdateSearchButton(tag);
        _navRail?.Sync(animate: true);
    }

    private void UpdateSearchButton(string tag)
    {
        if (tag == "search")
        {
            NavSearchButton.Background = ThemeResources.ResolveThemeBrush(ShellRoot, "NavActivePlateBrush");
            NavSearchButton.BorderBrush = ThemeResources.ResolveThemeBrush(ShellRoot, "NavActiveBorderBrush");
        }
        else
        {
            NavSearchButton.ClearValue(Control.BackgroundProperty);
            NavSearchButton.ClearValue(Control.BorderBrushProperty);
        }
    }

    private void UpdateSettingsButtonForeground(bool active)
    {
        var key = active ? "NavItemSelectedForegroundBrush" : "NavItemForegroundBrush";
        if (ThemeResources.ResolveThemeBrush(ShellRoot, key) is { } brush)
            SettingsButton.Foreground = brush;
        else
            SettingsButton.ClearValue(Control.ForegroundProperty);
    }

    private void UpdateNavVisuals(string tag)
    {
        UpdateSettingsButtonForeground(tag == "settings");
        UpdateSearchButton(tag);
        _navRail?.Sync(animate: false);
    }

    private void OnMainTabClick(object sender, ItemClickEventArgs e)
    {
        if (_currentTag is "detail" or "bilibili" && e.ClickedItem is ListViewItem { Tag: string tag } item && item.IsSelected)
            Navigate(tag);
    }

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingNav) return;
        if (NavList.SelectedItem is ListViewItem { Tag: string tag })
            ViewModel.NavigateCommand.Execute(tag);
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => ViewModel.NavigateCommand.Execute("settings");
    private void OnSearchNavClick(object sender, RoutedEventArgs e) => OpenSearch();

    private void OnTypographyChanged(object? sender, EventArgs args)
    {
        _railLayout = -1;
        UpdatePaneLayout();
    }

    private void UpdatePaneLayout()
    {
        if (IsPlaybackOnly || _currentTag == "player" || _fullScreen || _compact) return;
        var width = ShellRoot.ActualWidth;
        if (width <= 0) return;
        var inset = AppWindow.TitleBar.RightInset / (ShellRoot.XamlRoot?.RasterizationScale ?? 1);
        var gutter = Math.Max(152, inset + 24);
        CaptionGutter.Width = new GridLength(gutter);
        var available = (width - gutter) / Math.Max(1d, AppTypography.Scale);
        var wrap = available < 588;
        TitleBarRow.Height = new GridLength(wrap ? 110 : 66);
        var mode = available switch
        {
            >= 1270 => 0, >= 1090 => 1, >= 950 => 2, >= 810 => 3, >= 700 => 4, >= 588 => 5,
            >= 450 => 6, >= 365 => 7, >= 300 => 8, _ => 9
        };
        ScheduleTitleBarInput();
        if (mode == _railLayout) return;
        _railLayout = mode;
        // Keep the channel tab visible along with the other six destinations at every breakpoint.
        NavLabelBoards.Text = mode <= 1 || mode == 6 ? "我的频道" : "频道";
        var tabIcons = mode <= 2 || mode == 9;
        var tabText = mode != 9;
        var label = mode <= 3 || mode == 6;
        var keys = mode <= 1;
        var edge = mode is 5 or >= 7 ? 12 : 28;
        NavPane.Margin = new Thickness(edge, 0, 0, 0);
        Grid.SetRow(TopNavigation, wrap ? 1 : 0);
        Grid.SetColumn(TopNavigation, wrap ? 0 : 1);
        Grid.SetColumnSpan(TopNavigation, wrap ? 5 : 1);
        TopNavigation.HorizontalAlignment = wrap ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        TopNavigation.Margin = new Thickness(0, 0, wrap ? edge : 0, 0);
        var pad = mode switch { 0 => 16, 1 => 10, 2 => 8, 3 => 12, 4 => 9, 5 => 8, 6 => 11, 7 => 9, 8 => 6, _ => 8 };
        foreach (var item in NavList.Items.OfType<ListViewItem>())
        {
            item.Padding = new Thickness(pad, 0, pad, 0);
            if (item.Content is StackPanel panel)
            {
                panel.Children[0].Visibility = tabIcons ? Visibility.Visible : Visibility.Collapsed;
                panel.Children[1].Visibility = tabText ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        BrandText.Visibility = mode is 5 or 9 ? Visibility.Collapsed : Visibility.Visible;
        BrandBlock.Margin = new Thickness(0, 0, mode is 5 or 9 ? 9 : 22, 0);
        NavSearchLabel.Visibility = label ? Visibility.Visible : Visibility.Collapsed;
        SearchKeys.Visibility = keys ? Visibility.Visible : Visibility.Collapsed;
        NavSearchButton.Width = mode switch { 0 => 264, 1 => 176, 2 => 112, 3 => 132, 6 => 108, _ => 40 };
        NavSearchButton.Padding = label ? new Thickness(14, 0, 14, 0) : new Thickness(0);
        NavSearchContent.ColumnSpacing = label ? 9 : 0;
        NavSearchButton.HorizontalContentAlignment = label ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        _navRail?.Sync(animate: false);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => GoBack();

    internal void OpenLocal(string path) => OpenLocal([path]);

    internal void OpenLocal(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || _closing) return;
        _ = OpenLocalAsync(paths);
    }

    private async Task OpenLocalAsync(IReadOnlyList<string> paths)
    {
        try
        {
            var request = LocalMediaService.CreateRequest(paths[0], paths);
            await PresentPlaybackAsync(request);
        }
        catch (Exception ex) { Diagnostics.Log($"打开本地视频失败: {ex.GetType().Name} {ex.Message}"); }
    }

    internal async Task LaunchMainAppFromPlayerOnlyAsync()
    {
        if (!App.PlayerOnly || _closing) return;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;
        try
        {
            if (_currentTag == "player")
                await (_leavingPlayer && _leavePlayerTask is not null ? _leavePlayerTask : ViewModel.Player.PrepareLeaveAsync());
            Program.ReleaseActivationKey();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
                UseShellExecute = true
            });
            await ShutdownAsync();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"从播放器打开主界面失败: {ex.GetType().Name} {ex.Message}");
        }
    }

    private const string PeerPlaybackNotice = "播放期间会连接其他节点并交换文件分片。停止播放后会断开连接并清除本次缓存。";

    internal async Task OpenMagnetDialogAsync()
    {
        if (_closing || ContentFrame.XamlRoot is not { } root) return;
        var input = new TextBox { Header = "磁力链接", PlaceholderText = "magnet:?xt=urn:btih:…", MaxLength = MagnetPlayback.MaxLinkLength };
        var dialog = DialogKit.CreatePrompt(
            root,
            "打开磁力链接",
            input,
            PeerPlaybackNotice,
            "连接并播放",
            eyebrow: "MAGNET · 磁力播放",
            theme: ShellRoot.ActualTheme,
            primaryEnabled: false);
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = MagnetPlayback.TryParse(input.Text.Trim(), out _);
        if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary &&
            MagnetPlayback.TryParse(input.Text.Trim(), out var magnet))
        {
            ViewModel.Play(new PlaybackRequest
            {
                Kind = PlaybackKind.Vod, SiteKey = "magnet", Title = string.IsNullOrWhiteSpace(magnet.Name) ? "磁力播放" : magnet.Name,
                Url = input.Text.Trim(), VodId = magnet.InfoHashes.V1?.ToHex() ?? magnet.InfoHashes.V2?.ToHex() ?? "",
                MagnetApproved = true
            });
        }
    }

    internal async Task<bool> ConfirmMagnetPlaybackAsync(CancellationToken token, bool download = false)
    {
        if (token.IsCancellationRequested || _closing || ContentFrame.XamlRoot is not { } root) return false;
        var dialog = DialogKit.CreateConfirm(
            root,
            "使用磁力线路",
            download ? "下载期间会连接其他节点并交换文件分片。完成后仅保留保存的媒体文件。" : PeerPlaybackNotice,
            download ? "连接并下载" : "连接并播放",
            eyebrow: "MAGNET · 连接确认",
            theme: ShellRoot.ActualTheme);
        using var cancel = token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        return await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && !token.IsCancellationRequested;
    }

    internal void SearchTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || IsPlaybackOnly || _closing) return;
        OpenSearch();
        if (_currentTag != "search") return;
        var vm = ViewModel.Search;
        vm.Scope = vm.Scopes.FirstOrDefault();
        vm.Query = title.Trim();
        vm.SubmitCommand.Execute(null);
    }

    internal void OpenSearch()
    {
        if (IsPlaybackOnly) return;
        if (_currentTag == "search" && ContentFrame.Content is SearchPage page)
        {
            page.FocusQuery();
        }
        else if (_back.TryPeek(out var previous) && previous.Tag == "search") GoBack();
        else Navigate("search");
    }

    internal void OpenBilibiliLibrary(int? section = null)
    {
        if (IsPlaybackOnly) return;
        var target = section is >= 0 and <= 2 ? section.Value : ViewModel.Bilibili.RequestedSection;
        if (ContentFrame.Content is BilibiliLibraryPage page)
        {
            page.SelectSection(target);
            return;
        }
        ViewModel.Bilibili.RequestedSection = target;
        Navigate("bilibili");
    }

    internal void OpenSourceSettings()
    {
        if (IsPlaybackOnly) return;
        Navigate("settings");
        if (ContentFrame.Content is SettingsPage settings) settings.SelectSourceSection();
    }

    internal void OpenAiSettings()
    {
        if (IsPlaybackOnly) return;
        if (_currentTag == "settings" && ContentFrame.Content is SettingsPage current)
        {
            current.SelectAiSection();
            return;
        }
        _ = NavigateToAiSettingsAsync();
    }

    private async Task NavigateToAiSettingsAsync()
    {
        if (_leavingPlayer || _closing) return;
        await NavigateAsync("settings", false);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (ContentFrame.Content is SettingsPage page) page.SelectAiSection();
        });
    }

    internal bool IsPlayerFullScreen => _fullScreen;
    internal bool IsPlayerCompact => _compact;

    internal void SetCastFullScreen(bool enabled)
    {
        if (_currentTag == "cast")
        {
            SetPlayerPresenter(enabled ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
            MotionService.AnimateFullscreenTransition(ContentFrame, enabled);
        }
    }

    internal void NotifyCastOffer()
    {
        if (_closing || Environment.TickCount64 - _lastCastAlert < 5000) return;
        _lastCastAlert = Environment.TickCount64;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (_tray?.Notify("收到投屏请求", "打开流光影院，确认接收手机媒体。") != true && GetForegroundWindow() != hwnd)
        {
            // 返回值代表调用前的窗口激活状态。
            var flash = new WindowFlash { Size = (uint)Marshal.SizeOf<WindowFlash>(), Window = hwnd, Flags = 2, Count = 3 };
            _ = FlashWindowEx(ref flash);
        }
        if (!MessageBeep(0x40)) Diagnostics.Log("系统投屏提示音不可用");
    }

    private void UpdateBackButton()
    {
        var canGoBack = _currentTag != "player" && !PrimaryTags.Contains(_currentTag) && _back.Count > 0;
        BrandLogo.Visibility = canGoBack ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Visibility = canGoBack ? Visibility.Visible : Visibility.Collapsed;
        ScheduleTitleBarInput();
    }

    private void OnTitleBarLoaded(object sender, RoutedEventArgs e)
    {
        AppTitleBar.XamlRoot.Changed += (_, _) => ScheduleTitleBarInput();
        UpdateWindowChrome();
    }

    private void UpdateWindowChrome()
    {
        var presenterKind = AppWindow.Presenter.Kind;
        _fullScreen = presenterKind == AppWindowPresenterKind.FullScreen;
        _compact = presenterKind == AppWindowPresenterKind.CompactOverlay;
        var isCastFullScreen = _currentTag == "cast" && _fullScreen;
        var isPlayer = _currentTag == "player" || isCastFullScreen;
        var showExtendedTitleBar = !isPlayer && !_fullScreen && !_compact;
        if (ContentFrame.Content is PlayerPage player) player.SetCompactLayout(_compact);
        if (ContentFrame.Content is CastPage cast && _currentTag == "cast")
            cast.SetFullScreenLayout(isCastFullScreen);
        AppBackdrop.Visibility = isPlayer ? Visibility.Collapsed : Visibility.Visible;
        var systemBackdrop = isPlayer ? null : _defaultSystemBackdrop;
        if (!ReferenceEquals(SystemBackdrop, systemBackdrop)) SystemBackdrop = systemBackdrop;

        AppTitleBar.Visibility = showExtendedTitleBar ? Visibility.Visible : Visibility.Collapsed;
        if (showExtendedTitleBar && !IsPlaybackOnly) UpdatePaneLayout();
        else TitleBarRow.Height = new GridLength(0);

        ContentFrame.Background = isPlayer ? PlayerBlackBrush : null;
        if (isPlayer)
            ShellRoot.Background = PlayerBlackBrush;
        else if (ThemeResources.ResolveThemeBrush(ShellRoot, "AppBackgroundBrush") is { } appBackground)
            ShellRoot.Background = appBackground;

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            try
            {
                var titleBar = AppWindow.TitleBar;
                if (ExtendsContentIntoTitleBar != showExtendedTitleBar)
                    ExtendsContentIntoTitleBar = showExtendedTitleBar;
                if (showExtendedTitleBar) titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            }
            catch (Exception ex) { Diagnostics.Log($"标题栏模式更新跳过: {ex.GetType().Name}"); }
        }

        UpdateCaptionTheme();
        SyncDwmDarkMode(isPlayer || ShellRoot.ActualTheme != ElementTheme.Light);
        // The DWM owns the outer edge and the native caption buttons. Color that edge through
        // DWM and keep the overlapped presenter's caption and resize styles intact.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var overlappedState = (AppWindow.Presenter as OverlappedPresenter)?.State;
        _overlappedState = overlappedState;
        var isMaximized = overlappedState == OverlappedPresenterState.Maximized ||
            presenterKind == AppWindowPresenterKind.Overlapped && IsZoomed(hwnd);
        if (_tray is not null)
        {
            _tray.UseBlackBackground = isPlayer || _fullScreen;
            _tray.SetPlayerResizeEdge(isPlayer && presenterKind == AppWindowPresenterKind.Overlapped && !ThemeResources.IsHighContrast);
        }
        var border = isPlayer || _fullScreen ? DwmColorNone : DwmColorDefault;
        var darkPlayerCaption = isPlayer && !ThemeResources.IsHighContrast;
        var caption = darkPlayerCaption ? 0 : DwmColorDefault;
        var text = darkPlayerCaption ? 0x00F4F4F4 : DwmColorDefault;
        var corners = _fullScreen || isPlayer && isMaximized ? DwmCornerDoNotRound : DwmCornerDefault;
        _ = DwmSetWindowAttribute(hwnd, DwmBorderColor, ref border, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmCaptionColor, ref caption, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmTextColor, ref text, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmWindowCornerPreference, ref corners, sizeof(int));
        ScheduleTitleBarInput();
    }

    private void SyncDwmDarkMode(bool dark)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0) return;
            var enabled = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int));
        }
        catch { }
    }

    private void UpdateCaptionTheme()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        Windows.UI.Color? foreground = null;
        Windows.UI.Color? inactiveForeground = null;
        if (!ThemeResources.IsHighContrast)
        {
            // 与 Styles/Tokens.xaml 的 PrimaryTextBrush / SecondaryTextBrush 保持一致；
            // 播放器页面始终为深色画布，窗口化时标题栏按钮同步保持浅色。
            if (_currentTag != "player" && !(_currentTag == "cast" && _fullScreen) && ShellRoot.ActualTheme == ElementTheme.Light)
            {
                foreground = Windows.UI.Color.FromArgb(255, 0x1F, 0x20, 0x24);
                inactiveForeground = Windows.UI.Color.FromArgb(255, 0x53, 0x55, 0x5E);
            }
            else
            {
                foreground = Windows.UI.Color.FromArgb(255, 0xF4, 0xF3, 0xEE);
                inactiveForeground = Windows.UI.Color.FromArgb(255, 0x9E, 0x9E, 0xA8);
            }
        }
        try
        {
            var caption = AppWindow.TitleBar;
            var background = _currentTag == "player" || _currentTag == "cast" && _fullScreen
                ? Colors.Black : Colors.Transparent;
            caption.ButtonForegroundColor = foreground;
            caption.ButtonInactiveForegroundColor = inactiveForeground;
            caption.BackgroundColor = background;
            caption.InactiveBackgroundColor = background;
            caption.ButtonBackgroundColor = background;
            caption.ButtonInactiveBackgroundColor = background;
        }
        catch (Exception ex) { Diagnostics.Log($"标题栏按钮配色跳过: {ex.GetType().Name}"); }
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleTitleBarInput();

    private void ScheduleTitleBarInput()
    {
        if (_titleInputQueued) return;
        _titleInputQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _titleInputQueued = false;
            if (_closing || AppTitleBar.XamlRoot is not { } root) return;
            var rects = new List<RectInt32>();
            if (!IsPlaybackOnly && AppTitleBar.Visibility == Visibility.Visible)
            {
                var scale = root.RasterizationScale;
                // Leave the wordmark and all inter-group gutters to DWM for drag, snap and double-click.
                foreach (FrameworkElement control in new FrameworkElement[] { BackButton, TopNavigation, NavSearchButton, SettingsButton })
                {
                    if (control.Visibility != Visibility.Visible || !control.IsHitTestVisible ||
                        control.ActualWidth <= 0 || control.ActualHeight <= 0 || control.XamlRoot != root) continue;
                    var bounds = control.TransformToVisual(null).TransformBounds(
                        new Windows.Foundation.Rect(0, 0, control.ActualWidth, control.ActualHeight));
                    var x = (int)Math.Floor(bounds.X * scale);
                    var y = (int)Math.Floor(bounds.Y * scale);
                    rects.Add(new RectInt32(x, y, (int)Math.Ceiling(bounds.Right * scale) - x,
                        (int)Math.Ceiling(bounds.Bottom * scale) - y));
                }
            }
            var regions = rects.ToArray();
            if (_titleInputRegions is not null && _titleInputRegions.SequenceEqual(regions)) return;
            try
            {
                InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, regions);
                _titleInputRegions = regions;
            }
            catch (Exception ex) { Diagnostics.Log($"标题栏输入区域不可用 ({ex.GetType().Name} 0x{ex.HResult:X8})"); }
        });
    }

    private void OnNavigationRequested(object? sender, string tag) => Navigate(tag);

    private void OnFullScreenRequested(object? sender, EventArgs e)
    {
        if (_playbackWindow is { } child) { child.OnFullScreenRequested(sender,e); return; }
        if (_closing || _currentTag!="player") return;
        var entering = !_fullScreen;
        if (SetPlayerPresenter(entering ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped))
            MotionService.AnimateFullscreenTransition(ContentFrame, entering);
    }

    private void OnCompactOverlayRequested(object? sender, EventArgs e)
    {
        if (_playbackWindow is { } child) { child.OnCompactOverlayRequested(sender,e); return; }
        if (_currentTag != "player" || _closing) return;
        if (!_compact && (!ViewModel.Player.HasMedia || ViewModel.Player.IsMusicMode || ViewModel.Player.IsCasting)) return;
        if (!SetPlayerPresenter(_compact ? AppWindowPresenterKind.Overlapped : AppWindowPresenterKind.CompactOverlay))
            ViewModel.Player.QualityMessage = "Windows 暂时无法切换画中画。";
    }

    private bool SetPlayerPresenter(AppWindowPresenterKind kind)
    {
        try
        {
            var current = AppWindow.Presenter;
            if (current.Kind != kind)
            {
                if (current is OverlappedPresenter overlapped) _playerOverlappedPresenter = overlapped;
                if (kind == AppWindowPresenterKind.CompactOverlay)
                {
                    var pictureInPicture = CompactOverlayPresenter.Create();
                    pictureInPicture.InitialSize = CompactOverlaySize.Medium;
                    AppWindow.SetPresenter(pictureInPicture);
                }
                else if (kind == AppWindowPresenterKind.Overlapped && _playerOverlappedPresenter is { } previous)
                    AppWindow.SetPresenter(previous);
                else
                    AppWindow.SetPresenter(kind);
                Diagnostics.Log($"窗口呈现模式已切换: {current.Kind}->{AppWindow.Presenter.Kind}");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"窗口呈现模式切换失败 ({kind}): {ex.GetType().Name}");
            return false;
        }
        UpdateWindowChrome();
        UpdatePaneLayout();
        return true;
    }

    private bool _closing;
    private bool _allowClose;
    private bool _closePromptOpen;
    private bool _updateInstallPending;
    private Flyout? _closeFlyout;
    private ContentDialog? _updateDialog;
    private AppUpdateRelease? _pendingUpdate;
    internal bool IsClosing => _closing || _updateInstallPending;

    internal async Task ShowUpdateAsync(AppUpdateRelease release)
    {
        if (IsClosing || IsPlaybackOnly) return;
        if (_currentTag=="player" || _playbackWindow!=null)
        {
            _pendingUpdate = release;
            return;
        }
        if (_updateDialog is not null || ContentFrame.XamlRoot is not { } root) return;
        using var dialog = new UpdateDialog(release, App.Services.Updates);
        DialogKit.Configure(dialog, root, ShellRoot.ActualTheme, maxWidth: 560);
        _updateDialog = dialog;
        try { await DialogKit.ShowAsync(dialog); }
        catch (Exception ex)
        {
            _pendingUpdate = release;
            Diagnostics.Log($"更新弹窗暂不可用: {ex.GetType().Name}");
        }
        finally { _updateDialog = null; }
    }

    internal void BeginUpdateInstallation(string installerPath)
    {
        if (IsClosing) return;
        if (!File.Exists(installerPath)) throw new FileNotFoundException("更新安装包不存在，请重新下载。", installerPath);
        _updateInstallPending = true;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = true,
                WorkingDirectory = AppPaths.Root
            };
            var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var isPortable = !File.Exists(Path.Combine(baseDir, "unins000.exe"));
            foreach (var argument in new[] { "/SILENT", "/NORESTART", "/CLOSEAPPLICATIONS", "/RELAUNCH" }) start.ArgumentList.Add(argument);
            if (isPortable) start.ArgumentList.Add("/PORTABLE");
            start.ArgumentList.Add("/DIR=" + baseDir);
            start.ArgumentList.Add("/LOG=" + Path.Combine(AppPaths.Root, "update-install.log"));
            if (System.Diagnostics.Process.Start(start) is null) throw new InvalidOperationException("无法启动安装程序。");
            _ = ShutdownAsync();
        }
        catch
        {
            _updateInstallPending = false;
            throw;
        }
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        if (_updateInstallPending)
        {
            if (!_closing) _ = ShutdownAsync();
            return;
        }
        if (IsPlaybackOnly)
        {
            if (!_closing) _ = ShutdownAsync();
            return;
        }
        if (_tray?.IsEndingSession == true) _ = ShutdownAsync();
        else if (!_closing && !_closePromptOpen) _ = ApplyCloseChoiceAsync();
    }

    private async Task ApplyCloseChoiceAsync()
    {
        _closePromptOpen = true;
        try
        {
            var behavior = _closeBehavior;
            if (behavior == WindowCloseBehavior.Ask)
            {
                var (choice, remember) = await ShowCloseChoiceAsync();
                if (choice is null || _closing) return;
                behavior = choice.Value;
                if (remember) await ViewModel.Settings.SaveCloseBehaviorAsync(behavior);
            }
            if (behavior == WindowCloseBehavior.MinimizeToTray)
            {
                if (_currentTag == "player") ViewModel.Player.FlushHistoryOnExit();
                if (_tray?.TryMinimizeFromClose() != true && AppWindow.Presenter is OverlappedPresenter presenter)
                    presenter.Minimize();
            }
            else await ShutdownAsync();
        }
        catch (Exception ex) { Diagnostics.Log($"关闭窗口操作失败: {ex.Message}"); }
        finally { _closePromptOpen = false; }
    }

    private async Task<(WindowCloseBehavior? Choice, bool Remember)> ShowCloseChoiceAsync()
    {
        var result = new TaskCompletionSource<WindowCloseBehavior?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remember = new CheckBox { Content = "记住此选择" };
        var tray = new Button { Content = "最小化到托盘" };
        var exit = new Button { Content = "退出" };
        var cancel = new Button { Content = "取消" };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Children = { tray, exit, cancel }
        };
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            Content = new StackPanel { Spacing = 12, Children = { remember, actions } } };
        _closeFlyout = flyout;
        tray.Click += (_, _) => { result.TrySetResult(WindowCloseBehavior.MinimizeToTray); flyout.Hide(); };
        exit.Click += (_, _) => { result.TrySetResult(WindowCloseBehavior.Exit); flyout.Hide(); };
        cancel.Click += (_, _) => flyout.Hide();
        flyout.Closed += (_, _) => result.TrySetResult(null);
        flyout.ShowAt(ClosePromptAnchor);
        try { return (await result.Task, remember.IsChecked == true); }
        finally { _closeFlyout = null; }
    }

    private const int ShutdownWatchdogSeconds = 15;
    private volatile string? _shutdownStep;

    private async Task ShutdownAsync()
    {
        if (_owner!=null) { await _owner.ReleasePlaybackWindowAsync(); return; }
        if (_closing) return;
        CapturePlacement();
        SavePlacement();
        _closing = true;
        AppTypography.Changed -= OnTypographyChanged;
        if (!IsPlaybackOnly) App.Services.SiteLink.Synced -= LinkedDataChanged;
        _closeFlyout?.Hide();
        _updateDialog?.Hide();
        Diagnostics.Log("Shutdown requested");
        // A native call that never returns must not leave a window that can neither be used nor closed.
        var watchdog = new System.Threading.Timer(_ => ForceExit(_shutdownStep), null,
            TimeSpan.FromSeconds(ShutdownWatchdogSeconds), Timeout.InfiniteTimeSpan);
        _tray?.Dispose();
        try
        {
            _shutdownStep="关闭单独播放页";
            if (_playbackWindow!=null && !await ReleasePlaybackWindowAsync()) ForceExit(_shutdownStep,0);
            if (ContentFrame.Content is PlayerPage activePlayer) await activePlayer.FlushPageSettingsAsync();
            if (!IsPlaybackOnly)
            {
                if (ViewModel.HasSearch)
                {
                    ViewModel.Search.CancelPending();
                    if (ViewModel.Search.SubmitCommand.ExecutionTask is { IsCompleted: false } pendingSearch)
                        await pendingSearch.WaitAsync(TimeSpan.FromSeconds(2))
                            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                }
                if (ContentFrame.Content is SearchPage search) search.CloseTransientUI(true);
                var download = ViewModel.HasVod ? ViewModel.Vod.CancelPendingWork() : null;
                if (ViewModel.HasSettings) ViewModel.Settings.CancelCloudLoginCommand.Execute(null);
                _shutdownStep = "保存设置";
                if (ViewModel.HasSettings) await ViewModel.Settings.FlushAsync();
                _shutdownStep = "结束播放";
                if (_currentTag == "player") await StopPlaybackForExitAsync();
                _shutdownStep = "停止投屏";
                if (ContentFrame.Content is CastPage cast) await cast.StopAsync();
                if (download is { IsCompleted: false })
                    await download.WaitAsync(TimeSpan.FromMilliseconds(750));
            }
            else if (_currentTag == "player")
            {
                _shutdownStep = "结束播放";
                await StopPlaybackForExitAsync();
            }
        }
        catch (Exception ex) { Diagnostics.Log($"结束当前任务失败: {ex.Message}"); }
        try
        {
            _shutdownStep = "卸载窗口内容";
            if (ContentFrame.Content is PlayerPage player)
            {
                ViewModel.Player.Service.ReleaseVideoOutput();
                player.DetachVideoOutput();
                player.Dispose();
            }
            else if (ContentFrame.Content is CastPage castPage)
            {
                castPage.Dispose();
            }
            ContentFrame.Content = null;
            if (!IsPlaybackOnly) App.Services.DetachSnifferHost();
        }
        catch (Exception ex) { Diagnostics.Log($"卸载窗口内容失败: {ex.Message}"); }
        try
        {
            _shutdownStep = "释放播放器界面";
            ViewModel.Dispose();
            _shutdownStep = "写入数据库";
            App.Services.Database.CheckpointWalSynchronously();
            _shutdownStep = "释放应用服务";
            await Task.Run(App.Services.Dispose);
            Diagnostics.Log("Application services disposed");
            _shutdownStep = "释放视频输出";
            ViewModel.Player.DisposeRetainedVideoOutputs();
            Diagnostics.Log("Retained video outputs disposed");
        }
        catch (Exception ex) { Diagnostics.Log($"释放应用资源失败: {ex.Message}"); }
        finally
        {
            watchdog.Dispose();
            // Windows 可能仍在释放本机组件。快捷方式启动可以立即获得单实例注册。
            Program.ReleaseActivationKey();
            Diagnostics.Log("Shutdown completed");
            _allowClose = true;
            Close();
        }
    }

    private const int StopPlaybackSeconds = 8;

    // Stopping playback joins libvlc's input thread, which a read on a dead connection can keep waiting.
    // Teardown must not continue over decode threads that are still running (see PrepareLeaveAsync), so a
    // stop that exceeds this bound ends the process here, after settings were already written.
    private async Task StopPlaybackForExitAsync()
    {
        var leave = _leavingPlayer && _leavePlayerTask is not null ? _leavePlayerTask : ViewModel.Player.PrepareLeaveAsync(forExit: true);
        try
        {
            await leave.WaitAsync(TimeSpan.FromSeconds(StopPlaybackSeconds))
                .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        catch (TimeoutException) { ForceExit(_shutdownStep, StopPlaybackSeconds); }
        if (App.Services.HasPlayer && App.Services.Player.HasActiveInput)
        {
            // A failed native Stop is unsafe to follow with a second Stop or
            // destruction of the frame callback host. The database is still open.
            ViewModel.Player.FlushHistoryOnExit();
            App.Services.Database.CheckpointWalSynchronously();
            ForceExit("解码线程未确认停止", 0);
        }
    }

    // Runs on a timer thread: the UI thread itself may be the one that is stuck.
    private static void ForceExit(string? step, int timeoutSeconds = ShutdownWatchdogSeconds)
    {
        try
        {
            var stalled = AppServices.DisposalStep is { } service ? $"{step ?? "未知阶段"} / {service}" : step ?? "未知阶段";
            Diagnostics.Log(timeoutSeconds > 0
                ? $"Shutdown watchdog: “{stalled}”超过 {timeoutSeconds} 秒未完成，强制结束进程"
                : $"Shutdown watchdog: {stalled}，停止拆卸本机资源");
            Program.ReleaseActivationKey();
            Diagnostics.Shutdown();
        }
        catch { }
        Environment.Exit(1);
    }

    public void Dispose()
    {
        _tray?.Dispose();
        if (_owner==null) ViewModel.Dispose();
    }
}
