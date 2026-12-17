using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Services.Cloud;

namespace TV.Controls;

public sealed partial class CloudLoginPanel : UserControl
{
    public CloudLoginPanel() => InitializeComponent();
    public event EventHandler? CloseRequested;
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is CloudLoginCoordinator coordinator && !coordinator.IsBusy)
            _ = coordinator.StartAsync(coordinator.Provider);
    }
}
