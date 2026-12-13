using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace TV.Controls;

/// <summary>
/// Unified Shiro-Ma-Glass dialog styling, theming, header typography, and multi-DPI responsive sizing helper.
/// Guarantees every modal dialog across the app matches the active theme, never overflows narrow/high-DPI viewports,
/// and shares consistent typography and button geometry.
/// </summary>
public static class DialogKit
{
    private static readonly SemaphoreSlim ShowGate = new(1, 1);
    private static int _activeDialogs;
    internal static bool HasActiveDialog => Volatile.Read(ref _activeDialogs) > 0;

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await ShowGate.WaitAsync();
        Interlocked.Increment(ref _activeDialogs);
        try { return await dialog.ShowAsync(); }
        finally
        {
            Interlocked.Decrement(ref _activeDialogs);
            ShowGate.Release();
        }
    }

    public static double ComputeWidthForViewport(double viewportWidth, double preferred = 440, double min = 300, double max = 560)
    {
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0)
            return Math.Clamp(preferred, min, max);

        var maxAllowed = Math.Max(260, viewportWidth - 72);
        var effectiveMax = Math.Min(max, maxAllowed);
        var effectiveMin = Math.Min(min, effectiveMax);
        return Math.Clamp(preferred, effectiveMin, effectiveMax);
    }

    public static double ComputeResponsiveWidth(XamlRoot? xamlRoot, double preferred = 440, double min = 300, double max = 560) =>
        ComputeWidthForViewport(xamlRoot?.Size.Width ?? 0, preferred, min, max);

    public static double ComputeHeightForViewport(double viewportHeight, double preferred = 400, double min = 220, double max = 520)
    {
        if (double.IsNaN(viewportHeight) || double.IsInfinity(viewportHeight) || viewportHeight <= 0)
            return Math.Clamp(preferred, min, max);

        var maxAllowed = Math.Max(180, viewportHeight - 240);
        var effectiveMax = Math.Min(max, maxAllowed);
        var effectiveMin = Math.Min(min, effectiveMax);
        return Math.Clamp(preferred, effectiveMin, effectiveMax);
    }

    public static double ComputeResponsiveHeight(double viewportHeight, double preferred = 400, double min = 220, double max = 520) =>
        ComputeHeightForViewport(viewportHeight, preferred, min, max);

    public static ElementTheme ResolveTheme(XamlRoot? xamlRoot, ElementTheme? explicitTheme = null)
    {
        if (explicitTheme is { } theme && theme != ElementTheme.Default) return theme;
        return xamlRoot?.Content is FrameworkElement fe ? fe.ActualTheme : ElementTheme.Default;
    }

    public static UIElement BuildHeader(string title, string? eyebrow = null, string? subtitle = null)
    {
        var stack = new StackPanel { Spacing = 3 };
        if (!string.IsNullOrWhiteSpace(eyebrow))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            var dot = new Ellipse { Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Center };
            if (TryGetResource<Brush>("VermilionBrush", out var accent)) dot.Fill = accent;
            var eyebrowBlock = new TextBlock { Text = eyebrow, VerticalAlignment = VerticalAlignment.Center };
            if (TryGetResource<Style>("EyebrowText", out var eyebrowStyle)) eyebrowBlock.Style = eyebrowStyle;
            row.Children.Add(dot);
            row.Children.Add(eyebrowBlock);
            stack.Children.Add(row);
        }

        var titleBlock = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        if (TryGetResource<Style>("SectionTitleText", out var titleStyle)) titleBlock.Style = titleStyle;
        stack.Children.Add(titleBlock);

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var subBlock = new TextBlock { Text = subtitle, TextWrapping = TextWrapping.Wrap };
            if (TryGetResource<Style>("MetaText", out var metaStyle)) subBlock.Style = metaStyle;
            stack.Children.Add(subBlock);
        }

        return stack;
    }

    public static ContentDialog Configure(
        ContentDialog dialog,
        XamlRoot? xamlRoot,
        ElementTheme? theme = null,
        double maxWidth = 540,
        bool destructivePrimary = false)
    {
        if (xamlRoot is not null) dialog.XamlRoot = xamlRoot;
        dialog.RequestedTheme = ResolveTheme(dialog.XamlRoot ?? xamlRoot, theme);
        dialog.CornerRadius = new CornerRadius(16);
        // Set ContentDialogMaxWidth resource instead of ContentDialog.MaxWidth so the full-viewport scrim stays centered.
        dialog.Resources["ContentDialogMaxWidth"] = ComputeResponsiveWidth(dialog.XamlRoot ?? xamlRoot, maxWidth, min: 300, max: maxWidth);

        if (TryGetResource<Style>("DialogPrimaryButtonStyle", out var primaryStyle))
            dialog.PrimaryButtonStyle = primaryStyle;
        if (TryGetResource<Style>("DialogSecondaryButtonStyle", out var secondaryStyle))
        {
            dialog.SecondaryButtonStyle = secondaryStyle;
            dialog.CloseButtonStyle = secondaryStyle;
        }
        if (destructivePrimary && TryGetResource<Style>("DialogDangerButtonStyle", out var dangerStyle))
            dialog.PrimaryButtonStyle = dangerStyle;

        // Align WinUI ContentDialog's DefaultButton AccentButtonStyle with Shiro Ink/Paper high-contrast palette
        // while keeping native system HighContrast colors untouched when HighContrast is active.
        if (!ThemeResources.IsHighContrast)
        {
            var isLight = dialog.RequestedTheme == ElementTheme.Light;
            var fill = new SolidColorBrush(isLight ? Windows.UI.Color.FromArgb(255, 35, 37, 43) : Windows.UI.Color.FromArgb(255, 244, 243, 238));
            var hover = new SolidColorBrush(isLight ? Windows.UI.Color.FromArgb(255, 53, 56, 66) : Windows.UI.Color.FromArgb(255, 255, 255, 255));
            var pressed = new SolidColorBrush(isLight ? Windows.UI.Color.FromArgb(255, 22, 23, 27) : Windows.UI.Color.FromArgb(255, 219, 217, 210));
            var ink = new SolidColorBrush(isLight ? Windows.UI.Color.FromArgb(255, 250, 248, 244) : Windows.UI.Color.FromArgb(255, 13, 13, 16));
            dialog.Resources["AccentButtonBackground"] = fill;
            dialog.Resources["AccentButtonBackgroundPointerOver"] = hover;
            dialog.Resources["AccentButtonBackgroundPressed"] = pressed;
            dialog.Resources["AccentButtonForeground"] = ink;
            dialog.Resources["AccentButtonForegroundPointerOver"] = ink;
            dialog.Resources["AccentButtonForegroundPressed"] = ink;
            dialog.Resources["AccentButtonBorderBrush"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            dialog.Resources["AccentButtonBorderBrushPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            dialog.Resources["AccentButtonBorderBrushPressed"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        return dialog;
    }

    public static ContentDialog CreateConfirm(
        XamlRoot xamlRoot,
        string title,
        string message,
        string primaryText,
        string closeText = "取消",
        string? eyebrow = null,
        ElementTheme? theme = null,
        bool defaultPrimary = false)
    {
        var width = ComputeResponsiveWidth(xamlRoot, preferred: 400, min: 280, max: 460);
        var body = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = width,
            LineHeight = 22
        };
        if (TryGetResource<Style>("BodyText", out var bodyStyle)) body.Style = bodyStyle;

        var dialog = new ContentDialog
        {
            Title = eyebrow is { Length: > 0 } ? BuildHeader(title, eyebrow) : title,
            Content = body,
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = defaultPrimary ? ContentDialogButton.Primary : ContentDialogButton.Close
        };
        return Configure(dialog, xamlRoot, theme, maxWidth: 480, destructivePrimary: !defaultPrimary);
    }

    public static ContentDialog CreatePrompt(
        XamlRoot xamlRoot,
        string title,
        UIElement input,
        string? hint,
        string primaryText,
        string closeText = "取消",
        string? eyebrow = null,
        ElementTheme? theme = null,
        bool primaryEnabled = true)
    {
        var width = ComputeResponsiveWidth(xamlRoot, preferred: 400, min: 280, max: 480);
        var panel = new StackPanel { Spacing = 10, MinWidth = Math.Min(320, width), MaxWidth = width };
        panel.Children.Add(input);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            var hintBlock = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
            if (TryGetResource<Style>("MetaText", out var metaStyle)) hintBlock.Style = metaStyle;
            panel.Children.Add(hintBlock);
        }

        var dialog = new ContentDialog
        {
            Title = eyebrow is { Length: > 0 } ? BuildHeader(title, eyebrow) : title,
            Content = panel,
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            IsPrimaryButtonEnabled = primaryEnabled,
            DefaultButton = ContentDialogButton.Primary
        };
        return Configure(dialog, xamlRoot, theme, maxWidth: 500);
    }

    private static bool TryGetResource<T>(string key, out T value) where T : class
    {
        if (Application.Current?.Resources is { } res && res.TryGetValue(key, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }
        value = null!;
        return false;
    }
}
