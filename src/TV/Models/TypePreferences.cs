namespace TV.Models;

internal sealed record TypePreferences
{
    public const string BuiltIn = "MiSans";
    public const string WindowsDefault = "系统默认";
    public const string Inherit = "跟随正文";
    public const string StorageKey = "ui.typography";
    public bool UseSystem { get; init; }
    internal const double MinScale = 90;
    internal const double MaxScale = 125;
    public double Scale { get; init; } = 100;
    internal static double NormalizeScale(double scale) => double.IsFinite(scale)
        ? Math.Round(Math.Clamp(scale, MinScale, MaxScale), 2, MidpointRounding.AwayFromZero) : 100;
    public string Body { get; init; } = BuiltIn;
    public string Display { get; init; } = Inherit;
    public string Card { get; init; } = Inherit;
    public string Number { get; init; } = Inherit;
    public string Player { get; init; } = Inherit;
    public string Danmaku { get; init; } = Inherit;
    public string Caption { get; init; } = Inherit;

    internal TypePreferences Validated(IReadOnlySet<string> installed)
    {
        string Resolve(string value, string fallback = Inherit) =>
            value is BuiltIn or WindowsDefault || IsFontName(value) && installed.Contains(value) ? value : fallback;

        return this with
        {
            Scale = NormalizeScale(Scale),
            Body = Resolve(Body, BuiltIn), Display = Resolve(Display), Card = Resolve(Card),
            Number = Resolve(Number), Player = Resolve(Player), Danmaku = Resolve(Danmaku), Caption = Resolve(Caption)
        };
    }

    internal static bool IsFontName(string? name) => name is { Length: > 0 and <= 120 } &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) &&
        name.IndexOfAny(['/', '\\', '#', ',', ':', '@', '|']) < 0;
}
