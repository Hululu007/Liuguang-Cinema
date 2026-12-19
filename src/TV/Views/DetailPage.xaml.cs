using TV.Controls;
using TV.Models;
using TV.Services;
using TV.Services.Vod.Native;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TV.ViewModels;

namespace TV.Views;

public sealed partial class DetailPage : Page
{
    private VodViewModel? _observed;
    private readonly Controls.CardHoverTracker _relatedCards = new("RelatedArt");

    public DetailPage()
    {
        InitializeComponent();
        MotionService.AttachTactile(PlayAction, 1.02f, 0.965f, -1f);
        MotionService.AttachTactile(FavoriteAction, 1.02f, 0.965f, -1f);
        MotionService.AttachTactile(DownloadAction, 1.02f, 0.965f, -1f);
        MotionService.AttachTactile(SearchAction, 1.02f, 0.965f, -1f);
        MotionService.AttachTactile(FindSourcesButton, 1.02f, 0.96f, -1f);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MotionService.Changed -= OnMotionPreferenceChanged;
        MotionService.Changed += OnMotionPreferenceChanged;
        MotionService.BindCoverParallax(DetailScroller, HeroBackdropLayer, .12f);
        Attach(DataContext as VodViewModel);
        if (_observed is null)
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (IsLoaded) Attach(DataContext as VodViewModel);
            });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        MotionService.Changed -= OnMotionPreferenceChanged;
        MotionService.UnbindCoverParallax(HeroBackdropLayer);
        Attach(null);
    }

    private void OnMotionPreferenceChanged(object? sender, EventArgs e)
    {
        if (IsLoaded) MotionService.BindCoverParallax(DetailScroller, HeroBackdropLayer, .12f);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeStage();

    private void ArrangeStage()
    {
        var width = ActualWidth;
        if (width <= 0) return;
        var solo = _observed?.IsLocalDetail == true ||
            _observed?.SelectedCard?.SourceSite is { } site && MusicChartCatalogProvider.Supports(site) &&
            _observed.SelectedLine is null;
        var scale = Math.Max(0, AppTypography.Scale - 1);
        var edge = DesktopSpacing.Edge(width);
        var gap = width < 1080 ? 16 : 20;
        var column = Math.Clamp(width * .345, 352 + scale * 88, 540);
        // Retain a useful first row of episodes beside the artwork on small laptop screens.
        var stacked = width - edge * 2 - gap - column < 424 + scale * 140;
        PageBody.Padding = new Thickness(edge, 4, edge, 22);
        SourceWidth.Width = new GridLength(solo || stacked ? 0 : column);
        Stage.ColumnSpacing = solo || stacked ? 0 : gap;
        Stage.RowSpacing = !solo && stacked ? 18 : 0;
        Grid.SetColumn(ContentColumns, stacked ? 0 : 1);
        Grid.SetRow(ContentColumns, stacked ? 1 : 0);
        ContentColumns.Visibility = solo ? Visibility.Collapsed : Visibility.Visible;
        ContentColumns.Padding = width < 560 ? new Thickness(12) :
            !stacked && column < 400 ? new Thickness(14, 12, 14, 12) : new Thickness(20, 16, 20, 16);
        var longSeries = !stacked && !solo && _observed?.SelectedLine?.Episodes.Count > 18;
        // Use whole rows, including the outer border and toolbars. Keep this independent
        // of the filtered count so typing in the search field cannot move the controls.
        var chrome = !stacked && column < 400 ? 190 : 198;
        var showRow = !stacked && RelatedSection.Visibility == Visibility.Visible;
        var shelf = MeasureShelf(width - 2 * edge);
        var room = ActualHeight - (showRow ? shelf.Height + 90 : 40);
        var heightBudget = Math.Min(room, (width - column - gap - edge * 2) * 1.08);
        var rows = Math.Clamp((int)((heightBudget - chrome) / 52), 4, 15);
        PageBody.Spacing = ActualHeight < 735 ? 12 : 20;
        HeroBanner.MinHeight = longSeries ? chrome + rows * 52 :
            Math.Clamp(showRow ? room : ActualHeight * (stacked ? .46 : .76), 316, Math.Clamp(width * .45, 380, 840));
        SizeRelated();
        var maxList = stacked ? 258 : longSeries ? rows * 52 : Math.Clamp(HeroBanner.MinHeight - 186, 146, 302);
        EpisodeGrid.MaxHeight = maxList;
        SourceList.MaxHeight = maxList + 42;
        SavePanel.Width = Math.Clamp(width - 94, 210, 340);
        EpisodeToSave.MaxHeight = Math.Clamp(ActualHeight - 340, 80, 262);
        UpdateArt();
    }

    private void OnHeroSizeChanged(object sender, SizeChangedEventArgs args) => UpdateArt();
    private void OnFeatureOpened(object sender, RoutedEventArgs args) => UpdateArt();

    private void UpdateArt()
    {
        var width = HeroBanner.ActualWidth;
        if (width < 1) return;
        var height = HeroBanner.ActualHeight;
        var image = FeatureBrush.ImageSource as BitmapImage;
        var ratio = image is { PixelHeight: > 0 } ? image.PixelWidth / (double)image.PixelHeight : .69;
        var landscape = ratio > 1;
        FeatureArt.Width = Math.Min(width, Math.Max(width * .36, height * Math.Clamp(ratio, .64, 1.92)));
        FeatureArt.Opacity = width < 550 ? .82 : 1;
        var edge = Math.Clamp(1 - FeatureArt.Width / width, .32, .64);
        var pad = width < 550 ? 18 : width > 880 ? 36 : 26;
        DetailInfo.Margin = new Thickness(pad);
        DetailInfo.MaxWidth = Math.Max(190, Math.Min(width - pad * 2, Math.Max(354, width * (landscape ? .58 : .54))));
        // Keep the text edge readable regardless of poster ratio, then reveal the artwork.
        TextShade.Offset = Math.Clamp((pad + DetailInfo.MaxWidth) / width, .51, .82);
        EdgeShade.Offset = Math.Clamp(edge, .38, TextShade.Offset - .05);
        EdgeClear.Offset = Math.Min(1, TextShade.Offset + .24);
        FilmTitle.FontSize = AppTypography.Scale * (width switch { < 500 => 26, < 680 => 30, < 960 => 36, _ => 42 });
        Synopsis.MaxLines = width < 550 ? 2 : 3;
        Synopsis.LineHeight = Math.Max(24, 24 * AppTypography.Scale);
        Byline.MaxWidth = Math.Max(50, DetailInfo.MaxWidth - (string.IsNullOrWhiteSpace(_observed?.Detail?.Rating) ? 0 : 95));
    }

    private void OnPlaylistResize(object sender, SizeChangedEventArgs args) => ResizeChapters();
    private void OnEpisodeGridLoaded(object sender, RoutedEventArgs args) => ResizeChapters();

    private void ResizeChapters()
    {
        if (PlaybackPanel.ActualWidth < 1 || EpisodeGrid.ItemsPanelRoot is not ItemsWrapGrid cells) return;
        var available = Math.Max(1, PlaybackPanel.ActualWidth - 9);
        var max = _observed?.Episodes.Take(80).Select(ep => ep.Name?.Length ?? 0).DefaultIfEmpty().Max() ?? 0;
        var min = max switch { <= 3 => 69, <= 6 => 98, <= 12 => 144, _ => 222 };
        var columns = Math.Max(1, (int)(available / (min * Math.Max(1, AppTypography.Scale))));
        cells.ItemWidth = Math.Floor(available / columns);
        cells.ItemHeight = max>12 ? Math.Ceiling(68*Math.Max(1,AppTypography.Scale)) : 52;
        if (ReorderEpisodes is not null) ReorderEpisodes.MinWidth=available<332 ? 46 : 54;
        SitePicker.ShowHeader = LinePicker.ShowHeader = available >= 360;
    }

    private void OnEpisodeContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (ReferenceEquals(sender, EpisodeGrid) && !e.InRecycleQueue && e.ItemContainer is FrameworkElement cell)
            MotionService.AttachTactile(cell, 1, .972f, -.5f);
    }

    private void OnSectionsOpening(object sender, object args)
    {
        SectionMenu.Items.Clear();
        if (_observed is null) return;
        var items = _observed.Episodes;
        for (int start = 0; start < items.Count; start += 50)
        {
            var target = items[start];
            var end = Math.Min(items.Count, start + 50);
            var from = _observed.ReverseEpisodes ? items.Count - start : start + 1;
            var to = _observed.ReverseEpisodes ? items.Count - end + 1 : end;
            var option = new MenuFlyoutItem { Text = $"{from} – {to}" };
            option.Click += (_, _) =>
            {
                if (_observed?.Episodes.Contains(target) == true)
                    EpisodeGrid.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
            };
            SectionMenu.Items.Add(option);
        }
    }

    private BilibiliLibraryViewModel? _relatedLibrary;
    private void Attach(VodViewModel? model)
    {
        if (_relatedLibrary is not null) _relatedLibrary.Videos.CollectionChanged -= OnRelatedChanged;
        _relatedLibrary = model is null ? null : App.Window.ViewModel.LoadedBilibili;
        if (_relatedLibrary is not null) _relatedLibrary.Videos.CollectionChanged += OnRelatedChanged;
        if (_observed is not null)
        {
            _observed.Items.CollectionChanged -= OnRelatedChanged;
            _observed.Episodes.CollectionChanged -= OnEpisodesChanged;
            _observed.PropertyChanged -= OnObservedPropertyChanged;
        }
        CancelRelated();
        _observed = model;
        if (_observed is not null)
        {
            _observed.Items.CollectionChanged += OnRelatedChanged;
            _observed.Episodes.CollectionChanged += OnEpisodesChanged;
            _observed.PropertyChanged += OnObservedPropertyChanged;
        }
        if (model is null) { RelatedList.ItemsSource = null; return; }
        ArrangeStage();
        UpdatePlayback();
        UpdateRelated();
        ScrollCurrentEpisode();
    }

    private bool _relatedQueued;
    private void OnRelatedChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_relatedQueued) return;
        _relatedQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _relatedQueued = false;
            if (IsLoaded) UpdateRelated();
        });
    }

    private void OnEpisodesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        UpdatePlayback();
        ScrollCurrentEpisode();
    }

    private void OnObservedPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VodViewModel.Detail) or nameof(VodViewModel.SelectedCard) or nameof(VodViewModel.SelectedLine))
            ArrangeStage();
        if (e.PropertyName is nameof(VodViewModel.Detail) or nameof(VodViewModel.SelectedCard) or nameof(VodViewModel.IsDetailLoading))
        {
            UpdateRelated();
        }
        if (e.PropertyName == nameof(VodViewModel.CurrentEpisode)) ScrollCurrentEpisode();
        if (e.PropertyName is nameof(VodViewModel.SelectedLine) or nameof(VodViewModel.SelectedCard)
            or nameof(VodViewModel.Detail) or nameof(VodViewModel.CurrentEpisode) or nameof(VodViewModel.IsDetailLoading)
            or nameof(VodViewModel.PrimaryPlayText) or nameof(VodViewModel.IsFindingSources) or nameof(VodViewModel.DetailSources)
            or nameof(VodViewModel.IsDownloading) or nameof(VodViewModel.EpisodeFilter))
            UpdatePlayback();
    }

    private bool _sourceQueued;
    private void AlignSourceSelection()
    {
        if (_sourceQueued) return;
        _sourceQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _sourceQueued = false;
            if (IsLoaded && SourceList.Visibility == Visibility.Visible &&
                _observed?.SelectedCard is { } card && SourceList.Items.Contains(card) && SourceList.SelectedItem != card)
                SourceList.SelectedItem = card;
        });
    }

    private bool _scrollQueued;
    private void ScrollCurrentEpisode()
    {
        if (_scrollQueued) return;
        _scrollQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _scrollQueued = false;
            if (!IsLoaded || _observed == null || EpisodeGrid.Visibility != Visibility.Visible) return;
            ResizeChapters();
            if (_observed.CurrentEpisode is { } episode && EpisodeGrid.Items.Contains(episode))
            {
                EpisodeGrid.SelectedItem = episode;
                EpisodeGrid.ScrollIntoView(episode);
            }
            else if (EpisodeGrid.Items.Count > 0) EpisodeGrid.ScrollIntoView(EpisodeGrid.Items[0]);
        });
    }

    private void UpdatePlayback()
    {
        if (_observed is not { } vm) return;
        var count = vm.SelectedLine?.Episodes.Count ?? 0;
        var many = count > 1;
        var play = count > 0;
        var original = !play && !vm.IsDetailLoading && !vm.IsLocalDetail
            ? NativeVodProviderRouter.CatalogPage(vm.SelectedCard?.SourceSite, vm.Detail) : null;
        var search = !play && !vm.IsDetailLoading && !vm.IsLocalDetail && original is null;
        var local = vm.IsLocalDetail;
        var live = NativeVodProviderRouter.IsLiveRoom(vm.SelectedCard?.SourceSite);
        var showSources = !many && !local;
        SourceList.Visibility = showSources ? Visibility.Visible : Visibility.Collapsed;
        if (showSources) AlignSourceSelection();
        EpisodeGrid.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
        EpisodeTools.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
        ReorderEpisodes.Visibility = many && !live && !local && vm.OrderTarget!=null ? Visibility.Visible : Visibility.Collapsed;
        EpisodeQuery.Visibility = count > 8 ? Visibility.Visible : Visibility.Collapsed;
        SectionPicker.Visibility = vm.Episodes.Count > 50 && string.IsNullOrWhiteSpace(vm.EpisodeFilter) ?
            Visibility.Visible : Visibility.Collapsed;
        NothingFound.Visibility = many && vm.Episodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SiteWidth.Width = many ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PickerRow.ColumnSpacing = many ? 8 : 0;
        SitePicker.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
        LinePicker.Visibility = vm.Lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PickerRow.Visibility = many || vm.Lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaylistTitle.Text = many ? $"选集 · {count}" : $"播放来源 · {vm.DetailSources.Count}";
        FindSourcesButton.IsEnabled = !vm.IsFindingSources && !vm.IsDetailLoading;
        DownloadAction.Visibility = vm.IsDownloading || play && !local && !live && !DjMusicProvider.Supports(vm.SelectedCard?.SourceSite) && !NetEaseMusicProvider.Supports(vm.SelectedCard?.SourceSite) ? Visibility.Visible : Visibility.Collapsed;
        SearchAction.Visibility = search || local ? Visibility.Collapsed : Visibility.Visible;
        PlayAction.IsEnabled = play || search || original != null;
        PlayText.Text = original is not null ? "打开原站" : search ? "全站找片" :
            vm.IsDetailLoading && !play ? "加载中" : vm.PrimaryPlayText;
        if (!Equals(ToolTipService.GetToolTip(PlayAction), original?.IdnHost))
            ToolTipService.SetToolTip(PlayAction, original?.IdnHost);
        var heading = OverviewLabels(vm.SelectedCard?.SourceSite, vm.Detail).Heading;
        if (OverviewText.Text != heading)
        {
            OverviewText.Text = heading;
            AutomationProperties.SetName(OverviewAction, heading);
        }
        AutomationProperties.SetName(PlayAction, PlayText.Text);
        PlayGlyph.IsFilled = !search && original is null;
        PlayGlyph.PathData = ThemeResources.TryGet<string>(original is not null ? "IconOpenSite" :
            search ? "IconSearch" : "IconPlaySolid") ?? "";
        ResizeChapters();
    }

    private CancellationTokenSource? _suggestions;
    private VodCardViewModel? _subject;
    private VodCardViewModel[] _home = [];
    private bool _attempted;
    private void CancelRelated()
    {
        _suggestions?.Cancel();
        _suggestions = null;
        _subject = null;
        _home = [];
        _attempted = false;
    }

    private (double Width, double Height, int Columns) MeasureShelf(double width)
    {
        var scale = Math.Max(1, AppTypography.Scale);
        var columns = Math.Clamp((int)Math.Round((width + 14) / (Math.Clamp(ActualHeight * .26, 176, 234) * scale)), 2, 12);
        var dpi = XamlRoot?.RasterizationScale ?? 1;
        var peek = RelatedList.Items.Count > columns ? Math.Clamp(width*.05,36,78) : 0;
        var stride = Math.Max(110, Math.Floor((width + 14 - peek) / columns * dpi) / dpi);
        var art = Math.Clamp(Math.Min((stride - 14) * .78, (ActualHeight - 610) * 2.3), 84, 254);
        return (stride, Math.Ceiling(art + 14 + 26 * scale), columns);
    }

    private void OnRelatedLayout(object sender, RoutedEventArgs args) => SizeRelated();
    private void OnRelatedResize(object sender, SizeChangedEventArgs args) => SizeRelated();
    private void SizeRelated()
    {
        if (RelatedSection.Visibility != Visibility.Visible || RelatedList.ActualWidth <= 0) return;
        var (w, h, count) = MeasureShelf(Math.Max(1, RelatedSection.ActualWidth));
        RelatedList.Height = h;
        RelatedList.Margin = new Thickness(0, 0, RelatedList.Items.Count > count ? 0 : RelatedSection.ActualWidth - count * w, 0);
        if (RelatedList.ItemsPanelRoot is ItemsWrapGrid panel)
        {
            panel.ItemWidth = Math.Max(110, w);
            panel.ItemHeight = h;
        }
        RelatedHint.Bind(RelatedList);
        RelatedHint.Refresh(RelatedList.Items.Count > count);
    }

    private void UpdateRelated()
    {
        if (_observed is not { } vm) return;
        if (!ReferenceEquals(_subject, vm.SelectedCard))
        {
            CancelRelated();
            _subject = vm.SelectedCard;
            VisualTreeHelpers.FindDescendant<ScrollViewer>(RelatedList)?.ChangeView(0, null, null, true);
        }
        var cards = Array.Empty<VodCardViewModel>();
        if (_subject is { } card && card.Item.SiteKey is not ("" or "local"))
        {
            var shell = App.Window.ViewModel;
            IEnumerable<VodCardViewModel> pool = vm.Items;
            if (shell.HasSearch) pool = pool.Concat(shell.Search.Rows);
            if (card.Item.SiteKey == BilibiliVodProvider.LibraryKey && shell.LoadedBilibili is { HasCurrentAccount: true } bili)
                pool = pool.Concat(bili.Videos);
            var focus = vm.Detail is { } loaded && loaded.SiteKey == card.Item.SiteKey && loaded.Id == card.Item.Id ? loaded : card.Item;
            cards = pool.Concat(_home)
                .Where(c => ReferenceEquals(c.SourceSite, card.SourceSite) && c.Item.SiteKey == card.Item.SiteKey &&
                    !string.IsNullOrWhiteSpace(c.Item.Id) && c.Item.Id != card.Item.Id && !string.IsNullOrWhiteSpace(c.Item.Name) &&
                    !string.Equals(c.Item.Name.Trim(), card.Item.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                .DistinctBy(c => c.Item.Id).DistinctBy(c => c.Item.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(c => Affinity(focus, c.Item)).Take(48).ToArray();
            if (!_attempted && !vm.IsDetailLoading && vm.Detail != null && cards.Length < 8 &&
                card.SourceSite is { PickerAvailable: true, Tool: SourceTool.None } site &&
                !MusicChartCatalogProvider.Supports(site) && !NativeVodProviderRouter.IsLiveRoom(site) &&
                ReferenceEquals(App.Services.Config.FindSite(site.Key), site))
            {
                _attempted = true;
                _ = SupplementAsync(site, card);
            }
        }
        var visible = cards.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var changed = RelatedSection.Visibility != visible;
        RelatedSection.Visibility = visible;
        if (RelatedList.ItemsSource is not VodCardViewModel[] prior || !prior.SequenceEqual(cards))
            RelatedList.ItemsSource = cards;
        if (changed) ArrangeStage();
        else SizeRelated();
    }

    private static int Affinity(VodItem a, VodItem b)
    {
        static bool Same(string? x, string? y) => !string.IsNullOrWhiteSpace(x) && x.Equals(y, StringComparison.OrdinalIgnoreCase);
        return (Same(a.TypeName, b.TypeName) ? 8 : 0) + (Same(a.Director, b.Director) ? 4 : 0)
             + (Same(a.Area, b.Area) ? 2 : 0) + (Same(a.Year, b.Year) ? 1 : 0);
    }

    private async Task SupplementAsync(SourceSite site, VodCardViewModel subject)
    {
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        _suggestions = request;
        try
        {
            await Task.Delay(200, request.Token);
            var home = await App.Services.Vod.GetHomeAsync(site, request.Token);
            if (!IsLoaded || request.IsCancellationRequested || !ReferenceEquals(_subject, subject) ||
                !ReferenceEquals(App.Services.Config.FindSite(site.Key), site)) return;
            _home = home.List.Where(item => string.IsNullOrEmpty(item.SiteKey) || item.SiteKey == site.Key).Take(80).Select(item =>
            {
                var copy = item.Copy();
                copy.SiteKey = site.Key;
                copy.SiteName = site.Name;
                return new VodCardViewModel(copy, App.Services);
            }).ToArray();
            UpdateRelated();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"相关推荐不可用 {ex.GetType().Name}"); }
        finally { if (ReferenceEquals(request, _suggestions)) _suggestions = null; }
    }

    private void OnSourcePicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VodCardViewModel card && _observed is { } vm && vm.DetailSources.Contains(card)) vm.SelectedCard = card;
    }

    private async void OnReorderEpisodes(object sender,RoutedEventArgs e)
    {
        if (_observed is not { OrderTarget: { } target } vm) return;
        try
        {
            if (await EpisodeOrderDialog.ShowAsync(this,target,()=>IsLoaded && ReferenceEquals(vm.OrderTarget,target)))
            {
                vm.ReverseEpisodes=false;
                vm.EpisodeFilter="";
                ScrollCurrentEpisode();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"选集顺序保存失败 {ex.GetType().Name}");
            if (IsLoaded) vm.DetailStatus=ex is InvalidDataException ? ex.Message : "暂时无法保存选集顺序，请重试。";
        }
    }

    private void OnPlayEpisodeClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Episode episode && _observed is { } vm && vm.Episodes.Contains(episode))
            vm.PlayEpisodeCommand.Execute(episode);
    }

    private void OnDownloadOpened(object sender, object e)
    {
        if (EpisodeToSave.SelectedItems.Count == 0 && (_observed?.CurrentEpisode ?? _observed?.SelectedLine?.Episodes.FirstOrDefault()) is { } episode &&
            EpisodeToSave.Items.Contains(episode))
        {
            EpisodeToSave.SelectedItems.Add(episode);
            EpisodeToSave.ScrollIntoView(episode);
        }
        RefreshDownloadActions();
    }

    private void OnDownloadSelection(object sender, SelectionChangedEventArgs e) => RefreshDownloadActions();

    private void RefreshDownloadActions()
    {
        if (SaveSelected is null || SaveSingle is null || SelectEveryEpisode is null) return;
        var count = EpisodeToSave.SelectedItems.Count;
        SaveSelected.IsEnabled = count > 0;
        SaveSelected.Content = count > 0 ? $"下载选中 · {count}" : "下载选中";
        SaveSingle.IsEnabled = count == 1;
        SelectEveryEpisode.Content = count > 0 && count == EpisodeToSave.Items.Count ? "取消全选" : "全选";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not VodViewModel viewModel) return;
        var episodes = EpisodeToSave.SelectedItems.Cast<Models.Episode>().ToArray();
        if (episodes.Length == 0 || viewModel.SelectedLine is not { } line || !line.Episodes.ToHashSet().IsSupersetOf(episodes)) return;
        if (viewModel.SaveEpisodesCommand.CanExecute(episodes)) viewModel.SaveEpisodesCommand.Execute(episodes);
    }

    private void OnSelectAllEpisodesClick(object sender, RoutedEventArgs e)
    {
        if (EpisodeToSave.SelectedItems.Count == EpisodeToSave.Items.Count) EpisodeToSave.SelectedItems.Clear();
        else EpisodeToSave.SelectAll();
    }

    private void OnSaveAsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not VodViewModel viewModel) return;
        if (EpisodeToSave.SelectedItems.Count != 1 || EpisodeToSave.SelectedItems[0] is not Episode episode ||
            viewModel.SelectedLine?.Episodes.Contains(episode) != true) return;
        if (viewModel.SaveEpisodeCommand.CanExecute(episode)) viewModel.SaveEpisodeCommand.Execute(episode);
    }

    private async void OnPlayFirstClick(object sender, RoutedEventArgs e)
    {
        MotionService.PulseElement(PlayAction, 0.94f);
        if (_observed is not { } vm) return;
        if ((vm.CurrentEpisode ?? vm.FirstOrderedEpisode) is { } episode)
            vm.PlayEpisodeCommand.Execute(episode);
        else if (!vm.IsDetailLoading && !vm.IsLocalDetail)
        {
            if (NativeVodProviderRouter.CatalogPage(vm.SelectedCard?.SourceSite, vm.Detail) is not { } page)
            {
                OnSearchTitleClick(sender, e);
                return;
            }
            var selected = vm.SelectedCard;
            try { if (await Windows.System.Launcher.LaunchUriAsync(page)) return; }
            catch (Exception ex) { Diagnostics.Log("原站打开失败 " + ex.GetType().Name); }
            if (IsLoaded && ReferenceEquals(vm.SelectedCard, selected)) vm.DetailStatus = "无法打开原站，请检查默认浏览器。";
        }
    }

    private void OnFavoriteVisualClick(object sender, RoutedEventArgs e) =>
        MotionService.PulseElement(FavoriteAction, 0.93f);

    private void OnRelatedClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: VodCardViewModel card } || DataContext is not VodViewModel viewModel) return;
        viewModel.SelectedCard = card;
        DetailScroller.ChangeView(null, 0, null, true);
    }

    private void OnRelatedIn(object sender, PointerRoutedEventArgs e) => _relatedCards.SetHovered(sender, true);
    private void OnRelatedOut(object sender, PointerRoutedEventArgs e) => _relatedCards.SetHovered(sender, false);
    private void OnRelatedPressed(object sender, PointerRoutedEventArgs e) => Controls.CardHoverTracker.SetPressed(sender, true);
    private void OnRelatedReleased(object sender, PointerRoutedEventArgs e) => Controls.CardHoverTracker.SetPressed(sender, false);

    private void OnRelatedContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.ItemContainer.ContentTemplateRoot is FrameworkElement card)
            _relatedCards.Reset(card);
    }

    private void OnSearchTitleClick(object sender, RoutedEventArgs e)
    {
        if (_observed?.Detail is { } detail) App.Window.SearchTitle(detail.Name);
    }

    private static (string Heading, string Description, string Director, string Actor) OverviewLabels(SourceSite? site, VodItem? item)
    {
        if (site is not null)
        {
            if (MusicChartCatalogProvider.Supports(site) || DjMusicProvider.Supports(site) || NetEaseMusicProvider.Supports(site))
                return ("歌曲信息", "专辑", "歌手", "歌手");
            if (TangDouVodProvider.Supports(site))
                return ("课程信息", "标签", "发布者", "演示");
            if (AcFunVodProvider.Supports(site) || (BilibiliVodProvider.Supports(site) ||
                    site.Key == BilibiliVodProvider.LibraryKey) && item?.Id.StartsWith("ss", StringComparison.Ordinal) != true)
                return ("视频信息", "简介", "UP 主", "UP 主");
            if (FirstAidVodProvider.Supports(site))
                return ("内容信息", "简介", "发布者", "讲解");
            if (NativeVodProviderRouter.IsLiveRoom(site))
                return ("节目信息", "简介", "频道", "主播");
            if (WweHighlightsProvider.Supports(site))
                return ("内容信息", "简介", "发布者", "选手");
        }
        return ("简介与演职员", "简介", "导演", "主演");
    }

    private async void OnShowOverview(object sender, RoutedEventArgs e)
    {
        if (_observed?.Detail is not { } item || XamlRoot is null) return;
        var panel = new StackPanel { Spacing = 16 };
        void Add(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var block = new StackPanel { Spacing = 4 };
            block.Children.Add(new TextBlock { Text = label, Style = ThemeResources.TryGet<Style>("LabelText") });
            block.Children.Add(new TextBlock { Text = value.Trim(), TextWrapping = TextWrapping.Wrap,
                Style = ThemeResources.TryGet<Style>("BodyText"), IsTextSelectionEnabled = true });
            panel.Children.Add(block);
        }
        var labels = OverviewLabels(_observed.SelectedCard?.SourceSite, item);
        Add(labels.Description, item.Description);
        Add(labels.Director, item.Director);
        if (labels.Actor != labels.Director || item.Actor != item.Director)
            Add(labels.Actor, item.Actor);
        var dialog = new ContentDialog { Title = item.Name, CloseButtonText = "关闭",
            Content = new ScrollViewer { MaxHeight = Math.Max(120, ActualHeight * .61), Padding = new Thickness(0, 0, 16, 0), Content = panel } };
        try { await DialogKit.ShowAsync(DialogKit.Configure(dialog, XamlRoot, ActualTheme, maxWidth: 700)); }
        catch (Exception ex) { Diagnostics.Log($"简介窗口关闭 {ex.GetType().Name}"); }
    }
}
