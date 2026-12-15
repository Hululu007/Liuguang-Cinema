using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using TV.Controls;
using TV.Models;
using TV.ViewModels;


namespace TV.Views;

public sealed partial class BilibiliLibraryPage : Page
{
    private readonly NavigationRailController _segments;
    private BilibiliLibraryViewModel? _active;

    public BilibiliLibraryPage()
    {
        InitializeComponent();
        _segments = NavigationMotion.AttachHorizontalList(SegmentList, SegmentTrackHost, SegmentGlidePill,
            HorizontalIndicatorMode.PillMatchWidth, SegmentScroller);
        MotionService.AttachTactile(RefreshButton, 1.04f, .94f, -1f);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (DataContext is not BilibiliLibraryViewModel vm) return;
        SegmentList.SelectedIndex = vm.RequestedSection;
        _active = vm;
        _segments.Sync(animate: false);
        Activate(vm.RequestedSection);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _active?.Suspend();
        _active = null;
    }

    internal void SelectSection(int section) => SegmentList.SelectedIndex = Math.Clamp(section, 0, 2);
    internal void Refresh() => Activate(SegmentList.SelectedIndex, true);

    private void OnSegmentSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_active is not { } vm || SegmentList.SelectedIndex is not (>= 0 and <= 2)) return;
        _segments.Sync(animate: true, bringIntoView: true);
        MotionService.SlideAcross(BiliGrid, SegmentList.SelectedIndex > vm.RequestedSection ? 9 : -9);
        Activate(SegmentList.SelectedIndex);
    }

    private async void Activate(int section, bool force = false)
    {
        if (_active is not { } vm || section < 0) return;
        try
        {
            var loading = vm.ActivateAsync(section, force);
            UpdateBiliGrid();
            await loading;
            if (_active == vm && vm.RequestedSection == section) UpdateBiliGrid();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (_active == vm && vm.RequestedSection == section) vm.Notice = "暂时无法加载，请刷新重试。"; }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs args) => Refresh();

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        var compact = width < 890 * AppTypography.Scale;
        var small = width < 680 * AppTypography.Scale;
        var edge = width < 800 ? 15 : width < 1080 ? 22 : 30;
        RootLayout.Padding = new Thickness(edge, 12, edge, 22);
        Header.RowSpacing = compact ? 12 : 0;
        Header.ColumnSpacing = small ? 8 : 16;
        AccountLabel.MaxWidth = small ? 106 : 188;
        Grid.SetRow(SegmentTrack, compact ? 1 : 0);
        Grid.SetColumn(SegmentTrack, compact ? 0 : 1);
        Grid.SetColumnSpan(SegmentTrack, compact ? 4 : 1);
        Grid.SetRow(BiliSearchGroup, small ? 1 : 0);
        Grid.SetColumn(BiliSearchGroup, small ? 0 : 1);
        Grid.SetColumnSpan(BiliSearchGroup, small ? 2 : 1);
        BiliSearchGroup.Margin = new Thickness(0, small ? 10 : 0, 0, 0);
        BiliQuery.Width = small ? double.NaN : width < 960 ? 186 : 268;
        _segments?.Sync(animate: false);
    }

    private void OnBiliGridLoaded(object sender, RoutedEventArgs e) => UpdateBiliGrid();
    private void OnBiliGridSizeChanged(object sender, SizeChangedEventArgs e) => UpdateBiliGrid();

    private void UpdateBiliGrid()
    {
        if (BiliGrid.ItemsPanelRoot is not ItemsWrapGrid panel || BiliGrid.ActualWidth < 32 || _active is not { } vm) return;
        var layout = CoverLayout.Measure(BiliGrid.ActualWidth, vm.IsFavorites, 0, XamlRoot?.RasterizationScale ?? 1);
        var height = layout.CellHeight + Math.Ceiling(47 * Math.Max(0, AppTypography.Scale - 1));
        if (double.IsNaN(panel.ItemWidth) || Math.Abs(panel.ItemWidth - layout.CellWidth) > .01) panel.ItemWidth = layout.CellWidth;
        if (double.IsNaN(panel.ItemHeight) || Math.Abs(panel.ItemHeight - height) > .01) panel.ItemHeight = height;
    }

    private void OnBiliSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        _active?.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private void OnBiliClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VodCardViewModel card) _active?.Open(card);
    }

    private async void OnBiliLogin(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || !IsLoaded || sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            using var dialog = new BilibiliLoginDialog(App.Services.BilibiliAccount, XamlRoot);
            await DialogKit.ShowAsync(dialog);
        }
        catch (Exception) { if (_active is { } vm) vm.Notice = "暂时无法打开 B 站登录"; }
        finally { button.IsEnabled = true; }
    }

}
