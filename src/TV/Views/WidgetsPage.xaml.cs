using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media;
using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text;
using System.Text.Json;
using TV.Controls;
using TV.Services.Widgets;

namespace TV.Views;

public sealed partial class WidgetsPage : Page
{
    // Public binding surfaces keep the XAML runtime independent of internal service records.
    public sealed record Offer(string Title, string Description, string Action, int Index, string Origin, string Icon, Brush Tint, Brush Art)
    {
        public string AccessibleName => Action + " " + Title;
    }
    private readonly ObservableCollection<WidgetMedia> _results = [];
    private sealed record CategoryTrail(int ModuleIndex, WidgetMedia Selection, WidgetMedia[] Rows,
        Dictionary<string, string> Values, int Page, bool HasMore, double Offset);
    private CategoryTrail? _trail;
    private string ResultCount => Selected?.IsCategory == true ? $"{_results.Count} 个分类" : $"{_results.Count} 部";
    public sealed record Choice(string Title, string Id)
    {
        public override string ToString() => Title;
    }
    private readonly Dictionary<WidgetField, (FrameworkElement Control, Func<string> Read)> _fields = [];
    private WidgetPackage[] _packages = [];
    private WidgetListing[] _offers = [];
    private CancellationTokenSource? _pending;
    private bool _selecting;
    private int _page = 1;
    private string _pin = "";
    private bool _loaded;
    private bool _catalogChanged;
    private static readonly string[] FileTypes = [".js", ".json", ".fwd"];
    private const string PinSetting = "widgets.pinned-module";
    private WidgetPackage? Current => _packages.ElementAtOrDefault(Installed.SelectedIndex);
    private WidgetModule? Selected => Current?.Info.Modules.ElementAtOrDefault(Modules.SelectedIndex);
    private string CurrentKey => Current?.Info.Id + "/" + Selected?.Id;

    public WidgetsPage()
    {
        InitializeComponent();
        Results.ItemsSource = _results;
        ViewportPaging.SetCommand(Results, new AsyncRelayCommand(() => LoadResultsAsync(_page + 1)));
        MotionService.AttachTactile(Mine);
        MotionService.AttachTactile(Market);
    }

    private void OnResize(object sender, SizeChangedEventArgs e)
    {
        var edge = e.NewSize.Width < 930 ? 16 : 30;
        Layout.Padding = new Thickness(edge, 12, edge, 22);
        Inspector.Width = new GridLength(Math.Clamp(e.NewSize.Width * .264, 266, 376));
        Desk.ColumnSpacing = edge == 16 ? 12 : 20;
        SizeOffers();
        ResizeResults();
    }

    private void SizeOffers()
    {
        if (Layout.ActualWidth < 1) return;
        var scale = Math.Max(0, AppTypography.Scale - 1);
        // Leave room for the scroll gutter and independent rounding of all three cells.
        StoreLayout.MinItemWidth = Math.Max(300 + 120 * scale, Math.Floor((Layout.ActualWidth - 176) / 3));
        StoreLayout.MinItemHeight = Math.Clamp((Layout.ActualHeight - 234) / 2, 198, 255) + scale * 42;
    }

