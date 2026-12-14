using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TV.Services.Widgets;

internal sealed record WidgetOption(string Name, string Value);
internal sealed record WidgetField(string Name, string Label, string Type, string Initial, bool Required,
    WidgetOption[] Options, string Parent, string[] Conditions)
{
    public WidgetOption[] Suggestions { get; init; } = [];
    internal bool IsVisible => Type is not ("constant" or "page" or "offset" or "count");
}
internal sealed record WidgetModule(string Id, string Title, string Function, WidgetField[] Fields)
{
    public string Kind { get; init; } = "media_list";
    internal bool IsCategory => Kind == "category";
    internal bool HasPages => Fields.Any(x => x.Type is "page" or "offset");
    public int TimeoutSeconds { get; init; } = 22;

    // The same decision drives both the form and its serialized arguments.
    // A hidden parent must never activate another field via an old input.
    internal bool Applies(WidgetField field, IReadOnlyDictionary<string, string> values)
    {
        for (var depth = 0; field.Parent.Length > 0; depth++)
        {
            if (depth >= Fields.Length || Fields.FirstOrDefault(x => x.Name == field.Parent) is not { } parent) return false;
            var value = parent.IsVisible ? values.GetValueOrDefault(parent.Name, parent.Initial) : parent.Initial;
            if (!field.Conditions.Contains(value)) return false;
            field = parent;
        }
        return true;
    }

    internal string Arguments(IReadOnlyDictionary<string, string> values, int page, WidgetCategory? category = null)
    {
        var args = new Dictionary<string, object>();
        if (category != null && !IsCategory)
        {
            // Declared fields (including hidden constants and paging) always use
            // this module's rules. Carry only bounded, extra scalar parameters.
            foreach (var (key, value) in category.Parameters)
                if (key is not ("page" or "offset" or "count") && !Fields.Any(f => f.Name == key))
                    args[key] = value;
        }
        var count = int.TryParse(Fields.FirstOrDefault(f => f.Type == "count")?.Initial, out var size)
            ? Math.Clamp(size, 1, 100) : 20;
        foreach (var f in Fields)
        {
            if (!Applies(f, values)) continue;
            var v = f.IsVisible ? values.GetValueOrDefault(f.Name, f.Initial) : f.Initial;
            if (f.IsVisible && string.IsNullOrWhiteSpace(v) && f.Required)
                throw new InvalidDataException($"请填写“{f.Label}”。");
            args[f.Name] = f.Type switch
            {
                "page" => page - (v == "0" ? 1 : 0),
                "offset" => (page - 1) * count,
                "count" => count,
                "boolean" => v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1",
                "number" when double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) => n,
                "number" when v.Length > 0 => throw new InvalidDataException($"“{f.Label}”需要数字。"),
                _ => v
            };
        }
        return JsonSerializer.Serialize(args);
    }
}

internal sealed record WidgetInfo(string Id, string Title, string Description, string Version, string Author, WidgetModule[] Modules);
internal sealed record WidgetPackage(WidgetInfo Info, string Source, string Origin, string Digest)
{
    internal bool Online => Origin.Length > 0;
}
internal sealed record WidgetListing(string Id, string Title, string Description, string Url, string Digest, string Resource = "");
internal sealed record WidgetMedia(string Title, string Poster, string Subtitle, string Summary)
{
    internal WidgetCategory? Category { get; init; }
}

internal sealed record WidgetCategory(string Id, string Target, IReadOnlyDictionary<string, JsonElement> Parameters)
{
    // Only a declared list module in the same installation can receive a category.
    // If matching is ambiguous let the user choose. Never invoke a name from the response.
    internal WidgetModule[] Targets(WidgetInfo info)
    {
        var eligible = info.Modules.Where(m => m.Kind is "media_list" or "list" or "media").ToArray();
        if (Target.Length > 0)
        {
            var direct = eligible.FirstOrDefault(m => m.Id == Target);
            return direct != null ? [direct] : eligible.Where(m => m.Function == Target).ToArray();
        }
        if (Parameters.Count == 0) return [];
        var ranked = eligible.Select(m => (Module: m, Score: Inputs(m).Count)).OrderByDescending(x => x.Score).ToArray();
        if (ranked.Length > 1 && ranked[0].Score > ranked[1].Score) return [ranked[0].Module];
        return ranked.Select(x => x.Module).ToArray();
    }

