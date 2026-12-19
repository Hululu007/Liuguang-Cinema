using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace TV.Controls;

/// <summary>
/// Centralized theme-aware resource lookup helpers shared across windows and custom controls.
/// </summary>
public static class ThemeResources
{
    private static readonly AccessibilitySettings Accessibility = new();

    public static bool IsHighContrast => Accessibility.HighContrast;

    private static ResourceDictionary? _summer;
    internal static bool IsSummer => _summer is not null;
    internal static void Apply(FrameworkElement root, int choice,bool summerWhenFollowing=false)
    {
        var next = choice switch { 1 or 3 => ElementTheme.Light, 2 => ElementTheme.Default, _ => ElementTheme.Dark };
        var paired = choice is 3 or 4 || choice==2 && summerWhenFollowing;
        if ((_summer is not null) != paired)
        {
            var merged = Application.Current.Resources.MergedDictionaries;
            var palette = paired ? new ResourceDictionary { Source = new Uri("ms-appx:///Styles/Summer.xaml") } : null;
            // A palette can change without changing ActualTheme. Invalidate cached ThemeResources in that case.
            if (next == root.ActualTheme || next == ElementTheme.Default)
                root.RequestedTheme = root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
            if (_summer is not null) merged.Remove(_summer);
            if (palette is not null) merged.Add(palette);
            _summer = palette;
        }
        root.RequestedTheme = next;
    }

    public static Brush? ResolveThemeBrush(FrameworkElement scope, string key)
    {
        var themeKey = Accessibility.HighContrast
            ? "HighContrast"
            : scope.ActualTheme == ElementTheme.Light ? "Light" : "Default";
        foreach (var dict in Application.Current.Resources.MergedDictionaries.Reverse())
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themed) &&
                themed is ResourceDictionary rd &&
                rd.TryGetValue(key, out var raw) &&
                raw is Brush brush)
                return brush;
        }
        return Application.Current.Resources.TryGetValue(key, out var fallback) ? fallback as Brush : null;
    }

    public static double GetDouble(string key, double fallback) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is double number
            ? number
            : fallback;

    public static T? TryGet<T>(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is T typed
            ? typed
            : default;
}