    private void OnOfferLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button tile) MotionService.AttachTactile(tile, 1.008f, .982f, 0);
    }

    private void OnResultsSize(object sender, SizeChangedEventArgs e) => ResizeResults();
    private void OnResultsLoaded(object sender, RoutedEventArgs e) => ResizeResults();

    private void ResizeResults()
    {
        if (Results.ItemsPanelRoot is not ItemsWrapGrid grid || Results.ActualWidth < 42) return;
        var space = Results.ActualWidth - 9;
        var category = Selected?.IsCategory == true;
        var minWidth = category ? 200 : 356;
        var columns = Math.Clamp((int)(space / (minWidth * Math.Max(1, AppTypography.Scale * .91))), 1, category ? 8 : 5);
        var dpi = XamlRoot?.RasterizationScale ?? 1;
        var width = Math.Floor(space / columns * dpi) / dpi;
        var height = category ? 78 + Math.Ceiling(44 * Math.Max(0, AppTypography.Scale - 1))
            : 154 + Math.Ceiling(94 * Math.Max(0, AppTypography.Scale - 1));
        if (Math.Abs(grid.ItemWidth - width) <= .01 && Math.Abs(grid.ItemHeight - height) <= .01) return;
        grid.ItemWidth = width;
        grid.ItemHeight = height;
        grid.InvalidateMeasure();
        Results.InvalidateMeasure();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Stop();
        Status.Text = Desk.Visibility == Visibility.Visible && _results.Count > 0 ? ResultCount : "";
    }
    private void OnCancel(object sender, RoutedEventArgs e) { Stop(); Status.Text = "已取消"; }
    private void Stop()
    {
        var previous = _pending;
        _pending = null;
        previous?.Cancel();
        SetBusy(false);
    }
    private void SetBusy(bool busy)
    {
        ViewportPaging.SetBusy(Results, busy);
        Run.IsEnabled = !busy;
        Cancel.Visibility = Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = busy;
    }

    private async void Start(string message, Func<CancellationToken, Task> action) => await StartAsync(message, action);

    private async Task StartAsync(string message, Func<CancellationToken, Task> action)
    {
        Stop();
        using var request = new CancellationTokenSource();
        _pending = request;
        Status.Text = message;
        SetBusy(true);
        try { await action(request.Token); }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status.Text = ex switch
            {
                InvalidDataException => ex.Message,
                JsonException => "文件不是有效的组件或清单。",
                TimeoutException or OperationCanceledException => "请求超时，请重试。",
                HttpRequestException => "无法下载组件，请检查地址与网络。",
                _ => "操作未完成，请重试。"
            };
            Services.Diagnostics.Log("组件操作失败 " + ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(request, _pending)) { _pending = null; SetBusy(false); }
            // Cancellation after a successful disk commit can interrupt ReloadAsync.
            // Reconcile on return or once the replacing command is idle.
            if (_catalogChanged && _pending == null && IsLoaded)
            {
                _catalogChanged = false;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_loaded && _pending == null && IsLoaded) Refresh();
                });
            }
        }
    }

    internal void Refresh() => Start("正在读取组件…", token => ReloadAsync(token));

    private async Task ReloadAsync(CancellationToken token, string? selected = null)
    {
        var list = await Task.Run(() => WidgetStore.ReadAsync(token), token);
        var pin = await App.Services.Database.GetSettingAsync(PinSetting, token);
        token.ThrowIfCancellationRequested();
        // An updated package may have retired the pinned module.
        if (!string.IsNullOrEmpty(pin) &&
            !list.Any(p => p.Info.Modules.Any(module => pin == p.Info.Id + "/" + module.Id)))
        {
            await App.Services.Database.SetSettingAsync(PinSetting, "", token);
            token.ThrowIfCancellationRequested();
            pin = null;
        }
        _catalogChanged = false;
        _loaded = true;
        _pin = pin ?? "";
        _packages = list;
        _selecting = true;
        Installed.ItemsSource = list.Select(x => new Choice(x.Info.Title, x.Info.Id)).ToArray();
        Installed.SelectedIndex = list.Length == 0 ? -1 :
            Math.Max(0, Array.FindIndex(list, x => selected != null ? x.Info.Id == selected : _pin.StartsWith(x.Info.Id + "/", StringComparison.Ordinal)));
        _selecting = false;
        PopulateModules();
        if (list.Length == 0) ShowStore(WidgetStore.Featured);
        else ShowDesk();
    }

    private static string IconFor(string id)
    {
        var resource = id switch
        {
            "liuguang.calendar" => "IconCalendar", "liuguang.series" => "IconGlobe",
            "liuguang.film" => "IconFilm", "liuguang.double" => "IconDoubleFeature",
            "liuguang.sound" => "IconMusic", "liuguang.city" => "IconCity",
            _ => "IconWidgets"
        };
        return (string)Application.Current.Resources[resource];
    }

    private Offer Describe(WidgetListing entry, int index)
    {
        var origin = entry.Resource switch
        {
            "calendar" => "Bangumi", "series" => "TVmaze", "film" or "double" or "sound" or "city" => "流光影院 · 离线",
            _ => Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ? uri.IdnHost : "组件清单"
        };
        var color = (index % 3) switch { 0 => 0x375FDE, 1 => 0x09856E, _ => 0xCB3656 };
        var tint = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color));
        var art = entry.Resource switch
        {
            "calendar" => "grove", "series" => "coast", "film" => "ridge", "double" => "orbit",
            "sound" => "lagoon", "city" => "metro", _ => ""
        };
        var installed = _packages.FirstOrDefault(p => p.Info.Id == entry.Id);
        var action = installed == null ? "预览" : installed.Origin == entry.Url ? "打开" : "核对";
        return new(entry.Title, entry.Description, action, index, origin,
            IconFor(art.Length == 0 ? "" : entry.Id), tint, art.Length == 0 ? tint : PosterImage.SceneBrush(art));
    }
    private void ShowStore(WidgetListing[] entries, string? label = null)
    {
        _offers = entries;
        SizeOffers();
        CategoryBack.Visibility = Visibility.Collapsed;
        StoreHeading.Text = label ?? "流光精选";
        Offers.ItemsSource = entries.Select(Describe).ToArray();
        if (Desk.Visibility == Visibility.Visible) MotionService.SlideAcross(StoreScroll, 10);
        Desk.Visibility = Visibility.Collapsed;
        StoreScroll.Visibility = Visibility.Visible;
        Market.Style = (Style)Application.Current.Resources["PrimaryButtonStyle"];
        Mine.Style = (Style)Application.Current.Resources["SecondaryButtonStyle"];
        Mine.Content = $"已安装  {_packages.Length}";
        Status.Text = label is null ? "" : $"清单中有 {entries.Length} 个可选组件";
        StoreScroll.ChangeView(null, 0, null, true);
    }

    private void ShowDesk()
    {
        if (StoreScroll.Visibility == Visibility.Visible) MotionService.SlideAcross(Desk, -10);
        StoreScroll.Visibility = Visibility.Collapsed;
        Desk.Visibility = Visibility.Visible;
        Mine.Style = (Style)Application.Current.Resources["PrimaryButtonStyle"];
        Market.Style = (Style)Application.Current.Resources["SecondaryButtonStyle"];
        Mine.Content = $"已安装  {_packages.Length}";
        StoreHeading.Text = _trail?.Selection.Title ?? Current?.Info.Title ?? "已安装";
        CategoryBack.Visibility = _trail is null ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = _results.Count > 0 ? ResultCount : "";
        DispatcherQueue.TryEnqueue(ResizeResults);
    }

    private void OnMine(object sender, RoutedEventArgs e)
    {
        Stop();
        if (_packages.Length > 0) ShowDesk();
        else Status.Text = "还没有组件。请在商店选择，或从文件和地址导入。";
    }
    private void OnMarket(object sender, RoutedEventArgs e) { Stop(); ShowStore(WidgetStore.Featured); }
    private void OnPackage(object? sender, EventArgs e)
    {
        if (_selecting) return;
        Stop();
        PopulateModules();
    }
    private void PopulateModules()
    {
        _selecting = true;
        var entries = Current?.Info.Modules ?? [];
        Modules.ItemsSource = entries.Select(m => new Choice(m.Title, m.Id)).ToArray();
        Modules.SelectedIndex = entries.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(entries, m => _pin == Current?.Info.Id + "/" + m.Id));
        _selecting = false;
        BuildFields();
    }
    private void OnModule(object? sender, EventArgs e)
    {
        if (_selecting) return;
        Stop();
        BuildFields();
    }

    private void BuildFields(Dictionary<string, string>? initial = null, CategoryTrail? trail = null)
    {
        _trail = trail;
        CategoryBack.Visibility = trail is null ? Visibility.Collapsed : Visibility.Visible;
        ResetResults();
        _fields.Clear();
        Fields.Children.Clear();
        if (Selected is not { } module || Current is not { } package) return;
        StoreHeading.Text = trail?.Selection.Title ?? package.Info.Title;
        var category = module.IsCategory;
        Run.Content = category ? "加载分类" : "加载片单";
        var template = (DataTemplate)Resources[category ? "CategoryTile" : "MediaTile"];
        if (Results.ItemTemplate != template) Results.ItemTemplate = template;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Results, category ? "组件分类" : "组件片单");
        // Switching templates can replace ItemsPanelRoot after the selection
        // event. Set tile geometry again after GridView has realized the new panel.
        ResizeResults();
        DispatcherQueue.TryEnqueue(ResizeResults);
        ModuleIcon.PathData = IconFor(package.Info.Id);
        ModuleName.Text = module.Title;
        Status.Text = "";
        Notes.Text = string.Join("   ·   ", new[] { "v" + package.Info.Version.TrimStart('v', 'V'), package.Info.Description }
            .Where(x => x.Length > 0));
        OptionsScroll.ChangeView(null, 0, null, true);
        ToolTipService.SetToolTip(Notes, Notes.Text);
        Update.Visibility = package.Online ? Visibility.Visible : Visibility.Collapsed;
        Pin.Content = _pin == CurrentKey ? "取消固定" : "设为首选";
        foreach (var definition in module.Fields.Where(f => f.IsVisible))
        {
            var field = definition;
            if (initial != null && initial.TryGetValue(field.Name, out var value))
            {
                var choices = field.Options;
                if (choices.Length != 0 && !choices.Any(o => o.Value == value))
                    choices = [new WidgetOption(value.Length == 0 ? "全部" : value, value), .. choices];
                field = field with { Initial = value, Options = choices };
            }
            var label = field.Label + (field.Required ? " *" : "");
            if (field.Options.Length > 0)
            {
                var options = new AnchoredChoice
                {
                    Header = label, HorizontalAlignment = HorizontalAlignment.Stretch, DisplayMemberPath = "Title",
                    ItemsSource = field.Options.Select(o => new Choice(o.Name, o.Value)).ToArray(),
                    SelectedIndex = Math.Max(0, Array.FindIndex(field.Options, o => o.Value == field.Initial))
                };
                _fields[field] = (options, () => (options.SelectedItem as Choice)?.Id ?? "");
                options.SelectionChanged += (_, _) => FieldChanged(field, options);
            }
            else if (field.Type == "boolean")
            {
                var toggle = new CheckBox { Content = label, IsChecked = field.Initial is "true" or "1", VerticalAlignment = VerticalAlignment.Bottom };
                _fields[field] = (toggle, () => toggle.IsChecked == true ? "true" : "false");
                toggle.Click += (_, _) => FieldChanged(field, toggle);
            }
            else if (field.Suggestions.Length > 0)
            {
                var choices = field.Suggestions.Select(s => new Choice(s.Name, s.Value)).ToArray();
                var input = new AutoSuggestBox
                {
                    Header = label, Text = field.Initial, TextMemberPath = nameof(Choice.Id),
                    DisplayMemberPath = nameof(Choice.Title), MaxSuggestionListHeight = 240,
                    HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = choices[0].Title
                };
                _fields[field] = (input, () => input.Text);
                var previous = input.Text;
                input.GotFocus += (_, _) =>
                {
                    if (!input.IsSuggestionListOpen) input.ItemsSource = choices;
                };
                input.TextChanged += (_, args) =>
                {
                    if (previous == input.Text) return;
                    previous = input.Text;
                    FieldChanged(field, input);
                    if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                    {
                        var q = input.Text.Trim();
                        input.ItemsSource = choices.Where(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            c.Id.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
                    }
                };
                input.QuerySubmitted += (sender, args) =>
                {
                    if (args.ChosenSuggestion is null && _pending is null) _ = LoadResultsAsync(1);
                };
            }
            else
            {
                var text = new TextBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch, Text = field.Initial, MaxLength = 2048, IsSpellCheckEnabled = false };
                text.KeyDown += (sender, e) =>
                {
                    if (e.Key != Windows.System.VirtualKey.Enter || _pending is not null) return;
                    e.Handled = true;
                    _ = LoadResultsAsync(1);
                };
                _fields[field] = (text, () => text.Text);
                var previous = text.Text;
                text.TextChanged += (_, _) =>
                {
                    if (previous == text.Text) return;
                    previous = text.Text;
                    FieldChanged(field, text);
                };
            }
            Fields.Children.Add(_fields[field].Control);
        }
        ChangeFields(false);
    }

    private Dictionary<string, string> Values() => _fields.ToDictionary(k => k.Key.Name, k => k.Value.Read());
    private void FieldChanged(WidgetField field, FrameworkElement control)
    {
        if (_fields.TryGetValue(field, out var current) && ReferenceEquals(current.Control, control)) ChangeFields();
    }

    private void ChangeFields(bool stop = true)
    {
        if (stop && Desk.Visibility == Visibility.Visible && _pending is not null && !_selecting) Stop();
        var values = Values();
        foreach (var (field, ui) in _fields)
            ui.Control.Visibility = Selected?.Applies(field, values) == true ? Visibility.Visible : Visibility.Collapsed;
        ResetResults();
        if (stop && !_selecting && Desk.Visibility == Visibility.Visible) Status.Text = "";
    }

    private void OnPin(object sender, RoutedEventArgs e)
    {
        var next = _pin == CurrentKey ? "" : CurrentKey;
        Start("正在保存…", async token =>
        {
            await App.Services.Database.SetSettingAsync(PinSetting, next, token);
            token.ThrowIfCancellationRequested();
            _pin = next;
            Pin.Content = _pin == CurrentKey ? "取消固定" : "设为首选";
            Status.Text = next.Length > 0 ? "下次优先打开此数据源" : "已取消固定";
        });
    }

    private void ResetResults()
    {
        _page = 0;
        ViewportPaging.SetMore(Results, false);
        _results.Clear();
        DeskEmpty.Visibility = Visibility.Visible;
    }

    private async void OnRun(object sender, RoutedEventArgs e) => await LoadResultsAsync(1);

    private Task LoadResultsAsync(int page)
    {
        if (Current is not { } package || Selected is not { } module || Desk.Visibility != Visibility.Visible ||
            !IsLoaded || page > 1 && (_pending is not null || page != _page + 1)) return Task.CompletedTask;
        var values = Values();
        var category = _trail?.Selection.Category;
        ViewportPaging.SetMore(Results, false);
        return StartAsync(module.IsCategory ? "正在读取分类…" : "正在读取片单…", async token =>
        {
            var rows = await Task.Run(() => WidgetStore.RunAsync(package, module, values, page, token, category), token);
            token.ThrowIfCancellationRequested();
            if (page == 1) _results.Clear();
            var fresh = Models.PageWindow.NewRows(_results, rows, item => (item.Title, item.Subtitle, item.Poster, item.Category?.Id));
            foreach (var row in fresh) _results.Add(row);
            _page = page;
            DeskEmpty.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Status.Text = _results.Count > 0 ? ResultCount : "没有匹配的条目";
            if (page == 1 && fresh.Count > 0)
            {
                ResizeResults();
                Results.ScrollIntoView(fresh[0]);
                DispatcherQueue.TryEnqueue(ResizeResults);
                MotionService.SlideAcross(Results, 8);
            }
            ViewportPaging.SetMore(Results, module.HasPages && fresh.Count > 0 && page < 1000 && _results.Count < 5000);
        });
    }

    private void OnResult(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not WidgetMedia row || !_results.Contains(row)) return;
        if (row.Category != null) OpenCategory(row, Results.ContainerFromItem(row) as FrameworkElement ?? Results);
        else App.Window.SearchTitle(row.Title);
    }

    private void OnCategoryArtLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) SetCategoryArt(element, element.DataContext);
    }
    private void OnCategoryArt(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (IsLoaded && sender.IsLoaded) SetCategoryArt(sender, args.NewValue);
    }
    private static void SetCategoryArt(FrameworkElement sender, object value)
    {
        if (sender is not Border { Child: LineIcon icon } art || value is not WidgetMedia row) return;
        var (name, tint) = row.Title switch
        {
            "梦与现实" or "奇幻" => ("IconMoon", 0x385CC2),
            "亲情" or "家庭" => ("IconFamily", 0x008669),
            "时空" or "历史" => ("IconClock", 0x2858CC),
            "爱情" or "恋爱" => ("IconHeart", 0xD83B5C),
            "音乐" or "歌舞" => ("IconMusic", 0xD03D69),
            "悬疑" or "推理" => ("IconSearch", 0x3059C4),
            "动画" or "动漫" => ("IconFilm", 0x00866E),
            "喜剧" or "搞笑" => ("IconSmile", 0xC93952),
            "科幻" => ("IconSpark", 0x3158CA),
            "旅行" or "冒险" => ("IconGlobe", 0x008471),
            _ => ("IconLibrary", 0x476887)
        };
        icon.PathData = ThemeResources.TryGet<string>(name) ?? "";
        art.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(tint >> 16), (byte)(tint >> 8), (byte)tint));
    }

    private void OnCategoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WidgetMedia row } button) OpenCategory(row, button);
    }

    private void OpenCategory(WidgetMedia row, FrameworkElement anchor)
    {
        if (row.Category is not { } category || Current is not { } package ||
            Selected is not { IsCategory: true } source || !_results.Contains(row)) return;
        var targets = category.Targets(package.Info);
        if (targets.Length == 0)
        {
            Status.Text = "此分类没有可用的片单入口";
            return;
        }
        void Visit(WidgetModule target)
        {
            if (!IsLoaded || Desk.Visibility != Visibility.Visible || !ReferenceEquals(Current, package) ||
                !ReferenceEquals(Selected, source) || !_results.Contains(row)) return;
            var offset = VisualTreeHelpers.FindDescendant<ScrollViewer>(Results)?.VerticalOffset ?? 0;
            var snapshot = new CategoryTrail(Modules.SelectedIndex, row, _results.ToArray(), Values(),
                _page, ViewportPaging.GetMore(Results), offset);
            Stop();
            _selecting = true;
            try { Modules.SelectedIndex = Array.IndexOf(package.Info.Modules, target); }
            finally { _selecting = false; }
            BuildFields(category.Inputs(target), snapshot);
            CategoryBack.Focus(FocusState.Programmatic);
            _ = LoadResultsAsync(1);
        }
        if (targets.Length == 1) Visit(targets[0]);
        else
        {
            var picker = new MenuFlyout();
            foreach (var target in targets)
            {
                var action = new MenuFlyoutItem { Text = target.Title };
                action.Click += (_, _) => Visit(target);
                picker.Items.Add(action);
            }
            picker.ShowAt(anchor);
        }
    }

    private void OnCategoryBack(object sender, RoutedEventArgs e) => ReturnToCategories();

    internal bool ReturnToCategories()
    {
        if (_trail is not { } previous || Desk.Visibility != Visibility.Visible || !IsLoaded) return false;
        Stop();
        _selecting = true;
        try { Modules.SelectedIndex = previous.ModuleIndex; }
        finally { _selecting = false; }
        BuildFields(previous.Values);
        foreach (var row in previous.Rows) _results.Add(row);
        _page = previous.Page;
        DeskEmpty.Visibility = Visibility.Collapsed;
        Status.Text = ResultCount;
        Results.UpdateLayout();
        ResizeResults();
        VisualTreeHelpers.FindDescendant<ScrollViewer>(Results)?.ChangeView(null, previous.Offset, null, true);
        ViewportPaging.SetMore(Results, previous.HasMore);
        MotionService.SlideAcross(Results, -8);
        if (Results.ContainerFromItem(previous.Selection) is GridViewItem item)
            item.Focus(FocusState.Programmatic);
        return true;
    }

    private static async void FetchPoster(Image image)
    {
        ClearPoster(image);
        if (image.DataContext is not WidgetMedia { Poster.Length: > 0 } item) return;
        using var cts = new CancellationTokenSource();
        image.Tag = cts;
        try
        {
            var poster = await App.Services.Images.GetWidgetImageAsync(item.Poster, cts.Token);
            if (!cts.IsCancellationRequested && ReferenceEquals(image.DataContext, item)) image.Source = poster;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or InvalidDataException) { }
        finally { if (ReferenceEquals(image.Tag, cts)) image.Tag = null; }
    }
    private static void ClearPoster(Image image)
    {
        (image.Tag as CancellationTokenSource)?.Cancel();
        image.Tag = null;
        image.Source = null;
    }
    private void OnPoster(object sender, RoutedEventArgs e) => FetchPoster((Image)sender);
    private void OnPosterChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (IsLoaded) FetchPoster((Image)sender);
    }
    private void OnPosterUnloaded(object sender, RoutedEventArgs e) => ClearPoster((Image)sender);

    private void OnOffer(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Offer offer }) return;
        if ((uint)offer.Index >= (uint)_offers.Length) return;
        var listing = _offers[offer.Index];
        int index = Array.FindIndex(_packages, p => p.Info.Id == listing.Id);
        if (index >= 0)
        {
            Stop();
            if (_packages[index].Origin != listing.Url)
            {
                Status.Text = "已有相同标识的组件，来源不同。请核对原安装地址。";
                return;
            }
            Installed.SelectedIndex = index;
            ShowDesk();
            return;
        }
        Start("正在校验组件…", async token =>
        {
            var package = await Task.Run(() => WidgetStore.FromListingAsync(listing, token), token);
            await ConfirmAsync(package, null, token, listing.Resource.Length > 0);
        });
    }

    private void OnLocal(object sender, RoutedEventArgs e) => Start("选择脚本或清单…", async token =>
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
        foreach (var type in FileTypes) picker.FileTypeFilter.Add(type);
        var file = await picker.PickSingleFileAsync();
        token.ThrowIfCancellationRequested();
        if (file == null) { Status.Text = ""; return; }
        await using var input = File.OpenRead(file.Path);
        if (input.Length is 0 or > WidgetWorker.MaxSource) throw new InvalidDataException("脚本或清单应小于 512 KB。");
        var bytes = new byte[input.Length];
        await input.ReadExactlyAsync(bytes, token);
        await ImportAsync(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), "", token);
    });

    private void OnUrl(object sender, RoutedEventArgs e) => Start("导入在线组件…", async token =>
    {
        var box = new TextBox { PlaceholderText = "https://…/widget.js", MaxLength = 4096, IsSpellCheckEnabled = false };
        var prompt = DialogKit.CreatePrompt(XamlRoot, "从地址导入", box, "支持公开的 HTTPS 脚本或 .fwd 清单。请勿填写账号、密钥或带令牌的链接。", "预览");
        if (await DialogKit.ShowAsync(prompt) != ContentDialogResult.Primary)
        {
            if (!token.IsCancellationRequested) Status.Text = "";
            return;
        }
        token.ThrowIfCancellationRequested();
        var url = box.Text.Trim();
        var text = await WidgetNetwork.DownloadAsync(url, token);
        await ImportAsync(text, url, token);
    });

    private async Task ImportAsync(string text, string origin, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (text.TrimStart() is ['{' or '[', ..])
        {
            var catalog = WidgetFormat.Catalog(text);
            ShowStore(catalog, origin.Length == 0 ? "本地清单" : new Uri(origin).IdnHost);
            return;
        }
        var package = await Task.Run(() => WidgetStore.PreviewAsync(text, origin, token), token);
        var previous = _packages.FirstOrDefault(x => x.Info.Id == package.Info.Id);
        await ConfirmAsync(package, previous, token);
    }

    private async Task ConfirmAsync(WidgetPackage package, WidgetPackage? previous, CancellationToken token, bool bundled = false)
    {
        token.ThrowIfCancellationRequested();
        var info = package.Info;
        if (previous is not null)
        {
            if (previous.Origin == package.Origin && previous.Digest == package.Digest)
            {
                Status.Text = "已安装此版本";
                return;
            }
            WidgetStore.EnsureNewer(previous, package);
        }
        var who = bundled ? "随应用提供" : package.Online ? new Uri(package.Origin).IdnHost : "本地文件";
        var version = previous == null ? info.Version : $"{previous.Info.Version} → {info.Version}";
        var action = previous == null ? "安装" : "更新";
        var details = $"{who}  ·  {version}\n{info.Id}\n{info.Author}\n\n{info.Description[..Math.Min(120, info.Description.Length)]}\n" +
            $"{info.Modules.Length} 个数据源 · {string.Join("、", info.Modules.Take(3).Select(m => m.Title))}\n\n" +
            $"SHA-256   {package.Digest[..16]}…\n运行时组件能联网，并能发送你在组件中填写的内容。请核对来源，勿输入隐私信息。";
        var prompt = DialogKit.CreateConfirm(XamlRoot, action + "组件", details, action, eyebrow: info.Title);
        if (await DialogKit.ShowAsync(prompt) != ContentDialogResult.Primary)
        {
            if (!token.IsCancellationRequested) Status.Text = "";
            return;
        }
        token.ThrowIfCancellationRequested();
        await WidgetStore.SaveAsync(package, previous, token);
        _loaded = false;
        _catalogChanged = true;
        await ReloadAsync(token, info.Id);
        Status.Text = $"已{action}";
    }

    private void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (Current is not { } package) return;
        Start("正在检查原地址…", async token =>
        {
            var update = await Task.Run(() => WidgetStore.CheckUpdateAsync(package, token), token);
            token.ThrowIfCancellationRequested();
            if (update == null) { Status.Text = "已是最新版本"; return; }
            await ConfirmAsync(update, package, token);
        });
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Current is not { } package) return;
        Start("移除组件", async token =>
        {
            var dialog = DialogKit.CreateConfirm(XamlRoot, "移除组件", $"移除“{package.Info.Title}”的本地副本？原文件与收藏不会受影响。", "移除");
            if (await DialogKit.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                if (!token.IsCancellationRequested) Status.Text = "";
                return;
            }
            token.ThrowIfCancellationRequested();
            await WidgetStore.RemoveAsync(package, token);
            _loaded = false;
            _catalogChanged = true;
            // Complete this local association even if the user has just left the page.
            if (_pin.StartsWith(package.Info.Id + "/", StringComparison.Ordinal))
                await App.Services.Database.SetSettingAsync(PinSetting, "", CancellationToken.None);
            await ReloadAsync(token);
            Status.Text = "已移除组件";
        });
    }
}
