using System.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TV.Controls;

public sealed class AnchoredChoice : DropDownButton
{
    private readonly TextBlock _caption = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _label = new()
    {
        Visibility = Visibility.Collapsed,
        VerticalAlignment = VerticalAlignment.Center,
        FontSize = ThemeResources.GetDouble("FontSizeMeta", 13),
        Opacity = 0.72
    };
    private readonly Border _labelDivider = new()
    {
        Width = 1,
        Height = 14,
        Margin = new Thickness(8, 0, 8, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
        Opacity = 0.28
    };
    private readonly Flyout _menu = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
    private sealed record Row(object Value, string Label)
    {
        public override string ToString() => Label;
    }
    private bool _synchronizing;

    public AnchoredChoice()
    {
        if (ThemeResources.TryGet<Style>("GlassDropDownButtonStyle") is { } dropDownStyle)
            Style = dropDownStyle;

        _caption.FontSize = ThemeResources.GetDouble("FontSizeSecondary", 14);
        _caption.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        var content = new Grid { VerticalAlignment = VerticalAlignment.Center, ColumnDefinitions =
        {
            new ColumnDefinition { Width = GridLength.Auto },
            new ColumnDefinition { Width = GridLength.Auto },
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
        }};
        Grid.SetColumn(_labelDivider, 1);
        Grid.SetColumn(_caption, 2);
        content.Children.Add(_label);
        content.Children.Add(_labelDivider);
        content.Children.Add(_caption);
        Content = content;
        Height = 40;
        MinHeight = 40;
        MinWidth = 148;
        Padding = new Thickness(14, 0, 12, 0);
        if (ThemeResources.TryGet<CornerRadius>("RadiusControl") is { } radius && radius.TopLeft > 0)
            CornerRadius = radius;
        HorizontalContentAlignment = HorizontalAlignment.Left;
        VerticalContentAlignment = VerticalAlignment.Center;
        FontSize = ThemeResources.GetDouble("FontSizeSecondary", 14);
        Flyout = _menu;
        _menu.Opening += (_, _) => BuildMenu();
        _menu.Closed += (_, _) => { if (!_menu.IsOpen) _menu.Content = null; };
        Unloaded += (_, _) => _menu.Hide();
        Loaded += (_, _) => { UpdateDividerBrush(); Synchronize(); };
        ActualThemeChanged += (_, _) => UpdateDividerBrush();
        TV.Views.MotionService.AttachTactile(this, 1.015f, 0.975f, 0f);
    }

    private void UpdateDividerBrush()
    {
        _labelDivider.Background = Foreground;
        _caption.FontSize = ThemeResources.GetDouble("FontSizeSecondary", 15);
        _label.FontSize = ThemeResources.GetDouble("FontSizeMeta", 14);
        if (ThemeResources.TryGet<Microsoft.UI.Xaml.Media.FontFamily>("BodyFontFamily") is { } font)
            _caption.FontFamily = _label.FontFamily = font;
    }

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(AnchoredChoice), new PropertyMetadata(null, OnSourceChanged));
    public static readonly DependencyProperty OptionsProperty = DependencyProperty.Register(nameof(Options), typeof(string), typeof(AnchoredChoice), new PropertyMetadata("", OnSourceChanged));
    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(nameof(SelectedItem), typeof(object), typeof(AnchoredChoice), new PropertyMetadata(null, OnItemChanged));
    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(nameof(SelectedIndex), typeof(int), typeof(AnchoredChoice), new PropertyMetadata(-1, OnIndexChanged));
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string), typeof(AnchoredChoice), new PropertyMetadata("", OnAppearanceChanged));
    public static readonly DependencyProperty ShowHeaderProperty = DependencyProperty.Register(nameof(ShowHeader), typeof(bool), typeof(AnchoredChoice), new PropertyMetadata(true, OnAppearanceChanged));
    public static readonly DependencyProperty DisplayMemberPathProperty = DependencyProperty.Register(nameof(DisplayMemberPath), typeof(string), typeof(AnchoredChoice), new PropertyMetadata("", OnAppearanceChanged));
    public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.Register(nameof(PlaceholderText), typeof(string), typeof(AnchoredChoice), new PropertyMetadata("选择", OnAppearanceChanged));

    public IEnumerable? ItemsSource { get => (IEnumerable?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public string Options { get => (string)GetValue(OptionsProperty); set => SetValue(OptionsProperty, value); }
    public object? SelectedItem { get => GetValue(SelectedItemProperty); set => SetValue(SelectedItemProperty, value); }
    public int SelectedIndex { get => (int)GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }
    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public bool ShowHeader { get => (bool)GetValue(ShowHeaderProperty); set => SetValue(ShowHeaderProperty, value); }
    public string DisplayMemberPath { get => (string)GetValue(DisplayMemberPathProperty); set => SetValue(DisplayMemberPathProperty, value); }
    public string PlaceholderText { get => (string)GetValue(PlaceholderTextProperty); set => SetValue(PlaceholderTextProperty, value); }
    public event EventHandler? SelectionChanged;

    // A short default list keeps scene pickers compact without hiding installed fonts from search.
    internal IReadOnlySet<string>? PinnedChoices { get; set; }
    internal string? SearchPrompt { get; set; }

    private static void OnSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((AnchoredChoice)sender).Synchronize();

    private static void OnItemChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var choice = (AnchoredChoice)sender;
        if (!choice._synchronizing) choice.Synchronize(useIndex: false);
        choice.SelectionChanged?.Invoke(choice, EventArgs.Empty);
    }

    private static void OnIndexChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((AnchoredChoice)sender).Synchronize(useIndex: true);

    private static void OnAppearanceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((AnchoredChoice)sender).UpdateCaption();

    private object[] Values() => ItemsSource?.Cast<object>().ToArray() ?? Options.Split('|', StringSplitOptions.RemoveEmptyEntries);

    private void Synchronize(bool? useIndex = null)
    {
        if (_synchronizing) return;
        _synchronizing = true;
        try
        {
            var values = Values();
            if (useIndex == true || useIndex is null && SelectedItem is null)
                SelectedItem = SelectedIndex >= 0 && SelectedIndex < values.Length ? values[SelectedIndex] : null;
            else
                SelectedIndex = Array.IndexOf(values, SelectedItem);
            UpdateCaption();
        }
        finally { _synchronizing = false; }
    }

    private string TextFor(object? item) => item is null ? PlaceholderText
        : (DisplayMemberPath.Length > 0 ? item.GetType().GetProperty(DisplayMemberPath)?.GetValue(item)?.ToString() : null)
            ?? item.ToString() ?? PlaceholderText;

    private void UpdateCaption()
    {
        _caption.Text = TextFor(SelectedItem);
        _label.Text = Header;
        var showPrefix = ShowHeader && Header.Length > 0;
        _label.Visibility = showPrefix ? Visibility.Visible : Visibility.Collapsed;
        _labelDivider.Visibility = showPrefix ? Visibility.Visible : Visibility.Collapsed;
        var announced = Header.Length > 0 ? Header : _caption.Text;
        AutomationProperties.SetName(this, announced);
        AutomationProperties.SetItemStatus(this, SelectedItem is null ? "" : _caption.Text);
    }

    private void BuildMenu()
    {
        var all = Values().Select(value => new Row(value, TextFor(value))).ToArray();
        var height = XamlRoot?.Size.Height ?? 720;
        var width = XamlRoot?.Size.Width ?? 720;
        var initial = PinnedChoices is { } pinned
            ? all.Where(row => pinned.Contains(row.Label) || Equals(row.Value, SelectedItem)).ToArray()
            : all;
        var searchable = all.Length >= 10 || initial.Length != all.Length;
        var list = new ListView
        {
            MaxHeight = Math.Clamp(height * .58, 118, 430),
            MinHeight = 0,
            IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.Single,
            ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection(),
            SingleSelectionFollowsFocus = true,
            ItemsSource = initial
        };
        if (searchable)
            list.Height = Math.Min(list.MaxHeight, Math.Max(120, initial.Length * 40));
        AutomationProperties.SetName(list, string.IsNullOrWhiteSpace(Header) ? PlaceholderText : Header);
        var hint = new TextBlock { Text = all.Length == 0 ? "暂无选项" : "没有匹配项",
            FontSize = 16, Margin = new Thickness(12), Visibility = all.Length > 0 ? Visibility.Collapsed : Visibility.Visible };
        var panel = new StackPanel
        {
            Width = Math.Max(140, Math.Min(width - 72, Math.Clamp(ActualWidth - 32, searchable ? 310 : 200, 404))),
            Spacing = 8
        };
        void Select(Row choice)
        {
            // The source may have been switched or removed while the list was open.
            if (Array.IndexOf(Values(), choice.Value) >= 0) SelectedItem = choice.Value;
            _menu.Hide();
        }
        list.ItemClick += (_, args) => { if (args.ClickedItem is Row choice) Select(choice); };
        if (searchable)
        {
            var search = new TextBox { PlaceholderText = SearchPrompt ?? "搜索" + Header };
            AutomationProperties.SetName(search, search.PlaceholderText);
            search.TextChanged += (_, _) =>
            {
                var term = search.Text.Trim();
                var results = term.Length == 0 ? initial : all.Where(row => row.Label.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
                list.ItemsSource = results;
                list.SelectedItem = results.FirstOrDefault(row => Equals(row.Value, SelectedItem));
                hint.Visibility = results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (results.Length != 0) list.ScrollIntoView(results[0]);
            };
            search.KeyDown += (_, args) =>
            {
                if (list.Items.FirstOrDefault() is not Row first) return;
                if (args.Key == Windows.System.VirtualKey.Enter)
                {
                    args.Handled = true;
                    Select(first);
                }
                else if (args.Key == Windows.System.VirtualKey.Down)
                {
                    args.Handled = true;
                    list.SelectedItem = first;
                    list.Focus(FocusState.Keyboard);
                }
            };
            panel.Children.Add(search);
        }
        var resultsHost = new Grid();
        hint.VerticalAlignment = VerticalAlignment.Top;
        hint.IsHitTestVisible = false;
        resultsHost.Children.Add(list);
        resultsHost.Children.Add(hint);
        panel.Children.Add(resultsHost);
        list.Loaded += (_, _) =>
        {
            if (initial.FirstOrDefault(row => Equals(row.Value, SelectedItem)) is { } active)
            {
                list.SelectedItem = active;
                list.ScrollIntoView(active);
            }
        };
        _menu.Content = panel;
    }
}
