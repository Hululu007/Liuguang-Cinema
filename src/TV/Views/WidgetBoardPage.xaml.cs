using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using TV.Services.Widgets;
using TV.Controls;
using TV.Models;

namespace TV.Views;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The page disposes its two cancellation sources on Unloaded and recreates them on Loaded.")]
public sealed partial class WidgetBoardPage : Page
{
    private WidgetBoards _data = new([], 0);
    private WidgetPackage[] _packages = [];
    private CancellationTokenSource? _life, _render;
    private bool _changing, _writing;
    private WidgetBoard? Current => _draft ?? _data.Pages.ElementAtOrDefault(_data.Selected);
    private readonly Dictionary<WidgetShelf, WidgetMedia[]> _sessionRows = [];
    private readonly Dictionary<int, WidgetMedia[]> _loaded = [];
    private readonly Dictionary<WidgetMedia, object> _local = new(ReferenceEqualityComparer.Instance);
    private readonly List<Action> _resize = [];
    public WidgetBoardPage() => InitializeComponent();

    private static Style StyleFor(string name) => (Style)Application.Current.Resources[name];
    private static Button ActionButton(string caption, Action clicked, string style = "GhostButtonStyle")
    {
        var button = new Button { Content = caption, Style = StyleFor(style), VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => clicked();
        return button;
    }
    private static TextBlock Title(string text) => new() { Text = text, Style = StyleFor("SectionTitleText"),
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private static TextBlock Message(string text) => new() { Text = text, Style = StyleFor("SecondaryText"), TextWrapping = TextWrapping.Wrap };

    private void OnResize(object sender, SizeChangedEventArgs args)
    {
        Body.Padding = DesktopSpacing.Body(args.NewSize.Width, args.NewSize.Height);
        foreach (var resize in _resize) resize();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _draft = null;
        _sessionRows.Clear();
        _local.Clear();
        _render?.Cancel();
        _render?.Dispose();
        _render = null;
        _life?.Cancel();
        _life?.Dispose();
        _life = null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        var token = (_life = new()).Token;
        try
        {
            var data = await WidgetBoards.ReadAsync(token);
            var packages = await WidgetStore.ReadAsync(token);
            if (token.IsCancellationRequested) return;
            _packages = packages;
            Render(data);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) { Body.IsHitTestVisible = false; Rows.Children.Add(Message("无法读取频道配置")); } }
    }

    private async Task SaveAsync(WidgetBoards data)
    {
        if (_writing || _life == null) return;
        _writing = true;
        var token = _life.Token;
        try
        {
            await data.SaveAsync(token);
            if (!token.IsCancellationRequested) Render(data);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) Rows.Children.Insert(0, Message(ex is InvalidDataException ? ex.Message : "频道未保存，请重试"));
        }
        finally { _writing = false; }
    }

    private Task ReplaceAsync(WidgetBoard page)
    {
        var pages = _data.Pages.ToArray();
        pages[_data.Selected] = page;
        return SaveAsync(_data with { Pages = pages });
    }

