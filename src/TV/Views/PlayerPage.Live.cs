using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TV.Controls;
using TV.Models;
using TV.Services;

namespace TV.Views;

public sealed partial class PlayerPage
{
    private ContentDialog? _liveGuide;
    private bool? _liveTranslation;

    private void OnLiveLineOpening(object? sender, object args)
    {
        OnMenuFlyoutOpening(sender, args);
        LiveLineFlyout.Items.Clear();
        var lines = ViewModel.LiveLines;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var item = new RadioMenuFlyoutItem
            {
                GroupName = "LiveLine", Text = string.IsNullOrWhiteSpace(line.SourceName) ? $"线路 {index + 1}" : $"线路 {index + 1} · {line.SourceName}",
                IsChecked = ReferenceEquals(line, ViewModel.CurrentLiveChannel)
            };
            item.Click += async (_, _) => await ViewModel.SelectLiveLineAsync(line);
            LiveLineFlyout.Items.Add(item);
        }
    }

    private async void OnGoLiveClick(object sender, RoutedEventArgs args) => await ViewModel.ReturnToLiveAsync();

    private async void OnLiveGuideClick(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is not { } root || _liveGuide is not null || ViewModel.CurrentLiveChannel is not { } channel) return;
        _hideTimer.Stop();
        using var cancellation = new CancellationTokenSource();
        var status = new TextBlock { Text = "正在获取节目单…", Style = (Style)Application.Current.Resources["MetaText"], TextWrapping = TextWrapping.Wrap };
        var timeline = new StackPanel { Spacing = 4 };
        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader(channel.Name + " · 节目单", "EPG · 直播节目单"),
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                MaxHeight = Math.Clamp(ActualHeight - 190, 160, 520),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel { Spacing = 8, Children = { status, timeline } }
            }
        }, root, ElementTheme.Dark, maxWidth: 520);
        _liveGuide = dialog;

        async Task FillAsync(LiveChannel current, CancellationToken token)
        {
            try
            {
                var programs = await App.Services.Epg.GetScheduleAsync(current, token);
                if (token.IsCancellationRequested || !ReferenceEquals(current, ViewModel.CurrentLiveChannel)) return;
                var now = DateTimeOffset.UtcNow;
                status.Text = programs.Length == 0 ? "这条线路暂无可用的节目单。"
                    : "按播出时间排列，可回看的节目提供跳转按钮。";
                // 以直播时刻为中心呈现常用时段，并按节目单时序显示。
                var currentIndex = Array.FindIndex(programs, item => item.End > now);
                if (currentIndex < 0) currentIndex = programs.Length;
                foreach (var program in programs.Skip(Math.Max(0, currentIndex - 72)).Take(160))
                {
                    var live = program.Start <= now && program.End > now;
                    var time = $"{program.Start.ToLocalTime():MM-dd HH:mm} – {program.End.ToLocalTime():HH:mm}";
                    var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 5, 0, 5) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(new StackPanel { Spacing = 2, Children =
                    {
                        new TextBlock { Text = live ? time + " · 正在直播" : time, Style = (Style)Application.Current.Resources["MetaText"] },
                        new TextBlock { Text = program.Title, TextWrapping = TextWrapping.Wrap }
                    } });
                    if (ViewModel.CanPlayProgram(program))
                    {
                        var button = new Button { Content = "从头播放", Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
                        AutomationProperties.SetName(button, "播放 " + program.Title);
                        Grid.SetColumn(button, 1);
                        row.Children.Add(button);
                        button.Click += async (_, _) =>
                        {
                            if (!ReferenceEquals(current, ViewModel.CurrentLiveChannel)) return;
                            dialog.Hide();
                            await ViewModel.PlayProgramAsync(program);
                        };
                    }
                    timeline.Children.Add(row);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Diagnostics.Log($"直播节目单暂不可用 ({ex.GetType().Name})");
                if (!token.IsCancellationRequested) status.Text = "节目单加载失败，请稍后重试。";
            }
        }

        var loading = FillAsync(channel, cancellation.Token);
        try { await DialogKit.ShowAsync(dialog); }
        catch (Exception ex) { Diagnostics.Log($"节目单暂时无法打开 ({ex.GetType().Name})"); }
        finally
        {
            await cancellation.CancelAsync();
            await loading;
            _liveGuide = null;
            if (IsLoaded) ShowControls();
        }
    }

    private void ShowLiveSubtitleMenu(FrameworkElement anchor)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top, MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["PlayerGlassMenuFlyoutPresenterStyle"] };
        var caption = new ToggleMenuFlyoutItem { Text = "实时字幕", IsChecked = ViewModel.IsRealtimeSubtitleActive && _liveTranslation != true };
        var translate = new ToggleMenuFlyoutItem { Text = "实时翻译", IsChecked = ViewModel.IsRealtimeSubtitleActive && _liveTranslation == true };
        caption.Click += async (_, _) => await ChangeLiveCaptionAsync(false);
        translate.Click += async (_, _) => await ChangeLiveCaptionAsync(true);
        menu.Items.Add(caption);
        menu.Items.Add(translate);
        menu.Opening += OnMenuFlyoutOpening;
        menu.Closed += OnMenuFlyoutClosed;
        menu.ShowAt(anchor.IsLoaded ? anchor : SubtitleSettingsButton);
    }

    private async void OnLiveTranslateClick(object sender, RoutedEventArgs args) => await ChangeLiveCaptionAsync(true);

    private async Task ChangeLiveCaptionAsync(bool translate)
    {
        if (!ViewModel.IsLivePlayback) return;
        var stopping = ViewModel.IsRealtimeSubtitleActive && _liveTranslation == translate;
        if (!stopping && !await EnsureBailianConfiguredAsync()) return;
        await ViewModel.ToggleRealtimeSubtitleAsync(stopping ? null : translate);
        _liveTranslation = translate;
        ShowOsd(ViewModel.IsRealtimeSubtitleActive ? translate ? "实时翻译已开启" : "实时字幕已开启" : "实时字幕已关闭");
    }
}
