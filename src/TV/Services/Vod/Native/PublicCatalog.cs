using System.Text;
using System.Text.Json;
using TV.Services.Http;

namespace TV.Services.Vod.Native;

// Public provider requests have fixed destinations. Never inherit repository cookies or headers.
internal static class PublicCatalog
{
    internal static bool NumericId(string value) => value.Length is > 0 and <= 14 && value[0] != '0' && value.All(char.IsAsciiDigit);

    internal static async Task<string> ReadAsync(SourceHttpClient http, Uri uri, CancellationToken token)
    {
        var result = await http.SendTrustedApiAsync(uri, NativeSiteToolkit.CreateBrowserHeaders(new Uri(uri, "/")),
            null, 3 * 1024 * 1024, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        if ((int)result.StatusCode is < 200 or >= 300)
            throw new HttpRequestException($"站点暂时无法访问（HTTP {(int)result.StatusCode}）。");
        return SourceHttpClient.DecodeText(result.Payload.Content);
    }

    // Read one JSON value at a known site marker. Do not evaluate scripts in the response.
    internal static JsonElement ObjectAt(string html, string marker)
    {
        var index = html.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return default;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(index + marker.Length)..].TrimStart()));
        try
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : default;
        }
        catch (JsonException) { return default; }
    }

    internal static JsonElement Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var result) ? result : default;

    internal static IEnumerable<JsonElement> Items(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }

    internal static bool Media(string url, string suffix, out Uri? uri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            !SourceHttpClient.IsPublicHttpAddress(uri) || !uri.IdnHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || uri.Fragment.Length != 0) return false;
        return true;
    }
}
