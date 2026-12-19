using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Services.Http;
using System.Globalization;
using System.Text.Json.Nodes;
using TV.Models;

namespace TV.Services.Link;

[Flags]
internal enum LinkScope { None = 0, Repositories = 1, History = 2, Favorites = 4, Preferences = 8, All = 15 }

// Explicit fields only. Never send a whole settings table, cookie jar, playback request or executable configuration.
internal sealed record SyncItem(int Scope, string Id, long At, string Site = "", string Title = "", string Line = "",
    string Episode = "", long Position = 0, long Duration = 0, string Value = "")
{
    internal string Key => $"{Scope}|{Site}|{Id}";
    internal string Identity => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)));
}

internal static class LinkSyncPolicy
{
    internal const int Limit = 480;
    internal const long DurationLimit = 60L * 24 * 60 * 60 * 1000;
    internal static readonly Dictionary<string, string> Preferences = new(StringComparer.Ordinal)
    {
        ["theme"] = "ui.theme", ["motion"] = "ui.animations", ["next"] = "playback.autoNext",
        ["resume"] = "playback.resume", ["awake"] = "playback.preventSleep", ["adaptive"] = "playback.adaptiveQuality",
        ["scale"] = TypePreferences.StorageKey
    };
    private static readonly string[] SecretIds = ["token=", "password=", "apikey="];
    private static readonly string[] Themes = ["classicDark", "classicLight", "system", "summerLight", "summerNight"];
    internal static string ClockKey(string setting) => "link.at." + setting;
    internal static bool IsPreference(string key) => Preferences.ContainsValue(key);
    internal static bool Changed(string setting, string? previous, string current)
    {
        if (!IsPreference(setting) || previous == current) return false;
        if (setting != TypePreferences.StorageKey) return true;
        return Preference("scale", previous ?? "{}", false) != Preference("scale", current, false);
    }
    internal static string? Preference(string key, string value, bool fromPhone, string? local = null)
    {
        if (!Preferences.ContainsKey(key)) return null;
        if (key == "scale")
        {
            // The wire format is a ratio with four fractional digits at most (0.01 %).
            // Do not transmit fonts, local paths or platform-specific typography options.
            var source = fromPhone ? local ?? "{}" : value;
            if (source.Length > 4096) return null;
            try
            {
                if (JsonNode.Parse(source) is not JsonObject prefs) return null;
                if (!fromPhone)
                {
                    var percent = prefs["Scale"] == null ? 100d :
                        prefs["Scale"] is JsonValue node && node.TryGetValue<double>(out var n) ? n : double.NaN;
                    if (!double.IsFinite(percent) || percent is < TypePreferences.MinScale or > TypePreferences.MaxScale) return null;
                    return (TypePreferences.NormalizeScale(percent) / 100d).ToString("0.####", CultureInfo.InvariantCulture);
                }
                if (value.Length is < 1 or > 6 || value[0] is not ('0' or '1') ||
                    value.Length > 1 && (value[1] != '.' || value.Length == 2) ||
                    !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var ratio) ||
                    ratio is < 0.9m or > 1.25m) return null;
                prefs["Scale"] = (double)(ratio * 100m);
                return prefs.ToJsonString();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
        }
        if (key == "theme")
        {
            if (fromPhone) return Array.IndexOf(Themes, value) is var i && i >= 0 ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return value.Length == 1 && value[0] is >= '0' and <= '4' ? Themes[value[0] - '0'] : null;
        }
        if (value is not ("true" or "false")) return null;
        return key == "motion" ? (value == "true" ? "false" : "true") : value;
    }

    internal static bool PublicRepository(string url) =>
        url.Length is > 8 and <= 512 && !url.Any(c => c is '?' or '#' or '@' or '\\' || char.IsControl(c)) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        SourceHttpClient.IsPublicHttpAddress(uri) && uri.Host.Contains('.') && !DnsResolverService.IsLocalOrLanHost(uri.IdnHost) &&
        !uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
        uri.Segments.All(x => x.Length <= 100 && !x.Contains("token", StringComparison.OrdinalIgnoreCase) &&
            !x.Contains("password", StringComparison.OrdinalIgnoreCase) && !x.Contains("apikey", StringComparison.OrdinalIgnoreCase));

