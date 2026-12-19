using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services;

namespace TV.Views;

public sealed partial class SettingsPage
{
    private bool _noticeOpen;

    private async void OnReadNotice(object sender, RoutedEventArgs args)
    {
        if (_noticeOpen || XamlRoot is not { } root || sender is not Button { Tag: string key, Content: string title } ||
            key is not ("Agreement" or "Disclaimer" or "License")) return;

        _noticeOpen = true;
        try
        {
            using var stream = typeof(SettingsPage).Assembly.GetManifestResourceStream("TV.Legal." + key)
                ?? throw new FileNotFoundException();
            using var reader = new StreamReader(stream);
            var body = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 14, 4) };
            var contents = reader.ReadToEnd();
            if (key == "License")
            {
                using var thirdParty = typeof(SettingsPage).Assembly.GetManifestResourceStream("TV.Legal.ThirdParty")
                    ?? throw new FileNotFoundException();
                using var notices = new StreamReader(thirdParty);
                contents += "\n\n" + notices.ReadToEnd();
            }
            foreach (var text in contents.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (text.StartsWith("# ", StringComparison.Ordinal)) continue;
                var heading = text.StartsWith("## ", StringComparison.Ordinal);
                body.Children.Add(new TextBlock
                {
                    Text = heading ? text[3..] : text,
                    IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                    Style = ThemeResources.TryGet<Style>(heading ? "SectionTitleText" : "BodyText"),
                    Margin = new Thickness(0, heading ? 9 : 0, 0, 0)
                });
            }
            var scroller = new ScrollViewer
            {
                MaxHeight = Math.Clamp(root.Size.Height - 216, 116, 640),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = body
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroller, title);
            var dialog = new ContentDialog
            {
                Title = title, Content = scroller, CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close
            };
            await DialogKit.ShowAsync(DialogKit.Configure(dialog, root, ActualTheme, 750));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("读取授权说明失败 " + ex.GetType().Name);
            if (IsLoaded) ViewModel.StatusMessage = "无法打开" + title;
        }
        finally { _noticeOpen = false; }
    }

    private async void OnOpenFontLicense(object sender, RoutedEventArgs args)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "MiSans-license.pdf");
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (await Windows.System.Launcher.LaunchFileAsync(file)) return;
        }
        catch (Exception ex) { Diagnostics.Log("字体授权文件打开失败 " + ex.GetType().Name); }
        if (IsLoaded) ViewModel.StatusMessage = "请用 PDF 阅读器打开安装目录下的 Assets\\Fonts\\MiSans-license.pdf";
    }
}
