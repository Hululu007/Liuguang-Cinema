using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TV.Controls;
using TV.Models;
using TV.ViewModels;
using TV.Services;

namespace TV.Views;

public sealed partial class SettingsPage
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scaleDebounce;
    private bool _syncingScale;
    private bool _appearanceReady;
    private bool _populating;
    private int _appearanceRevision;

    public sealed record Palette(string Label, Brush Surface, Brush Ink, Brush Accent, Brush Selection, Brush Positive)
    {
        public override string ToString() => Label;
    }

    private static Palette Sample(string name, uint background, uint ink, uint accent, uint selection, uint positive)
    {
        static SolidColorBrush Brush(uint hex) => new(Windows.UI.Color.FromArgb(255, (byte)(hex >> 16), (byte)(hex >> 8), (byte)hex));
        return new(name, Brush(background), Brush(ink), Brush(accent), Brush(selection), Brush(positive));
    }

    private AnchoredChoice[] TypefaceSelectors => [BodyChoice, DisplayChoice, CardChoice, NumberChoice, PlayerChoice, DanmakuChoice, CaptionChoice];

    private async void PrepareAppearance()
    {
        if (!IsLoaded || DataContext is not SettingsViewModel vm || AppearancePane.Visibility != Visibility.Visible) return;
        var revision = ++_appearanceRevision;
        var fonts = await AppTypography.SystemFonts;
        if (!IsLoaded || revision != _appearanceRevision || !ReferenceEquals(vm, DataContext)) return;
        _populating = true;
        try
        {
            if (!_appearanceReady)
            {
                PaletteChoices.ItemsSource = new[]
                {
                    Sample("深色", 0x101218, 0xF4F3EE, 0xE8503E, 0x64646F, 0x474751),
                    Sample("浅色", 0xF2F4F6, 0x1F2024, 0xC93A2B, 0xCCD1D6, 0xA1A6AD),
                    Sample("跟随系统", 0xD8E3F0, 0x222632, 0xFDFEFF, 0x8099B1, 0x252F40),
                    Sample("晴夏 · 浅色", 0xF5F8FF, 0x1B2843, 0xD32641, 0x255BD8, 0x006F55),
                    Sample("夏夜 · 深色", 0x0C1322, 0xF1F5FF, 0xFF5971, 0x91B8FF, 0x54E4B8)
                };
                TypeScale.Minimum = ScaleValue.Minimum = TypePreferences.MinScale;
                TypeScale.Maximum = ScaleValue.Maximum = TypePreferences.MaxScale;
                string[] faces = [TypePreferences.BuiltIn, TypePreferences.WindowsDefault,
                    .. fonts.Where(n => n is not (TypePreferences.BuiltIn or TypePreferences.Inherit or TypePreferences.WindowsDefault))
                        .Order(StringComparer.CurrentCultureIgnoreCase)];
                string[] other = [TypePreferences.Inherit, .. faces];
                var common = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    TypePreferences.Inherit, TypePreferences.BuiltIn, TypePreferences.WindowsDefault,
                    "等线", "微软雅黑", "Microsoft YaHei", "DengXian", "楷体", "KaiTi", "Segoe UI", "Consolas"
                };
                foreach (var selector in TypefaceSelectors)
                {
                    selector.PinnedChoices = common;
                    selector.SearchPrompt = "搜索本机字体";
                    selector.ItemsSource = selector == BodyChoice ? faces : other;
                }
                _appearanceReady = true;
            }
            PaletteChoices.SelectedIndex = vm.ThemeIndex;
            SetValues(AppTypography.Current);
            LayoutPalettes();
        }
        catch (Exception ex) { Diagnostics.Log("字体列表加载失败 " + ex.GetType().Name); }
        finally { _populating = false; }
    }

    private void SetValues(TypePreferences value)
    {
        UseSystemFont.IsOn = value.UseSystem;
        SetScale(value.Scale);
        BodyChoice.SelectedItem = value.Body;
        DisplayChoice.SelectedItem = value.Display;
        CardChoice.SelectedItem = value.Card;
        NumberChoice.SelectedItem = value.Number;
        PlayerChoice.SelectedItem = value.Player;
        DanmakuChoice.SelectedItem = value.Danmaku;
        CaptionChoice.SelectedItem = value.Caption;
        SetTypefaceEnabled();
    }

    private void SetTypefaceEnabled()
    {
        ShowTypefaces.IsEnabled = !UseSystemFont.IsOn;
        foreach (var selector in TypefaceSelectors) selector.IsEnabled = !UseSystemFont.IsOn;
        if (UseSystemFont.IsOn) ShowSceneFonts(false);
    }

    private void ShowSceneFonts(bool expanded)
    {
        FontGrid.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        FaceChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShowTypefaces, expanded ? "收起分场景字体" : "展开分场景字体");
    }

    private void OnShowTypefaces(object sender, RoutedEventArgs e) => ShowSceneFonts(FontGrid.Visibility != Visibility.Visible);

    private void SetScale(double scale)
    {
        _syncingScale = true;
        try
        {
            scale = TypePreferences.NormalizeScale(scale);
            TypeScale.Value = scale;
            ScaleValue.Value = scale;
            ScalePreview.FontSize = 16 * scale / 100;
        }
        finally { _syncingScale = false; }
    }

    private void OnScaleSlid(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncingScale || !_appearanceReady || _populating || !IsLoaded) return;
        SetScale(e.NewValue);
        // The label previews every pointer position. Commit once when the pointer settles.
        if (_scaleDebounce is null)
        {
            _scaleDebounce = DispatcherQueue.CreateTimer();
            _scaleDebounce.Interval = TimeSpan.FromMilliseconds(165);
            _scaleDebounce.IsRepeating = false;
            _scaleDebounce.Tick += (_, _) => SaveAppearance();
        }
        _scaleDebounce.Stop();
        _scaleDebounce.Start();
    }

    private void FlushTypeScale()
    {
        if (_scaleDebounce?.IsRunning == true) SaveAppearance(flush: true);
    }

    private void OnScaleTyped(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_syncingScale || !_appearanceReady || _populating || !IsLoaded) return;
        SetScale(double.IsFinite(e.NewValue) ? e.NewValue : TypeScale.Value);
        SaveAppearance();
    }

    private void OnPaletteReady(object sender, RoutedEventArgs e) => LayoutPalettes();
    private void OnPaletteSize(object sender, SizeChangedEventArgs e) => LayoutPalettes();
    private void LayoutPalettes()
    {
        var width = PaletteChoices.ActualWidth;
        if (width < 1 || PaletteChoices.ItemsPanelRoot is not ItemsWrapGrid cells) return;
        var columns = width >= 620 * AppTypography.Scale ? 5 : width >= 410 ? 3 : 2;
        cells.ItemWidth = Math.Max(90, Math.Floor((width - 6) / columns));
        cells.ItemHeight = Math.Round(114 + AppTypography.Scale * 22);
    }

    private void OnAppearanceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.ThemeIndex) || !_appearanceReady || _populating ||
            !IsLoaded || !ReferenceEquals(DataContext, sender) || sender is not SettingsViewModel vm ||
            PaletteChoices.SelectedIndex == vm.ThemeIndex) return;
        _populating = true;
        try { PaletteChoices.SelectedIndex = vm.ThemeIndex; }
        finally { _populating = false; }
    }

    private void OnPalettePicked(object sender, SelectionChangedEventArgs e)
    {
        if (_populating || !_appearanceReady || !IsLoaded) return;
        if (PaletteChoices.SelectedIndex is >= 0 and <= 4) ViewModel.ThemeIndex = PaletteChoices.SelectedIndex;
        else PaletteChoices.SelectedIndex = ViewModel.ThemeIndex;
    }

    private void OnFontGridSize(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 560 * AppTypography.Scale;
        var rows = compact ? 6 : 3;
        if (FontGrid.RowDefinitions.Count == rows) return;
        FontGrid.RowDefinitions.Clear();
        for (int i = 0; i < rows; i++) FontGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < FontGrid.Children.Count; i++)
        {
            var selector = (FrameworkElement)FontGrid.Children[i];
            Grid.SetColumn(selector, compact ? 0 : i % 2);
            Grid.SetColumnSpan(selector, compact ? 2 : 1);
            Grid.SetRow(selector, compact ? i : i / 2);
        }
    }

    private void OnSystemFontToggled(object sender, RoutedEventArgs e)
    {
        if (_populating || !_appearanceReady) return;
        SetTypefaceEnabled();
        SaveAppearance();
    }

    private void OnTypePicked(object? sender, EventArgs e) => SaveAppearance();

    private async void SaveAppearance(bool flush = false)
    {
        _scaleDebounce?.Stop();
        if (!_appearanceReady || _populating || (!IsLoaded && !flush) || App.Window.Content is not FrameworkElement root) return;
        static string Chosen(AnchoredChoice selector) => selector.SelectedItem as string ?? TypePreferences.Inherit;
        var settings = new TypePreferences
        {
            Scale = TypePreferences.NormalizeScale(TypeScale.Value), UseSystem = UseSystemFont.IsOn,
            Body = Chosen(BodyChoice), Display = Chosen(DisplayChoice), Card = Chosen(CardChoice),
            Number = Chosen(NumberChoice), Player = Chosen(PlayerChoice), Danmaku = Chosen(DanmakuChoice), Caption = Chosen(CaptionChoice)
        };
        try
        {
            if (settings != AppTypography.Current) await AppTypography.SaveAsync(root, settings);
            if (IsLoaded)
            {
                ArrangeSettings(ActualWidth, ActualHeight);
                LayoutPalettes();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("保存字体设置失败 " + ex.GetType().Name);
            if (IsLoaded) ViewModel.StatusMessage = "字体偏好未保存";
        }
    }

    private void OnResetType(object sender, RoutedEventArgs e)
    {
        if (!_appearanceReady) return;
        _populating = true;
        try { SetValues(new TypePreferences()); }
        finally { _populating = false; }
        SaveAppearance();
    }
}
