using System.Globalization;
using System.Text;

namespace TV.Models;

public readonly record struct EpisodeTimingOutroInput(bool IsPercent, int Seconds, double Percent);

public sealed partial record EpisodeTiming(long IntroEndMs = 0, long OutroStartMs = 0)
{
    private const int MaxMinutes = 360;
    private const int MaxTotalSeconds = MaxMinutes * 60;

    public long IntroPreserveMs { get; init; }
    public long OutroBonusMs { get; init; }
    public bool PreserveIntroBonus { get; init; }
    public bool PreserveOutroBonus { get; init; }
    // Default true preserves 100% lossless backward compatibility with previously persisted JSON records.
    public bool SkipIntroEnabled { get; init; } = true;
    public bool SkipOutroEnabled { get; init; } = true;
    /// <summary>
    /// When &gt; 0 (0..100), dynamically resolves outro start position per episode duration so multi-episode
    /// series with varying runtimes skip the outro accurately without re-configuring every episode.
    /// </summary>
    public double OutroStartPercent { get; init; }

    internal long ResolveOutroStartMs(long durationMs)
    {
        if (!SkipOutroEnabled) return 0;
        var mark=OutroStartPercent>0 && durationMs>0 ? OutroFromPercent(OutroStartPercent,durationMs)
            : TailMs>0 ? durationMs-TailMs : OutroStartMs;
        if (durationMs>0 && (mark>=durationMs || PreserveOutroBonus && OutroBonusMs>0 && mark>=durationMs-OutroBonusMs))
            return 0;
        var intro=SkipIntroEnabled && IntroEndMs>1000 && IntroEndMs<durationMs-1000 ? IntroEndMs : 0;
        return mark>=intro+1000 ? mark : 0;
    }

