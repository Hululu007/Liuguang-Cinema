// Test build only. Renders the application's own XAML tree (no desktop capture).
// Only run on a signed-out disposable fixture. Optical state is checked separately from XAML pixels.
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Controls;
using TV.Models;
using TV.Views;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TV;

public sealed partial class MainWindow
{
    // RenderTargetBitmap cannot render an open Popup. The real window coordinates are
    // asserted first. For visual review only, host the very same controls in the test XAML root.
    private async Task RenderTestPanelAsync(string root, string name, FrameworkElement target, Action<object> write)
    {
        if (!File.Exists(Path.Combine(root,"winui-qa.fixture")) || !WindowPlaybackAudio.ToMemory)
            throw new InvalidOperationException("Requires an isolated test fixture");
        var panel = new Border { Child = target, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRowSpan(panel, Math.Max(ShellRoot.RowDefinitions.Count,1));
        Grid.SetColumnSpan(panel, Math.Max(ShellRoot.ColumnDefinitions.Count,1));
        ShellRoot.Children.Add(panel);
        try { await CaptureRootAsync(root,name,340,write,panel); }
        finally { ShellRoot.Children.Remove(panel); panel.Child = null; }
    }

    // Only the full layout sweep overlaps PNG encoding with the next page's
    // settling time. Keep at most one previous buffer and drain it on failure.
    private Task? _layoutImageWrite;

    private async Task DrainLayoutImageAsync()
    {
        var write = _layoutImageWrite;
        _layoutImageWrite = null;
        if (write != null) await write;
    }

    private static async Task EncodeLayoutImageAsync(string path, uint width, uint height, byte[] pixels)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private async Task CaptureRootAsync(string root, string name, int delay, Action<object> Write, FrameworkElement? element = null)
    {
        await Task.Delay(delay);
        if (_closing || ContentFrame.Content is not FrameworkElement { IsLoaded: true } view ||
            view.ActualWidth < 160 || view.ActualHeight < 90)
            throw new InvalidOperationException("page unavailable " + name);
        var target = element ?? ShellRoot;
        target.UpdateLayout();
        var width = (int)Math.Round(target.ActualWidth);
        var height = (int)Math.Round(target.ActualHeight);
        var bitmap = new RenderTargetBitmap();
        var renderWidth = Math.Min(width, 1240);
        var factor = element == null ? renderWidth / ShellRoot.XamlRoot.RasterizationScale / width : 1;
        await bitmap.RenderAsync(target, (int)Math.Round(width * factor), (int)Math.Round(height * factor)).AsTask().WaitAsync(TimeSpan.FromSeconds(6));
        var pixels = await bitmap.GetPixelsAsync();
        using var reader = DataReader.FromBuffer(pixels);
        var bgra = new byte[pixels.Length];
        reader.ReadBytes(bgra);
        if (bgra.Length < 4096 || bgra.Skip(4).Where((v, i) => v != bgra[i % 4]).Take(1000).Count() < 1000)
            throw new InvalidOperationException("empty XAML render " + name);
        var path = Path.Combine(root, name + ".png");
        var pixelsWide = (uint)bitmap.PixelWidth;
        var pixelsHigh = (uint)bitmap.PixelHeight;
        if (_layoutImageWrite != null)
        {
            await DrainLayoutImageAsync();
            _layoutImageWrite = Task.Run(() => EncodeLayoutImageAsync(path, pixelsWide, pixelsHigh, bgra));
        }
        else await EncodeLayoutImageAsync(path, pixelsWide, pixelsHigh, bgra);
        if (element != null)
        {
            Write(new { panel = name, width, height, pixels = new[] { bitmap.PixelWidth, bitmap.PixelHeight } });
            return;
        }
        Write(new { name, page = view.GetType().Name, width, height, bitmap.PixelWidth, bitmap.PixelHeight,
            scale = AppTypography.Scale, theme = ShellRoot.ActualTheme.ToString() });
    }

    private async Task CheckDesktopLayoutAsync(string root)
    {
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        Task Capture(string name, int delay = 390) => CaptureRootAsync(root, name, delay, Write);

        static void Activate(Button button)
        {
            if (!button.IsEnabled) throw new InvalidOperationException("disabled " + button.Name);
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            var invoke = (Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke);
            invoke.Invoke();
        }

        async Task WaitUntil(Func<bool> ready, string operation)
        {
            for (var tick = 0; !ready(); tick++)
            {
                if (_closing || tick > 140) throw new InvalidOperationException(operation);
                await Task.Delay(70);
            }
        }

        IEnumerable<DependencyObject> PopupTree() => VisualTreeHelper.GetOpenPopupsForXamlRoot(ShellRoot.XamlRoot)
            .Where(p => p.IsOpen && p.Child != null)
            .SelectMany(p => LayoutElements(p.Child).Prepend(p.Child));

        async Task InspectFlyouts(string pageName)
        {
            if (ContentFrame.Content is not FrameworkElement page) return;
            foreach (var button in LayoutElements(page).OfType<Button>().Where(b =>
                         b is { IsLoaded: true, IsEnabled: true, ActualWidth: > 1, ActualHeight: > 1,
                                Visibility: Visibility.Visible, Flyout: Flyout }).ToArray())
            {
                var point = button.TransformToVisual(page).TransformPoint(default);
                if (point.X < 0 || point.Y < 0 || point.Y + button.ActualHeight > page.ActualHeight ||
                    point.X + button.ActualWidth > page.ActualWidth) continue;
                var flyout = (Flyout)button.Flyout;
                if (flyout.Content is not FrameworkElement panel) continue;
                try
                {
                    flyout.ShowAt(button);
                    await WaitUntil(() => flyout.IsOpen && panel.ActualWidth > 0, "show " + pageName);
                    await Task.Delay(220);
                    DependencyObject? parent = panel;
                    while (parent != null && parent is not FlyoutPresenter)
                        parent = VisualTreeHelper.GetParent(parent);
                    if (parent is not FlyoutPresenter presenter) throw new InvalidOperationException("no presenter " + pageName);
                    var start = panel.TransformToVisual(presenter).TransformPoint(default).X;
                    var end = start + panel.ActualWidth;
                    var available = presenter.ActualWidth - presenter.Padding.Right - presenter.BorderThickness.Right;
                    Write(new { flyout = pageName, button.Name, start, end, available, presenter.ActualWidth });
                    if (start < presenter.Padding.Left - 1 || end > available + 1)
                        throw new InvalidOperationException("clipped flyout " + pageName + "/" + button.Name);

                }
                finally
                {
                    flyout.Hide();
                    await Task.Delay(215);
                }
            }
        }

        async Task Confirm(string label)
        {
            Button? action = null;
            await WaitUntil(() => (action = PopupTree().OfType<Button>().FirstOrDefault(b =>
                b.Content as string == label && b.IsEnabled && b.ActualHeight >= 24)) != null, "dialog " + label);
            await Task.Delay(260);
            Activate(action!);
            // The Popup disappears before ShowAsync completes. Return control to the
            // original command before dispatching another click on the underlying page.
            await WaitUntil(() => !DialogKit.HasActiveDialog && !PopupTree().Contains(action), "dismiss " + label);
            await Task.Yield();
        }

        async Task CheckNotices(SettingsPage page)
        {
            foreach (var tag in new[] { "Agreement", "Disclaimer", "License" })
            {
                var button = LayoutElements(page).OfType<Button>().Single(x => x.Tag as string == tag);
                Activate(button);
                await WaitUntil(() => PopupTree().OfType<TextBlock>().Where(t => t.IsTextSelectionEnabled)
                    .Sum(t => t.Text?.Length ?? 0) > 220, "notice body " + tag);
                await Confirm("关闭");
                Write(new { notice = tag });
            }
        }

        async Task CheckStore()
        {
            if (ContentFrame.Content is not WidgetsPage store) throw new InvalidOperationException("store page");
            T Find<T>(string name) where T : FrameworkElement => (T)store.FindName(name);
            var cards = LayoutElements(store).OfType<Button>().Where(b => b.Tag is WidgetsPage.Offer && b.ActualWidth > 0).ToArray();
            var top = cards.Min(c => c.TransformToVisual(store).TransformPoint(default).Y);
            var first = cards.Count(c => Math.Abs(c.TransformToVisual(store).TransformPoint(default).Y - top) <= 1);
            if (SettingsButton.FocusState == FocusState.Keyboard || NavSearchButton.FocusState == FocusState.Keyboard)
                throw new InvalidOperationException("stale settings or search focus");
            Write(new { offers = cards.Length, first, store.ActualWidth });
            if (cards.Length != 6 || first != 3) throw new InvalidOperationException("featured store layout");
            var filter = Find<TextBox>("FilterBox");
            filter.Text = "不存在的组件";
            await WaitUntil(() => Find<Button>("ResetStoreFilter").Visibility == Visibility.Visible, "empty market filter");
            filter.Text = "双片";
            await WaitUntil(() => LayoutElements(store).OfType<Button>().Any(b => b.Tag is WidgetsPage.Offer { Title: "双片联映" } && b.ActualWidth > 0), "filter offers");
            await Task.Delay(180);
            var tile = LayoutElements(store).OfType<Button>().Single(c => c.Tag is WidgetsPage.Offer { Title: "双片联映", Action: "预览" } && c.ActualWidth > 0);
            Activate(tile);
            await Confirm("安装");
            var desk = Find<Grid>("Desk");
            var results = Find<GridView>("Results");
            var run = Find<Button>("Run");
            await WaitUntil(() => desk.Visibility == Visibility.Visible && run.IsEnabled, "installed widget");
            Activate(run);
            await WaitUntil(() => results.Items.Count == 2 && run.IsEnabled, "double feature items");
            if (filter.Text.Length != 0) throw new InvalidOperationException("Filter leaked to results");
            await Capture("fixture-widget-results");
            var firstTitle = ((Services.Widgets.WidgetMedia)results.Items[0]).Title;
            filter.Text = firstTitle;
            await WaitUntil(() => results.Items.Count == 1, "filter results");
            filter.Text = "没有这条数据";
            await WaitUntil(() => results.Items.Count == 0 && Find<Button>("ClearResults").Visibility == Visibility.Visible, "empty media filter");
            Activate(Find<Button>("ClearResults"));
            await WaitUntil(() => results.Items.Count == 2, "reset results filter");
            var theme = Find<StackPanel>("Fields").Children.OfType<AnchoredChoice>().Single();
            theme.SelectedIndex = 1;
            await WaitUntil(() => results.Items.Count == 0, "reset widget selection");
            Activate(run);
            await WaitUntil(() => results.Items.Count == 2 && run.IsEnabled &&
                results.Items[0] is Services.Widgets.WidgetMedia { Title: "大鱼" }, "widget enum");
            var modules = Find<AnchoredChoice>("Modules");
            modules.SelectedIndex = 1;
            await WaitUntil(() => run.Content as string == "加载分类" && results.Items.Count == 0, "category module");
            Activate(run);
            await WaitUntil(() => results.Items.Count == 8 && run.IsEnabled, "category count");
            await Capture("fixture-widget-categories");
            if (results.ItemsPanelRoot is not ItemsWrapGrid categoryGrid ||
                results.ContainerFromIndex(7) is not GridViewItem end) throw new InvalidOperationException("category panel");
            var bottom = end.TransformToVisual(results).TransformPoint(default).Y + end.ActualHeight;
            Write(new { category = true, categoryGrid.ItemWidth, categoryGrid.ItemHeight, bottom, viewport = results.ActualHeight });
            if (end.ActualHeight is < 48 or > 92 || bottom > results.ActualHeight)
                throw new InvalidOperationException("category rows retained poster dimensions");
            filter.Text = "音乐";
            await WaitUntil(() => results.Items.Count == 1, "filter category");
            await Task.Delay(160);
            var music = LayoutElements(results).OfType<Button>().First(b =>
                b.DataContext is Services.Widgets.WidgetMedia { Title: "音乐", Category: not null });
            Activate(music);
            var back = Find<Button>("CategoryBack");
            await WaitUntil(() => results.Items.Count == 2 && run.IsEnabled && back.Visibility == Visibility.Visible &&
                results.Items[0] is Services.Widgets.WidgetMedia { Title: "曾经" }, "category dispatch");
            await Capture("fixture-widget-branch");
            if (results.ContainerFromIndex(1) is not GridViewItem { ActualHeight: >= 140 })
                throw new InvalidOperationException("media rows retained category dimensions");
            GoBack();
            await WaitUntil(() => modules.SelectedIndex == 1 && results.Items.Count == 1 && filter.Text == "音乐" &&
                back.Visibility == Visibility.Collapsed && _currentTag == "widgets", "category back");
            filter.Text = "";
            await WaitUntil(() => results.Items.Count == 8, "restore category list");
            Write(new { widgetCategory = true, widgetFilter = true });
            var pin = Find<Button>("Pin");
            Activate(pin);
            await WaitUntil(() => pin.Content as string == "取消固定", "pin widget");
            Activate(Find<Button>("RemoveButton"));
            await Confirm("移除");
            await WaitUntil(() => desk.Visibility == Visibility.Collapsed && run.IsEnabled, "remove widget");
            if ((await Services.Widgets.WidgetStore.ReadAsync(default)).Length != 0 ||
                !string.IsNullOrEmpty(await App.Services.Database.GetSettingAsync("widgets.pinned-module")))
                throw new InvalidOperationException("widget uninstall retained state");
            Write(new { widgetUi = true });
            var pack = await Services.Widgets.WidgetStore.FromListingAsync(
                Services.Widgets.WidgetStore.Featured.Single(x => x.Resource == "double"), default);
            await Services.Widgets.WidgetStore.SaveAsync(pack,null,default);
            var shelf = new Services.Widgets.WidgetShelf(pack.Info.Id, "program", pack.Digest, "双片联映", 0, 1, true,
                Filters: new() { ["theme"] = "父辈的背影" });
            var types = new Services.Widgets.WidgetShelf(pack.Info.Id,"moods",pack.Digest,"从类型挑选",1);
            var boards = new Services.Widgets.WidgetBoards([new("周末放映室", [shelf with { Span = 500 },types with { Span = 500 },
                shelf with { Layout = 2, Title = "图文片单" }])],0);
            await boards.SaveAsync(default);
            Navigate("boards");
            await WaitUntil(() => ContentFrame.Content is WidgetBoardPage b && LayoutElements(b).OfType<ListView>()
                .Count(v => v.Items.Count > 0) == 3, "widget channels");
            await Capture("channels",630);
            if (ContentFrame.Content is not WidgetBoardPage channels ||
                !LayoutElements(channels).OfType<TextBlock>().Any(t => t.Text == "大鱼" && t.ActualWidth > 15))
                throw new InvalidOperationException("channel filter rendering");
            channels.CheckDraft();
            if (Environment.GetEnvironmentVariable("TV_QA_BOARD_EDIT") == "1")
            {
                Write(new { manualLayout = true });
                for (var tick = 0; tick < 340 && !File.Exists(Path.Combine(root,"resume.qa")); tick++) await Task.Delay(250);
            }
            for (var size = 0; size < 3; size++)
            {
                var examples = Enumerable.Range(0,8).Select(n => types with { Layout = n, Size = size, Span = 500, Title = "样式 " + (n+1) }).ToArray();
                await channels.CheckVariantsAsync(new Services.Widgets.WidgetBoard("样式测试",examples),Capture);
            }
            Navigate("widgets");
            await Task.Delay(380);
            var template = Services.Widgets.CinemaCollection.Create();
            await new Services.Widgets.WidgetBoards([template],0).SaveAsync(default);
            Navigate("boards");
            await WaitUntil(() => ContentFrame.Content is WidgetBoardPage b &&
                LayoutElements(b).OfType<ListView>().Count(v => v.Items.Count > 0) == 3,"channel rebind");
            ((WidgetBoardPage)ContentFrame.Content).Configure(1);
            ComboBox? selector = null;
            await WaitUntil(() => (selector = PopupTree().OfType<ComboBox>().FirstOrDefault(c => c.Header as string == "数据源")) != null,"data picker");
            selector!.SelectedIndex = selector.Items.Cast<string>().ToList().FindIndex(x => x.Contains("双片联映") && x.Contains("·  双片联映"));
            ComboBox? moduleFilter = null;
            await WaitUntil(() => (moduleFilter = PopupTree().OfType<ComboBox>().FirstOrDefault(c => c.Header as string == "联映主题")) != null,"rebind filters");
            moduleFilter!.SelectedIndex = 1;
            await Confirm("保存");
            await WaitUntil(() => LayoutElements(ContentFrame).OfType<TextBlock>().Any(t => t.Text == "步履不停"),"rebind results");
            await Capture("channel-rebound",620);
            var saved = (await Services.Widgets.WidgetBoards.ReadAsync(default)).Pages[0].Sections;
            if (saved[0] != template.Sections[0] || saved[2] != template.Sections[2] ||
                saved[1].Package != pack.Info.Id || saved[1].Module != "program" || saved[1].Filters?["theme"] != "父辈的背影" ||
                saved[1].Layout != 7 || saved[1].Span != 420)
                throw new InvalidOperationException("per-widget source");
            Navigate("widgets");
            await Task.Delay(380);
            await Services.Widgets.WidgetStore.RemoveAsync(pack,default);
            Navigate("boards");
            await WaitUntil(() => ContentFrame.Content is WidgetBoardPage b &&
                LayoutElements(b).OfType<TextBlock>().Any(t => t.Text.Contains("请安装对应组件")), "missing module");
            await new Services.Widgets.WidgetBoards([],0).SaveAsync(default);
            Write(new { widgetBoard = true });
        }

        async Task CheckMusicCatalog()
        {
            // A card retains its originating site even if the repository has since been removed.
            // No network access or browser launch is required for this check.
            var site = new SourceSite { Key = "chart-qa", Name = "酷我", Type = 3, Api = "csp_KuwoAmns" };
            var item = new VodItem { Id = "1234", Name = "穿过南方的雨", TypeName = "音乐", SiteKey = site.Key,
                SiteName = site.Name, Remarks = "仅目录", Director = "A-B 乐队", Content = "雨季", Year = "2026" };
            var vod = ViewModel.Vod;
            var sites = (App.Services.Config.Current ?? await App.Services.Config.LoadAsync()).Sites;
            ViewModels.VodCardViewModel card;
            sites.Add(site);
            try { card = new(item, App.Services); }
            finally { sites.Remove(site); }
            vod.SelectedCard = card;
            await WaitUntil(() => _currentTag == "detail" && !vod.IsDetailLoading &&
                ContentFrame.Content is DetailPage { IsLoaded: true }, "catalog detail");
            var page = (DetailPage)ContentFrame.Content;
            await Capture("summer-chart");
            var play = (Button)page.FindName("PlayAction");
            if (!play.IsEnabled || (string?)ToolTipService.GetToolTip(play) != "www.kuwo.cn" ||
                ((TextBlock)page.FindName("PlayText")).Text != "打开原站" ||
                ((TextBlock)page.FindName("OverviewText")).Text != "歌曲信息" ||
                !((TextBlock)page.FindName("Byline")).Text.Contains(item.Director) ||
                ((FrameworkElement)page.FindName("ContentColumns")).Visibility != Visibility.Collapsed ||
                ((Button)page.FindName("DownloadAction")).Visibility != Visibility.Collapsed ||
                vod.IsFindingSources || vod.Episodes.Count != 0 || vod.Lines.Count != 0)
                throw new InvalidOperationException("misleading chart controls");
            Activate((Button)page.FindName("OverviewAction"));
            await WaitUntil(() => PopupTree().OfType<TextBlock>().Any(t => t.Text == "歌手"), "song credits");
            await Confirm("关闭");
            GoBack();
            await WaitUntil(() => _currentTag == "vod", "chart origin");
            Write(new { catalogDetail = true });
        }

        async Task DetailCheck(string name)
        {
            var vod = ViewModel.Vod;
            await WaitUntil(() => !vod.IsLoading, "initial home request");
            var episodes = string.Join('#', Enumerable.Range(1, 122)
                .Select(i => $"第{i:D3}集$https://example.invalid/{i}.mp4"));
            var related = new List<string> { "追光日记", "冰原之上", "海风与山脊", "远方的岛", "冬日来信", "松林夜航", "蓝色海湾", "四季之歌", "城市微光", "海平面", "极地生活", "不眠之城", "追光日记" }
                .Select((title, index) => new ViewModels.VodCardViewModel(new VodItem
                {
                    Name = title, Id = "qa-related-" + index,
                    SiteKey = Services.Vod.Native.BilibiliVodProvider.LibraryKey,
                    TypeName = index % 2 == 0 ? "纪录片" : "剧情", Year = "2026"
                }, App.Services)).ToArray();
            foreach (var suggestion in related) vod.Items.Add(suggestion);
            var detailCard = new ViewModels.VodCardViewModel(new VodItem
            {
                Id = "qa-episode-layout", SiteKey = Services.Vod.Native.BilibiliVodProvider.LibraryKey, SiteName = "哔哩哔哩",
                Name = "追逐极光的人们：穿越北极圈的漫长冬夜", Year = "2026", TypeName = "纪录片",
                Remarks = "全 122 集", Actor = "海岸观测队,罗南,安琪,江河,何明远,艾莉森,苏菲,沈舟",
                Director = "周海,张白", Area = "中国大陆", SiteRating = "9.2",
                Content = string.Concat(Enumerable.Repeat("一支小队沿着海岸向北，在冬日记录每一场极光。", 12)),
                PlayFrom = "高清$$$备用", PlayUrl = episodes + "$$$片花$https://example.invalid/teaser.mp4"
            }, App.Services) { HasPreloadedDetail = true, DetailLoadedAt = Environment.TickCount64 };
            // Use the same revision and freshness metadata as an already-resolved alternate.
            detailCard.SourceRevision = App.Services.Vod.CatalogRevision(detailCard.SourceSite ??
                throw new InvalidOperationException("No local library fixture"));
            vod.SelectedCard = detailCard;
            for (var i = 0; i < 60 && (_currentTag != "detail" || vod.Episodes.Count != 122); i++)
                await Task.Delay(90);
            if (ContentFrame.Content is not DetailPage page || vod.Lines.Count != 2 || vod.Episodes.Count != 122)
                throw new InvalidOperationException($"detail {_currentTag} {vod.Lines.Count}/{vod.Episodes.Count}");
            await Capture(name + "-detail", 650);
            var search = (TextBox)page.FindName("EpisodeQuery");
            var reverse = (Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)page.FindName("Reverse");
            var section = (DropDownButton)page.FindName("SectionPicker");
            var picker = (AnchoredChoice)page.FindName("LinePicker");
            var download = (Button)page.FindName("DownloadAction");
            if (search.ActualWidth < 80 || reverse.ActualWidth < 50 || section.ActualWidth < 45 ||
                picker.ActualHeight < 20 || download.ActualHeight < 20)
                throw new InvalidOperationException($"episode tools {search.ActualWidth}/{reverse.ActualWidth}/{section.ActualWidth}/{picker.ActualHeight}/{download.ActualHeight}");
            var row = (ListView)page.FindName("RelatedList");
            var sectionRow = (StackPanel)page.FindName("RelatedSection");
            if (row.Items.Count != 12 || row.ItemsPanelRoot is not ItemsWrapGrid { MaximumRowsOrColumns: 1 } strip ||
                row.Items[1] is not ViewModels.VodCardViewModel { Item.TypeName: "纪录片" } ||
                strip.ItemWidth < 110 || sectionRow.Visibility != Visibility.Visible)
                throw new InvalidOperationException("detail suggestions, deduplication or priority");
            Write(new { shelf = name, row.ActualHeight, strip.ItemWidth, top = sectionRow.TransformToVisual(ShellRoot).TransformPoint(default).Y });
            if (name == "summer" && AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { IsMaximizable: true } window)
            {
                window.Maximize();
                await Capture("wide-detail", 680);
                var bottom = sectionRow.TransformToVisual(ShellRoot).TransformPoint(default).Y + sectionRow.ActualHeight;
                Write(new { shelf = "maximized", bottom, ShellRoot.ActualHeight, strip.ItemWidth });
                if (strip.MaximumRowsOrColumns != 1 || row.Items.Count != 12 || strip.ItemWidth < 110)
                    throw new InvalidOperationException("maximized shelf");
                window.Restore();
                await Task.Delay(520);
            }
            await InspectFlyouts(name + "-detail");
            var grid = (GridView)page.FindName("EpisodeGrid");
            var firstRow = grid.TransformToVisual(ShellRoot).TransformPoint(default).Y + 52;
            Write(new { name, firstRow, grid.ActualHeight, grid.ActualWidth, view = ShellRoot.ActualHeight });
            if (firstRow > ShellRoot.ActualHeight || grid.ActualHeight < 200)
                throw new InvalidOperationException("first episode not in viewport");
            reverse.IsChecked = true;
            await Task.Delay(120);
            if (!vod.ReverseEpisodes || vod.Episodes[0].Name != "第122集" || vod.Episodes[^1].Name != "第001集")
                throw new InvalidOperationException("reverse order");
            var menu = (MenuFlyout)section.Flyout;
            menu.ShowAt(section);
            await Task.Delay(220);
            var groups = menu.Items.OfType<MenuFlyoutItem>().Select(x => x.Text).ToArray();
            menu.Hide();
            if (!groups.SequenceEqual(new[] { "122 – 73", "72 – 23", "22 – 1" }))
                throw new InvalidOperationException("reverse jump groups: " + string.Join("/", groups));
            search.Text = "119";
            await Task.Delay(160);
            if (vod.Episodes.Count != 1 || vod.Episodes[0].Name != "第119集" || section.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("episode filter");
            picker.SelectedItem = vod.Lines[1];
            await Task.Delay(200);
            if (vod.Episodes.Count != 1 || vod.Episodes[0].Name != "片花" || search.Text.Length != 0 ||
                vod.CurrentEpisode != vod.Episodes[0])
                throw new InvalidOperationException("line change should drop stale filter and selection");
            Write(new { detail = name, groups, current = vod.CurrentEpisode.Name });
            GoBack();
            await Task.Delay(350);
            foreach (var suggestion in related) vod.Items.Remove(suggestion);
            if (_currentTag != "vod") throw new InvalidOperationException("lost detail origin");
        }

        async Task SettingsCheck(string name, bool full)
        {
            await NavigateAsync("settings", false);
            if (ContentFrame.Content is not SettingsPage settings) throw new InvalidOperationException("settings");
            settings.SelectSourceSection();
            await Capture(name + "-sources");
            await InspectFlyouts(name + "-sources");
            var title = (TextBlock)settings.FindName("SettingsTitle");
            var ink = (title.Foreground as SolidColorBrush)?.Color;
            var expectedInk = (ThemeResources.ResolveThemeBrush(ShellRoot, "PrimaryTextBrush") as SolidColorBrush)?.Color;
            Write(new { actual = settings.ActualTheme.ToString(), page = title.ActualTheme.ToString(),
                host = ShellRoot.ActualTheme.ToString(), ink = ink?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                expectedInk = expectedInk?.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            if (ink is null || !ink.Equals(expectedInk) || settings.ActualTheme != ShellRoot.ActualTheme)
                throw new InvalidOperationException("cached settings palette");
            var actions = LayoutElements(settings).OfType<Button>()
                .Where(c => c.Content is "导入链接" or "本地导入" or "刷新" && c.ActualWidth > 0 && c.ActualHeight > 0)
                .Select(c => new { label = c.Content as string, c.ActualWidth, c.ActualHeight,
                    top = c.TransformToVisual(settings).TransformPoint(default).Y }).ToArray();
            var sourceButtons = LayoutElements(settings).OfType<Button>()
                .Where(c => c.Content is "导入链接" or "本地导入" or "刷新" && c.ActualWidth > 0 && c.ActualHeight > 0).ToArray();
            var activeRows = LayoutElements(settings).OfType<TextBlock>().Count(t => t.Text == "使用中" && t.ActualHeight > 0);
            var lights = sourceButtons.Select(button => new { button.Content, ambient = AppBackdrop.TestTracking(button),
                local = GlassOpticsEngine.CheckControlLight(button) }).ToArray();
            foreach (var button in sourceButtons)
                if (button.IsEnabled && button.IsLoaded) GlassOpticsEngine.CheckPointerExit(button, settings);
            Write(new { actions, lights, activeRows, primary = (NavList.SelectedItem as ListViewItem)?.Tag,
                focus = NavList.Items.OfType<ListViewItem>().Select(item => item.FocusState.ToString()).ToArray() });
            if (activeRows != 1 || NavList.SelectedIndex != -1 ||
                NavList.Items.OfType<ListViewItem>().Any(item => item.FocusState == FocusState.Keyboard))
                throw new InvalidOperationException("active repository / navigation");
            if (MotionService.CanAnimate && !ThemeResources.IsHighContrast && lights.Any(p => p.ambient != 4 || p.local != 5))
                throw new InvalidOperationException("incomplete optical tracking");
            if (actions.Length != 3 || actions.Max(x => x.top) - actions.Min(x => x.top) > 1 ||
                actions.Max(x => x.ActualHeight) - actions.Min(x => x.ActualHeight) > 1)
                throw new InvalidOperationException("source action alignment");
            var sections = (ListView)settings.FindName("SettingsSections");
            sections.SelectedIndex = 3;
            await Capture(name + "-accounts");
            var preferences = (Grid)settings.FindName("BiliPreferences");
            var choices = preferences.Children.OfType<AnchoredChoice>().ToArray();
            var library = ViewModel.Bilibili;
            var target = full ? 2 : 1;
            if (choices.Length != 2 || !ReferenceEquals(preferences.DataContext, library))
                throw new InvalidOperationException("Bilibili preference ownership");
            choices[0].SelectedIndex = target;
            choices[1].SelectedIndex = 3;
            await Task.Delay(210);
            if (library.FavoriteOrder != target || library.FollowStatus != 3)
                throw new InvalidOperationException("Bilibili preference propagation");
            sections.SelectedIndex = 5;
            await Capture(name + "-appearance");
            var active = (ListViewItem)sections.SelectedItem;
            var selectedIcon = LayoutElements(active).OfType<Microsoft.UI.Xaml.Shapes.Path>().FirstOrDefault(p => p.Stroke != null);
            var label = LayoutElements(active).OfType<TextBlock>().FirstOrDefault(t => t.Text == "外观与内容");
            if (selectedIcon?.Stroke is not SolidColorBrush glyph || label?.Foreground is not SolidColorBrush type ||
                !type.Color.Equals(glyph.Color))
                throw new InvalidOperationException("selected navigation color");
            var marker = (Border)settings.FindName("SettingsNavIndicator");
            var line = active.TransformToVisual(settings).TransformPoint(new(0, active.ActualHeight / 2)).Y;
            var markerY = marker.TransformToVisual(settings).TransformPoint(new(0, marker.ActualHeight / 2)).Y;
            if (Math.Abs(line - markerY) > 1.5) throw new InvalidOperationException("selected navigation center");
            if (full)
            {
                sections.SelectedIndex = 7;
                await Capture(name + "-about");
                await CheckNotices(settings);
            }
        }

        try
        {
            _layoutImageWrite = Task.CompletedTask;
            await Task.Delay(1600);
            var dpi = ShellRoot.XamlRoot.RasterizationScale;
            async Task Frame(int width, int height, int theme, double scale)
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(width * dpi), (int)Math.Round(height * dpi)));
                ViewModel.Settings.ThemeIndex = theme;
                SetTheme(theme);
                await AppTypography.SaveAsync(ShellRoot, new TypePreferences { Scale = scale });
                await Task.Delay(350);
                ShellRoot.UpdateLayout();
                var tabs = NavList.Items.OfType<ListViewItem>().Select(i => i.Tag as string).ToArray();
                Write(new { navWidth = ShellRoot.ActualWidth, scale, tabs, TopNavigation.ScrollableWidth, _railLayout });
                if (!tabs.SequenceEqual(PrimaryTags) || TopNavigation.ScrollableWidth > 1 ||
                    NavContentBoards.ActualWidth <= 0 || NavLabelBoards.Visibility == Visibility.Visible && NavLabelBoards.IsTextTrimmed)
                    throw new InvalidOperationException($"Primary tabs clipped at {width} {scale}% ({TopNavigation.ScrollableWidth})");
            }
            await Frame(1268, 758, 3, 100);
            await new Services.Widgets.WidgetBoards([Services.Widgets.CinemaCollection.Create()],0).SaveAsync(default);
            await NavigateAsync("boards",false);
            await WaitUntil(() => ContentFrame.Content is WidgetBoardPage b &&
                LayoutElements(b).OfType<ListView>().Count(v => v.Items.Count > 0) == 3, "default channel");
            await WaitUntil(() => LayoutElements(ContentFrame).OfType<Image>().Count(i =>
                i.DataContext is WidgetBoardPage.Card && i.Source is BitmapSource { PixelWidth: > 0 }) >= 7,"channel artwork on first load");
            if (NavList.SelectedItem is not ListViewItem { Tag: "boards" } || BackButton.Visibility == Visibility.Visible)
                throw new InvalidOperationException("Channel should be a primary tab");
            await Capture("premiere",640);
            var manage = LayoutElements(ContentFrame).OfType<Button>().Single(b => b.Content as string == "管理频道");
            var addWidget = LayoutElements(ContentFrame).OfType<Button>().Single(b => b.Content as string == "添加小部件");
            var dy = manage.TransformToVisual(addWidget).TransformPoint(default).Y;
            if (Math.Abs(dy) > 5 || manage.ActualWidth < 48)
                throw new InvalidOperationException("channel actions alignment " + dy);
            await Frame(972,680,4,125);
            await Capture("premiere-night",560);
            foreach (var width in new[] { 1010, 1090, 1150, 1280, 1430, 1480 })
                await Frame(width, 748, 4, 100);
            await Frame(1600,920,3,100);
            await Capture("premiere-wide",540);
            await Frame(1268, 758, 3, 100);
            await NavigateAsync("vod", false);
            await Capture("summer-vod", 1500);
            await InspectFlyouts("summer-vod");
            await DetailCheck("summer");
            await CheckMusicCatalog();
            await SettingsCheck("summer", true);
            await NavigateAsync("cloud", false);
            if (ViewModel.CloudDrive.Destinations.Any(x => x.Provider is null) ||
                ((CloudDrivePage)ContentFrame.Content).FindName("BiliGrid") != null)
                throw new InvalidOperationException("Bilibili retained in cloud navigation");
            await Capture("summer-cloud");
            await NavigateAsync("library", false);
            await Task.Delay(300);
            if (((LibraryPage)ContentFrame.Content).FindName("BiliLibraryEntry") is not Button { IsLoaded: true, ActualWidth: > 0 })
                throw new InvalidOperationException("No Bilibili library entry");
            OpenBilibiliLibrary(0);
            await Capture("summer-favorites");
            if (ContentFrame.Content is not BilibiliLibraryPage || NavList.SelectedItem is not ListViewItem { Tag: "library" } ||
                !_back.TryPeek(out var previous) || previous.Tag != "library")
                throw new InvalidOperationException("Bilibili library navigation");
            var account = ViewModel.Bilibili;
            if (!account.NeedsLogin || account.SignedIn || account.Videos.Count != 0)
                throw new InvalidOperationException("expected signed-out fixture");
            var biliFilters = LayoutElements((FrameworkElement)ContentFrame.Content)
                .OfType<AnchoredChoice>().Where(c => c.Header is "收藏排序" or "观看状态").ToArray();
            if (biliFilters.Length != 2 || biliFilters[0].SelectedIndex != 2 || biliFilters[1].SelectedIndex != 3)
                throw new InvalidOperationException("Bilibili shared filters");
            biliFilters[0].SelectedIndex = 1;
            await Task.Delay(260);
            var prefs = await App.Services.Database.GetSettingPairAsync("ui.bilibili.favoriteOrder", "ui.bilibili.followStatus", default);
            if (prefs != ("1", "3")) throw new InvalidOperationException("Bilibili stored filters");
            await CheckBilibiliLibraryAsync(Capture);
            foreach (var tag in new[] { "live", "library", "cast", "widgets", "search" })
            {
                await NavigateAsync(tag, false);
                await Capture("summer-" + tag, tag == "library" ? 1200 : 390);
                if (tag is "live" or "search" or "cast") await InspectFlyouts("summer-" + tag);
                if (tag == "widgets") await CheckStore();
                if (ContentFrame.Content is CastPage cast) await cast.VerifyDockExitAsync(Write);
                if (ContentFrame.Content is SearchPage search) search.VerifySuggestionExit();
            }
            await Frame(970, 680, 4, 125);
            await NavigateAsync("vod", false);
            await Capture("night-vod", 800);
            await InspectFlyouts("night-vod");
            await DetailCheck("night");
            await SettingsCheck("night", false);
            foreach (var tag in new[] { "cloud", "widgets", "live", "cast", "library", "search" })
            {
                await NavigateAsync(tag, false);
                await Capture("night-" + tag);
                if (tag is "live" or "search" or "cast") await InspectFlyouts("night-" + tag);
                if (ContentFrame.Content is CastPage cast) await cast.VerifyDockExitAsync(Write);
                if (ContentFrame.Content is SearchPage search) search.VerifySuggestionExit();
            }
            await Frame(1540, 900, 0, 106.75);
            await NavigateAsync("vod", false);
            await Capture("classic-vod", 900);
            SetTheme(1);
            await Capture("light-vod", 600);
            await DrainLayoutImageAsync();
            Write(new { completed = true });
        }
        catch (Exception ex)
        {
            Write(new { error = ex.GetType().Name, stage = ex is InvalidOperationException ? ex.Message : null,
                location = new StackTrace(ex).GetFrame(0)?.GetMethod()?.Name, _currentTag });
        }
        finally
        {
            try { await DrainLayoutImageAsync(); }
            finally { if (!_closing) await ShutdownAsync(); }
        }
    }

    internal static IEnumerable<DependencyObject> LayoutElements(DependencyObject element)
    {
        var count = VisualTreeHelper.GetChildrenCount(element);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            yield return child;
            foreach (var descendant in LayoutElements(child)) yield return descendant;
        }
    }
}
