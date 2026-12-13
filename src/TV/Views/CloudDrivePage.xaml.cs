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
    private bool _hasStaggered;
    private double _pendingOffsetX;
    private double _pendingOffsetY;
    private bool _hasPendingTransition;

    public CloudDrivePage()
    {
        InitializeComponent();
        _accountNav = NavigationMotion.AttachHorizontalList(
            AccountStrip,
            AccountTrackHost,
            AccountGlideBar,
            HorizontalIndicatorMode.BottomAccentBar,
            AccountScroller);
        MotionService.AttachTactile(CloudRefreshButton, 1.04f, 0.94f, -1f);
        MotionService.AttachTactile(GoUpButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(CloudSearchButton, 1.02f, 0.96f, -1f);
        MotionService.AttachTactile(CloudLoginButton, 1.025f, 0.96f, -1.5f);
    }
    private CloudDriveViewModel ViewModel => (CloudDriveViewModel)DataContext;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hasStaggered)
        {
            _hasStaggered = true;
            MotionService.StaggerEntrance(offsetY: 12, stepMs: 35, CloudHeader, AccountScroller, PathBar, EntriesHost);
        }
        if (_observed is not null) _observed.PropertyChanged -= OnViewModelPropertyChanged;
        _observed = ViewModel;
        _observed.PropertyChanged += OnViewModelPropertyChanged;
        try { await ViewModel.InitializeAsync(); }
        catch (Exception ex) { ViewModel.StatusMessage = ex.Message; }
        if (IsLoaded)
        {
            _lastAccountIndex = _observed.SelectedAccount is { } acc ? _observed.Accounts.IndexOf(acc) : -1;
            _accountNav.Sync(animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnViewModelPropertyChanged;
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
        if (e.PropertyName == nameof(CloudDriveViewModel.SelectedAccount) && _observed is not null)
        {
            var nextIndex = _observed.SelectedAccount is { } acc ? _observed.Accounts.IndexOf(acc) : -1;
            if (_lastAccountIndex >= 0 && nextIndex >= 0 && nextIndex != _lastAccountIndex)
            {
                _pendingOffsetX = nextIndex > _lastAccountIndex ? 16 : -16;
                _pendingOffsetY = 0;
            }
            else
            {
                _pendingOffsetX = 0;
                _pendingOffsetY = 10;
            }
            _lastAccountIndex = nextIndex;
            _hasPendingTransition = true;
            _accountNav.Sync(animate: true, bringIntoView: true);
        }
        else if (e.PropertyName == nameof(CloudDriveViewModel.IsLoading) && _observed is { IsLoading: false } && _hasPendingTransition)
        {
            _hasPendingTransition = false;
            MotionService.EnterSection(EntriesHost, offsetY: _pendingOffsetY, offsetX: _pendingOffsetX);
        }
    }

    private void OnGoUpVisualClick(object sender, RoutedEventArgs e)
    {
        _pendingOffsetX = -18;
        _pendingOffsetY = 0;
        _hasPendingTransition = true;
    }

    private void OnBreadcrumbVisualClick(object sender, RoutedEventArgs e)
    {
        _pendingOffsetX = -14;
        _pendingOffsetY = 0;
        _hasPendingTransition = true;
    }

    private void OnEntryClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CloudDriveItem { IsFolder: true })
        {
            _pendingOffsetX = 18;
            _pendingOffsetY = 0;
            _hasPendingTransition = true;
        }
        ViewModel.OpenEntryCommand.Execute(e.ClickedItem as CloudDriveItem);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler requires instance binding")]
    private void OnAccountContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (!e.InRecycleQueue && e.Item is CloudAccountInfo account)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e.ItemContainer, account.Name);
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
        CloudRoot.Padding = width < 760
            ? (Thickness)Application.Current.Resources["PagePaddingNarrow"]
            : width < 1080
                ? (Thickness)Application.Current.Resources["PagePaddingStandard"]
                : (Thickness)Application.Current.Resources["PagePaddingWide"];
        SearchBox.Width = width < 760 ? 164 : width < 1000 ? 196 : 232;
    }

    private void OnCloudLoginClick(object sender, RoutedEventArgs e) => _ = ShowCloudLoginAsync();

    private async Task ShowCloudLoginAsync()
    {
        if (_loginDialog is not null || ViewModel.RequiredLoginProvider is not { } provider || XamlRoot is null) return;
        var coordinator = App.Services.CloudLogin;
        var panel = new CloudLoginPanel { DataContext = coordinator };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader($"{CloudAccountInfo.DisplayName(provider)}登录", "CLOUD · 账号认证"),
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
        if (ViewModel.RequiredLoginProvider != provider) return;
        _loginDialog?.Hide();
        ViewModel.RequiredLoginProvider = null;
        await ViewModel.RefreshAccountsAsync();
        await ViewModel.LoadFolderCommand.ExecuteAsync(null);
    }
}