    internal static bool Text(string value, int limit) => value.Length <= limit && !value.Any(char.IsControl) &&
        !value.Contains("://", StringComparison.Ordinal) && !value.Contains("token=", StringComparison.OrdinalIgnoreCase);

    internal static bool PortableId(string id) => id.Length is > 0 and <= 512 && id is not ("." or "..") &&
        id.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '~' or ':' or '=' or '+') &&
        SecretIds.All(x => !id.Contains(x, StringComparison.OrdinalIgnoreCase));

    // Rotate by identity, not position: failures or recent edits cannot starve later entries.
    internal static List<SyncItem> Rotate(IEnumerable<SyncItem> rows, string after, int limit)
    {
        var sorted = rows.OrderBy(row => row.Identity, StringComparer.Ordinal).ToArray();
        return sorted.Where(row => string.CompareOrdinal(row.Identity, after) > 0)
            .Concat(sorted.Where(row => string.CompareOrdinal(row.Identity, after) <= 0)).Take(limit).ToList();
    }

    internal static IEnumerable<SyncItem> Newest(IEnumerable<SyncItem> rows) =>
        rows.GroupBy(row => row.Key, StringComparer.Ordinal).Select(group => group.MaxBy(row => row.At)!);

    // Acknowledged pages stop at the end of the sweep. Only repository imports
    // should rotate through failures and wrap back to the head of the list.
    internal static (List<SyncItem> Rows, int Remaining) Batch(IEnumerable<SyncItem> rows, string after)
    {
        var pending = Newest(rows).Select(row => (Row: row, Id: row.Identity))
            .Where(pair => string.CompareOrdinal(pair.Id, after) > 0)
            .OrderBy(pair => pair.Id, StringComparer.Ordinal).ToArray();
        var result = new List<SyncItem>();
        var bytes = 0;
        foreach (var (row, _) in pending)
        {
            if (result.Count == Limit) break;
            var size = JsonSerializer.SerializeToUtf8Bytes(row, JsonSerializerOptions.Web).Length + 1;
            if (bytes + size > 512 * 1024) break;
            bytes += size;
            result.Add(row);
        }
        if (result.Count == 0 && pending.Length != 0) throw new InvalidDataException("同步单条记录超出容量。");
        return (result, pending.Length - result.Count);
    }

    internal static bool Valid(SyncItem row, LinkScope scopes, long now)
    {
        if (row.At <= 0 || row.At > now + 60_000 || (row.Scope & (int)scopes) == 0) return false;
        if (row.Scope == (int)LinkScope.Preferences) return Preference(row.Id, row.Value, true) != null;
        if (row.Title.Length == 0 || !Text(row.Title, 160)) return false;
        if (row.Scope == (int)LinkScope.Repositories) return PublicRepository(row.Id);
        return row.Scope is (int)LinkScope.History or (int)LinkScope.Favorites &&
            LinkWire.IsKey(row.Site) && PortableId(row.Id) &&
            Text(row.Line,64) && Text(row.Episode,96) && row.Position is >= 0 and <= DurationLimit &&
            row.Duration is >= 0 and <= DurationLimit && (row.Duration == 0 || row.Position <= row.Duration);
    }

    internal static List<SyncItem> Decode(JsonElement message, LinkScope scopes, long now)
    {
        var items = message.GetProperty("rows");
        if (items.GetArrayLength() > Limit) throw new InvalidDataException("同步记录过多。");
        static long Number(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out var n) ? n : 0;
        var result = new Dictionary<string, SyncItem>(StringComparer.Ordinal);
        foreach (var obj in items.EnumerateArray())
        {
            if (obj.ValueKind != JsonValueKind.Object) continue;
            var row = new SyncItem(checked((int)Number(obj, "scope")), obj.String("id"), Number(obj, "at"), obj.String("site"),
                obj.String("title"), obj.String("line"), obj.String("episode"), Number(obj,"position"), Number(obj,"duration"), obj.String("value"));
            if (!Valid(row, scopes, now)) continue;
            if (!result.TryGetValue(row.Key, out var previous) || row.At > previous.At) result[row.Key] = row;
        }
        return [.. result.Values];
    }
}
