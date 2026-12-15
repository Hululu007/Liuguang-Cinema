using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Models;
using TV.Services;
using TV.ViewModels;

namespace TV.Views;

public sealed partial class LibraryPage : Page
{
    private bool _dialogOpen;

    private async void OnOpenMagnetClick(object sender, RoutedEventArgs e)
    {
        try { await App.Window.OpenMagnetDialogAsync(); }
        catch (Exception ex) { Diagnostics.Log($"打开磁力链接对话框失败: {ex.GetType().Name}"); }
    }

    private readonly NavigationRailController _segmentNav;

    public LibraryPage()
    {
        InitializeComponent();
        _segmentNav = NavigationMotion.AttachHorizontalList(
            SegmentList,
            SegmentTrackHost,
            SegmentGlidePill,
            HorizontalIndicatorMode.PillMatchWidth,
            SegmentScroller);
        MotionService.AttachTactile(BiliLibraryEntry, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(LocalMediaButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(LibraryRefreshButton, 1.04f, 0.94f, -1f);
    }

    private LibraryViewModel ViewModel => (LibraryViewModel)DataContext;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (SegmentList.SelectedIndex != ViewModel.SelectedTab)
                SegmentList.SelectedIndex = Math.Clamp(ViewModel.SelectedTab, 0, 4);
            _segmentNav.Sync(animate: false);
            UpdateVisibleCoverLayout();
            await ViewModel.LoadCommand.ExecuteAsync(null);
            UpdateVisibleCoverLayout();
        }
        catch (Exception ex) { Diagnostics.Log($"媒体库页面加载失败: {ex.GetType().Name}"); }
    }

