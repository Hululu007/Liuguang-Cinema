using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Vod.Native;
using TV.ViewModels;
using VirtualKey = Windows.System.VirtualKey;

namespace TV.Views;

public sealed partial class VodPage : Page
{
    private ScrollViewer? _postersScroll;
    private VodViewModel? _observed;
    private readonly NavigationRailController _categoryNav;
    private bool _syncingCategory;
    private bool _browseLayoutReady;
    private bool _backToTopVisible;

    public VodPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        _categoryNav = NavigationMotion.AttachHorizontalList(
            CategoryNavList,
            CategoryTrackHost,
            CategoryGlidePill,
            HorizontalIndicatorMode.PillMatchWidth,
            CategoryScroller);
        MotionService.AttachTactile(RepoSwitcherButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(ShelfMenu);
        MotionService.AttachTactile(HeaderReloadButton, 1.04f, 0.94f, -1f);
        MotionService.AttachTactile(FilterButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(BackToTop, 1.06f, 0.93f, -2f);
        Unloaded += OnPageUnloaded;
    }

    private VodViewModel ViewModel => (VodViewModel)DataContext;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Diagnostics.Log("VodPage loaded");
        AttachCategoryObserver(ViewModel);
        AppTypography.Changed += RefreshFeatureTypography;
        UpdateWelcome();
        _ = LoadShelfPreferencesAsync();
        SyncShowcase();
        _ = LoadResumeAsync();
        SyncCategorySelection(animate: false);
        try { await ViewModel.InitializeAsync(); Diagnostics.Log("VodPage initialized"); }
        catch (Exception ex) { ViewModel.StatusMessage = "加载失败：" + ex.Message; }
        if (IsLoaded) SyncCategorySelection(animate: false);
    }

