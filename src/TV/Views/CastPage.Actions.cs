using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using QRCoder;
using TV.Models;
using TV.Controls;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Imaging;
using Windows.ApplicationModel.DataTransfer;

namespace TV.Views;

public sealed partial class CastPage
{
    private ContentDialog? _dialog;
    private CancellationTokenSource? _saveCancellation;

    private async void OnSenderClick(object sender, RoutedEventArgs args)
    {
        if (_receiver is not { } receiver || _dialog is not null || receiver.Discovery.Interfaces is not { Length: > 0 } networks) return;
        try
        {
            var size = Math.Clamp(ActualHeight - 285, 144, 232);
            var image = new Image { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center, Stretch = Stretch.Uniform };
            AutomationProperties.SetName(image, "投屏二维码");
            var link = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.NoWrap };
            AutomationProperties.SetName(link, "投屏链接");
            var adapters = new ComboBox
            {
                Header = "接收端所在网络",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = networks.Select(network => $"{network.Name} · {network.Address}").ToArray(),
                Visibility = networks.Length > 1 ? Visibility.Visible : Visibility.Collapsed,
                SelectedIndex = 0
            };
            var dialog = new ContentDialog
            {
                Title = Controls.DialogKit.BuildHeader("投到这台电脑", "局域网投屏"),
                PrimaryButtonText = "复制链接", CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
                Content = new StackPanel { Spacing = 12, Children =
                {
                    new TextBlock { Text = "同一局域网内用手机或 iPad 扫码，Mac 可在浏览器打开配对链接。",
                        Style = (Style)Application.Current.Resources["BodyText"], TextWrapping = TextWrapping.Wrap },
                    adapters,
                    new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.White), Padding = new Thickness(8),
                        CornerRadius = new CornerRadius(10), Child = image, HorizontalAlignment = HorizontalAlignment.Center },
                    link
                } }
            };

            async Task RenderQrAsync()
            {
                var index = adapters.SelectedIndex;
                if (index < 0) return;
                var network = networks[index];
                var address = receiver.SenderAddress(network);
                link.Text = address.AbsoluteUri;
                dialog.PrimaryButtonText = "复制链接";
                using var data = QRCodeGenerator.GenerateQrCode(link.Text, QRCodeGenerator.ECCLevel.M);
                using var qr = new PngByteQRCode(data);
                var bitmap = await BitmapImages.FromBytesAsync(qr.GetGraphic(6));
                if (adapters.SelectedIndex == index) image.Source = bitmap;
            }

            adapters.SelectionChanged += async (_, _) =>
            {
                try { await RenderQrAsync(); }
                catch (Exception ex) { Diagnostics.Log($"切换投屏二维码失败 (0x{ex.HResult:X8})"); }
            };
            dialog.PrimaryButtonClick += async (_, click) =>
            {
                click.Cancel = true;
                var deferral = click.GetDeferral();
                try
                {
                    for (var attempt = 0; attempt < 4 && receiver == _receiver; attempt++)
                    {
                        try
                        {
                            var data = new DataPackage();
                            data.SetText(link.Text);
                            if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                        {
                            dialog.PrimaryButtonText = "重试复制";
                            return;
                        }
                            dialog.PrimaryButtonText = "已复制";
                            return;
                        }
                        catch (Exception ex) when (ex.HResult == unchecked((int)0x800401D0) && attempt < 3) { await Task.Delay(65); }
                        catch (Exception ex)
                        {
                            Diagnostics.Log($"投屏链接复制失败 (0x{ex.HResult:X8})");
                            dialog.PrimaryButtonText = "重试复制";
                            return;
                        }
                    }
                }
                finally { deferral.Complete(); }
            };
            await RenderQrAsync();
            if (receiver != _receiver || _incoming is not null) return;
            await ShowDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏二维码无法显示 (0x{ex.HResult:X8})");
            ShowFeedback("无法显示二维码", "请关闭窗口，再重新打开手机扫码。", InfoBarSeverity.Warning);
        }
    }

    private async void OnHelpClick(object sender, RoutedEventArgs args)
    {
        var bodyStyle = (Style)Application.Current.Resources["BodyText"];
        await ShowDialogAsync(new ContentDialog
        {
            Title = Controls.DialogKit.BuildHeader("手机找不到投屏设备", "HELP · 连接排查"),
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { Text = "在视频应用中点 TV 图标，也可扫码或在 Mac 打开配对链接，发送视频、音乐和直链。",
                    Style = bodyStyle, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "请让手机和电脑连到同一个路由器。访客网络或路由器的设备隔离可能拦住投屏。iPhone 上还需给视频应用开启「本地网络」权限。",
                    Style = bodyStyle, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "如果电脑一直没有收到设备搜索，请在 Windows 安全中心的「允许应用通过防火墙」中，允许流光影院访问专用网络。",
                    Style = bodyStyle, TextWrapping = TextWrapping.Wrap }
            } }
        });
    }

    private async Task ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialog is not null || XamlRoot is not { } root) return;
        _dialog = dialog;
        Controls.DialogKit.Configure(dialog, root, ActualTheme, maxWidth: 460);
        try { await DialogKit.ShowAsync(dialog); }
        catch (Exception ex) { Diagnostics.Log($"打开投屏弹窗失败 (0x{ex.HResult:X8})"); }
        finally { _dialog = null; }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs args)
    {
        if (_playing is not { } offer || _saveCancellation is not null || Player.ResolvedMedia is not { } media) return;
        using var cancellation = new CancellationTokenSource();
        _saveCancellation = cancellation;
        var token = cancellation.Token;
        SaveButton.IsEnabled = SaveMusicButton.IsEnabled = false;
        Feedback.IsOpen = false;
        DownloadStatus.Visibility = Visibility.Visible;
        DownloadText.Text = "正在准备下载";
        DownloadProgress.IsIndeterminate = true;
        DownloadProgress.Value = 0;
        try
        {
            var downloads = App.Services.Downloads;
            var request = offer.InternetMedia is not null ? media : null;
            var extension = request is not null
                ? await downloads.GetExtensionAsync(request, token)
                : Path.GetExtension(offer.LocalMedia) ?? ".mp4";
            token.ThrowIfCancellationRequested();

            var invalid = Path.GetInvalidFileNameChars();
            var filename = string.Concat(offer.Title.Take(100).Select(c => invalid.Contains(c) ? '_' : c)).Trim(' ', '.');
            var picker = new FileSavePicker(App.Window.AppWindow.Id)
            {
                SuggestedFileName = filename.Length > 0 ? filename : "投送视频",
                SuggestedStartLocation = PickerLocationId.VideosLibrary
            };
            picker.FileTypeChoices.Add(extension == ".m3u8" ? "离线 HLS 播放列表" : "媒体文件", [extension]);
            var destination = await picker.PickSaveFileAsync().AsTask(token);
            if (destination is null) return;
            token.ThrowIfCancellationRequested();
            DownloadText.Text = "正在下载";
            var progress = new Progress<double>(value =>
            {
                if (_saveCancellation != cancellation || token.IsCancellationRequested) return;
                DownloadProgress.IsIndeterminate = false;
                DownloadProgress.Value = value;
                DownloadText.Text = "正在下载 " + value.ToString("0", CultureInfo.CurrentCulture) + "%";
            });
            if (request is not null) await downloads.SaveAsync(request, destination.Path, progress, token);
            else await downloads.SaveLocalAsync(offer.LocalMedia!, destination.Path, progress, token);

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await App.Services.Database.SaveDownloadAsync(new DownloadEntry(destination.Path, offer.Title, "投屏"), timeout.Token);
                if (_playing?.Id == offer.Id) ShowFeedback("媒体已保存", "可在媒体库的「下载」中打开。", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"投屏下载记录写入失败 (0x{ex.HResult:X8})");
                if (_playing?.Id == offer.Id) ShowFeedback("文件已保存", "可在所选目录中打开。", InfoBarSeverity.Success);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Diagnostics.Log($"投屏下载失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            if (_playing?.Id == offer.Id)
                ShowFeedback("无法下载该媒体", ex is NotSupportedException ? ex.Message : "请检查链接有效期、网络和磁盘空间。", InfoBarSeverity.Warning);
        }
        finally
        {
            _saveCancellation = null;
            DownloadStatus.Visibility = Visibility.Collapsed;
            SaveButton.IsEnabled = SaveMusicButton.IsEnabled = true;
        }
    }

    private void OnCancelSaveClick(object sender, RoutedEventArgs args) => CancelSave();
    private void CancelSave() => _saveCancellation?.Cancel();
}
