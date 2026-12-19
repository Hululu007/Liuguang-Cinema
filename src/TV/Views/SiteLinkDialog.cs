using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QRCoder;
using TV.Controls;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Imaging;
using TV.Services.Link;
using Windows.ApplicationModel.DataTransfer;

namespace TV.Views;

public sealed partial class SettingsPage
{
    private bool _syncLink;

    private void SyncSiteLink()
    {
        _syncLink = true;
        try
        {
            SiteLinkSwitch.IsOn = App.Services.SiteLink.Enabled;
            SiteLinkStatus.Text = App.Services.SiteLink.Status;
        }
        finally { _syncLink = false; }
    }

    private void RefreshSiteLink() => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) SyncSiteLink(); });

    private async void OnSiteLinkToggled(object sender, RoutedEventArgs e)
    {
        if (_syncLink || !IsLoaded) return;
        var enabled = SiteLinkSwitch.IsOn;
        SiteLinkSwitch.IsEnabled = false;
        try
        {
            var link = App.Services.SiteLink;
            await Task.Run(() => link.Toggle(enabled));
            if (IsLoaded && enabled && !link.Paired) await SiteLinkDialog.OpenAsync(XamlRoot);
        }
        catch (Exception ex) { Diagnostics.Log($"联动设置失败: {ex.GetType().Name}"); }
        finally { SiteLinkSwitch.IsEnabled = true; SyncSiteLink(); }
    }

    private async void OnSiteLinkClick(object sender, RoutedEventArgs e) => await SiteLinkDialog.OpenAsync(XamlRoot);
}

public sealed partial class VodPage
{
    private async void OnSiteLinkClick(object sender, RoutedEventArgs e) =>
        await SiteLinkDialog.OpenAsync(XamlRoot, ViewModel.SelectedSite?.Name);
}

internal static class SiteLinkDialog
{
    internal static async Task OpenAsync(XamlRoot root, string? site = null)
    {
        try { await ShowAsync(root, site); }
        catch (Exception ex) { Diagnostics.Log($"联动指南无法显示: {ex.GetType().Name}"); }
    }

