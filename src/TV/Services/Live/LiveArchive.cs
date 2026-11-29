using System.Globalization;
using System.Text.RegularExpressions;
using TV.Models;

namespace TV.Services.Live;

internal sealed partial record LiveArchive(string Mode, string Template, int Days, double CorrectionHours, Uri Playlist)
{
    internal static LiveArchive? FromAttributes(Dictionary<string, string> channel, Dictionary<string, string> playlist, Uri origin)
    {
        string? Read(string name) => channel.GetValueOrDefault(name) ?? playlist.GetValueOrDefault(name);
        var mode = (Read("catchup") ?? "").ToLowerInvariant();
        var template = Read("catchup-source") ?? "";
        if (mode == "shift") template = "utc={utc}&lutc={lutc}";
        else if (mode is not ("default" or "append") || template.Length == 0) return null;
        var days = int.TryParse(Read("catchup-days"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedDays) ? Math.Clamp(parsedDays, 0, 14) : 1;
        if (days == 0) return null;
        var correction = double.TryParse(Read("catchup-correction"), NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) &&
                         double.IsFinite(hours) ? Math.Clamp(hours, -12, 14) : 0;
        return new(mode, template, days, correction, origin);
    }

    internal bool Contains(DateTimeOffset start, DateTimeOffset now) =>
        start >= now.AddDays(-Days) && start < now.AddSeconds(-3);

    internal Uri? Resolve(LiveChannel channel, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        if (!Contains(start, now) || end <= start) return null;
        end = end < now ? end : now;
        var duration = (long)(end - start).TotalSeconds;
        var time = start.UtcDateTime.AddHours(CorrectionHours);
        var utc = start.AddHours(CorrectionHours).ToUnixTimeSeconds();
        var formatted = TokenPattern().Replace(Template, match => match.Groups[1].Value switch
        {
            "utc" or "timestamp" => utc.ToString(CultureInfo.InvariantCulture),
            "utcend" => (utc + duration).ToString(CultureInfo.InvariantCulture),
            "lutc" => now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            "duration" => duration.ToString(CultureInfo.InvariantCulture),
            "offset" => ((long)(now - start).TotalSeconds).ToString(CultureInfo.InvariantCulture),
            "Y" or "m" or "d" or "H" or "M" or "S" => time.ToString(match.Groups[1].Value switch
            {
                "Y" => "yyyy", "m" => "MM", "d" => "dd", "H" => "HH", "M" => "mm", _ => "ss"
            }, CultureInfo.InvariantCulture),
            _ => match.Value
        });
        if (formatted == Template || formatted.Contains('{') || !Uri.TryCreate(channel.Url, UriKind.Absolute, out var live)) return null;
        Uri? result;
        if (Mode == "default") Uri.TryCreate(Playlist, formatted, out result);
        else
        {
            var builder = new UriBuilder(live);
            builder.Query = string.Join("&", new[] { live.Query.TrimStart('?'), formatted.TrimStart('?', '&') }.Where(part => part.Length > 0));
            result = builder.Uri;
        }
        return result is { Scheme: "http" or "https", UserInfo.Length: 0 } ? result : null;
    }

    [GeneratedRegex(@"\$?\{([^{}]+)\}")]
    private static partial Regex TokenPattern();
}