    private void Render(WidgetBoards data)
    {
        _render?.Cancel();
        _render?.Dispose();
        _render = new();
        var token = _render.Token;
        var same = ReferenceEquals(data,_data);
        var resetScroll = !same && (_data.Selected != data.Selected || data.Pages.Length != _data.Pages.Length);
        _data = data;
        if (_draft != null)
        {
            foreach (var (host, next) in _slots)
                if (host.Tag is WidgetShelf prior && _sessionRows.TryGetValue(prior,out var rows)) _sessionRows[next] = rows;
        }
        _slots.Clear();
        UpdateEditor();
        _resize.Clear();
        _loaded.Clear();
        if (!same)
        {
            var keep = Current?.Sections ?? [];
            foreach (var key in _sessionRows.Keys.Where(k => !keep.Contains(k)).ToArray()) _sessionRows.Remove(key);
            var used = _sessionRows.Values.SelectMany(x => x).ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var item in _local.Keys.Where(i => !used.Contains(i)).ToArray()) _local.Remove(item);
        }
        Rows.Children.Clear();
        if (resetScroll) Scroll.ChangeView(null, 0, null, true);
        _changing = true;
        Pages.ItemsSource = data.Pages;
        Pages.SelectedIndex = data.Pages.Length > 0 ? data.Selected : -1;
        _changing = false;
        ArrangeButton.Visibility = Pages.Visibility = Add.Visibility = Current != null && _draft == null ? Visibility.Visible : Visibility.Collapsed;
        EditChannel.IsEnabled = Current != null;
        if (Current is not { Sections.Length: > 0 }) ArrangeButton.Visibility = Visibility.Collapsed;
        if (Current is not { } page)
        {
            var hero = new Grid { Background = PosterImage.SceneBrush("orbit"), MinHeight = 286, CornerRadius = new CornerRadius(24) };
            var content = new StackPanel { Spacing = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(32) };
            content.Children.Add(new TextBlock { Text = "把喜欢的片单放在一起", Style = StyleFor("PageTitleText"),
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), TextWrapping = TextWrapping.Wrap });
            content.Children.Add(ActionButton("新建频道", () => OnNew(this, null!), "PrimaryButtonStyle"));
            hero.Children.Add(content);
            Rows.Children.Add(hero);
            content.Children.Add(ActionButton("添加默认放映室", () => OnTemplate(this,null!), "SecondaryButtonStyle"));
            return;
        }
        if (page.Sections.Length == 0)
            Rows.Children.Add(ActionButton("选择组件或本机片单", () => OnAdd(this, null!), "SecondaryButtonStyle"));
        foreach (var (s, i) in page.Sections.Select((s,i) => (s,i))) ShowSection(i, s, token);
    }

    private void OnPick(object? sender, EventArgs args)
    {
        if (!_changing && !_writing && Pages.SelectedIndex >= 0 && Pages.SelectedIndex != _data.Selected)
            _ = SaveAsync(_data with { Selected = Pages.SelectedIndex });
    }
    private void OnStore(object sender, RoutedEventArgs args) => App.Window.Navigate("widgets");

    private async void OnNew(object sender, RoutedEventArgs args) => await EditPageAsync(null);
    private async void OnEdit(object sender, RoutedEventArgs args) => await EditPageAsync(Current);
    private async Task EditPageAsync(WidgetBoard? page)
    {
        var input = new TextBox { Header = "频道名称", Text = page?.Name ?? "", PlaceholderText = "例如，周末放映室", MaxLength = 40 };
        var panel = new StackPanel { Spacing = 12, Children = { input } };
        var prompt = DialogKit.CreatePrompt(XamlRoot, page == null ? "新建频道" : "编辑频道", panel, null, "保存");
        if (page != null) prompt.SecondaryButtonText = "删除频道";
        prompt.IsPrimaryButtonEnabled = page != null;
        input.TextChanged += (_, _) => prompt.IsPrimaryButtonEnabled = input.Text.Trim().Length != 0 &&
            !_data.Pages.Any(p => !ReferenceEquals(p,page) && p.Name == input.Text.Trim());
        var result = await DialogKit.ShowAsync(prompt);
        if (!IsLoaded) return;
        if (result == ContentDialogResult.Primary)
        {
            WidgetBoard next = new(input.Text.Trim(), page?.Sections ?? []);
            if (page != null) await ReplaceAsync(next);
            else await SaveAsync(_data with { Pages = [.. _data.Pages, next], Selected = _data.Pages.Length });
        }
        else if (result == ContentDialogResult.Secondary && page != null &&
            await DialogKit.ShowAsync(DialogKit.CreatePrompt(XamlRoot, "删除这个频道？", Message(page.Name), null, "删除")) == ContentDialogResult.Primary)
            await SaveAsync(_data with { Pages = _data.Pages.Where(p => !ReferenceEquals(page,p)).ToArray(), Selected = 0 });
    }

    private async void OnAdd(object sender, RoutedEventArgs args)
    {
        if (Current is not { } page) return;
        var layout = LayoutChoice(0);
        var size = SizeChoice(1);
        var panel = new StackPanel { Spacing = 10, Children = { layout, size, Title("本机") } };
        var options = new List<CheckBox>();
        void Option(WidgetShelf s)
        {
            var check = new CheckBox { Content = s.Title, Tag = s, HorizontalAlignment = HorizontalAlignment.Stretch };
            options.Add(check);
            panel.Children.Add(check);
        }
        foreach (var item in CinemaCollection.Create().Sections) Option(item);
        Option(new("", "history", "", "继续观看"));
        Option(new("", "favorites", "", "我的收藏"));
        foreach (var p in _packages)
        {
            var modules = p.Info.Modules.Where(m => m.Kind != "search").ToArray();
            if (modules.Length == 0) continue;
            panel.Children.Add(Title(p.Info.Title));
            foreach (var m in modules) Option(new(p.Info.Id, m.Id, p.Digest, m.Title));
        }
        var prompt = DialogKit.CreatePrompt(XamlRoot, "添加小部件", new ScrollViewer { Content = panel,
            MaxHeight = Math.Clamp(ActualHeight - 240, 150, 540) }, null, "添加", primaryEnabled: false);
        foreach (var option in options)
            option.Click += (_, _) => prompt.IsPrimaryButtonEnabled = options.Any(c => c.IsChecked == true);
        if (await DialogKit.ShowAsync(prompt) != ContentDialogResult.Primary || Current != page || !IsLoaded) return;
        var added = options.Where(c => c.IsChecked == true).Select(c => ((WidgetShelf)c.Tag) with { Layout = layout.SelectedIndex, Size = size.SelectedIndex, Span = DefaultSpan(size.SelectedIndex) });
        await ReplaceAsync(page with { Sections = [.. page.Sections, .. added] });
    }

    private static ComboBox LayoutChoice(int index) => new() { Header = "卡片布局", HorizontalAlignment = HorizontalAlignment.Stretch,
        ItemsSource = StyleNames, SelectedIndex = index };

    private WidgetPackage? Package(WidgetShelf shelf) => _packages.FirstOrDefault(p => p.Info.Id == shelf.Package);
    internal async void Configure(int index)
    {
        if (Current is not { } page) return;
        var s = page.Sections[index];
        var sources = new List<(string Label,WidgetShelf Source)>();
        foreach (var package in _packages)
            foreach (var module in package.Info.Modules.Where(m => m.Kind != "search"))
                sources.Add((package.Info.Title + "  ·  " + module.Title,
                    new(package.Info.Id,module.Id,package.Digest,module.Title)));
        foreach (var builtin in CinemaCollection.Create().Sections) sources.Add(("流光精选  ·  " + builtin.Title,builtin));
        sources.Add(("本机  ·  继续观看",new("", "history", "", "继续观看")));
        sources.Add(("本机  ·  我的收藏",new("", "favorites", "", "我的收藏")));
        int current = sources.FindIndex(x => x.Source.Package == s.Package && x.Source.Module == s.Module);
        if (current < 0) { current = sources.Count; sources.Add(("来源已移除  ·  " + s.Title,s)); }
        var source = new ComboBox { Header = "数据源", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = sources.Select(x => x.Label).ToArray(), SelectedIndex = current };
        var title = new TextBox { Header = "小部件标题", Text = s.Title, MaxLength = 120 };
        var layout = LayoutChoice(s.Layout);
        var size = SizeChoice(s.Size);
        var number = new CheckBox { Content = "显示序号", IsChecked = s.Numbered };
        var caption = new CheckBox { Content = "显示副标题", IsChecked = s.Caption };
        var fields = new StackPanel { Spacing = 8 };
        var styleRow = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new(), new() { Width = new GridLength(106) } } };
        Grid.SetColumn(size,1);
        styleRow.Children.Add(layout);
        styleRow.Children.Add(size);
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { number,caption } };
        var panel = new StackPanel { Spacing = 12, Children = { source,fields,title,styleRow,toggles } };
        Viewbox? preview = null;
        if (_loaded.TryGetValue(index,out var samples) && samples.Length > 0)
        {
            preview = Preview(layout,size,number,caption,s,samples);
            panel.Children.Insert(0,preview);
        }
        var choices = new Dictionary<int,Dictionary<string,string>>();
        void UpdateSource()
        {
            int at = source.SelectedIndex;
            if ((uint)at >= sources.Count) return;
            fields.Children.Clear();
            if (preview != null) preview.Visibility = at == current ? Visibility.Visible : Visibility.Collapsed;
            var selected = sources[at].Source;
            var p = Package(selected);
            var m = p?.Info.Modules.FirstOrDefault(module => module.Id == selected.Module);
            if (p == null || m == null) return;
            if (!choices.TryGetValue(at,out var values)) choices[at] = values = at == current ? s.Arguments(m) : [];
            if (at == current && !s.Matches(p)) fields.Children.Add(Message("组件版本已变更，保存后将使用当前版本。"));
            foreach (var field in m.Fields.Where(f => f.IsVisible && f.Options.Length > 0))
            {
                var combo = new ComboBox { Header = field.Label, HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = field.Options, DisplayMemberPath = "Name", SelectedIndex = Math.Max(0,
                        Array.FindIndex(field.Options, o => o.Value == values.GetValueOrDefault(field.Name, field.Initial))) };
                if (combo.SelectedItem is WidgetOption initial) values[field.Name] = initial.Value;
                combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is WidgetOption o) values[field.Name] = o.Value; };
                fields.Children.Add(combo);
            }
        }
        source.SelectionChanged += (_,_) => UpdateSource();
        UpdateSource();
        var dialog = DialogKit.CreatePrompt(XamlRoot, "编辑小部件", new ScrollViewer { Content = panel, MaxHeight = Math.Clamp(ActualHeight - 246, 164, 540) }, null, "保存");
        dialog.SecondaryButtonText = "移除小部件";
        title.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = title.Text.Trim().Length != 0;
        var action = await DialogKit.ShowAsync(dialog);
        if (!IsLoaded || page != Current || action == ContentDialogResult.None) return;
        var list = page.Sections.ToList();
        if (action == ContentDialogResult.Secondary) list.RemoveAt(index);
        else if ((uint)source.SelectedIndex < sources.Count)
        {
            var binding = sources[source.SelectedIndex].Source;
            list[index] = s with { Title = title.Text.Trim(), Layout = layout.SelectedIndex, Size = size.SelectedIndex,
                Span = size.SelectedIndex == s.Size ? s.Span : DefaultSpan(size.SelectedIndex),
                ArtHeight = size.SelectedIndex == s.Size && layout.SelectedIndex == s.Layout ? s.ArtHeight : 0,
                Numbered = number.IsChecked == true, Caption = caption.IsChecked == true,
                Package = binding.Package, Module = binding.Module, Digest = binding.Digest,
                Filters = choices.GetValueOrDefault(source.SelectedIndex) };
        }
        await ReplaceAsync(page with { Sections = list.ToArray() });
    }

    private void Move(int index, int delta)
    {
        if (Current is not { } page) return;
        var list = page.Sections.ToArray();
        (list[index], list[index+delta]) = (list[index+delta], list[index]);
        _ = ReplaceAsync(page with { Sections = list });
    }

    private void ShowSection(int index, WidgetShelf section, CancellationToken token)
    {
        var host = new StackPanel { Spacing = 10 };
        var bar = new Grid { ColumnSpacing = 8, Margin = new Thickness(0,0,12,0) };
        bar.ColumnDefinitions.Add(new());
        bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = Title(section.Title);
        ToolTipService.SetToolTip(title, section.Title);
        bar.Children.Add(title);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Grid.SetColumn(tools, 1);
        bar.Children.Add(tools);
        host.Children.Add(bar);
        var area = new Grid();
        host.Children.Add(area);
        Rows.Children.Add(host);
        host.Tag = section;
        ArrangeSlot(host,section,index);
        AddHandles(host,bar,area,index);
        var package = Package(section);
        var module = package?.Info.Modules.FirstOrDefault(m => m.Id == section.Module);
        var back = ActionButton("返回分类", () => { });
        back.Visibility = Visibility.Collapsed;
        tools.Children.Add(back);
        var serial = 0;
        Action<int>? turn = null;
        Action? measure = null;
        var indicator = new ShelfIndicator { Margin = new Thickness(0,0,8,0) };
        tools.Children.Add(indicator);
        WidgetModule? activeTarget = null;
        WidgetMedia? activeBranch = null;
        var menu = new MenuFlyout();
        MenuFlyoutItem Entry(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        Entry("编辑小部件", () => Configure(index));
        var refresh = Entry("刷新片单", () => { });
        refresh.Click += (_,_) => _ = Load(activeTarget,activeBranch);
        Entry("调整布局", BeginEdit);
        if (index > 0) Entry("上移", () => Move(index,-1));
        if (index < Current!.Sections.Length-1) Entry("下移", () => Move(index,1));
        var more = ActionButton("更多", () => { });
        more.Content = new FontIcon { Glyph = "\uE712", FontSize = 17 };
        more.Padding = new Thickness(6,0,6,0);
        more.MinWidth = more.Width = 32;
        more.MinHeight = more.Height = 32;
        more.Flyout = menu;
        AutomationProperties.SetName(more,section.Title+" 的选项");
        ToolTipService.SetToolTip(more,"编辑小部件和数据源");
        tools.Children.Add(more);

        _resize.Add(() => measure?.Invoke());
        void Draw(WidgetMedia[] items)
        {
            area.Children.Clear();
            if (items.Length == 0) { area.Children.Add(Message("暂时没有内容")); return; }
            var carousel = section.Layout >= 5;
            var view = new ListView { ItemTemplate = (DataTemplate)Resources["ShelfCard"],
                ItemContainerStyle = (Style)Resources["ShelfSlot"], ItemsPanel = (ItemsPanelTemplate)Resources["ShelfPanel"],
                SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, Padding = new Thickness(0) };
            AutomationProperties.SetName(view,section.Title);
            ScrollViewer.SetHorizontalScrollMode(view,ScrollMode.Enabled);
            ScrollViewer.SetHorizontalScrollBarVisibility(view, ScrollBarVisibility.Hidden);
            ScrollViewer.SetVerticalScrollMode(view,ScrollMode.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(view,ScrollBarVisibility.Disabled);
            indicator.Bind(view);
            double previous = 0;
            int group = 1;
            measure = () =>
            {
                var width = Math.Max(200, host.Width - (_draft == null ? 0 : 20));
                if (previous == width && section.Module != "cities") return;
                previous = width;
                var metrics = MeasureCards(section,width,items.Length,AppTypography.Scale,Available);
                if (section is { Layout: 0, ArtHeight: 0, Module: "cities", Package.Length: 0 } && ActualHeight < 650)
                {
                    double h = Math.Min(metrics.ImageHeight, Math.Max(102, ActualHeight*.19));
                    metrics = metrics with { ImageHeight = h, TileHeight = h + 44 * AppTypography.Scale };
                }
                var stride = metrics.Stride;
                group = metrics.Group;
                view.Width = width;
                view.HorizontalAlignment = HorizontalAlignment.Left;
                view.Height = metrics.TileHeight;
                view.ItemsSource = items.Select((item,n) => MakeCard(item,n,section,metrics)).ToArray();
                void SetSize()
                {
                    if (view.ItemsPanelRoot is ItemsWrapGrid panel) { panel.ItemWidth = stride; panel.ItemHeight = view.Height; }
                }
                SetSize();
                view.DispatcherQueue.TryEnqueue(SetSize);
                indicator.Refresh(items.Length > group);
            };
            view.Loaded += (_,_) => { previous = 0; measure(); };
            area.Children.Add(view);
            measure();
            turn = direction =>
            {
                if (VisualTreeHelpers.FindDescendant<ScrollViewer>(view) is not { } scroller) return;
                var offset = scroller.HorizontalOffset;
                var to = direction > 0 && offset >= scroller.ScrollableWidth-1 ? 0 : direction < 0 && offset < 1 ?
                    scroller.ScrollableWidth : Math.Clamp(offset+direction*((view.ItemsPanelRoot as ItemsWrapGrid)?.ItemWidth ?? previous/group)*group,0,scroller.ScrollableWidth);
                scroller.ChangeView(to,null,null,!MotionService.CanAnimate);
            };
            if (carousel && items.Length > 1 && _draft == null && MotionService.CanAnimate)
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
                timer.Tick += (_,_) =>
                {
                    if (!view.IsLoaded || token.IsCancellationRequested) { timer.Stop(); return; }
                    if (items.Length <= group || !MotionService.CanAnimate) return;
                    var top = view.TransformToVisual(Scroll).TransformPoint(default).Y;
                    if (top < Scroll.ActualHeight && top + view.ActualHeight > 0) turn(1);
                };
                view.PointerEntered += (_,_) => timer.Stop();
                view.PointerExited += (_,_) => { if (view.IsLoaded) timer.Start(); };
                view.GotFocus += (_,_) => timer.Stop();
                view.Unloaded += (_,_) => timer.Stop();
                timer.Start();
            }
            view.ItemClick += (_, e) =>
            {
                if (_draft != null || e.ClickedItem is not Card card || token.IsCancellationRequested) return;
                if (_local.TryGetValue(card.Item, out var local))
                {
                    if (local is HistoryEntry history) App.Window.ViewModel.Library.OpenHistoryCommand.Execute(history);
                    if (local is FavoriteEntry favorite) App.Window.ViewModel.Library.OpenFavoriteCommand.Execute(favorite);
                }
                else if (card.Item.Category is { } category && package != null)
                {
                    var targets = category.Targets(package.Info);
                    if (targets.Length == 1) _ = Load(targets[0], card.Item);
                    else if (targets.Length == 0) title.Text = "分类没有可用片单";
                    else
                    {
                        var picker = new MenuFlyout();
                        foreach (var target in targets)
                        {
                            var choice = new MenuFlyoutItem { Text = target.Title };
                            choice.Click += (_,_) => _ = Load(target,card.Item);
                            picker.Items.Add(choice);
                        }
                        picker.ShowAt(view.ContainerFromItem(card) as FrameworkElement ?? view);
                    }
                }
                else App.Window.SearchTitle(card.Title);
            };
        }

        back.Click += (_,_) =>
        {
            serial++;
            activeTarget = null;
            activeBranch = null;
            refresh.IsEnabled = true;
            back.Visibility = Visibility.Collapsed;
            title.Text = section.Title;
            if (_loaded.TryGetValue(index,out var rows)) Draw(rows);
        };
        async Task Load(WidgetModule? target = null, WidgetMedia? branch = null)
        {
            var request = ++serial;
            activeTarget = target;
            activeBranch = branch;
            refresh.IsEnabled = false;
            title.Text = branch?.Title ?? section.Title;
            back.Visibility = branch == null ? Visibility.Collapsed : Visibility.Visible;
            indicator.Visibility = Visibility.Collapsed;
            measure = null;
            area.Children.Clear();
            area.Children.Add(new ProgressBar { IsIndeterminate = true, Margin = new Thickness(0,14,0,14) });
            try
            {
                WidgetMedia[] results;
                if (section.Package.Length == 0)
                {
                    var local = new List<WidgetMedia>();
                    if (section.Module == "history")
                        foreach (var row in (await App.Services.Database.GetHistoryAsync(token)).Take(40))
                        {
                            var item = new WidgetMedia(row.Title,"",row.Subtitle,"");
                            local.Add(item); _local[item] = row;
                        }
                    else if (section.Module == "favorites")
                        foreach (var row in (await App.Services.Database.GetFavoritesAsync(token)).Take(40))
                        {
                            var item = new WidgetMedia(row.Title,"",row.Subtitle,"");
                            local.Add(item); _local[item] = row;
                        }
                    results = CinemaCollection.List(section.Module) ?? [.. local];
                }
                else
                {
                    if (package == null || module == null) throw new InvalidDataException("请安装对应组件或重新选择栏目");
                    if (!section.Matches(package)) throw new InvalidDataException("组件已更新，请编辑栏目确认新版本");
                    var args = branch?.Category?.Inputs(target!) ?? section.Arguments(module);
                    results = await WidgetStore.RunAsync(package, target ?? module, args, 1, token, branch?.Category);
                }
                if (token.IsCancellationRequested || request != serial) return;
                if (branch == null) _loaded[index] = _sessionRows[section] = results;
                Draw(results);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || request != serial) return;
                area.Children.Clear();
                area.Children.Add(Message(ex is InvalidDataException ? ex.Message : "栏目加载失败，请重试"));
            }
            finally { if (!token.IsCancellationRequested && request == serial) refresh.IsEnabled = true; }
        }
        if (_sessionRows.TryGetValue(section,out var cached))
        {
            _loaded[index] = cached;
            Draw(cached);
        }
        else _ = Load();
    }

    internal sealed record Card(WidgetMedia Item, double Width, double Height, int Layout, bool Caption, string Badge)
    {
        public string Title => Item.Title;
        public string Subtitle => Item.Subtitle;
        public string Description => Item.Summary;
        public bool Side => Layout is 2 or 4 or 6;
        public Visibility Footer => Layout is 5 or 7 ? Visibility.Collapsed : Visibility.Visible;
        public Visibility Overlay => Layout is 5 or 7 ? Visibility.Visible : Visibility.Collapsed;
        public double TextSize => Layout == 5 ? Math.Clamp(Width/18,24,40) : Math.Clamp(Width/11,18,22);
        public double LabelWidth => Side ? double.PositiveInfinity : Inline ? Math.Max(80, Width - 76) : Width;
        public double MetaSize => Layout == 5 ? 16 : 14;
        private bool Inline => Layout == 0 && Width > 176 && Subtitle.Length <= 4;
        public Visibility ShortCaption => Inline ? CaptionVisibility : Visibility.Collapsed;
        public Visibility LongCaption => Inline ? Visibility.Collapsed : CaptionVisibility;
        public Thickness Inset => Layout == 5 && Width > 420 ? new Thickness(28,60,26,24) : new Thickness(15,38,14,15);
        public int Column => Side ? 1 : 0;
        public int Row => Side ? 0 : 1;
        public Visibility BadgeVisibility => Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CaptionVisibility => Caption && Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DetailVisibility => Layout is 2 or 6 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnArt(object sender, RoutedEventArgs e) => LoadArt((Image)sender);
    private void OnArtChanged(FrameworkElement sender, DataContextChangedEventArgs e) { if (IsLoaded && sender.IsLoaded) LoadArt((Image)sender); }
    private void OffArt(object sender, RoutedEventArgs e) => WidgetsPage.ClearPoster((Image)sender);

}