    internal string FormatOutroInput() => OutroStartPercent > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{OutroStartPercent:0.##}%")
        : FormatMinutesSeconds(TailMs>0 ? TailMs : OutroStartMs);

    internal static string FormatMinutesSeconds(long milliseconds)
    {
        var totalSeconds = Math.Max(0, milliseconds) / 1000;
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

    /// <summary>
    /// Deterministic forgiving time parser &amp; normalizer for user inputs:
    /// accepts "1:5" -&gt; "01:05", "90" -&gt; "01:30", "01:60" -&gt; "02:00", "1:02:30" -&gt; "62:30",
    /// and full-width digits/colons. Empty input returns false with error=null so blur handlers restore defaults.
    /// </summary>
    internal static bool TryNormalizeTimeInput(string? raw, out int totalSeconds, out string formatted, out string? error)
    {
        totalSeconds = 0;
        formatted = "00:00";
        error = null;
        var text = NormalizeWidth(raw);
        if (text.Length == 0) return false;

        if (text.Contains('-', StringComparison.Ordinal))
        {
            error = "时间不能为负数，请输入如 01:30 或 90（秒）。";
            return false;
        }

        var parts = text.Split(':');
        long computed;
        if (parts.Length == 1)
        {
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out computed))
            {
                error = "格式无效：请输入分:秒（如 01:30）或秒数（如 90）。";
                return false;
            }
        }
        else if (parts.Length == 2)
        {
            if (parts[0].Length == 0 || parts[1].Length == 0 ||
                !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var mins) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var secs))
            {
                error = "格式无效：请输入分:秒，例如 01:30 或 1:5。";
                return false;
            }
            computed = mins * 60 + secs;
        }
        else if (parts.Length == 3)
        {
            if (parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0 ||
                !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mins) ||
                !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var secs))
            {
                error = "格式无效：请输入时:分:秒（如 1:02:30）或分:秒（如 01:30）。";
                return false;
            }
            computed = hours * 3600 + mins * 60 + secs;
        }
        else
        {
            error = "格式无效：请输入分:秒（如 01:30）、秒数（如 90）或时:分:秒（如 1:02:30）。";
            return false;
        }

        if (computed < 0 || computed > MaxTotalSeconds)
        {
            error = $"时间超出允许范围，最长为 {MaxMinutes}:00。";
            return false;
        }

        totalSeconds = (int)computed;
        formatted = FormatMinutesSeconds(totalSeconds * 1000L);
        return true;
    }

    /// <summary>
    /// Unified outro input parser accepting either time ("42:00", "1:5", "90") or percentage ("90%", "88.5％").
    /// Empty input returns false with error=null so blur handlers restore the default value.
    /// </summary>
    internal static bool TryNormalizeOutroInput(string? raw, out EpisodeTimingOutroInput value, out string formatted, out string? error)
    {
        value = default;
        formatted = "00:00";
        error = null;
        var text = NormalizeWidth(raw);
        if (text.Length == 0) return false;

        if (text.EndsWith('%'))
        {
            var numberPart = text[..^1].Trim();
            if (numberPart.Length == 0 ||
                !double.TryParse(numberPart, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var pct) ||
                !double.IsFinite(pct) || pct < 0 || pct > 100)
            {
                error = "百分比须在 0%–100% 之间，例如 90% 或 88.5%。";
                return false;
            }
            var rounded = Math.Round(pct, 2);
            if (rounded <= 0)
            {
                value = new(IsPercent: false, Seconds: 0, Percent: 0);
                formatted = "00:00";
                return true;
            }
            value = new(IsPercent: true, Seconds: 0, Percent: rounded);
            formatted = string.Create(CultureInfo.InvariantCulture, $"{rounded:0.##}%");
            return true;
        }

        if (!TryNormalizeTimeInput(text, out var seconds, out formatted, out error))
        {
            error ??= "请输入分:秒（如 42:00）或百分比（如 90%）。";
            return false;
        }
        value = new(IsPercent: false, Seconds: seconds, Percent: 0);
        return true;
    }

    private static string NormalizeWidth(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch is >= '０' and <= '９') sb.Append((char)('0' + (ch - '０')));
            else if (ch is '：' or '；') sb.Append(':');
            else if (ch is '％') sb.Append('%');
            else if (ch is '。' or '．') sb.Append('.');
            else if (!char.IsWhiteSpace(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    internal static double PositionPercent(long positionMs, long durationMs) => durationMs > 0
        ? Math.Round(Math.Clamp(positionMs * 100d / durationMs, 0, 100), 2)
        : 0;

    internal static long OutroFromPercent(double percent, long durationMs)
    {
        if (!double.IsFinite(percent) || durationMs <= 0) return 0;
        return (long)Math.Round(Math.Clamp(percent, 0, 100) * durationMs / 100d);
    }

    public static EpisodeTiming Normalize(EpisodeTiming? value)
    {
        if (value is null) return new();
        var intro = Math.Clamp(value.IntroEndMs, 0, MaxMinutes * 60 * 1000L);
        var outro = Math.Clamp(value.OutroStartMs, 0, MaxMinutes * 60 * 1000L);
        var pct = double.IsFinite(value.OutroStartPercent) ? Math.Round(Math.Clamp(value.OutroStartPercent, 0, 100), 2) : 0;
        var normalizedOutro = pct > 0 ? outro : (outro > intro || !value.SkipIntroEnabled ? outro : 0);
        return new EpisodeTiming(intro, normalizedOutro)
        {
            IntroPreserveMs = Math.Clamp(value.IntroPreserveMs, 0, MaxMinutes * 60 * 1000L),
            TailMs = normalizedOutro>0 || pct>0 ? 0 : Math.Clamp(value.TailMs,0,MaxMinutes*60*1000L),
            OutroBonusMs = Math.Clamp(value.OutroBonusMs, 0, MaxMinutes * 60 * 1000L),
            PreserveIntroBonus = value.PreserveIntroBonus,
            PreserveOutroBonus = value.PreserveOutroBonus,
            SkipIntroEnabled = value.SkipIntroEnabled,
            SkipOutroEnabled = value.SkipOutroEnabled,
            OutroStartPercent = pct
        };
    }

    internal static bool ShouldResetCompletedEpisodeStart(long savedPositionMs, long savedDurationMs, EpisodeTiming timing, bool skipEnabled)
    {
        if (savedDurationMs <= 0 || savedPositionMs <= 0) return false;
        if (skipEnabled && timing.SkipOutroEnabled && timing.PreserveOutroBonus &&
            timing.OutroBonusMs>0 && timing.OutroBonusMs<savedDurationMs) return savedPositionMs>=savedDurationMs-1000;
        if (savedPositionMs >= Math.Max(savedDurationMs - 15_000, (long)(savedDurationMs * 0.95)))
            return true;
        if (skipEnabled && timing.SkipOutroEnabled)
        {
            var outroMs = timing.ResolveOutroStartMs(savedDurationMs);
            if (outroMs > 0 && savedPositionMs >= Math.Max(0, outroMs - 1000))
                return true;
        }
        return false;
    }

    internal static string BuildTimingKey(PlaybackRequest request)
    {
        string showTitle;
        if (string.Equals(request.SiteKey, "local", StringComparison.OrdinalIgnoreCase))
        {
            var hasMultiEpisodeLocal = request.Lines.Sum(l => l.Episodes.Count) > 1;
            var folderName = !string.IsNullOrWhiteSpace(request.Subtitle)
                ? request.Subtitle
                : Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) && uri.IsFile
                    ? Path.GetFileName(Path.GetDirectoryName(uri.LocalPath) ?? string.Empty)
                    : string.Empty;
            showTitle = hasMultiEpisodeLocal && !string.IsNullOrWhiteSpace(folderName)
                ? NormalizeShowTitle(folderName)
                : NormalizeShowTitle(StripLocalEpisodeSuffix(request.Title));
        }
        else
        {
            showTitle = NormalizeShowTitle(request.Title);
        }

        var identity = string.IsNullOrEmpty(showTitle)
            ? $"{request.SiteKey}|{request.VodId}|{request.LineIndex}|{request.EpisodeIndex}"
            : showTitle;
        var scope = string.IsNullOrEmpty(showTitle) ? "ep." : "show.";
        return "playback.timing." + scope + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
    }

    internal static bool ShouldTriggerIntroSkip(EpisodeTiming timing, bool skipEnabled, bool alreadySkipped,
        bool canSeek, long positionMs, long durationMs)
    {
        if (!skipEnabled || alreadySkipped || !canSeek || durationMs <= 0 || !timing.SkipIntroEnabled) return false;
        if (timing.IntroEndMs <= 1000 || timing.IntroEndMs >= durationMs-1000) return false;
        var introPreserve = timing.PreserveIntroBonus ? timing.IntroPreserveMs : 0;
        return positionMs >= introPreserve && positionMs < timing.IntroEndMs - 750;
    }

    internal static bool ShouldTriggerOutroSkip(EpisodeTiming timing, bool skipEnabled, bool alreadySkipped,
        bool canSeek, long positionMs, long durationMs)
    {
        if (!skipEnabled || alreadySkipped || !canSeek || durationMs <= 0 || !timing.SkipOutroEnabled) return false;
        var outroMs = timing.ResolveOutroStartMs(durationMs);
        return outroMs > 0 && durationMs > outroMs && positionMs >= outroMs;
    }

    private static string NormalizeShowTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        return string.Concat(title.Where(static c => !char.IsWhiteSpace(c)).Select(c => char.ToLowerInvariant(c)));
    }

    private static string StripLocalEpisodeSuffix(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(title);
        var cleaned = System.Text.RegularExpressions.Regex.Replace(
            baseName,
            @"(?i)(?:[\s._\-]*(?:S\d{1,2}E\d{1,4}|EP?\d{1,4}|第\s*\d{1,4}\s*[集话期回])).*$",
            string.Empty).Trim(' ', '.', '_', '-');
        return cleaned.Length >= 2 ? cleaned : baseName;
    }
}
