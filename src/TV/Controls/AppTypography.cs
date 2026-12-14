using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;
using TV.Models;
using TV.Services;

namespace TV.Controls;

internal static class AppTypography
{
    private const string MiSans = "ms-appx:///Assets/Fonts/MiSansVF.ttf#MiSans VF";
    private static readonly SemaphoreSlim WriteLock = new(1, 1);
    private static readonly Lazy<Task<HashSet<string>>> Available = new(() => Task.Run(ReadSystemFamilies));
    private static int _revision;
    private static readonly (string Name, double Size, double Height)[] Sizes =
    [
        ("Hero", 36, 48), ("PageTitle", 30, 40), ("Section", 20, 28), ("CardTitle", 17, 24),
        ("Body", 16, 24), ("Secondary", 15, 22), ("Meta", 14, 20)
    ];

    internal static TypePreferences Current { get; private set; } = new();
    internal static double Scale => Current.Scale / 100d;
    internal static event EventHandler? Changed;
    internal static Task<HashSet<string>> SystemFonts => Available.Value;

    private static HashSet<string> ReadSystemFamilies()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var name in SkiaSharp.SKFontManager.Default.FontFamilies)
                if (TypePreferences.IsFontName(name)) names.Add(name);
        }
        catch (Exception ex) { Diagnostics.Log("枚举本机字体失败 " + ex.GetType().Name); }
        return names;
    }

    internal static async Task RestoreAsync(FrameworkElement root)
    {
        var revision = _revision;
        try
        {
            var text = await App.Services.Database.GetSettingAsync(TypePreferences.StorageKey);
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4096)
            {
                if (revision == _revision) Apply(root, new TypePreferences());
                return;
            }
            var stored = JsonSerializer.Deserialize<TypePreferences>(text) ?? new TypePreferences();
            var value = stored.Validated(await SystemFonts);
            if (revision == _revision) Apply(root, value);
        }
        catch (Exception ex)
        {
            if (revision == _revision) Apply(root, new TypePreferences());
            Diagnostics.Log("恢复字体偏好失败 " + ex.GetType().Name);
        }
    }

    internal static async Task SaveAsync(FrameworkElement root, TypePreferences preferences)
    {
        var revision = ++_revision;
        var value = preferences.Validated(await SystemFonts);
        if (revision != _revision) return;
        Apply(root, value);
        await WriteLock.WaitAsync();
        try
        {
            if (revision == _revision)
                await App.Services.Database.SetSettingAsync(TypePreferences.StorageKey, JsonSerializer.Serialize(value));
        }
        finally { WriteLock.Release(); }
    }

    private static void Apply(FrameworkElement root, TypePreferences value)
    {
        if (Current == value) return;
        Current = value;
        var resources = Application.Current.Resources;
        FontFamily Family(string name)
        {
            var effective = name == TypePreferences.Inherit ? value.Body : name;
            if (value.UseSystem || effective == TypePreferences.WindowsDefault) return FontFamily.XamlAutoFontFamily;
            return new FontFamily(effective == TypePreferences.BuiltIn ? MiSans : effective);
        }
        var body = Family(value.Body);
        resources["BodyFontFamily"] = body;
        resources["ContentControlThemeFontFamily"] = body;
        resources["DisplayFontFamily"] = Family(value.Display);
        resources["CardFontFamily"] = Family(value.Card);
        resources["MonoFontFamily"] = Family(value.Number);
        resources["PlayerFontFamily"] = Family(value.Player);
        resources["DanmakuFontFamily"] = Family(value.Danmaku);
        resources["CaptionFontFamily"] = Family(value.Caption);
        double Scaled(double size) => Math.Round(size * Scale, 3);
        foreach (var (name, size, height) in Sizes)
        {
            resources["FontSize" + name] = Scaled(size);
            resources["LineHeight" + name] = Scaled(height);
        }
        for (int size = 14; size <= 42; size++) resources["TypeSize" + size] = Scaled(size);
        resources["ControlContentThemeFontSize"] = Scaled(16);
        // Re-evaluate ThemeResource expressions in existing and cached pages without rebuilding the navigation stack.
        RefreshResources(root);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    // A child that pins its own theme, e.g. the player, doesn't inherit the
    // root's theme change. Refresh it separately when live typography changes.
    internal static void RefreshResources(FrameworkElement root)
    {
        var preference = root.RequestedTheme;
        root.RequestedTheme = root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        root.RequestedTheme = preference;
    }
}