    private static async Task ShowAsync(XamlRoot root, string? site)
    {
        var link = App.Services.SiteLink;
        var networks = CastInterface.ReadAvailable();
        static TextBlock Note(string text, string style = "BodyText") => new()
        {
            Text = text, Style = (Style)Application.Current.Resources[style], TextWrapping = TextWrapping.Wrap
        };
        var status = Note(link.Status, "LabelText");
        var fingerprint = Note("", "MetaText");
        var qrSide = Math.Clamp(root.Size.Width-132,176,244);
        var image = new Image { Width = qrSide, Height = qrSide, Stretch = Stretch.Uniform };
        AutomationProperties.SetName(image, "站点联动配对二维码，两分钟有效");
        var frame = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White), Padding = new Thickness(4),
            CornerRadius = new CornerRadius(12), Child = image, HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var adapters = new ComboBox
        {
            Header = "电脑连接地址", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = networks.Select(network => $"{network.Name} · {network.Address}").ToArray(),
            SelectedIndex = networks.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(networks, item => item.Address.ToString() == link.Address))
        };
        var path = link.BluetoothOnly ? 2 : link.Usb ? 1 : 0;
        var instructions = Note("");
        var radio = Note("", "MetaText");
        var next = Note("", "MetaText");
        var standby = new CheckBox { Content = "断开时自动改用蓝牙", IsChecked = link.Bluetooth && !link.BluetoothOnly };
        var scanAdapters = new Button { Content = "刷新", Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var addressRow = new Grid { ColumnSpacing = 8 };
        addressRow.ColumnDefinitions.Add(new ColumnDefinition());
        addressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(scanAdapters, 1);
        scanAdapters.VerticalAlignment = VerticalAlignment.Bottom;
        addressRow.Children.Add(adapters);
        addressRow.Children.Add(scanAdapters);
        var usbNote=Note("","MetaText");
        var lanNote=Note("","MetaText");
        var chooseTool=new Button { Content="选择并信任 adb.exe", Style=(Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var forgetTool=new HyperlinkButton { Content="取消对工具的信任" };
        var helper=Note("","MetaText");
        var bluetoothSettings=new HyperlinkButton { Content="打开系统蓝牙设置", NavigateUri=new Uri("ms-settings:bluetooth") };
        var bluetoothRetry=new Button { Content="重试蓝牙", Style=(Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var bluetoothActions=new StackPanel { Orientation=Orientation.Horizontal, Spacing=8,
            Children = { bluetoothSettings, bluetoothRetry } };
        var usbSetup=new Expander
        {
            Header="首次使用数据线", HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Content=new StackPanel { Spacing=8, Children =
            {
                Note("已运行 ADB 可直接连接。否则请从 Android 官网获取并解压平台工具，选择其中的 adb.exe。以后开启数据线联动时，电脑可自动启动这份工具。","MetaText"),
                new HyperlinkButton { Content="获取官方平台工具", NavigateUri=new Uri("https://developer.android.com/tools/releases/platform-tools?hl=zh-cn") },
                chooseTool, forgetTool, helper
            }}
        };
        chooseTool.Click+=async (_,_) =>
        {
            chooseTool.IsEnabled=false;
            try
            {
                var picker=new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
                picker.FileTypeFilter.Add(".exe");
                var picked=await picker.PickSingleFileAsync();
                if (picked==null) return;
                await Task.Run(()=>UsbTools.Remember(picked.Path));
                helper.Text="已记住平台工具。文件变化后需要重新选择。";
            }
            catch (InvalidDataException ex) { helper.Text=ex.Message; }
            catch (Exception ex)
            {
                Diagnostics.Log($"选择平台工具失败: {ex.GetType().Name}");
                helper.Text="请确认解压完整，并选择官方 adb.exe。";
            }
            finally { chooseTool.IsEnabled=true; }
        };
        forgetTool.Click+=(_,_) =>
        {
            try { UsbTools.Forget(); helper.Text="已取消自动启动，不影响其他程序使用 ADB。"; }
            catch (Exception ex) { Diagnostics.Log($"取消平台工具信任失败: {ex.GetType().Name}"); helper.Text="保存失败，请重试"; }
        };
        var routes = new Grid { ColumnSpacing = 6 };
        var options = new List<Button>();
        foreach (var (icon, title) in new[] { ("\uE701", "局域网"), ("\uE88E", "数据线"), ("\uE702", "蓝牙") })
        {
            routes.ColumnDefinitions.Add(new ColumnDefinition());
            var direction = root.Size.Width < 500 ? Orientation.Vertical : Orientation.Horizontal;
            var pick = new Button
            {
                Content = new StackPanel { Orientation = direction, Spacing = 6, Children =
                {
                    new FontIcon { Glyph = icon, FontSize = 16, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center }
                }},
                HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 9, 4, 9)
            };
            AutomationProperties.SetName(pick, title);
            Grid.SetColumn(pick, options.Count);
            options.Add(pick);
            routes.Children.Add(pick);
        }
        var titleHint = Note("请在手机「我的 → 站点解析深度联动」扫码，核对电脑名称和指纹。");
        var copy = new Button { Content = "复制配对串", Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var syncNow = new Button { Content = "立即同步", Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var syncStatus = Note(link.SyncStatus, "MetaText");
        var choices = new StackPanel { Spacing = 2 };
        var updating = false;
        void Scope(LinkScope scope, string label)
        {
            var check = new CheckBox { Content = label, IsChecked = link.Scopes.HasFlag(scope), Tag = scope };
            check.Click += (_, _) =>
            {
                if (updating) return;
                try { link.SetScopes(check.IsChecked == true ? link.Scopes | scope : link.Scopes & ~scope); }
                catch (Exception ex)
                {
                    check.IsChecked = link.Scopes.HasFlag(scope);
                    Diagnostics.Log($"联动授权保存失败: {ex.GetType().Name}");
                    status.Text = "无法保存同步范围，请检查数据目录。";
                }
            };
            choices.Children.Add(check);
        }
        Scope(LinkScope.Repositories, "仓库 · 补齐公共订阅，保留本机配置");
        Scope(LinkScope.History, "播放记录 · 以最近观看的分集和进度为准");
        Scope(LinkScope.Favorites, "收藏 · 合并点播收藏，删除只影响本机");
        Scope(LinkScope.Preferences, "通用偏好 · 外观、搜索、播放、字幕、弹幕与屏蔽规则、片头片尾、选集顺序");
        syncNow.Click += (_, _) => { link.SyncNow(); syncStatus.Text = "已请求同步"; };
        var confirm = new CheckBox { Content = "确认解除绑定，原手机将无法重连", Visibility = Visibility.Collapsed };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader("站点解析深度联动", site ?? "连接安卓手机"),
            CloseButtonText = "完成",
            Content = new ScrollViewer
            {
                MaxHeight = DialogKit.ComputeResponsiveHeight(root.Size.Height, 600, 190, 690),
                Content = new StackPanel { Spacing = 12, Children =
                {
                    status, routes, instructions, addressRow, lanNote, usbNote, usbSetup, standby, radio, bluetoothActions,
                    titleHint, frame, fingerprint, copy, next,
                    Note("双向同步", "LabelText"), syncStatus, syncNow, choices,
                    Note("只同步双方开启的项目。账号、文件和组件授权留在本机。手机会收到所选站点的搜索词与作品编号，播放沿用电脑设置。", "MetaText"),
                    confirm
                } }
            }
        }, root);
        var payload = "";
        var closed = false;
        var busy = false;
        bool RadioRequested() => path == 2 || standby.IsChecked == true;
        var needInvitation = false;
        var editing = false;
        void SelectPath()
        {
            for (var i = 0; i < options.Count; i++)
            {
                options[i].Style = (Style)Application.Current.Resources[i == path ? "PrimaryButtonStyle" : "SecondaryButtonStyle"];
                AutomationProperties.SetItemStatus(options[i], i == path ? "已选择" : "");
            }
            addressRow.Visibility=path==0 ? Visibility.Visible : Visibility.Collapsed;
            standby.Visibility=path==2 ? Visibility.Collapsed : Visibility.Visible;
            usbSetup.Visibility=usbNote.Visibility=path==1 ? Visibility.Visible : Visibility.Collapsed;
            adapters.Header="电脑所在网络";
            instructions.Text = path switch
            {
                1 => "用数据线连接一台手机，打开「开发者选项 → USB 调试」，解锁并授权这台电脑。无需共享网络。",
                2 => "先在系统蓝牙设置中配对，再用流光影院扫描下方二维码。无需同一网络。",
                _ => "手机和电脑连到同一路由器。电脑可以插网线，请避开访客网络。"
            };
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        void Refresh()
        {
            if (closed) return;
            status.Text = link.Status;
            radio.Visibility = RadioRequested() ? Visibility.Visible : Visibility.Collapsed;
            radio.Text = link.BluetoothStatus;
            bluetoothActions.Visibility=radio.Visibility;
            bluetoothRetry.Visibility = RadioRequested() && !link.BluetoothReady && !link.BluetoothStarting
                ? Visibility.Visible : Visibility.Collapsed;
            bluetoothRetry.IsEnabled = !busy;
            if (path == 1) usbNote.Text = link.Enabled ? link.CableStatus : "USB 通道未开启";
            usbNote.Visibility=path==1 && usbNote.Text.Length>0 ? Visibility.Visible : Visibility.Collapsed;
            lanNote.Text = link.Address.Length > 0 ? "局域网监听 · " + link.Address
                : link.SavedNetwork.Length > 0 ? "已记住网卡 · " + link.SavedNetwork
                : link.Enabled ? "正在准备局域网监听…" : "局域网未开启";
            lanNote.Visibility = path == 0 ? Visibility.Visible : Visibility.Collapsed;
            forgetTool.Visibility=UsbTools.Configured ? Visibility.Visible : Visibility.Collapsed;
            titleHint.Visibility = link.Paired ? Visibility.Collapsed : Visibility.Visible;
            next.Text = link.Paired ? "绑定已保存。手机开启联动后会自动连接，两端使用同一仓库即可选片。"
                : "二维码两分钟有效，关闭此页后失效。无法扫码时可在手机上粘贴完整配对串。";
            syncStatus.Text = link.SyncStatus;
            syncNow.IsEnabled = link.Connected && link.Scopes != LinkScope.None;
            updating = true;
            foreach (var check in choices.Children.OfType<CheckBox>())
                check.IsChecked = link.Scopes.HasFlag((LinkScope)check.Tag);
            updating = false;
            if (!link.PairingValid)
            {
                payload = "";
                image.Source = null;
                frame.Visibility = Visibility.Collapsed;
            }
            copy.Visibility = payload.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            fingerprint.Visibility = copy.Visibility;
            if (payload.Length > 0)
                fingerprint.Text = "证书指纹  " + string.Join(" ", link.CertificateId.Chunk(8).Select(chunk => new string(chunk)));
            confirm.Visibility = link.Paired ? Visibility.Visible : Visibility.Collapsed;
            var unbind=link.Paired && confirm.IsChecked==true;
            dialog.PrimaryButtonText=unbind ? "解除绑定" : !link.Enabled ? link.Paired ? "恢复联动" : "开启并配对" :
                link.Paired ? link.Connected ? "已连接" : "重试连接" :
                needInvitation ? "等待设备" : payload.Length==0 ? "显示配对码" : "更新配对码";
            dialog.IsPrimaryButtonEnabled=!busy && (unbind || !link.Connected && !needInvitation && (path!=0 || adapters.SelectedIndex>=0));
        }

        async Task PairAsync(bool configure = true)
        {
            if (closed || busy || path == 0 && adapters.SelectedIndex < 0) return;
            busy = true;
            needInvitation = false;
            adapters.IsEnabled = routes.IsHitTestVisible = standby.IsEnabled = scanAdapters.IsEnabled = false;
            try
            {
                var selected = path == 0 ? networks[adapters.SelectedIndex] : null;
                var useRadio = RadioRequested();
                var usb = path == 1;
                if (configure)
                    await Task.Run(() => link.Configure(true, selected, useRadio, usb));
                if (closed || !link.Enabled || link.Paired) return;
                var canGenerate = path switch
                {
                    1 => link.CableReady || useRadio && link.BluetoothReady,
                    2 => link.BluetoothReady,
                    _ => link.Address.Length > 0 || useRadio && link.BluetoothReady
                };
                if (!canGenerate)
                {
                    needInvitation = true;
                    return;
                }
                copy.Content = "复制配对串";
                payload = link.NewPairing();
                if (payload.Length == 0) return;
                var current = payload;
                using var data = QRCodeGenerator.GenerateQrCode(current, QRCodeGenerator.ECCLevel.M);
                using var qr = new PngByteQRCode(data);
                var bitmap = await BitmapImages.FromBytesAsync(qr.GetGraphic(6));
                if (closed || current != payload || !link.PairingValid) return;
                image.Source = bitmap;
                frame.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                link.CancelPairing();
                Diagnostics.Log($"站点联动二维码失败: {ex.GetType().Name}");
            }
            finally
            {
                busy = false;
                adapters.IsEnabled = routes.IsHitTestVisible = standby.IsEnabled = scanAdapters.IsEnabled = true;
                Refresh();
            }
        }

        void ReloadAdapters(bool preserve)
        {
            editing = true;
            try
            {
                var current = preserve ? link.Address : "";
                var savedName = preserve ? link.SavedNetwork : "";
                networks = CastInterface.ReadAvailable();
                adapters.ItemsSource = networks.Select(item => $"{item.Name} · {item.Address}").ToArray();
                var index = Array.FindIndex(networks, n => n.Address.ToString() == current);
                if (index < 0 && savedName.Length > 0)
                    index = Array.FindIndex(networks, n => n.Name == savedName);
                if (index < 0) index = Array.FindIndex(networks, n => !n.UsbTether);
                adapters.SelectedIndex = index < 0 && networks.Length > 0 && path == 0 ? 0 : index;
                adapters.PlaceholderText = "连接后刷新";
            }
            finally { editing = false; }
        }

        async Task ChangedAsync()
        {
            if (editing || closed || busy) return;
            needInvitation = false;
            link.CancelPairing();
            Refresh();
            if (link.Enabled) await PairAsync();
        }
        foreach (var pick in options)
        {
            pick.Click += async (_, _) =>
            {
                if (busy) return;
                path = options.IndexOf(pick);
                SelectPath();
                ReloadAdapters(true);
                await ChangedAsync();
            };
        }
        scanAdapters.Click += async (_, _) => { ReloadAdapters(true); await ChangedAsync(); };
        standby.Click += async (_, _) => await ChangedAsync();
        adapters.SelectionChanged += async (_, _) => await ChangedAsync();
        bluetoothRetry.Click += async (_, _) =>
        {
            if (busy) return;
            await PairAsync();
        };
        SelectPath();
        ReloadAdapters(true);
        confirm.Checked += (_, _) => Refresh();
        confirm.Unchecked += (_, _) => Refresh();
        copy.Click += (_, _) =>
        {
            if (payload.Length == 0 || !link.PairingValid) return;
            try
            {
                var data = new DataPackage();
                data.SetText(payload);
                var ok = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
                copy.Content = ok ? "已复制，请在手机上粘贴" : "复制失败，请重试";
            }
            catch { copy.Content = "复制失败，请扫码"; }
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (busy) return;
            if (link.Paired && confirm.IsChecked == true)
            {
                try { link.Forget(); confirm.IsChecked = false; }
                catch (Exception ex) { Diagnostics.Log($"解除绑定失败: {ex.GetType().Name}"); status.Text = "无法解除绑定，请检查数据目录。"; return; }
            }
            await PairAsync();
        };
        timer.Tick += async (_, _) =>
        {
            Refresh();
            // The service owns radio retries. Reconfiguring every tick would interrupt
            // Bluetooth startup or prevent a LAN invitation when the optional radio is off.
            if (needInvitation && !busy && !closed && link.Enabled && !link.Paired &&
                (path!=1 || link.CableReady) && (link.BluetoothReady || path != 2 && !link.BluetoothStarting))
                await PairAsync(configure: false);
        };
        dialog.Opened += async (_, _) =>
        {
            timer.Start();
            if (link.Enabled && !link.Paired) await PairAsync();
        };
        void OnLinkChanged()
        {
            dialog.DispatcherQueue.TryEnqueue(async () =>
            {
                if (closed) return;
                Refresh();
                if (needInvitation && !busy && link.Enabled && !link.Paired)
                    await PairAsync(configure: false);
            });
        }
        link.Changed += OnLinkChanged;
        Refresh();
        try { await DialogKit.ShowAsync(dialog); }
        finally { closed = true; link.Changed -= OnLinkChanged; timer.Stop(); link.CancelPairing(); image.Source = null; payload = ""; }
    }
}
