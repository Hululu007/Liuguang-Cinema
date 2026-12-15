using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using QRCoder;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Imaging;
using TV.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Devices.Enumeration;
using Windows.Media.Casting;

namespace TV.Controls;

public sealed partial class CastPickerPanel : UserControl, IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly FrameworkElement _anchor;
    private readonly DispatcherQueue _ui;
    private readonly Flyout _flyout;
    private readonly DispatcherQueueTimer _initialSearch;
    private readonly Dictionary<string, (DeviceInformation Info, Button Button)> _devices = new(StringComparer.Ordinal);
    private DeviceWatcher? _watcher;
    private CancellationTokenRegistration _leave;
    private CancellationTokenSource? _action;
    private Func<CastInterface[]> ReadNetworks { get; set; } = CastInterface.ReadAvailable;
    private CastInterface[] _networks = [];
    private bool _choosingNetwork, _closed;
    private string? _link;
    internal event Action? Dismissed;
    internal bool IsShowing => !_closed;

    internal CastPickerPanel(PlayerViewModel player, FrameworkElement anchor)
    {
        _player = player;
        _anchor = anchor;
        _ui = DispatcherQueue;
        InitializeComponent();
        Width = Math.Clamp((anchor.XamlRoot?.Size.Width ?? 380) - 92, 220, 320);
        _initialSearch = _ui.CreateTimer();
        _initialSearch.Interval = TimeSpan.FromSeconds(5);
        _initialSearch.IsRepeating = false;
        _initialSearch.Tick += (_, _) => UpdateSearch(false);
        _flyout = new Flyout
        {
            Content = this,
            Placement = anchor.TransformToVisual(null).TransformPoint(default).Y < (anchor.XamlRoot?.Size.Height ?? 600) / 2
                ? FlyoutPlacementMode.BottomEdgeAlignedRight : FlyoutPlacementMode.TopEdgeAlignedRight,
            FlyoutPresenterStyle = (Style)Application.Current.Resources["PlayerGlassFlyoutPresenterStyle"]
        };
        _flyout.Closed += (_, _) => Cleanup();
        _flyout.Opened += (_, _) =>
        {
            if (!_closed && !_player.IsCasting) _ui.TryEnqueue(StartDiscovery);
        };
    }

    internal void Show(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _anchor.Unloaded += OnAnchorUnloaded;
        _leave = token.Register(() => _ui.TryEnqueue(Hide));
        if (_player.IsCasting)
        {
            Heading.Text = "正在投屏";
            ScanButton.Visibility = RefreshButton.Visibility = Nearby.Visibility = Visibility.Collapsed;
            EndButton.Visibility = Visibility.Visible;
            Report(_player.CastingDeviceName);
        }
        _flyout.ShowAt(_anchor);
    }

    public void Dispose()
    {
        Hide();
        GC.SuppressFinalize(this);
    }

    internal void Hide()
    {
        if (_closed) return;
        try { _flyout.Hide(); }
        finally { Cleanup(); }
    }

    private void OnAnchorUnloaded(object sender, RoutedEventArgs e) => Hide();

    private void Cleanup()
    {
        if (_closed) return;
        _closed = true;
        _anchor.Unloaded -= OnAnchorUnloaded;
        _leave.Dispose();
        CancelAction();
        StopDiscovery();
        Dismissed?.Invoke();
    }

    private void CancelAction()
    {
        var old = _action;
        _action = null;
        old?.Cancel();
        _link = null;
        CodeImage.Source = null;
        CopyLinkButton.IsEnabled = false;
    }

    private void Report(string? text)
    {
        Feedback.Text = text ?? "";
        Feedback.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateSearch(bool initial)
    {
        if (_closed || _watcher == null) return;
        Busy.IsActive = initial;
        Busy.Visibility = initial ? Visibility.Visible : Visibility.Collapsed;
        DiscoveryStatus.Text = _devices.Count > 0 ? "附近设备" : initial ? "正在搜索设备…" : "暂未发现设备";
    }

    private void OnRefresh(object sender, RoutedEventArgs args) => StartDiscovery();

    private void StartDiscovery()
    {
        if (_closed || _action != null || _player.IsCasting) return;
        StopDiscovery();
        ScanButton.Visibility = Nearby.Visibility = RefreshButton.Visibility = Visibility.Visible;
        BackButton.Visibility = EndButton.Visibility = PairPanel.Visibility = Visibility.Collapsed;
        Heading.Text = "投屏";
        Report(null);
        try
        {
            var media = _player.IsMusicMode ? CastingPlaybackTypes.Audio : CastingPlaybackTypes.Video;
            var watcher = _watcher = DeviceInformation.CreateWatcher(CastingDevice.GetDeviceSelector(media));
            watcher.Added += OnAdded;
            watcher.Removed += OnRemoved;
            watcher.Updated += OnUpdated;
            watcher.EnumerationCompleted += OnEnumerated;
            watcher.Stopped += OnStopped;
            UpdateSearch(true);
            _initialSearch.Start();
            watcher.Start();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏设备发现未启动 (0x{ex.HResult:X8})");
            ShowDiscoveryFailure();
        }
    }

    private void StopDiscovery()
    {
        _initialSearch.Stop();
        Busy.IsActive = false;
        Devices.Children.Clear();
        _devices.Clear();
        if (_watcher is not { } watcher) return;
        _watcher = null;
        watcher.Added -= OnAdded;
        watcher.Removed -= OnRemoved;
        watcher.Updated -= OnUpdated;
        watcher.EnumerationCompleted -= OnEnumerated;
        watcher.Stopped -= OnStopped;
        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }
        catch (Exception ex) { Diagnostics.Log($"结束设备发现 (0x{ex.HResult:X8})"); }
    }

    private void ShowDiscoveryFailure()
    {
        StopDiscovery();
        Busy.Visibility = Visibility.Collapsed;
        DiscoveryStatus.Text = "设备搜索中断，请刷新";
    }

    private void Dispatch(DeviceWatcher sender, Action change) => _ui.TryEnqueue(() =>
    {
        if (_closed || _watcher != sender) return;
        try { change(); }
        catch (Exception ex)
        {
            Diagnostics.Log($"更新投屏设备状态 (0x{ex.HResult:X8})");
            ShowDiscoveryFailure();
        }
    });

    private void OnAdded(DeviceWatcher sender, DeviceInformation device) => Dispatch(sender, () =>
    {
        if (string.IsNullOrEmpty(device.Id) || _devices.Count >= 64 || _devices.ContainsKey(device.Id)) return;
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(10), MinHeight = 44,
            Tag = device.Id
        };
        button.Click += OnDevice;
        SetDeviceName(button, device);
        _devices.Add(device.Id, (device, button));
        Devices.Children.Add(button);
        UpdateSearch(_initialSearch.IsRunning);
    });

    private static void SetDeviceName(Button button, DeviceInformation device)
    {
        var label = string.IsNullOrWhiteSpace(device.Name) ? "无线播放设备" : device.Name;
        button.Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    private void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate e) => Dispatch(sender, () =>
    {
        if (_devices.Remove(e.Id, out var item)) Devices.Children.Remove(item.Button);
        UpdateSearch(_initialSearch.IsRunning);
    });

    private void OnUpdated(DeviceWatcher sender, DeviceInformationUpdate e) => Dispatch(sender, () =>
    {
        if (!_devices.TryGetValue(e.Id, out var item)) return;
        item.Info.Update(e);
        SetDeviceName(item.Button, item.Info);
    });

    private void OnEnumerated(DeviceWatcher sender, object args) => Dispatch(sender, () =>
    {
        // Keep watching after the initial enumeration, including late joins/removals.
        _initialSearch.Stop();
        UpdateSearch(false);
    });

    private void OnStopped(DeviceWatcher sender, object args) => Dispatch(sender, ShowDiscoveryFailure);

    private void OnBack(object sender, RoutedEventArgs args)
    {
        CancelAction();
        StartDiscovery();
    }

    private CancellationTokenSource StartAction(string title)
    {
        StopDiscovery();
        CancelAction();
        ScanButton.Visibility = RefreshButton.Visibility = Nearby.Visibility = PairPanel.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        Heading.Text = title;
        Report("准备连接…");
        return _action = new CancellationTokenSource();
    }

    private async void OnDevice(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string id } || !_devices.TryGetValue(id, out var device)) return;
        using var action = StartAction(device.Info.Name);
        await ConnectAsync(action, id, null);
    }

    private async void OnScan(object sender, RoutedEventArgs args)
    {
        using var action = StartAction("扫码播放");
        try
        {
            var networks = await Task.Run(ReadNetworks, action.Token);
            if (_closed || action != _action) return;
            _networks = networks.Where(n => n.PrefixLength < 32).ToArray();
            if (_networks.Length == 0)
            {
                Report("请先连接 Wi-Fi 或有线局域网");
                return;
            }
            _choosingNetwork = true;
            Adapter.ItemsSource = _networks.Select(n => n.Name + " · " + n.Address).ToArray();
            Adapter.SelectedIndex = 0;
            Adapter.Visibility = _networks.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            _choosingNetwork = false;
            await ConnectAsync(action, null, _networks[0]);
        }
        catch (Exception ex)
        {
            if (!_closed && _action == action) Report("无法打开局域网，请重试");
            if (ex is not OperationCanceledException) Diagnostics.Log($"读取配对网络 (0x{ex.HResult:X8})");
        }
        finally { if (_action == action) _action = null; }
    }

    private async void OnNetworkSelected(object sender, SelectionChangedEventArgs args)
    {
        var index = Adapter.SelectedIndex;
        if (_choosingNetwork || _closed || index < 0 || index >= _networks.Length) return;
        using var action = StartAction("扫码播放");
        await ConnectAsync(action, null, _networks[index]);
    }

    private async Task ConnectAsync(CancellationTokenSource action, string? id, CastInterface? network)
    {
        try
        {
            var error = await _player.ConnectToDeviceAsync(id, network,
                uri => ShowCodeAsync(uri, action),
                status =>
                {
                    if (!_closed && _action == action) Report(status);
                }, action.Token);
            if (_closed || _action != action) return;
            _action = null;
            if (error == null && _player.IsCasting) { Hide(); return; }
            StartDiscovery();
            Report(error ?? "请重新选择设备");
        }
        catch (Exception ex)
        {
            if (!_closed && _action == action)
            {
                _action = null;
                StartDiscovery();
                Report("无法连接，请重试");
            }
            if (ex is not OperationCanceledException) Diagnostics.Log($"连接投屏设备 (0x{ex.HResult:X8})");
        }
        finally { if (_action == action) _action = null; }
    }

    private async Task ShowCodeAsync(Uri address, CancellationTokenSource action)
    {
        if (_closed || _action != action) return;
        var text = address.AbsoluteUri;
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using var code = new PngByteQRCode(data);
        var bitmap = await BitmapImages.FromBytesAsync(code.GetGraphic(6));
        if (_closed || _action != action) return;
        _link = text;
        CodeImage.Source = bitmap;
        PairPanel.Visibility = Visibility.Visible;
        CopyLinkButton.Content = "复制配对链接";
        CopyLinkButton.IsEnabled = true;
        Report("同一局域网 · 两分钟内扫码");
    }

    private void OnCopy(object sender, RoutedEventArgs args)
    {
        if (_link == null || _closed) return;
        try
        {
            var data = new DataPackage();
            data.SetText(_link);
            CopyLinkButton.Content = Clipboard.SetContentWithOptions(data,
                new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }) ? "已复制" : "重试复制";
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"复制播放链接 (0x{ex.HResult:X8})");
            CopyLinkButton.Content = "重试复制";
        }
    }

    private async void OnEnd(object sender, RoutedEventArgs args)
    {
        EndButton.IsEnabled = false;
        try
        {
            await _player.StopCastingAsync(resume: true);
            Hide();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"恢复本机播放 (0x{ex.HResult:X8})");
            EndButton.IsEnabled = true;
            Report("请在本机重新打开此媒体");
        }
    }
}
