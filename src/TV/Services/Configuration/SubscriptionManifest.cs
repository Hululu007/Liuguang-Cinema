using System.Text.Json;
using System.Text.Json.Nodes;
using TV.Models;

namespace TV.Services.Configuration;

/// <summary>Normalize data subscriptions only. UZ modules are descriptions, never executable TVBox sites.</summary>
internal static class SubscriptionManifest
{
    private static readonly string[] Collections = ["storeHouse", "storehouse", "warehouses", "仓库", "urls", "sources"];

    // Accept a bounded run of server diagnostics before a JSON document. Do not
    // extract URLs or objects from an HTML page, script, or login challenge.
    internal static string Payload(string value)
    {
        var text = value.AsSpan().TrimStart();
        if (!text.StartsWith("<br", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("<b>", StringComparison.OrdinalIgnoreCase))
            return value;
        var warning = false;
        var start = 0;
        for (var n = 0; n < 40 && start < Math.Min(8192, text.Length); n++)
        {
            var part = text[start..Math.Min(text.Length, 8192)];
            var index = part.IndexOf('\n');
            var line = (index < 0 ? part : part[..index]).Trim();
            if (line is ['{' or '[', ..])
            {
                var body = text[start..].Trim();
                return warning && body[^1] is '}' or ']' ? body.ToString() : value;
            }
            if (line.StartsWith("<b>Warning</b>:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("<b>Notice</b>:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("<b>Deprecated</b>:", StringComparison.OrdinalIgnoreCase)) warning = true;
            else if (!line.IsEmpty && !line.Equals("<br />", StringComparison.OrdinalIgnoreCase) &&
                     !line.Equals("<br>", StringComparison.OrdinalIgnoreCase)) return value;
            if (index < 0) break;
            start += index + 1;
        }
        return value;
    }

    internal static ConfigDocument Parse(string cleaned)
    {
        // Ordinary TVBox objects keep the original converters and do not require a second DOM.
        var text = cleaned.AsSpan().TrimStart();
        if (text.StartsWith("{") && !Collections.Any(k => cleaned.Contains("\"" + k + "\"",StringComparison.Ordinal)) &&
            !cleaned.Contains("\"data\"", StringComparison.Ordinal) && !cleaned.Contains("\"list\"", StringComparison.Ordinal) &&
            !cleaned.Contains("\"codeID\"",StringComparison.Ordinal) &&
            (!cleaned.Contains("\"api\"",StringComparison.Ordinal) ||
             cleaned.Contains("\"sites\"",StringComparison.Ordinal) && cleaned.Contains("\"key\"",StringComparison.Ordinal) &&
             !cleaned.Contains("\"uzExtensions\"",StringComparison.Ordinal)))
            return JsonSerializer.Deserialize<ConfigDocument>(cleaned,JsonUtil.Options) ?? throw new JsonException();
        var root = JsonNode.Parse(cleaned);
        if (root is not JsonObject && root is not JsonArray) throw new JsonException();
        var doc = root as JsonObject ?? new JsonObject();
        if (doc["data"] is JsonObject nested && !HasEntries(doc) && string.IsNullOrEmpty(Read(doc["msg"])) &&
            (!int.TryParse(Read(doc["code"]), out var status) || status >= 0)) doc = nested;
        JsonArray? rows = root as JsonArray;
        if (!HasEntries(doc) && string.IsNullOrEmpty(Read(doc["msg"])))
        {
            rows ??= doc["data"] as JsonArray ?? doc["list"] as JsonArray;
            if (rows == null && doc.ContainsKey("type") && doc.ContainsKey("api")) rows = [doc];
            if (rows != null) doc = [];
        }
        if (doc["sites"] is JsonArray sites && IsUz(sites)) rows = sites;
        if (rows != null) NormalizeArray(doc,rows);
        if (Collections.Any(doc.ContainsKey))
        {
            var warehouses = new JsonArray();
            var urls = new JsonArray();
            foreach (var key in Collections)
            {
                if (doc[key] is not JsonArray entries) continue;
                var warehouse = key is not ("urls" or "sources");
                foreach (var entry in entries.Take(120))
                {
                    var obj = entry as JsonObject;
                    var address = obj is null ? Read(entry) : First(obj,"url","sourceUrl","地址");
                    if (!Address(address) && !address.StartsWith("file:",StringComparison.OrdinalIgnoreCase) && !address.StartsWith("clan:",StringComparison.OrdinalIgnoreCase)) continue;
                    var label = obj is null ? "" : First(obj,"name","sourceName","名称");
                    if (warehouse) warehouses.Add(new JsonObject { ["sourceName"] = label, ["sourceUrl"] = address });
                    else urls.Add(new JsonObject { ["name"] = label, ["url"] = address });
                }
                doc.Remove(key);
            }
            doc["storeHouse"] = warehouses;
            doc["urls"] = urls;
        }
        return doc.Deserialize<ConfigDocument>(JsonUtil.Options) ?? throw new JsonException();
    }

    private static bool HasEntries(JsonObject doc) =>
        doc.ContainsKey("sites") || doc.ContainsKey("lives") || Collections.Any(doc.ContainsKey);
    private static string First(JsonObject obj, params string[] keys) =>
        keys.Select(key => Read(obj[key])).FirstOrDefault(s => s.Length != 0) ?? "";
    private static string Read(JsonNode? value) => value is JsonValue v ? v.ToString().Trim() : "";
    private static int Type(JsonObject entry) => int.TryParse(Read(entry["type"]),out var type) ? type : -1;
    private static bool IsUz(JsonArray entries) => entries.OfType<JsonObject>().Any(entry =>
        !entry.ContainsKey("key") && entry.ContainsKey("api") && (Type(entry) is 10 or 100 or 101 or 200 or 300 or 400 || entry.ContainsKey("codeID")));
    private static bool Address(string address) => address.Length is > 0 and <= 4096 &&
        !address.Any(c => char.IsControl(c) || c == '\\') &&
        (!Uri.TryCreate(address,UriKind.Absolute,out var uri) ||
         uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 || address.StartsWith('/'));

    private static void NormalizeArray(JsonObject doc, JsonArray rows)
    {
        if (rows.Count > 4096) throw new InvalidDataException("订阅条目过多，请分批导入。");
        var uz = IsUz(rows);
        var sites = new JsonArray();
        var urls = doc["urls"] as JsonArray ?? new JsonArray();
        var lives = doc["lives"] as JsonArray ?? new JsonArray();
        var modules = new JsonArray();
        var seen = new HashSet<(int,string)>();
        foreach (var item in rows)
        {
            if (item is not JsonObject row || !row.ContainsKey("api"))
            {
                if (item is JsonObject || item?.GetValueKind() == JsonValueKind.String) urls.Add(item.DeepClone());
                continue;
            }
            var kind = Type(row);
            if (!uz || row.ContainsKey("key") || kind is >= 1 and <= 4)
            {
                sites.Add(row.DeepClone());
                continue;
            }
            var address = Read(row["api"]);
            if (kind is not (0 or 10 or 100 or 101 or 200 or 300 or 400) || Read(row["deprecated"]) == "1" ||
                !Address(address) || !seen.Add((kind,address))) continue;
            var name = Read(row["name"]);
            name = name[..Math.Min(160,name.Length)];
            if (kind == 0)
            {
                var xml = address.Split('?',2)[0].EndsWith(".xml",StringComparison.OrdinalIgnoreCase) ||
                    address.Contains("at=xml",StringComparison.OrdinalIgnoreCase);
                sites.Add(new JsonObject { ["name"] = name, ["api"] = address, ["type"] = xml ? 0 : 1 });
            }
            else if (kind == 10)
                lives.Add(new JsonObject { ["name"] = name, ["url"] = address });
            else
            {
                var version = Read(row["version"]);
                modules.Add(new JsonObject { ["name"] = name, ["api"] = address, ["type"] = kind,
                    ["version"] = version[..Math.Min(48, version.Length)] });
            }
        }
        doc["sites"] = sites;
        if (lives.Count > 0 && lives.Parent is null) doc["lives"] = lives;
        if (urls.Count > 0 && urls.Parent is null) doc["urls"] = urls;
        if (modules.Count > 0) doc["uzExtensions"] = modules;
    }
}
