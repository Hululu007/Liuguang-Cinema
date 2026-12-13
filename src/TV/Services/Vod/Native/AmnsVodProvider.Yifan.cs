using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TV.Models;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

public sealed partial class AmnsVodProvider
{
    private async Task<string> YifanBaseAsync(SourceSite site, CancellationToken token)
    {
        var state = State(site);
        if (state.YifanApi.Length > 0) return state.YifanApi;
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.YifanApi.Length > 0) return state.YifanApi;
            var declaration = await RequestAsync(site, "https://dataexbbff.github.io/rawTV.json", null, null, "GET", token).ConfigureAwait(false);
            if (!Uri.TryCreate(Text(declaration, "api"), UriKind.Absolute, out var api) || api.Scheme != "https" || !Public(api) || api.Query.Length > 0 || api.Fragment.Length > 0)
                throw new InvalidDataException("壹帆地址声明未提供有效的公共 HTTPS 接口。");
            return state.YifanApi = api.AbsoluteUri.TrimEnd('/');
        }
        finally { state.Gate.Release(); }
    }
    internal static string YifanSign(IReadOnlyDictionary<string, string> fields, long timestamp) =>
        Md5(string.Join("&", fields.Select(p => p.Key + "=" + p.Value)) + timestamp.ToString(CultureInfo.InvariantCulture) + "57688*1-331@");
    private Dictionary<string, string> YifanHeaders(SourceSite site, IReadOnlyDictionary<string, string> fields)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Fields("Accept", "*/*", "x-timestamp", time.ToString(CultureInfo.InvariantCulture), "x-sign", YifanSign(fields, time),
            "bundleid", "tv.ifvod.classic", "appversion", "2.3.6", "deviceinfo", "Windows desktop", "version", "TV3", "system", "TV",
            "deviceid", State(site).DeviceId, "User-Agent", "okhttp/3.12.0",
            // The reference wire format interprets Unix seconds as Date milliseconds.
            "If-Modified-Since", DateTimeOffset.FromUnixTimeMilliseconds(time).ToString("r", CultureInfo.InvariantCulture));
    }
    private async Task<JsonElement> YifanRequestAsync(SourceSite site, string path, Dictionary<string, string> fields, CancellationToken token) =>
        Required(await RequestAsync(site, await YifanBaseAsync(site, token).ConfigureAwait(false) + path, fields, YifanHeaders(site, fields), "GET", token).ConfigureAwait(false), "data", JsonValueKind.Object);
    private static List<VodItem> YifanCards(SourceSite site, JsonElement list) => Items(list).Select(v => Card(site, Text(v, "mediaId"), Text(v, "title"), Text(v, "coverImgUrl"), Text(v, "updateStatus", "resolutionDes"))).Where(v => v.Id.Length > 0 && v.Name.Length > 0).ToList();
    private async Task<CmsResponse> YifanHomeAsync(SourceSite site, CancellationToken token)
    {
        var data = await YifanRequestAsync(site, "/api/List/GetFilterTagsData", Fields("region", ""), token).ConfigureAwait(false);
        var sections = Items(Required(data, "list", JsonValueKind.Array)).ToArray();
        var blocks = sections.FirstOrDefault(v => Text(v, "name") == "全部版块");
        var categories = Items(Child(blocks, "list")).Select(v => new VodCategory { Id = Text(v, "classifyId"), Name = Text(v, "classifyName") }).Where(v => v.Id.Length > 0 && v.Name.Length > 0).ToList();
        var filters = new Dictionary<string, object>();
        foreach (var category in categories)
        {
            filters[category.Id] = sections.Where(v => Text(v, "name") != "全部版块").Select(v => new
            {
                key = Text(v, "name"), name = Text(v, "name"), value = Items(Child(v, "list")).Select(e => new { n = Text(e, "classifyName"), v = Text(e, "classifyId") }).ToArray()
            }).ToArray();
        }
        var home = await YifanRequestAsync(site, "/api/list/GetNavigationPage", Fields("categoryId", "2", "region", ""), token).ConfigureAwait(false);
        var rows = Items(Child(home, "list")).SelectMany(v => Items(Child(v, "rows"))).ToArray();
        return new CmsResponse { Categories = categories, Filters = JsonSerializer.SerializeToElement(filters), List = YifanCards(site, JsonSerializer.SerializeToElement(rows)) };
    }
    private async Task<CmsResponse> YifanCategoryAsync(SourceSite site, string category, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken token)
    {
        page = Math.Max(1, page);
        string Value(string key, string fallback) => filters?.GetValueOrDefault(key) ?? fallback;
        var ids = string.Join(",", Value("最新上传", "1_0"), category, Value("全部类型", "3_0"), Value("全部地区", "4_0"), Value("全部语言", "5_0"), Value("全部年份", "6_0"), Value("全部状态", "7_0"), Value("全部画质", "8_0"));
        var data = await YifanRequestAsync(site, "/api/List/GetConditionFilterData", Fields("ids", ids, "page", page.ToString(CultureInfo.InvariantCulture), "size", "30"), token).ConfigureAwait(false);
        return Page(YifanCards(site, Required(data, "list", JsonValueKind.Array)), page, 30);
    }
    private async Task<VodItem> YifanDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var data = await YifanRequestAsync(site, "/api/Video/VideoDetails", Fields("mediaId", id), token).ConfigureAwait(false);
        var item = Card(site, id, Text(data, "title"), Text(data, "coverImgUrl"), Text(data, "updateStatus"));
        item.Actor = Text(data, "actor"); item.Director = Text(data, "director"); item.Year = Text(data, "year"); item.Area = Text(data, "area"); item.Content = PlaybackParsing.StripHtml(Text(data, "description"));
        Lines(item, [("壹帆", Items(Required(data, "episodes", JsonValueKind.Array)).Select(v => (Text(v, "title"), id + "@@" + Text(v, "id"))))]);
        return item;
    }
    private async Task<CmsResponse> YifanSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var fields = Fields("_t", time);
        using var key = RSA.Create(2048);
        var headers = Fields("User-Agent", "okhttp-okgo/jeasonlzy", "Accept-Language", "zh-CN,zh;q=0.9", "lat", "0.0", "lng", "0.0",
            "bundleid", "com.cqcsy.ifvod", "appversion", "1.7.3", "system", "Android", "systemversion", "11", "deviceinfo", "Windows desktop",
            "deviceid", State(site).DeviceId, "version", "V3", "lang", "0", "x-timestamp", time, "x-pub", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        var root = await RequestAsync(site, Query(await YifanBaseAsync(site, token).ConfigureAwait(false) + "/api/List/GetTitleGetData", fields), Fields("SearchCriteria", keyword), headers, "JSON", token).ConfigureAwait(false);
        return new CmsResponse { PageCount = 1, List = YifanCards(site, Required(Required(root, "data", JsonValueKind.Object), "list", JsonValueKind.Array)) };
    }
    private async Task<SpiderPlayResult> YifanPlayAsync(SourceSite site, string id, CancellationToken token, QualityOption? quality = null)
    {
        var parts = id.Split("@@", 2);
        if (parts.Length != 2 || parts.Any(p => p.Length == 0)) throw new InvalidDataException("壹帆剧集标识无效。");
        var data = await YifanRequestAsync(site, "/api/Video/getplayData", Fields("mediaId", parts[0], "videoId", parts[1], "videoType", "1", "resolution", "", "lastMediaId", "", "liveLine", "", "subtitlePrefer", ""), token).ConfigureAwait(false);
        var options = Items(Required(data, "list", JsonValueKind.Array)).Where(v => Text(v, "mediaUrl").Length > 0).ToArray();
        if (options.Length == 0) throw new InvalidDataException("壹帆未提供可播放的视频地址，可能受片目或账号权限限制。");
        static int Height(string name) => name.Contains("4K", StringComparison.OrdinalIgnoreCase) ? 2160 :
            name.Contains("1080", StringComparison.Ordinal) ? 1080 : name.Contains("720", StringComparison.Ordinal) ? 720 : name.Contains("480", StringComparison.Ordinal) ? 480 : 0;
        var choices = options.Select((v, i) => new QualityOption(Text(v, "resolutionDes") is { Length: > 0 } name ? name : "线路 " + (i + 1), Height(Text(v, "resolutionDes"))) { ProviderId = 30000 + i }).ToArray();
        var index = quality?.ProviderId is >= 30000 and < 40000 ? Array.FindIndex(choices, q => q.ProviderId == quality.ProviderId) :
            quality?.Height is > 0 ? Array.FindIndex(choices, q => q.Height == quality.Height) : 0;
        if (index < 0) throw new NotSupportedException("壹帆未返回所选画质。");
        return Direct(site, Text(options[index], "mediaUrl"), new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" }) with
        { ProviderQualities = choices, ResolvedQuality = choices[index], ProviderVideoHeights = choices.Where(q => q.Height > 0).Select(q => q.Height).ToHashSet() };
    }
}
