using TV.Services.Persistence;

namespace TV.Services.Playback;

internal static class PlaybackFeatures
{
    internal const string NativeAdvancedColorKey = "playback.nativeAdvancedColor";
    internal const string ColorRestorationKey = "playback.colorRestoration";
    internal const string ClarityEnhancementKey = "playback.clarityEnhancement";
    internal const string SmartPrefetchKey = "playback.smartPrefetch";
    internal const string AdaptiveQualityKey = "playback.adaptiveQuality";

    internal const bool ColorRestorationAvailable = false;

    internal static bool DefaultValue(string key) => key is not (ColorRestorationKey or ClarityEnhancementKey);

    internal static bool IsEnabled(DatabaseService database, string key)
    {
        if (key == ColorRestorationKey && !ColorRestorationAvailable) return false;
        return database.TryGetCachedSetting(key) is { } value
            ? !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
            : DefaultValue(key);
    }

    internal static async Task<bool> IsEnabledAsync(DatabaseService database, string key, CancellationToken token)
    {
        if (key == ColorRestorationKey && !ColorRestorationAvailable) return false;
        return await database.GetSettingAsync(key, token).ConfigureAwait(false) is { } value
            ? !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
            : DefaultValue(key);
    }
}
