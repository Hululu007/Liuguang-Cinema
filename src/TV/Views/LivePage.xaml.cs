using Windows.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TV.ViewModels;

namespace TV.Views;

public sealed partial class LivePage : Page
{
    private readonly Controls.NavigationRailController _groupNav;
    private bool _narrow;
    private bool _ready;
    private int _stage;
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(20) };

    public LivePage()
    {
        InitializeComponent();
        _scheduleTimer.Tick += (_, _) => { if (IsLoaded) ViewModel.TickSchedule(); };
        _groupNav = Controls.NavigationMotion.AttachVerticalList(GroupList, GroupRailHost, GroupGlideIndicator);
        MotionService.AttachTactile(LiveReloadButton, 1.04f, 0.94f, -1f);
        MotionService.AttachTactile(LiveStreamButton, 1.04f, 0.94f, -1f);
        MotionService.AttachTactile(PlayChannelButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(FavoriteChannelButton, 1.02f, 0.96f, -1f);
    }

    private LiveViewModel ViewModel => (LiveViewModel)DataContext;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        MotionService.Changed -= OnMotionPreferenceChanged;
        MotionService.Changed += OnMotionPreferenceChanged;
        ViewModel.PropertyChanged -= OnLiveState;
        ViewModel.PropertyChanged += OnLiveState;
        _scheduleTimer.Start();
        UpdateGroupSection();
        ApplyLayout(ActualWidth);
        try { await ViewModel.ActivateAsync(); }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = "加载失败：" + ex.Message;
            ViewModel.HasError = true;
        }
        if (!IsLoaded) return;
        _ready = true;
        ResizeChannels();
        UpdateGroupSection();
        ApplyLayout(ActualWidth);
        _groupNav.Sync(animate: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        MotionService.Changed -= OnMotionPreferenceChanged;
        MotionService.SetBeaconPulsing(LiveBeacon, false);
        _ready = false;
        _scheduleTimer.Stop();
        if (DataContext is LiveViewModel model)
        {
            model.Suspend();
            model.PropertyChanged -= OnLiveState;
        }
    }

    private void OnMotionPreferenceChanged(object? sender, EventArgs e)
    {
        if (IsLoaded) MotionService.SetBeaconPulsing(LiveBeacon, LiveBadge.Visibility == Visibility.Visible);
    }

    private void OnImport(object sender, RoutedEventArgs e) => App.Window.OpenSourceSettings();
    private void OnDirect(object sender, RoutedEventArgs e) => LiveStreamButton.Flyout.ShowAt((FrameworkElement)sender);

    private void OnLiveState(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (!IsLoaded) return;
        if (args.PropertyName is nameof(LiveViewModel.NeedsSources) or nameof(LiveViewModel.HasChannels)
            or nameof(LiveViewModel.HasError) or nameof(LiveViewModel.IsLoading))
            ApplyLayout(ActualWidth);
        if (args.PropertyName == nameof(LiveViewModel.Groups)) UpdateGroupSection();
        if (args.PropertyName == nameof(LiveViewModel.SelectedChannel) && !_narrow && _ready && ViewModel is { HasSelectedChannel: true, IsLoading: false })
            MotionService.SlideAcross(ChannelDetailContent, 8);
        if (args.PropertyName == nameof(LiveViewModel.SearchText) && _narrow && !string.IsNullOrWhiteSpace(ViewModel.SearchText))
            ShowStage(1);
    }

    private void OnGroupClick(object sender, ItemClickEventArgs e)
    {
        if (_narrow && _ready) ShowStage(1);
    }

    private void OnChannelClick(object sender, ItemClickEventArgs e)
    {
        if (_narrow && _ready) ShowStage(2);
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        ViewModel.SearchText = "";
        ChannelSearch.Focus(FocusState.Keyboard);
    }

    private void OnChannelsSizeChanged(object sender, SizeChangedEventArgs e) => ResizeChannels();
    private void OnChannelsLoaded(object sender, RoutedEventArgs e) => ResizeChannels();

    private void ResizeChannels()
    {
        if (ChannelList.ItemsPanelRoot is not ItemsWrapGrid grid || ChannelList.ActualWidth < 48) return;
        var scale = Controls.AppTypography.Scale;
        var space = ChannelList.ActualWidth - 9;
        var columns = Math.Clamp((int)(space / (218 * Math.Max(1, scale * .87))), 1, 6);
        var dpi = XamlRoot?.RasterizationScale ?? 1;
        var width = Math.Floor(space / columns * dpi) / dpi;
        var height = 86 + Math.Ceiling(50 * Math.Max(0, scale - 1));
        if (double.IsNaN(grid.ItemWidth) || Math.Abs(grid.ItemWidth - width) > .01) grid.ItemWidth = width;
        if (double.IsNaN(grid.ItemHeight) || Math.Abs(grid.ItemHeight - height) > .01) grid.ItemHeight = height;
    }

    private void OnChannelKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ViewModel.SelectedItem is not { } item) return;
        e.Handled = true;
        ViewModel.PlayChannelCommand.Execute(item.Primary.Channel);
    }

    private void UpdateGroupSection() =>
        GroupSection.Visibility = ViewModel.Groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout(e.NewSize.Width);

    private void ApplyLayout(double width)
    {
        if (DataContext is not LiveViewModel model) return;
        LiveRoot.Padding = DesktopSpacing.Body(width, ActualHeight);
        StreamLabel.Visibility = width < 800 ? Visibility.Collapsed : Visibility.Visible;
        if (!model.IsLoading && model.HasChannels) DispatcherQueue.TryEnqueue(ResizeChannels);
        BodyGrid.Visibility = model.NeedsSources ? Visibility.Collapsed : Visibility.Visible;
        ChannelSearch.Visibility = model.HasSources ? Visibility.Visible : Visibility.Collapsed;
        ChannelSearch.Width = Math.Clamp(width * 0.26, 128, 264);
        var showBadge = model.HasChannels && !model.IsLoading && width >= 760;
        if (showBadge != (LiveBadge.Visibility == Visibility.Visible))
        {
            LiveBadge.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
            MotionService.SetBeaconPulsing(LiveBeacon, showBadge);
        }
        if (model.NeedsSources)
        {
            NarrowNav.Visibility = Visibility.Collapsed;
            _stage = 0;
            return;
        }
        _narrow = width > 0 && width < 828 * Math.Max(1, Controls.AppTypography.Scale);
        if (_narrow && (model.HasError || model.Groups.Count <= 1 && model.AvailableSources.Count <= 1)) _stage = 1;
        if (_narrow)
        {
            SourcesColumn.Width = new GridLength(1, GridUnitType.Star);
            ChannelsColumn.Width = new GridLength(0);
            DetailColumn.Width = new GridLength(0);
            BodyGrid.ColumnSpacing = 0;
            Grid.SetColumn(LeftPanel, 0);
            Grid.SetColumn(ChannelsPanel, 0);
            Grid.SetColumn(DetailPanel, 0);
            NarrowNav.Visibility = Visibility.Visible;
            ShowStage(_stage, animate: false);
            return;
        }

        SourcesColumn.Width = new GridLength(Math.Clamp(width * 0.18, 182, 246));
        ChannelsColumn.Width = new GridLength(1, GridUnitType.Star);
        DetailColumn.Width = new GridLength(Math.Clamp(width * 0.29, 264, 486));
        BodyGrid.ColumnSpacing = width < 1000 ? 14 : 20;
        Grid.SetColumn(LeftPanel, 0);
        Grid.SetColumn(ChannelsPanel, 1);
        Grid.SetColumn(DetailPanel, 2);
        LeftPanel.Visibility = Visibility.Visible;
        ChannelsPanel.Visibility = Visibility.Visible;
        DetailPanel.Visibility = Visibility.Visible;
        NarrowNav.Visibility = Visibility.Collapsed;
        _stage = 0;
    }

    private void ShowStage(int stage, bool animate = true)
    {
        var prev = _stage;
        _stage = Math.Clamp(stage, 0, 2);
        if (!_narrow)
        {
            LeftPanel.Visibility = Visibility.Visible;
            ChannelsPanel.Visibility = Visibility.Visible;
            DetailPanel.Visibility = Visibility.Visible;
            return;
        }

        LeftPanel.Visibility = _stage == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChannelsPanel.Visibility = _stage == 1 ? Visibility.Visible : Visibility.Collapsed;
        DetailPanel.Visibility = _stage == 2 ? Visibility.Visible : Visibility.Collapsed;
        NarrowBackButton.Visibility = _stage > 0 ? Visibility.Visible : Visibility.Collapsed;
        NarrowStageText.Text = _stage switch
        {
            0 => "直播源与分组",
            1 => "频道",
            _ => "频道详情"
        };

        if (animate && _stage != prev)
        {
            var dir = _stage > prev ? 12 : -10;
            FrameworkElement active = _stage switch { 0 => LeftPanel, 1 => ChannelsPanel, _ => DetailPanel };
            MotionService.SlideAcross(active, dir);
        }
    }

    private void OnNarrowBackClick(object sender, RoutedEventArgs e)
    {
        if (_narrow && _stage > 0) ShowStage(_stage - 1);
    }

    private void OnGroupSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || e.AddedItems.Count == 0) return;
        if (!_narrow && !ViewModel.IsLoading) MotionService.SlideAcross(ChannelsPanel, 9);
    }

    private void OnChannelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0) return;
        if (_narrow && _stage == 1 && _ready && !ViewModel.IsLoading
            && ChannelList.FocusState == FocusState.Keyboard) ShowStage(2);
    }

    private void OnChannelDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var target = e.OriginalSource as DependencyObject;
        while (target is not null && target != ChannelList && target is not GridViewItem)
            target = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(target);
        if (target is not GridViewItem { Content: LiveChannelItem item }) return;
        e.Handled = true;
        ViewModel.PlayChannelCommand.Execute(item.Primary.Channel);
    }

    private void OnFavoriteChannelVisualClick(object sender, RoutedEventArgs e) =>
        MotionService.PulseElement(FavoriteChannelButton, 0.93f);

    private void OnLineClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LiveChannelLine line) ViewModel.PlayChannelCommand.Execute(line.Channel);
    }
}
