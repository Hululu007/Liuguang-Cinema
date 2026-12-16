using TV.Services.Persistence;

namespace TV.Services.Playback;

internal static class PlaybackFeatures
{
    internal const string HardwareKey = "playback.hardware";
    internal const string NativeAdvancedColorKey = "playback.nativeAdvancedColor";
    internal const string ColorRestorationKey = "playback.colorRestoration";
    internal const string ClarityEnhancementKey = "playback.clarityEnhancement";
    internal const string SmartPrefetchKey = "playback.smartPrefetch";
    internal const string AdaptiveQualityKey = "playback.adaptiveQuality";

    internal const bool ColorRestorationAvailable = true;

    internal static bool DefaultValue(string key) => key != ClarityEnhancementKey;

    internal static bool IsEnabled(DatabaseService database, string key) =>
        database.TryGetCachedSetting(key) is { } value
            ? !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
            : DefaultValue(key);

    internal static async Task<bool> IsEnabledAsync(DatabaseService database, string key, CancellationToken token) =>
        await database.GetSettingAsync(key, token).ConfigureAwait(false) is { } value
            ? !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
            : DefaultValue(key);
}
