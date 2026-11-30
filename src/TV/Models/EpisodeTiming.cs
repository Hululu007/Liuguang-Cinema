using System.Globalization;

namespace TV.Models;

public sealed record EpisodeTiming(long IntroEndMs = 0, long OutroStartMs = 0)
{
    private const int MaxMinutes = 360;

    internal static string FormatMinutesSeconds(long milliseconds)
    {
        var totalSeconds = milliseconds / 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds / 60:00}:{totalSeconds % 60:00}");
    }

    internal static bool TryParseMinutesSeconds(string text, out int totalSeconds)
    {
        totalSeconds = 0;
        var time = text.AsSpan().Trim();
        var separator = time.IndexOf(':');
        if (separator <= 0 || time.Length - separator != 3 ||
            !int.TryParse(time[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            !int.TryParse(time[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            minutes > MaxMinutes || seconds >= 60 || (minutes == MaxMinutes && seconds != 0)) return false;
        totalSeconds = minutes * 60 + seconds;
        return true;
    }

    public static EpisodeTiming Normalize(EpisodeTiming? value)
    {
        if (value is null) return new();
        var intro = Math.Clamp(value.IntroEndMs, 0, MaxMinutes * 60 * 1000L);
        var outro = Math.Clamp(value.OutroStartMs, 0, MaxMinutes * 60 * 1000L);
        return new EpisodeTiming(intro, outro > intro ? outro : 0);
    }
}
