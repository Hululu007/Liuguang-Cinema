using System.Globalization;
using System.Text.Json;
using TV.Models;

namespace TV.Services.Vod.Native;

public sealed partial class AmnsVodProvider
{
    private const string AiguaBase = "https://tvapi211.magicetech.com/hr_1_2_2/apptvapi/web/index.php/";
    internal static string AiguaSign(IReadOnlyDictionary<string, string> fields) => Md5("jI7POOBbmiUZ0lmi" + string.Join("&",
        fields.Where(p => p.Key != "sign" && p.Value.Length > 0).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)) + "D9ShYdN51ksWptpkTu11yenAJu7Zu3cR").ToUpperInvariant();
    private Dictionary<string, string> AiguaFields(SourceSite site, Dictionary<string, string> fields)
    {
        var state = State(site);
        foreach (var pair in Fields("product", "4", "ver", "1.2.2", "debug", "1", "appId", "1", "osType", "3", "marketChannel", "tv",
            "sysVer", Environment.OSVersion.Version.Major.ToString(CultureInfo.InvariantCulture), "time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            "packageName", "com.gzsptv.gztvvideo", "udid", state.DeviceId)) fields[pair.Key] = pair.Value;
        if (state.AiguaToken.Length > 0) fields["token"] = state.AiguaToken;
        if (state.AiguaAuth.Length > 0) fields["authcode"] = state.AiguaAuth;
        fields["sign"] = AiguaSign(fields);
        return fields;
    }
    private async Task EnsureAiguaAsync(SourceSite site, CancellationToken token)
    {
        var state = State(site);
        if (state.AiguaToken.Length > 0) return;
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.AiguaToken.Length > 0) return;
            var result = await RequestAsync(site, AiguaBase + "user/auth-login", AiguaFields(site, []), null, "JSON", token).ConfigureAwait(false);
            var data = Required(result, "data", JsonValueKind.Object);
            var value = Text(data, "user_token"); var auth = Text(data, "authcode");
            if (value.Length == 0 || auth.Length == 0) throw new InvalidDataException("爱瓜匿名会话未建立，服务器未返回 user_token/authcode；未使用参考包中的账号或缓存会话。");
            state.AiguaToken = value; state.AiguaAuth = auth;
        }
        finally { state.Gate.Release(); }
    }
    private async Task<JsonElement> AiguaRequestAsync(SourceSite site, string path, Dictionary<string, string> fields, CancellationToken token)
    {
        await EnsureAiguaAsync(site, token).ConfigureAwait(false);
        var root = await RequestAsync(site, AiguaBase + path, AiguaFields(site, fields), null, "JSON", token).ConfigureAwait(false);
        var data = Child(root, "data");
        if (data.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)) throw new InvalidDataException("爱瓜接口未返回有效数据。");
        return data;
    }
    private static List<VodItem> AiguaCards(SourceSite site, JsonElement list) => Items(list).Select(v => Child(v, "video").ValueKind == JsonValueKind.Object ? Child(v, "video") : v)
        .Where(v => Text(v, "video_id").Length > 0).Select(v => Card(site, Text(v, "channel_id") + "@" + Text(v, "video_id"), Text(v, "video_name"), Text(v, "cover"), Text(v, "flag"))).ToList();
    private async Task<CmsResponse> AiguaHomeAsync(SourceSite site, CancellationToken token)
    {
        var channels = await AiguaRequestAsync(site, "video/filter-header", [], token).ConfigureAwait(false);
        var categories = Items(channels).Select(v => new VodCategory { Id = Text(v, "channel_id"), Name = Text(v, "channel_name") }).Where(v => v.Id.Length > 0 && v.Name.Length > 0).ToList();
        var filters = Items(channels).Where(v => Text(v, "channel_id").Length > 0).ToDictionary(v => Text(v, "channel_id"), v => Items(Child(v, "search_box")).Select(f => new
        {
            key = Text(f, "field"), name = Text(f, "label"), value = Items(Child(f, "list")).Select(e => new { n = Text(e, "display"), v = Text(e, "value") }).ToArray()
        }).ToArray());
        var home = await AiguaRequestAsync(site, "video/index-tv", [], token).ConfigureAwait(false);
        return new CmsResponse { Categories = categories, Filters = JsonSerializer.SerializeToElement(filters), List = AiguaCards(site, Child(Items(home).FirstOrDefault(), "banner")) };
    }
    private async Task<CmsResponse> AiguaCategoryAsync(SourceSite site, string category, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken token)
    {
        page = Math.Max(1, page);
        var fields = Fields("channel_id", category, "area", filters?.GetValueOrDefault("area") ?? "0", "year", filters?.GetValueOrDefault("year") ?? "0",
            "sort", filters?.GetValueOrDefault("sort") ?? "0", "tag", filters?.GetValueOrDefault("tag") ?? "hot", "status", filters?.GetValueOrDefault("status") ?? "0",
            "page_num", page.ToString(CultureInfo.InvariantCulture), "page_size", "24");
        var data = await AiguaRequestAsync(site, "video/filter-video", fields, token).ConfigureAwait(false);
        return Page(AiguaCards(site, Required(data, "list", JsonValueKind.Array)), page, 24);
    }
    private async Task<CmsResponse> AiguaSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var root = await RequestAsync(site, "https://m.aigua8.com/video/search-result-more", Fields("keyword", keyword, "channel_id", ""),
            new Dictionary<string, string> { ["Referer"] = "https://m.aigua8.com/video/search-result?keyword=" + Uri.EscapeDataString(keyword), ["User-Agent"] = NativeSiteToolkit.BrowserUserAgent }, "GET", token).ConfigureAwait(false);
        return new CmsResponse { PageCount = 1, List = AiguaCards(site, Required(Required(root, "data", JsonValueKind.Object), "list", JsonValueKind.Array)) };
    }
    private async Task<VodItem> AiguaDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var parts = id.Split('@', 2);
        if (parts.Length != 2 || parts.Any(v => v.Length == 0)) throw new InvalidDataException("爱瓜资源标识无效。");
        var state = State(site);
        var data = await AiguaRequestAsync(site, "video/detail", Fields("channel_id", parts[0], "video_id", parts[1]), token).ConfigureAwait(false);
        var item = Card(site, id, Text(data, "video_name"), Text(data, "cover"), Text(data, "flag"));
        var lines = new Dictionary<string, List<(string Name, string Id)>>(StringComparer.Ordinal);
        foreach (var chapter in Items(Child(data, "chapters")))
            foreach (var source in Items(Child(chapter, "sourcelist")))
            {
                var name = Text(source, "source_name"); var address = Text(source, "source_url");
                if (name.Length == 0 || address.Length == 0) continue;
                if (!lines.TryGetValue(name, out var episodes)) lines[name] = episodes = [];
                episodes.Add((Text(chapter, "title"), address));
            }
        Lines(item, lines.Select(p => (p.Key, (IEnumerable<(string Name, string Id)>)p.Value)));
        // Only a validated HTTP origin is retained; never treat an arbitrary ad URL as a media origin.
        if (state.AiguaOrigin.Length == 0)
        {
            try
            {
                var metadata = await AiguaRequestAsync(site, "video/watchlog-videoid", Fields("video_id", parts[1]), token).ConfigureAwait(false);
                if (Child(metadata, "detailadvert").ValueKind == JsonValueKind.Object) metadata = Child(metadata, "detailadvert");
                var origin = Text(Child(metadata, "play_before"), "ad_skip_url");
                if (origin.Length == 0) origin = Text(Child(metadata, "pause"), "ad_skip_url");
                if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == "https" && Public(uri))
                    state.AiguaOrigin = uri.GetLeftPart(UriPartial.Authority) + "/";
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException)
            {
                // Optional ad metadata must not discard an otherwise valid episode list.
            }
        }
        return item;
    }
}