    internal Dictionary<string, string> Inputs(WidgetModule target)
    {
        var result = new Dictionary<string, string>();
        var genreField = Parameters.TryGetValue("media_type", out var media) && media.ValueKind == JsonValueKind.String
            ? media.GetString() switch { "movie" => "movie_genre", "tv" => "tv_genre", _ => "" } : "";
        foreach (var field in target.Fields.Where(f => f.IsVisible))
        {
            // Some catalogs emit a single API filter but expose separate film/TV selectors.
            if (Parameters.TryGetValue(field.Name, out var value) ||
                (field.Name == genreField && Parameters.TryGetValue("with_genres", out value)))
                result[field.Name] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }
        return result;
    }
}

internal static partial class WidgetFormat
{
    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    [GeneratedRegex(@"^[$_\p{L}][$_\p{L}0-9]{0,99}(?:\.[$_\p{L}][$_\p{L}0-9]{0,99}){0,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static JsonElement Get(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value : default;
    private static JsonElement.ArrayEnumerator Items(this JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : default;
    private static string Scalar(this JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()?.Trim() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => e.GetRawText(),
        _ => ""
    };
    private static string Read(this JsonElement e, params string[] names) =>
        names.Select(k => e.Get(k).Scalar()).FirstOrDefault(v => v.Length > 0) ?? "";
    private static string Short(this string value, int limit = 120) => value.Length <= limit ? value : value[..limit];
    private static string Or(this string value, string fallback) => value.Length > 0 ? value : fallback;

    internal static WidgetInfo Metadata(JsonElement data, string identity)
    {
        var id = data.Read("id").Or("local." + Hash(identity)[..24]);
        var title = data.Read("title", "name");
        if (!Identifier().IsMatch(id) || title.Length is 0 or > 120)
            throw new InvalidDataException("组件需要有效的标识与名称。");
        var modules = new List<WidgetModule>();
        foreach (var entry in data.Get("modules").Items().Take(64))
        {
            var fn = entry.Read("functionName");
            if (fn.Length > 100 || !FunctionName().IsMatch(fn) ||
                fn.Split('.').Any(x => x.StartsWith("__", StringComparison.Ordinal) || x is "constructor" or "eval" or "Function" or "prototype")) continue;
            var moduleId = entry.Read("id").Or(fn);
            if (moduleId.Length > 128 || modules.Any(m => m.Id == moduleId)) continue;
            var fields = data.Get("globalParams").Items().Concat(entry.Get("params").Items())
                .Take(32).Select(Field).Where(x => x != null).Cast<WidgetField>()
                .GroupBy(f => f.Name).Select(g => g.Last()).ToList();
            if (entry.Read("type") == "search" && fields.All(x => x.Name != "keyword"))
                fields.Insert(0, new("keyword", "关键词", "string", "", true, [], "", []));
            modules.Add(new(moduleId, entry.Read("title", "name").Or(fn).Short(), fn, [.. fields])
            {
                Kind = entry.Read("type").Or("media_list").ToLowerInvariant().Short(40),
                TimeoutSeconds = Timeout(entry)
            });
        }
        if (modules.Count == 0) throw new InvalidDataException("组件没有可调用的全局数据源函数。");
        return new(id, title, data.Read("description").Short(480), data.Read("version").Or("1.0.0").Short(48),
            data.Read("author").Short(), [.. modules]);
    }

    private static int Timeout(JsonElement module)
    {
        if (int.TryParse(module.Read("timeoutSeconds"), out var seconds) && seconds > 0) return Math.Min(seconds, 22);
        if (int.TryParse(module.Read("timeoutMs"), out var milliseconds) && milliseconds > 0)
            return Math.Max(1, (Math.Min(milliseconds, 22000) + 999) / 1000);
        if (int.TryParse(module.Read("timeout"), out var timeout) && timeout > 0)
            return timeout < 1000 ? Math.Min(timeout, 22) : (Math.Min(timeout, 22000) + 999) / 1000;
        return 22;
    }

    private static WidgetOption[] Options(IEnumerable<JsonElement> values) =>
        values.Take(100).Select(x =>
        {
            var value = x.Read("value").Or(x.Scalar()).Short(1024);
            return new WidgetOption(x.Read("title", "label", "name").Or(value).Short(), value);
        }).Where(x => x.Name.Length > 0).DistinctBy(x => x.Value).ToArray();

    private static WidgetField? Field(JsonElement p)
    {
        var key = p.Read("name");
        if (!Identifier().IsMatch(key) || key is "__proto__" or "constructor" or "prototype") return null;
        var type = p.Read("type").ToLowerInvariant();
        var options = Options(p.Get("enumOptions").Items().Concat(p.Get("enumValues").Items()));
        var initial = p.Read("defaultValue", "value").Short(2048);
        if (type == "page") initial = p.Read("startPage").Or(initial);
        if (type == "language") initial = initial.Or("zh-CN");
        if (options.Length > 0 && !options.Any(x => x.Value == initial)) initial = options[0].Value;
        var when = p.Get("belongTo");
        if (when.ValueKind == JsonValueKind.Array) when = when.Items().FirstOrDefault();
        var condition = when.Get("value");
        return new(key, p.Read("label", "title").Or(key).Short(), type, initial,
            p.Read("required") is "true" or "1", options, when.Read("paramName"),
            condition.ValueKind == JsonValueKind.Array ? condition.Items().Take(50).Select(x => x.Scalar()).ToArray() : [condition.Scalar()])
        {
            Suggestions = Options(p.Get("placeholders").Items())
        };
    }

    private static WidgetCategory ReadCategory(JsonElement entry)
    {
        var values = new Dictionary<string, JsonElement>();
        var args = entry.Get("params");
        var length = 0;
        if (args.ValueKind == JsonValueKind.Object)
        {
            foreach (var pair in args.EnumerateObject().Take(32))
            {
                if (!Identifier().IsMatch(pair.Name) || pair.Name is "__proto__" or "prototype" or "constructor" ||
                    pair.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                    continue;
                var size = pair.Value.GetRawText().Length;
                if (size > 2048 || (length += size) > 8192) throw new InvalidDataException("分类参数过长。");
                values[pair.Name] = pair.Value.Clone();
            }
        }
        return new(entry.Read("id").Short(128), entry.Read("moduleId", "targetModule", "functionName").Short(128), values);
    }

    internal static WidgetMedia[] Media(JsonElement result, bool categories = false)
    {
        if (result.ValueKind != JsonValueKind.Array) throw new InvalidDataException("数据源没有返回列表。");
        var items = new List<WidgetMedia>();
        foreach (var entry in result.EnumerateArray().Take(150))
        {
            var name = entry.Read("title", "name", "originalTitle", "mediaTitle", "original_title", "original_name").Short();
            if (name.Length == 0 || name.Any(char.IsControl)) continue;
            if (categories)
            {
                var icon = entry.Read("icon", "image");
                if (icon.StartsWith("//", StringComparison.Ordinal)) icon = "https:" + icon;
                items.Add(new(name, WidgetNetwork.IsAllowed(icon, true) ? icon : "", "", "") { Category = ReadCategory(entry) });
                continue;
            }
            var poster = entry.Read("posterPath", "posterUrl", "poster", "cover", "image", "poster_path", "poster_url",
                "backdropPath", "backdropUrl", "backdrop_path", "backdrop_url");
            // Bangumi's public calendar still advertises legacy HTTP artwork. Only
            // upgrade the scheme for the known CDN. Keep the HTTPS-only image policy.
            if (poster.StartsWith("http://lain.bgm.tv/", StringComparison.OrdinalIgnoreCase)) poster = "https:" + poster[5..];
            if (poster.StartsWith("//", StringComparison.Ordinal)) poster = "https:" + poster;
            else if (poster.StartsWith('/')) poster = "https://image.tmdb.org/t/p/w342" + poster;
            var caption = string.Join("  ·  ", new[] { entry.Read("releaseDate", "year", "date", "release_date", "first_air_date").Short(10),
                entry.Read("subTitle", "subtitle", "genreTitle", "mediaType", "media_type").Short(50), entry.Read("rating", "voteAverage", "vote_average").Short(8) }
                .Where(s => s.Length > 0));
            var summary = entry.Read("description", "overview", "summary").Short(500);
            items.Add(new(name, WidgetNetwork.IsAllowed(poster, true) ? poster : "", caption,
                summary.Equals(name, StringComparison.OrdinalIgnoreCase) ? "" : summary));
        }
        if (items.Count == 0 && result.GetArrayLength() > 0) throw new InvalidDataException(categories ? "此列表没有带名称的分类。" : "此列表没有带片名的媒体条目。");
        return [.. items];
    }

    internal static WidgetListing[] Catalog(string json)
    {
        var data = JsonSerializer.Deserialize<JsonElement>(json);
        var list = (data.ValueKind == JsonValueKind.Array ? data : data.Get("widgets")).Items().Take(100).Select(x => new WidgetListing(
            x.Read("id"), x.Read("title", "name").Short(), x.Read("description").Short(320),
            x.Read("url"), x.Read("sha256").ToUpperInvariant())).Where(x => Identifier().IsMatch(x.Id) &&
            x.Title.Length > 0 && WidgetNetwork.IsAllowed(x.Url, true) && x.Url.IndexOfAny(['?', '#']) < 0 &&
            (x.Digest.Length == 0 || x.Digest.Length == 64 && x.Digest.All(char.IsAsciiHexDigit)))
            .DistinctBy(x => x.Id).ToArray();
        if (list.Length == 0) throw new InvalidDataException("清单中没有带 HTTPS 地址的组件。");
        return list;
    }
}