    private CancellationTokenSource? _resumeRead;
    private HistoryEntry? _recent;

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _resumeRead?.Cancel();
        AppTypography.Changed -= RefreshFeatureTypography;
        AttachCategoryObserver(null);
    }

    private void OnVodResize(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 760;
        var edge = DesktopSpacing.Edge(e.NewSize.Width);
        VodRoot.Padding = new Thickness(edge, 4, Math.Max(4, edge - 14), 6);
        WelcomeCopy.Padding = new Thickness(narrow ? 22 : 36);
        WelcomeCopy.MaxWidth = Math.Max(250, Math.Min(520, e.NewSize.Width - 58));
        WelcomeFrame.Height = Math.Clamp(Math.Min(e.NewSize.Width * .32, e.NewSize.Height * .56), 270, 480);
        for (var i = 0; i < WelcomeLinks.Children.Count; i++)
        {
            var item = (Button)WelcomeLinks.Children[i];
            Grid.SetColumn(item, narrow ? 0 : i);
            Grid.SetRow(item, narrow ? i : 0);
            Grid.SetColumnSpan(item, narrow ? 3 : 1);
            item.MinHeight = narrow ? 74 : 106;
        }
        var width = e.NewSize.Width;
        var slim = width < 630;
        var stacked = width < 1110;
        var tiny = width < 510;
        RepoSwitcherButton.MaxWidth = Math.Clamp(width * (stacked ? .19 : .135), 94, 215);
        SiteChoice.MaxWidth = Math.Clamp(width * (stacked ? .32 : .165), 128, 248);
        Grid.SetColumnSpan(SourcePath, slim ? 3 : stacked ? 2 : 1);
        Grid.SetColumn(CategoryScroller, stacked ? 0 : 1);
        Grid.SetRow(CategoryScroller, stacked ? 1 : 0);
        Grid.SetColumnSpan(CategoryScroller, tiny ? 3 : slim ? 2 : stacked ? 3 : 1);
        CategoryScroller.Margin = new Thickness(0, stacked ? 8 : 0, 0, 0);
        Grid.SetRow(ShelfTools, tiny ? 2 : slim ? 1 : 0);
        Grid.SetColumn(ShelfTools, tiny ? 0 : 2);
        Grid.SetColumnSpan(ShelfTools, tiny ? 3 : 1);
        ShelfTools.Margin = new Thickness(0, slim ? 8 : 0, 0, 0);
        LayoutLabel.Visibility = FilterLabel.Visibility = slim ? Visibility.Collapsed : Visibility.Visible;
        HeaderReloadButton.Visibility = slim && !tiny ? Visibility.Collapsed : Visibility.Visible;
        ShelfMenu.Padding = FilterButton.Padding = slim ? new Thickness(10, 0, 10, 0) : new Thickness(14, 0, 14, 0);
        UpdateResumeVisibility();
        if (DataContext is VodViewModel) ApplyShelf();
    }

    private void UpdateWelcome()
    {
        var welcome = ViewModel.ShowEmptyRepositoryState && !ViewModel.ShowSiteUnavailablePage;
        WelcomeScroll.Visibility = welcome ? Visibility.Visible : Visibility.Collapsed;
        VodStage.Visibility = welcome ? Visibility.Collapsed : Visibility.Visible;
        var alert = !ViewModel.IsLoading && !string.IsNullOrWhiteSpace(ViewModel.StatusMessage);
        BrowseFooter.Visibility = !welcome && !ViewModel.ShowSpecialSiteJumpPage && !ViewModel.ShowSiteUnavailablePage &&
            (alert || ViewModel.HasSiteTool || ViewModel.IsPushSite || ViewModel.HasPendingVerification)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadResumeAsync()
    {
        _resumeRead?.Cancel();
        using var read = new CancellationTokenSource();
        _resumeRead = read;
        try
        {
            var entry = await Task.Run(() => App.Services.Database.GetLatestResumeAsync(read.Token), read.Token);
            if (read.IsCancellationRequested || !IsLoaded) return;
            _recent = entry;
            WelcomeTitle.Text = entry?.Title ?? "今天看什么？";
            WelcomeHint.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
            WelcomeHint.Text = entry == null ? "" :
                $"{entry.Subtitle}   已观看 {entry.Progress:0}%".Trim();
            ResumeMeter.Value = entry?.Progress ?? 0;
            ResumeMeter.Visibility = entry != null ? Visibility.Visible : Visibility.Collapsed;
            UpdateResumeVisibility();
            ToolTipService.SetToolTip(ResumeButton, entry?.Title);
            StartLabel.Text = entry == null ? "播放本地视频" : "继续观看";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StartFilm, StartLabel.Text);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log("读取最近播放失败 " + ex.GetType().Name); }
        finally { if (ReferenceEquals(read, _resumeRead)) _resumeRead = null; }
    }

    private void OnStartFilm(object sender, RoutedEventArgs e)
    {
        if (_recent == null) { OnEmptyOpenLocalVideoClick(sender, e); return; }
        App.Window.ViewModel.Library.OpenHistoryCommand.Execute(_recent);
    }

    private void OnWelcomeLink(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) App.Window.Navigate(tag);
    }

    private void AttachCategoryObserver(VodViewModel? model)
    {
        if (ReferenceEquals(_observed, model)) return;
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVodViewModelPropertyChanged;
            _observed.Categories.CollectionChanged -= OnCategoriesCollectionChanged;
        }
        _observed = model;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVodViewModelPropertyChanged;
            _observed.Categories.CollectionChanged += OnCategoriesCollectionChanged;
        }
    }

    private void OnCategoriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _categoryNav.ResetAnchor();
            CategoryScroller.ChangeView(0, null, null, disableAnimation: true);
        }
        SyncCategorySelection(animate: false);
    }

    private void OnVodViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VodViewModel.ShowEmptyRepositoryState) or nameof(VodViewModel.ShowSiteUnavailablePage)
            or nameof(VodViewModel.IsLoading) or nameof(VodViewModel.HasSiteTool) or nameof(VodViewModel.HasPendingVerification)
            or nameof(VodViewModel.StatusMessage) or nameof(VodViewModel.ShowSpecialSiteJumpPage)) UpdateWelcome();
        if (e.PropertyName == nameof(VodViewModel.ShowGallery)) SyncShowcase();
        if (e.PropertyName == nameof(VodViewModel.SelectedCategory))
        {
            // 若 ListView 已指向同一选中项（由用户直接点击触发），保留正在滑行的弹簧动画不被 animate:false 覆盖
            if (_observed is not null && ReferenceEquals(CategoryNavList.SelectedItem, _observed.SelectedCategory))
                return;
            SyncCategorySelection(animate: false);
        }
    }

    private void SyncCategorySelection(bool animate)
    {
        if (_observed is null) return;
        var target = _observed.SelectedCategory;
        if (!ReferenceEquals(CategoryNavList.SelectedItem, target))
        {
            _syncingCategory = true;
            try { CategoryNavList.SelectedItem = target; }
            finally { _syncingCategory = false; }
        }
        _categoryNav.Sync(animate);
    }

    private void UpdateResumeVisibility() =>
        ResumeButton.Visibility = _recent != null && ActualWidth >= 820 ? Visibility.Visible : Visibility.Collapsed;

    private bool _shelfLoaded;
    private bool _loadingShelf;
    private const string ShelfSetting = "vod.coverLayout";
    private static readonly SemaphoreSlim PreferenceWrite = new(1, 1);

    private async Task LoadShelfPreferencesAsync()
    {
        if (_shelfLoaded || _loadingShelf) return;
        _loadingShelf = true;
        try
        {
            var raw = await App.Services.Database.GetSettingAsync(ShelfSetting);
            var parts = raw?.Split('|') ?? [];
            ShowSpotlight.IsOn = parts.ElementAtOrDefault(0) != "0";
            CoverStyle.SelectedIndex = int.TryParse(parts.ElementAtOrDefault(1), out var style) ? Math.Clamp(style, 0, 2) : 0;
            CoverSize.SelectedIndex = int.TryParse(parts.ElementAtOrDefault(2), out var size) ? Math.Clamp(size, 0, 2) : 0;
            _shelfLoaded = true;
            if (IsLoaded) ApplyShelf();
        }
        catch (Exception ex) { Diagnostics.Log("读取点播布局失败 " + ex.GetType().Name); }
        finally { _loadingShelf = false; }
    }

    private async void OnShelfPreference(object sender, RoutedEventArgs e)
    {
        if (_loadingShelf || !_shelfLoaded || !IsLoaded) return;
        ApplyShelf();
        var value = $"{(ShowSpotlight.IsOn ? 1 : 0)}|{CoverStyle.SelectedIndex}|{CoverSize.SelectedIndex}";
        await PreferenceWrite.WaitAsync();
        try { await App.Services.Database.SetSettingAsync(ShelfSetting, value); }
        catch (Exception ex) { Diagnostics.Log("保存点播布局失败 " + ex.GetType().Name); }
        finally { PreferenceWrite.Release(); }
    }

    private void ApplyShelf()
    {
        if (DataContext is not VodViewModel vm) return;
        vm.SetSpotlight(ShowSpotlight.IsOn && ActualWidth >= 870 && ActualHeight >= 490);
        ResizeShelf();
    }

    private void SyncShowcase()
    {
        if (DataContext is not VodViewModel vm) return;
        var cards = new[] { Headliner, SecondFeature, ThirdFeature };
        GalleryHost.Visibility = vm.ShowGallery ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < cards.Length; i++)
        {
            _galleryCards.Reset(cards[i]);
            var card = vm.ShowGallery ? vm.Items.ElementAtOrDefault(i) : null;
            cards[i].DataContext = card;
            if (card != null) _ = card.LoadVisualAsync(largeArtwork: true);
            if (card != null && i == 0) _ = card.LoadFeatureAsync();
        }
        ResizeShelf();
        var shelf = (vm.SelectedSite, vm.SelectedCategory?.Id);
        if (_savedShelf != shelf)
        {
            _savedShelf = shelf;
            _savedOffset = 0;
            _postersScroll?.ChangeView(null, 0, null, true);
        }
    }

    private void OnSiteCastClick(object sender, RoutedEventArgs e) => App.Window.Navigate("cast");

    private async void OnSiteToolClick(object sender, RoutedEventArgs e)
    {
        switch (ViewModel.SelectedSite?.Tool)
        {
            case SourceTool.Settings:
                App.Window.Navigate("settings");
                break;
            case SourceTool.CloudDrive:
            case SourceTool.Market:
                App.Window.Navigate("cloud");
                break;
            case SourceTool.Files:
                App.Window.ViewModel.Library.SelectedTab = 3;
                App.Window.Navigate("library");
                break;
            case SourceTool.Push when XamlRoot is not null:
                var input = new TextBox { Header = "媒体直链或网盘分享地址", PlaceholderText = "https://", MaxLength = 4096 };
                var dialog = DialogKit.CreatePrompt(XamlRoot, "播放推送链接", input, null, "播放", eyebrow: "STREAM · 推送直链", theme: ActualTheme);
                if (await DialogKit.ShowAsync(dialog) != ContentDialogResult.Primary) return;
                if (Uri.TryCreate(input.Text.Trim(), UriKind.Absolute, out var uri) && TV.Services.Http.MediaRequestHeaders.IsHttpAddress(uri))
                    ViewModel.PlayPushedLink(uri);
                else ViewModel.StatusMessage = "请输入有效的 HTTP 或 HTTPS 链接。";
                break;
        }
    }

    private void OnSiteToolSecondaryClick(object sender, RoutedEventArgs e)
    {
        switch (ViewModel.SelectedSite?.Tool)
        {
            case SourceTool.Settings:
                App.Window.Navigate("cloud");
                break;
            case SourceTool.CloudDrive:
            case SourceTool.Files:
            case SourceTool.Market:
                App.Window.Navigate("settings");
                break;
            case SourceTool.Push:
                App.Window.Navigate("cast");
                break;
        }
    }

    private async void OnDiyEndpointClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedSite is not { } site || !DiyVodProvider.Supports(site) || XamlRoot is null) return;
        var input = new TextBox
        {
            Header = "公开 CMS 接口", MaxLength = 1024, PlaceholderText = "https://…/api.php/provide/vod/",
            Text = App.Services.Database.TryGetCachedSetting(DiyVodProvider.Setting(site)) ?? ""
        };
        try
        {
            var dialog = DialogKit.CreatePrompt(XamlRoot, "设置接口", input, null, "保存", theme: ActualTheme);
            input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
                string.IsNullOrWhiteSpace(input.Text) || DiyVodProvider.Normalize(input.Text.Trim()) != null;
            if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary)
                await ViewModel.SetDiyEndpointAsync(site, input.Text.Trim());
        }
        catch (Exception) { if (site == ViewModel.SelectedSite) ViewModel.StatusMessage = "保存接口失败，请重试。"; }
    }

    private void OnRefreshRepositoryClick(object sender, RoutedEventArgs e) =>
        ViewModel.RefreshRepositoryCommand.Execute(null);

    private void OnRepoMenuOpening(object? sender, object e)
    {
        RepoSwitcherFlyout.Items.Clear();
        var activeId = ViewModel.ActiveRepository?.Id;
        foreach (var repo in ViewModel.Repositories)
        {
            var target = repo;
            var item = new ToggleMenuFlyoutItem
            {
                Text = repo.MenuLabel,
                IsChecked = string.Equals(repo.Id, activeId, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += async (_, _) => await ViewModel.SelectRepositoryCommand.ExecuteAsync(target);
            RepoSwitcherFlyout.Items.Add(item);
        }
        RepoSwitcherFlyout.Items.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = "管理与导入仓库…" };
        manage.Click += (_, _) => App.Window.Navigate("settings");
        RepoSwitcherFlyout.Items.Add(manage);
    }

    private async void OnVerifySiteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PendingVerification is not { } challenge || XamlRoot is null) return;
        try
        {
            var dialog = new SiteVerificationDialog(App.Services, challenge, XamlRoot);
            if (await dialog.ShowAsync() && IsLoaded)
            {
                App.Services.Vod.InvalidateSiteCache(ViewModel.SelectedSite);
                ViewModel.PendingVerification = null;
                ViewModel.ReloadCommand.Execute(null);
            }
        }
        catch (Exception ex) { ViewModel.StatusMessage = "验证面板打开失败：" + ex.Message; }
    }

    private (SourceSite? Site, string? Category) _savedShelf;
    private double _savedOffset;

    private void OnPostersLoaded(object sender, RoutedEventArgs e)
    {
        _browseLayoutReady = false;
        _backToTopVisible = false;
        BackToTop.Visibility = Visibility.Collapsed;
        _postersScroll = VisualTreeHelpers.FindDescendant<ScrollViewer>(Posters);
        if (_postersScroll is not null)
        {
            _postersScroll.ViewChanged -= OnBrowseScroll;
            _postersScroll.ViewChanged += OnBrowseScroll;
            ResizeShelf();
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsLoaded) return;
            _browseLayoutReady = true;
            ResizeShelf();
            if (_savedOffset > 0 && _savedShelf == (ViewModel.SelectedSite, ViewModel.SelectedCategory?.Id))
                _postersScroll?.ChangeView(null, _savedOffset, null, true);
        });
    }

    private void OnPostersUnloaded(object sender, RoutedEventArgs e)
    {
        _browseLayoutReady = false;
        if (_postersScroll is not null)
        {
            _postersScroll.ViewChanged -= OnBrowseScroll;
            _savedOffset = _postersScroll.VerticalOffset;
        }
        _postersScroll = null;
    }

    private void OnTopClick(object sender, RoutedEventArgs e) =>
        _postersScroll?.ChangeView(null, 0, null, disableAnimation: !MotionService.CanAnimate);

    private void OnBrowseScroll(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_browseLayoutReady || _postersScroll is null) return;
        UpdateBackToTop(_postersScroll.VerticalOffset > Math.Max(200, _postersScroll.ViewportHeight * .65));
    }

    private void UpdateBackToTop(bool visible)
    {
        if (visible == _backToTopVisible) return;
        _backToTopVisible = visible;
        MotionService.SetFloatingVisible(BackToTop, visible, offsetY: 16, hiddenScale: 0.84f);
    }

    private void OnEmptyImportRepositoryClick(object sender, RoutedEventArgs e) => App.Window.OpenSourceSettings();

    private async void OnEmptyOpenLocalVideoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
            foreach (var extension in new[] { ".mp4", ".mkv", ".avi", ".mov", ".ts", ".m2ts", ".webm", ".mp3", ".flac" })
                picker.FileTypeFilter.Add(extension);
            var file = await picker.PickSingleFileAsync();
            if (file is not null) App.Window.OpenLocal(file.Path);
        }
        catch (Exception ex) { WelcomeStatus.Text = ViewModel.StatusMessage = "打开本地视频失败：" + ex.Message; }
    }

    private void OnCategorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCategory) return;
        if (CategoryNavList.SelectedItem is not VodCategory category) return;

        if (ViewModel.SelectedSite is { } site && BilibiliVodProvider.Supports(site) && BilibiliVodProvider.IsLoginCategory(category.Id))
        {
            _syncingCategory = true;
            try { CategoryNavList.SelectedItem = ViewModel.SelectedCategory; }
            finally { _syncingCategory = false; }
            _categoryNav.Sync(animate: false);
            App.Window.OpenBilibiliLibrary();
            return;
        }

        if (!ReferenceEquals(ViewModel.SelectedCategory, category))
        {
            ViewModel.SelectedCategory = category;
            _postersScroll?.ChangeView(null, 0, null, disableAnimation: false);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler requires instance binding")]
    private void OnCategoryContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is VodCategory category)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(args.ItemContainer, category.Name);
    }

    private readonly CardHoverTracker _posterCards = new("PosterArt", withPlayOverlay: true);
    private readonly CardHoverTracker _galleryCards = new("GalleryArt");

    private void OnPosterContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement card)
            _posterCards.Reset(card);
    }

    private void OnPosterViewportChanged(object sender, SizeChangedEventArgs args) => ResizeShelf();

    private void OnSpotlightSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is Grid grid) LayoutFeature(grid);
    }

    private sealed record FeatureParts(
        Border Art, ImageBrush Image, Grid? Wash, Microsoft.UI.Xaml.Shapes.Rectangle? Floor,
        LinearGradientBrush? Edge, StackPanel? Caption, TextBlock? Title, long Subscription, long? CaptionSubscription);

    private readonly Dictionary<Grid, FeatureParts> _features = [];

    private void OnFeatureLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Grid grid || _features.ContainsKey(grid)) return;
        FrameworkElement? Part(string name) => VisualTreeHelpers.FindDescendantByName(grid, name);
        if (Part("GalleryArt") is not Border { Background: ImageBrush brush } art) return;
        // Cached bitmaps can already be decoded by the time they are assigned. ImageOpened alone
        // misses those swaps, leaving a landscape still in the narrow portrait frame.
        var token = brush.RegisterPropertyChangedCallback(ImageBrush.ImageSourceProperty, (_, _) => LayoutFeature(grid));
        var heading = Part("FeatureTitle") as TextBlock;
        var caption = Part("CaptionInfo") as StackPanel;
        var captionToken = caption == null ? heading?.RegisterPropertyChangedCallback(TagProperty, (_, _) => LayoutFeature(grid)) : null;
        _features.Add(grid, new(art, brush, Part("Wash") as Grid, Part("GlassFloor") as Microsoft.UI.Xaml.Shapes.Rectangle,
            (Part("FeatureEdge") as Microsoft.UI.Xaml.Shapes.Rectangle)?.Fill as LinearGradientBrush,
            caption, heading, token, captionToken));
        brush.ImageOpened += OnFeatureImageOpened;
        grid.DataContextChanged += OnFeatureContextChanged;
        grid.Unloaded += OnFeatureUnloaded;
        LayoutFeature(grid);
    }

    private void OnFeatureUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Grid grid || !_features.Remove(grid, out var parts)) return;
        grid.Unloaded -= OnFeatureUnloaded;
        grid.DataContextChanged -= OnFeatureContextChanged;
        if (parts.CaptionSubscription is { } captionToken)
            parts.Title?.UnregisterPropertyChangedCallback(TagProperty, captionToken);
        parts.Image.ImageOpened -= OnFeatureImageOpened;
        parts.Image.UnregisterPropertyChangedCallback(ImageBrush.ImageSourceProperty, parts.Subscription);
    }

    private void OnFeatureContextChanged(FrameworkElement sender, DataContextChangedEventArgs e)
    {
        if (sender is Grid grid) LayoutFeature(grid);
    }

    private void OnFeatureImageOpened(object sender, RoutedEventArgs e)
    {
        foreach (var (grid, parts) in _features)
            if (ReferenceEquals(parts.Image, sender)) LayoutFeature(grid);
    }

    private void RefreshFeatureTypography(object? sender, EventArgs e)
    {
        foreach (var grid in _features.Keys) LayoutFeature(grid);
    }

    // When a subtitle fits on its own line, keep it together instead of
    // stranding the last glyph. Measure the selected typeface at its actual size.
    private readonly TextBlock _headingMeasure = new();
    private string PosterTitle(TextBlock label, double width)
    {
        var value = label.Tag as string ?? "";
        if (value.Length is < 4 or > 100 || width < 1) return value;
        var split = value.IndexOfAny(['：', ':', '·', '—']);
        if (split < 1 || split > value.Length - 3) return value;
        _headingMeasure.FontFamily = label.FontFamily;
        _headingMeasure.FontWeight = label.FontWeight;
        _headingMeasure.FontSize = label.FontSize;
        bool Fits(string text)
        {
            _headingMeasure.Text = text;
            _headingMeasure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return _headingMeasure.DesiredSize.Width <= width - 1;
        }
        if (Fits(value)) return value;
        var first = value[..(split + 1)].TrimEnd();
        var second = value[(split + 1)..].TrimStart();
        return Fits(first) && Fits(second) ? first + "\n" + second : value;
    }

    private void LayoutFeature(Grid grid)
    {
        var width = grid.ActualWidth;
        var height = grid.ActualHeight;
        if (width <= 0 || height <= 0 || !_features.TryGetValue(grid, out var parts)) return;
        var lead = parts.Edge is not null;
        if (parts.Floor is { } floor)
            floor.Height = Math.Min(height, Math.Max(height * (lead ? .77 : .51), (lead ? 182 : 146) * AppTypography.Scale));
        var ratio = parts.Image.ImageSource is Microsoft.UI.Xaml.Media.Imaging.BitmapSource { PixelHeight: > 0, PixelWidth: > 0 } bitmap
            ? bitmap.PixelWidth / (double)bitmap.PixelHeight : .68;
        var portrait = ratio < 1.12;
        var target = lead && portrait ? Math.Min(width, Math.Max(width * .615, height * ratio)) : width;
        parts.Art.Width = target;
        parts.Image.Stretch = lead ? Stretch.UniformToFill : Stretch.Uniform;
        if (parts.Wash is { } wash) wash.Visibility = !lead || portrait ? Visibility.Visible : Visibility.Collapsed;
        if (parts.Edge is not { } tint)
        {
            if (parts.Title is { } label)
            {
                var text = PosterTitle(label, width - 32);
                if (label.Text != text) label.Text = text;
            }
            return;
        }

        var edge = 1 - target / width;
        if (parts.Caption is { } content && parts.Title is { } title)
        {
            content.MaxWidth = Math.Max(128, width * (portrait ? .565 : .91) - 36);
            content.Margin = new Thickness(0, 0, 0, portrait && height >= 284 ? Math.Round(height * .116) : 0);
            var compact = height < 252 * AppTypography.Scale || width < 505;
            if (grid.DataContext is VodCardViewModel card)
                card.SetCompactFeature(compact || content.MaxWidth < 285 * AppTypography.Scale);
            title.FontSize = AppTypography.Scale * (compact ? 25 : 36);
            title.MaxLines = height < 165 * AppTypography.Scale ? 1 : 2;
        }
        tint.GradientStops[2].Offset = Math.Max(.17, edge);
        tint.GradientStops[2].Color = Windows.UI.Color.FromArgb(portrait ? (byte)255 : (byte)62, 12, 24, 47);
        tint.GradientStops[3].Offset = Math.Max(.52, edge + .26);
    }

    private void ResizeShelf()
    {
        if (Posters.ItemsPanelRoot is not ItemsWrapGrid panel || DataContext is not VodViewModel vm ||
            Posters.ActualWidth < 1) return;
        var site = vm.SelectedSite;
        var video = site != null && (BilibiliVodProvider.Supports(site) || NativeVodProviderRouter.IsLiveRoom(site) ||
            AcFunVodProvider.Supports(site) || TangDouVodProvider.Supports(site) || WweHighlightsProvider.Supports(site) ||
            KanqiuVodProvider.Supports(site) || TuXiaoBeiVodProvider.Supports(site));
        var wide = CoverStyle.SelectedIndex switch { 1 => true, 2 => false, _ => video };
        var viewport = _postersScroll?.ViewportWidth ?? 0;
        var available = viewport > 0 ? Math.Min(Posters.ActualWidth, viewport) : Posters.ActualWidth;
        var layout = CoverLayout.Measure(available, wide, CoverSize.SelectedIndex, XamlRoot?.RasterizationScale ?? 1);
        var strip = Math.Max(1, layout.CellWidth * layout.Columns - CoverLayout.ColumnGap);
        GalleryHost.Width = strip;
        var height = wide
            ? Math.Clamp(Math.Min(ActualHeight * .39, strip * .185), 172, 346)
            : Math.Clamp(Math.Min(ActualHeight * .475, strip * .315), 215, 388);
        GalleryHost.Height = height;
        var side = wide ? (strip - 2 * CoverLayout.ColumnGap) * .273 : Math.Clamp(height * .692, strip * .182, strip * .255);
        SideColumnA.Width = SideColumnB.Width = new GridLength(Math.Max(1, Math.Floor(side)));
        if (Math.Abs(panel.ItemWidth - layout.CellWidth) > .01) panel.ItemWidth = layout.CellWidth;
        if (Math.Abs(panel.ItemHeight - layout.CellHeight) > .01) panel.ItemHeight = layout.CellHeight;
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VodCardViewModel card }) ViewModel.SelectedCard = card;
    }

    private void OnFeaturedIn(object sender, PointerRoutedEventArgs e) => _galleryCards.SetHovered(sender, true);
    private void OnFeaturedOut(object sender, PointerRoutedEventArgs e) => _galleryCards.SetHovered(sender, false);
    private void OnCardIn(object sender, PointerRoutedEventArgs e) => _posterCards.SetHovered(sender, true);
    private void OnCardOut(object sender, PointerRoutedEventArgs e) => _posterCards.SetHovered(sender, false);
    private void OnCardPressed(object sender, PointerRoutedEventArgs e) => CardHoverTracker.SetPressed(sender, true);
    private void OnCardReleased(object sender, PointerRoutedEventArgs e) => CardHoverTracker.SetPressed(sender, false);
}
