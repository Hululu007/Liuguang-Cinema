using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using TV.Controls;
using TV.Models;
using TV.ViewModels;

namespace TV.Views;

public sealed partial class CloudDrivePage : Page
{
    private ContentDialog? _loginDialog;
    private CloudDriveViewModel? _observed;
    private readonly NavigationRailController _accountNav;
    private int _lastAccountIndex = -1;
    private double _pendingOffsetX;
    private bool _hasPendingTransition;

    public CloudDrivePage()
    {
        InitializeComponent();
        _accountNav = NavigationMotion.AttachVerticalList(AccountStrip, AccountTrackHost, AccountGlideBar);
    }
    private CloudDriveViewModel ViewModel => (CloudDriveViewModel)DataContext;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_observed is not null) _observed.PropertyChanged -= OnViewModelPropertyChanged;
        _observed = ViewModel;
        _observed.PropertyChanged += OnViewModelPropertyChanged;
        var vm = _observed;
        try { await vm.InitializeAsync(); }
        catch (Exception ex) { if (IsLoaded && ReferenceEquals(vm, _observed)) vm.StatusMessage = ex.Message; }
        if (IsLoaded && ReferenceEquals(_observed, vm))
        {
            _lastAccountIndex = DestinationIndex(vm);
            UpdateBiliGrid();
            _accountNav.Sync(animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnViewModelPropertyChanged;
            _observed.Suspend();
            _observed = null;
        }
        if (_loginDialog is not null)
        {
            App.Services.CloudLogin.Succeeded -= OnCloudLoginSucceeded;
            App.Services.CloudLogin.Close();
            _loginDialog.Hide();
            _loginDialog = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CloudDriveViewModel.Destination) && _observed is { } vm)
        {
            var next = DestinationIndex(vm);
            _hasPendingTransition = false;
            if (_lastAccountIndex >= 0 && next >= 0 && next != _lastAccountIndex)
            {
                var offset = next > _lastAccountIndex ? 10 : -10;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded || _lastAccountIndex != next) return;
                    if (vm.InBilibili) UpdateBiliGrid();
                    MotionService.SlideAcross(vm.InBilibili ? BiliHost : DriveHost, offset);
                });
            }
            _lastAccountIndex = next;
            _accountNav.Sync(animate: true, bringIntoView: true);
        }
        else if (e.PropertyName == nameof(CloudDriveViewModel.IsLoading) && _observed is { IsLoading: false } && _hasPendingTransition)
        {
            _hasPendingTransition = false;
            MotionService.SlideAcross(EntriesHost, _pendingOffsetX);
        }
    }

    private void OnGoUpVisualClick(object sender, RoutedEventArgs e)
    {
        _pendingOffsetX = -18;
        _hasPendingTransition = true;
    }

    private void OnBreadcrumbVisualClick(object sender, RoutedEventArgs e)
    {
        _pendingOffsetX = -14;
        _hasPendingTransition = true;
    }

    private void OnEntryClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CloudDriveItem { IsFolder: true })
        {
            _pendingOffsetX = 18;
            _hasPendingTransition = true;
        }
        ViewModel.OpenEntryCommand.Execute(e.ClickedItem as CloudDriveItem);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler requires instance binding")]
    private void OnAccountContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (!e.InRecycleQueue && e.Item is CloudDestination account)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e.ItemContainer, account.Title);
    }

    private void OnSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        ViewModel.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var edge = width < 800 ? 15 : width < 1080 ? 22 : 30;
        CloudRoot.Padding = new Thickness(edge, 12, edge, 22);
        CloudRoot.ColumnSpacing = width < 900 ? 12 : 20;
        AccountColumn.Width = new GridLength(width < 860 ? 170 : width < 1100 ? 196 : 224);
        SearchBox.Width = width < 760 ? 150 : width < 1000 ? 192 : 236;
        var stack = width < 920 + 240 * Math.Max(0, AppTypography.Scale - 1);
        Grid.SetRow(BiliSearchGroup, stack ? 1 : 0);
        Grid.SetColumn(BiliSearchGroup, stack ? 0 : 1);
        BiliSearchGroup.Margin = new Thickness(0, stack ? 10 : 0, 0, 0);
        BiliQuery.Width = stack ? double.NaN : width < 1100 ? 190 : 236;
    }

    private static int DestinationIndex(CloudDriveViewModel vm)
    {
        for (var i = 0; i < vm.Destinations.Count; i++)
            if (ReferenceEquals(vm.Destinations[i], vm.Destination)) return i;
        return -1;
    }

    private void OnBiliGridLoaded(object sender, RoutedEventArgs e) => UpdateBiliGrid();
    private void OnBiliGridSizeChanged(object sender, SizeChangedEventArgs e) => UpdateBiliGrid();

    private void UpdateBiliGrid()
    {
        if (BiliGrid.ItemsPanelRoot is not ItemsWrapGrid panel || BiliGrid.ActualWidth < 32 || _observed is not { InBilibili: true } vm) return;
        var layout = CoverLayout.Measure(BiliGrid.ActualWidth, vm.Bilibili.IsFavorites, 0, XamlRoot?.RasterizationScale ?? 1);
        var height = layout.CellHeight + Math.Ceiling(47 * Math.Max(0, AppTypography.Scale - 1));
        if (double.IsNaN(panel.ItemWidth) || Math.Abs(panel.ItemWidth - layout.CellWidth) > .01) panel.ItemWidth = layout.CellWidth;
        if (double.IsNaN(panel.ItemHeight) || Math.Abs(panel.ItemHeight - height) > .01) panel.ItemHeight = height;
    }

    private void OnBiliSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        ViewModel.Bilibili.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private void OnBiliClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VodCardViewModel card) ViewModel.Bilibili.Open(card);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        try { await ViewModel.RefreshCurrentAsync(); }
        catch (Exception ex) { if (_observed is { } vm) vm.StatusMessage = ex.Message; }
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
        catch (Exception) { if (_observed is { } vm) vm.Bilibili.Notice = "暂时无法打开 B 站登录"; }
        finally { button.IsEnabled = true; }
    }

    private void OnCloudLoginClick(object sender, RoutedEventArgs e) => _ = ShowCloudLoginAsync();

    private async Task ShowCloudLoginAsync()
    {
        if (_loginDialog is not null || ViewModel.RequiredLoginProvider is not { } provider || XamlRoot is null) return;
        var coordinator = App.Services.CloudLogin;
        var panel = new CloudLoginPanel { DataContext = coordinator };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = $"{CloudAccountInfo.DisplayName(provider)}登录",
            Content = panel,
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Close
        }, XamlRoot, ActualTheme, maxWidth: 420);
        _loginDialog = dialog;
        coordinator.Succeeded += OnCloudLoginSucceeded;
        panel.CloseRequested += (_, _) => dialog.Hide();
        dialog.Opened += async (_, _) =>
        {
            try { await coordinator.StartAsync(provider); }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = "登录面板无法打开：" + ex.Message;
                dialog.Hide();
            }
        };
        dialog.Closing += (_, _) => coordinator.Close();
        try { await DialogKit.ShowAsync(dialog); }
        catch (Exception ex) { ViewModel.StatusMessage = "登录面板无法打开：" + ex.Message; }
        finally
        {
            coordinator.Succeeded -= OnCloudLoginSucceeded;
            coordinator.Close();
            _loginDialog = null;
        }
    }

    private async void OnCloudLoginSucceeded(object? sender, CloudProviderKind provider)
    {
        if (!IsLoaded || _loginDialog is null || ViewModel.Destination?.Provider != provider) return;
        _loginDialog?.Hide();
        ViewModel.RequiredLoginProvider = null;
        try { await ViewModel.RefreshAccountsAsync(); }
        catch (Exception ex) { if (IsLoaded) ViewModel.StatusMessage = ex.Message; }
    }
}
