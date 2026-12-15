using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Services.Http;

namespace TV.Services.Vod.Native;

// Public provider requests have fixed destinations. Never inherit repository cookies or headers.
internal static class PublicCatalog
{
    internal static bool NumericId(string? value) => value is { Length: > 0 and <= 14 } && value[0] != '0' && value.All(char.IsAsciiDigit);

    // TextContent includes inline script and style bodies. Strip non-visible nodes
    // before extracting a title, credit, score, playlist label or synopsis.
    internal static async Task<IDocument> ParseVisibleAsync(string body, CancellationToken token)
    {
        var doc = await new HtmlParser().ParseDocumentAsync(body, token).ConfigureAwait(false);
        foreach (var element in doc.QuerySelectorAll("script, style, template, noscript"))
            element.Remove();
        return doc;
    }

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

    // Third-party artwork is fetched independently of the page. Only known
    // public image paths are eligible. Do not forward nested proxy queries.
    internal static bool Poster(Uri uri)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.Query.Length > 0 ||
            uri.Fragment.Length > 0 || !uri.AbsolutePath.StartsWith("/upload/vod/", StringComparison.Ordinal) ||
            Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".webp" or ".png")) return false;
        return uri.IdnHost is "img.lzipic.com" or "p.bfvp26.com" or "p.lzp261118.com" or "img.picbf.com" or
            "p.lzp261211.com" or "p.lztutu.com" or "p.bfp261112.com" or "img.bfzypic.com" or "pub2.bfzy.tv" or
            "img.feifeiimg.vip" or "www.9881099.xyz" or "mtzy2.com" or "pic.ry-pic.com" or "ps.ryzypics.com" or
            "p.bfp261211.com" or "tupian.ffeiimg.com" or "img1.wsyzy.org" or "pic3.yzzyimg.online" or
            "web.feifeiacc.vip" or "kuaizi.cc";
    }

    internal static bool Media(string url, string suffix, out Uri? uri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            !SourceHttpClient.IsPublicHttpAddress(uri) || !uri.IdnHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || uri.Fragment.Length != 0) return false;
        return true;
    }
}