    private void OnCoverGridLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is GridView grid) UpdateCoverLayout(grid);
    }

    private void OnCoverGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is GridView grid) UpdateCoverLayout(grid);
    }

    private void UpdateVisibleCoverLayout()
    {
        var grid = ViewModel.SelectedTab switch
        {
            1 => FavoritesGrid,
            2 => DownloadsGrid,
            3 => LocalGrid,
            4 => MediaServerGrid,
            _ => HistoryGrid
        };
        UpdateCoverLayout(grid);
    }

    private static void UpdateCoverLayout(GridView? grid)
    {
        if (grid?.ItemsPanelRoot is not ItemsWrapGrid panel || grid.ActualWidth <= 20) return;
        var viewport = VisualTreeHelpers.FindDescendant<ScrollViewer>(grid)?.ViewportWidth ?? 0;
        var width = viewport > 0 ? Math.Min(viewport, grid.ActualWidth) : grid.ActualWidth;
        var wide = grid.Name is "LocalGrid" or "DownloadsGrid" ||
            grid.Name == "HistoryGrid" && grid.Items.Count > 0 &&
            grid.Items.Take(12).All(item => item is HistoryEntry { LocalMediaPath: not null });
        var layout = CoverLayout.Measure(width, wide, 0, grid.XamlRoot?.RasterizationScale ?? 1);
        var height = layout.CellHeight + Math.Ceiling(47 * Math.Max(0, AppTypography.Scale - 1));
        if (!double.IsFinite(panel.ItemWidth) || Math.Abs(panel.ItemWidth - layout.CellWidth) > .01) panel.ItemWidth = layout.CellWidth;
        if (!double.IsFinite(panel.ItemHeight) || Math.Abs(panel.ItemHeight - height) > .01) panel.ItemHeight = height;
    }

    private void OnSegmentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var previous = ViewModel.SelectedTab;
        if (SegmentList.SelectedIndex < 0 || previous == SegmentList.SelectedIndex) return;
        ViewModel.SelectedTab = SegmentList.SelectedIndex;
        SetHistoryEditMode(false);
        MotionService.SlideAcross(ContentHost, SegmentList.SelectedIndex > previous ? 12 : -12);
        DispatcherQueue.TryEnqueue(UpdateVisibleCoverLayout);
    }

    private void OnManageHistoryClick(object sender, RoutedEventArgs e) =>
        SetHistoryEditMode(HistoryGrid.SelectionMode == ListViewSelectionMode.None);

    private void SetHistoryEditMode(bool enabled)
    {
        if (HistoryGrid is null) return;
        HistoryGrid.IsItemClickEnabled = !enabled;
        HistoryGrid.SelectionMode = enabled ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
        ManageHistoryButton.Content = enabled ? "完成" : "管理记录";
        SearchBox.IsEnabled = LibraryRefreshButton.IsEnabled = !enabled;
        SelectVisibleHistoryButton.Visibility = DeleteSelectedHistoryButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateHistorySelection();
    }

    private void OnSelectVisibleHistoryClick(object sender, RoutedEventArgs e) => HistoryGrid.SelectAll();
    private void OnHistorySelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateHistorySelection();

    private void UpdateHistorySelection()
    {
        var count = HistoryGrid?.SelectedItems.Count ?? 0;
        if (DeleteSelectedHistoryButton is null) return;
        DeleteSelectedHistoryButton.IsEnabled = count > 0;
        DeleteSelectedHistoryButton.Content = count == 0 ? "删除所选" : $"删除所选（{count}）";
        var editing = HistoryGrid?.SelectionMode == ListViewSelectionMode.Multiple;
        if (HistoryGrid?.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        var end = Math.Min(HistoryGrid.Items.Count - 1, panel.LastCacheIndex);
        for (var index = Math.Max(0, panel.FirstCacheIndex); index <= end; index++)
            if (HistoryGrid.ContainerFromIndex(index) is GridViewItem item) UpdateHistoryCard(item, editing, item.IsSelected);
    }

    private void OnHistoryCardChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.ItemContainer is GridViewItem item)
            UpdateHistoryCard(item, HistoryGrid.SelectionMode == ListViewSelectionMode.Multiple, item.IsSelected);
    }

    private static void UpdateHistoryCard(GridViewItem item, bool editing, bool selected)
    {
        if (item.ContentTemplateRoot is not FrameworkElement content) return;
        if (content.FindName("HistoryCardMenu") is Button menu) menu.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        if (content.FindName("HistoryCardSelected") is Border badge) badge.Visibility = editing && selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnDeleteSelectedHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen) return;
        var selected = HistoryGrid.SelectedItems.OfType<HistoryEntry>().ToArray();
        if (selected.Length == 0 || XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var dialog = DialogKit.CreateConfirm(
                XamlRoot,
                $"删除 {selected.Length} 条观看记录？",
                "这些记录的播放进度与已看集数将一并清除。",
                "删除",
                eyebrow: "观看记录",
                theme: ActualTheme);
            if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && await ViewModel.DeleteHistoryEntriesAsync(selected))
                SetHistoryEditMode(false);
        }
        catch (Exception ex) { Diagnostics.Log($"删除观看记录对话框异常: {ex.GetType().Name}"); }
        finally { _dialogOpen = false; }
    }

    private void OnHistoryClick(object sender, ItemClickEventArgs e) => ViewModel.OpenHistoryCommand.Execute(e.ClickedItem as HistoryEntry);
    private void OnFavoriteClick(object sender, ItemClickEventArgs e) => ViewModel.OpenFavoriteCommand.Execute(e.ClickedItem as FavoriteEntry);
    private void OnDownloadClick(object sender, ItemClickEventArgs e) => ViewModel.OpenDownloadCommand.Execute(e.ClickedItem as DownloadEntry);
    private void OnLocalMediaClick(object sender, ItemClickEventArgs e) => ViewModel.OpenLocalMediaCommand.Execute(e.ClickedItem as LocalMediaEntry);
    private void OnBrowseVodClick(object sender, RoutedEventArgs e) => App.Window.Navigate("vod");

    private static void ShowMenu(Button button, params (string Label, Action Run)[] actions)
    {
        var menu = new MenuFlyout();
        foreach (var (label, run) in actions)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    private void OnHistoryMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: HistoryEntry entry } button || HistoryGrid.SelectionMode != ListViewSelectionMode.None) return;
        if (entry.Kind == "Vod")
            ShowMenu(button, ("打开节目详情", () => ViewModel.OpenHistoryDetail(entry)),
                ("已观看剧集", () => _ = ShowWatchedEpisodesAsync(entry)),
                ("删除记录", () => ViewModel.DeleteHistoryCommand.Execute(entry)));
        else ShowMenu(button, ("删除记录", () => ViewModel.DeleteHistoryCommand.Execute(entry)));
    }

    private async Task ShowWatchedEpisodesAsync(HistoryEntry entry)
    {
        if (_dialogOpen) return;
        _dialogOpen = true;
        try
        {
            var episodes = await ViewModel.GetWatchedEpisodesAsync(entry);
            if (!IsLoaded || XamlRoot is not { } root) return;
            if (episodes.Count == 0)
            {
                var message = DialogKit.CreatePrompt(root, "已观看剧集", new TextBlock { Text = "暂无分集记录。" },
                    hint: null, primaryText: "", closeText: "关闭", theme: ActualTheme);
                await DialogKit.ShowAsync(message);
                return;
            }
            var list = new ListView { MaxHeight = Math.Clamp(root.Size.Height - 210, 140, 380), SelectionMode = ListViewSelectionMode.Single };
            foreach (var episode in episodes)
            {
                var position = TimeSpan.FromMilliseconds(HistoryEntry.ResumePosition(episode.PositionMs, 0));
                var name = string.IsNullOrWhiteSpace(episode.Name) ? $"第 {episode.EpisodeIndex + 1} 集" : episode.Name;
                list.Items.Add(new ListViewItem
                {
                    Content = new TextBlock { Text = $"{name} · {PlayerSeekBar.FormatTime(position)}", TextTrimming = TextTrimming.CharacterEllipsis },
                    Tag = episode
                });
            }
            list.SelectedIndex = 0;
            var dialog = DialogKit.CreatePrompt(root, "已观看剧集", list, hint: null, primaryText: "继续播放", theme: ActualTheme);
            if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && list.SelectedItem is ListViewItem { Tag: WatchedEpisode selected })
                ViewModel.OpenWatchedEpisode(entry, selected);
        }
        catch (Exception ex) { Diagnostics.Log($"展示已观看剧集失败: {ex.GetType().Name}"); }
        finally { _dialogOpen = false; }
    }

    private void OnFavoriteMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FavoriteEntry entry } button)
            ShowMenu(button, ("移除收藏", () => ViewModel.RemoveFavoriteCommand.Execute(entry)));
    }

    private void OnDownloadMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadEntry entry } button)
            ShowMenu(button, ("所在文件夹", () => _ = RevealDownloadAsync(entry)),
                ("移除下载记录", () => ViewModel.RemoveDownloadCommand.Execute(entry)));
    }

    private void OnLocalMediaMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LocalMediaEntry entry } button)
            ShowMenu(button, ("打开媒体详情", () => ViewModel.OpenLocalDetail(entry.Path, entry.Title)),
                ("从本地库移除", () => ViewModel.RemoveLocalMediaCommand.Execute(entry)));
    }

    private void OnRemoveLocalFolderClick(object sender, RoutedEventArgs e) => ViewModel.RemoveLocalFolderCommand.Execute((sender as Button)?.Tag as string);

    private async void OnAddMediaServerClick(object sender, RoutedEventArgs e)
    {
        try { await OpenMediaServerDialogAsync(null); }
        catch (Exception ex) { Diagnostics.Log($"添加媒体服务器失败: {ex.GetType().Name}"); }
    }

    private async void OnEditMediaServerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel.SelectedMediaServer is { } current)
                await OpenMediaServerDialogAsync(current);
        }
        catch (Exception ex) { Diagnostics.Log($"编辑媒体服务器失败: {ex.GetType().Name}"); }
    }

    private async Task OpenMediaServerDialogAsync(MediaServerConfig? editing)
    {
        if (_dialogOpen || XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var dialog = new MediaServerDialog(ViewModel.MediaServerService, editing);
            DialogKit.Configure(dialog, XamlRoot, ActualTheme, maxWidth: 540);
            if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && dialog.SavedServer is { } saved)
            {
                SegmentList.SelectedIndex = 4;
                ViewModel.SelectedTab = 4;
                await ViewModel.ReloadMediaServersAsync(saved.Id);
                DispatcherQueue.TryEnqueue(UpdateVisibleCoverLayout);
            }
        }
        finally { _dialogOpen = false; }
    }

    private async void OnRemoveMediaServerClick(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen || ViewModel.SelectedMediaServer is not { } server || XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var confirm = DialogKit.CreateConfirm(
                XamlRoot,
                $"移除「{server.DisplayName}」？",
                "仅删除本机保存的连接与加密凭据，不会影响远程服务器或 NAS 上的任何文件。",
                "移除",
                eyebrow: "MEDIA SERVER · 移除连接",
                theme: ActualTheme);
            if (await DialogKit.ShowAsync(confirm) == ContentDialogResult.Primary)
                await ViewModel.RemoveMediaServerAsync(server);
        }
        catch (Exception ex) { Diagnostics.Log($"移除媒体服务器失败: {ex.GetType().Name}"); }
        finally { _dialogOpen = false; }
    }

    private async void OnImportNasFolderClick(object sender, RoutedEventArgs e)
    {
        try { await ViewModel.ImportCurrentNasFolderToLocalAsync(); }
        catch (Exception ex) { Diagnostics.Log($"导入 NAS 文件夹失败: {ex.GetType().Name}"); }
    }

    private async void OnMediaServerItemClick(object sender, ItemClickEventArgs e)
    {
        try
        {
            if (e.ClickedItem is MediaServerItem item)
                await ViewModel.OpenMediaServerItemAsync(item);
        }
        catch (Exception ex) { Diagnostics.Log($"打开媒体服务器条目失败: {ex.GetType().Name}"); }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var narrow = width < 910 * AppTypography.Scale;
        BiliEntryLabel.Visibility = width < 560 * AppTypography.Scale ? Visibility.Collapsed : Visibility.Visible;
        var mediaToolbarNarrow = width < 1100 * AppTypography.Scale;
        var veryNarrow = width < 540;
        RootLayout.Padding = veryNarrow ? new Thickness(16, 8, 16, 20) : new Thickness(30, 12, 30, 22);
        var stacked = width < 990 * AppTypography.Scale;
        Grid.SetColumnSpan(SegmentTrack, stacked ? 2 : 1);
        Grid.SetColumn(TabTools, stacked ? 0 : 1);
        Grid.SetColumnSpan(TabTools, stacked ? 2 : 1);
        Grid.SetRow(TabTools, stacked ? 1 : 0);
        TabTools.Margin = new Thickness(0, stacked ? 8 : 0, 0, 0);
        TabTools.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeaderGrid.RowSpacing = narrow ? 10 : 0;
        SearchBox.Width = narrow ? double.NaN : Math.Clamp(width * .25, 210, 400);
        SearchBox.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        Grid.SetRow(SearchBox, narrow ? 1 : 0);
        Grid.SetColumn(SearchBox, narrow ? 0 : 1);
        Grid.SetColumnSpan(SearchBox, narrow ? 5 : 1);

        // Multi-DPI / narrow-window stacking for Self-Hosted Media Server header & toolbar
        Grid.SetRow(AddMediaServerButton, veryNarrow ? 1 : 0);
        Grid.SetColumn(AddMediaServerButton, veryNarrow ? 0 : 1);
        AddMediaServerButton.HorizontalAlignment = veryNarrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        Grid.SetRow(MediaServerOpsPane, mediaToolbarNarrow ? 1 : 0);
        Grid.SetColumn(MediaServerOpsPane, mediaToolbarNarrow ? 0 : 1);
        Grid.SetColumnSpan(MediaServerOpsPane, mediaToolbarNarrow ? 2 : 1);
        MediaServerOpsPane.HorizontalAlignment = mediaToolbarNarrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        DispatcherQueue.TryEnqueue(() => UpdateVisibleCoverLayout());
    }

    private void OnBiliLibraryClick(object sender, RoutedEventArgs e) => App.Window.OpenBilibiliLibrary();

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Refresh();

    internal async void Refresh()
    {
        if (!LibraryRefreshButton.IsEnabled || _dialogOpen) return;
        try
        {
            if (ViewModel.IsLocalTab) await ViewModel.RefreshLocalCommand.ExecuteAsync(null);
            else if (ViewModel.IsMediaServerTab) await ViewModel.RefreshMediaServerAsync();
            else await ViewModel.LoadCommand.ExecuteAsync(null);
            if (IsLoaded) UpdateVisibleCoverLayout();
        }
        catch (Exception ex) { Diagnostics.Log($"刷新媒体库失败: {ex.GetType().Name}"); }
    }

    private async Task RevealDownloadAsync(DownloadEntry entry)
    {
        if (Path.GetDirectoryName(entry.FilePath) is not { } path) return;
        try
        {
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path);
            await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch (Exception) { ViewModel.ReportError("文件夹已移动或删除。"); }
    }
}
