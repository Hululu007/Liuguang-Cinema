using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TV.Models;

namespace TV.Services.Vod;

// Only accept a named CMS collection or a recognisable array of VOD rows.
// Shared by declared CMS, site discovery, local feeds and public fallbacks.
internal static class CmsPayload
{
    private sealed class TextField : JsonConverter<string>
    {
        public override bool HandleNull => true;
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? "";
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var number))
                return number.ToString(CultureInfo.InvariantCulture);
            reader.Skip();
            return "";
        }
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private static readonly JsonSerializerOptions Options = new(JsonUtil.Options) { Converters = { new TextField() } };

    private static JsonElement Field(JsonElement source, params ReadOnlySpan<string> names)
    {
        if (source.ValueKind != JsonValueKind.Object) return default;
        foreach (var name in names)
            if (source.TryGetProperty(name, out var property)) return property;
        foreach (var item in source.EnumerateObject())
            foreach (var name in names)
                if (name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)) return item.Value;
        return default;
    }

    private static bool Failed(JsonElement envelope) =>
        Field(envelope, "success").ValueKind == JsonValueKind.False ||
        int.TryParse(Field(envelope, "code").ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code >= 400;

    private static bool HasCollection(JsonElement source) =>
        Field(source, "list").ValueKind == JsonValueKind.Array ||
        Field(source, "class").ValueKind == JsonValueKind.Array;

    private static bool HasVodRows(JsonElement source) => source.ValueKind == JsonValueKind.Array &&
        source.EnumerateArray().Take(8).Any(x => Field(x, "vod_id").ValueKind is JsonValueKind.String or JsonValueKind.Number);

    internal static CmsResponse? ReadJson(string text) => ReadJson(text, out _);

    internal static CmsResponse? ReadJson(string text, out bool hasList)
    {
        hasList = false;
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
        });
        var root = document.RootElement;
        if (Failed(root)) return null;
        var body = root;
        var nested = false;
        // A sibling containing page metadata must not replace an explicit
        // response list. Some feeds put class at the top and data.list below.
        if (Field(root, "list").ValueKind != JsonValueKind.Array)
        {
            var inner = Field(root, "data", "result");
            if (HasCollection(inner) || HasVodRows(inner)) { body = inner; nested = true; }
        }
        if (Failed(body)) return null;
        var result = HasCollection(body) ? body.Deserialize<CmsResponse>(Options) :
            HasVodRows(body) ? new CmsResponse { List = body.Deserialize<List<VodItem>>(Options) ?? [] } : null;
        if (result is null) return null;
        hasList = body.ValueKind == JsonValueKind.Array || Field(body, "list").ValueKind == JsonValueKind.Array;
        result.Categories.RemoveAll(static x => x is null);
        result.List.RemoveAll(static x => x is null);
        if (result.Categories.Count == 0 && nested && Field(root, "class") is { ValueKind: JsonValueKind.Array } categories)
            result.Categories = categories.Deserialize<List<VodCategory>>(Options) ?? [];
        if (result.Filters.ValueKind == JsonValueKind.Undefined && Field(root, "filters") is { ValueKind: JsonValueKind.Object } filters)
            result.Filters = filters.Clone();
        int Number(params ReadOnlySpan<string> keys)
        {
            var field = Field(body, keys);
            if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) field = Field(root, keys);
            return int.TryParse(field.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 0;
        }

        if (result.Page <= 0) result.Page = Number("page", "current_page", "currentPage");
        if (result.PageCount <= 0) result.PageCount = Number("pagecount", "page_count", "last_page", "totalPage");
        if (result.Total <= 0) result.Total = Number("total");
        if (result.Limit <= 0) result.Limit = Number("limit", "pagesize", "page_size", "per_page");
        CompletePaging(result);
        return result;
    }

    internal static void CompletePaging(CmsResponse result)
    {
        if (result.PageCount <= 0 && result.Total > 0 && result.Limit > 0)
            result.PageCount = 1 + (result.Total - 1) / result.Limit;
    }

    // A single partial response may omit its ID. A mismatched ID or a
    // list with no match must never open another title's playback rows.
    internal static VodItem? MatchDetail(IEnumerable<VodItem> items, string id)
    {
        VodItem? first = null;
        int count = 0;
        foreach (var item in items)
        {
            if (item == null) continue;
            if (item.Id == id) return item;
            first ??= item;
            count++;
        }
        return count == 1 && string.IsNullOrWhiteSpace(first?.Id) ? first : null;
    }

    internal static Uri WithQuery(Uri endpoint, IEnumerable<(string Key, string Value)> parameters)
    {
        var query = parameters.ToArray();
        var builder = new UriBuilder(endpoint) { Fragment = "" };
        var keys = query.Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => !keys.Contains(Uri.UnescapeDataString(pair.Split('=', 2)[0])));
        builder.Query = string.Join('&', kept.Concat(query.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))));
        return builder.Uri;
    }
}
