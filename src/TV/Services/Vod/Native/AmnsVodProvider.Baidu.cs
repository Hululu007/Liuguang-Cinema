using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TV.Models;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

public sealed partial class AmnsVodProvider
{
    private const string BaiduBase = "https://mbd.baidu.com";
    private static readonly string[] BaiduSearchAttributes = ["title"];
    private async Task<JsonElement> BaiduRequestAsync(SourceSite site, string path, object body, CancellationToken token, bool detail = false)
    {
        var query = detail ? Fields("action", "feed", "cmd", "451", "service", "bdbox", "osname", "baiduboxapp", "osbranch", "a0") : Fields("service", "bdbox");
        using var response = JsonDocument.Parse(await RequestTextAsync(site, Query(BaiduBase + path, query), Fields("data", JsonSerializer.Serialize(body)),
            new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0 baiduboxapp/15.21.0.10 (Baidu; P1 11)" }, "FORM", token, State(site).BaiduCookies).ConfigureAwait(false));
        if (detail && Text(response.RootElement, "errno") == "-1")
            throw new SiteUnavailableException("百度短剧详情未通过当前会话校验（errno=-1），无法获取剧集。", "amns-bddj-session");
        return Required(response.RootElement, "data", JsonValueKind.Object).Clone();
    }
    private static IEnumerable<JsonElement> Descendants(JsonElement node, int depth = 0)
    {
        if (depth > 12) yield break;
        if (node.ValueKind == JsonValueKind.Object)
        {
            yield return node;
            foreach (var field in node.EnumerateObject())
                foreach (var child in Descendants(field.Value, depth + 1)) yield return child;
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray())
                foreach (var child in Descendants(item, depth + 1)) yield return child;
    }
    private static List<VodItem> BaiduCards(SourceSite site, JsonElement data) => Descendants(data)
        .Where(v => Text(v, "collId", "collection_id", "res_id").Length > 0 && Text(v, "title").Length > 0)
        .Select(v =>
        {
            var id = Text(v, "collId", "collection_id", "res_id");
            if (id.StartsWith("sv_", StringComparison.Ordinal)) id = id[3..];
            return Card(site, id, Text(v, "title"), Text(v, "img"), Text(v, "updateStatus", "update_schedule"));
        }).DistinctBy(v => v.Id, StringComparer.Ordinal).ToList();
    private async Task<CmsResponse> BaiduHomeAsync(SourceSite site, CancellationToken token)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var data = await BaiduRequestAsync(site, "/feedapi/v1/feedlist/sn", new
        {
            direction = "auto", refresh_type = 0, bundleVersion = "2.82.11", moduleName = "FeedSnShortVideo", subBundleVersion = "1.0.131.1",
            frontVerson = "1.0.0.0", type = "multi", source = "bdbox_feed_attentiontab", upload_ids = Array.Empty<string>(), info = new { apinfo = "0" },
            data = new { tab_id = "216", tab_name = "", is_sub = 0, last_update_time = 0, session_id = time.ToString(CultureInfo.InvariantCulture),
                click_id = State(site).DeviceId, refresh_index = 1, refresh_count = 1, refresh_state = 4, pre_render = 0, is_close_individual = 0,
                context = new { }, from = "feed", page = "feed_video_landing", source = "feed", component_version = "", pd = "feed",
                drama = new { themes = Array.Empty<string>(), isNewThemes = 1, cursor = "", from = "tab" }, refreshIndex = 1 }
        }, token).ConfigureAwait(false);
        var themes = Descendants(data).Where(v => Child(v, "types").ValueKind == JsonValueKind.Array && Text(v, "kind").Length > 0).ToArray();
        var categories = themes.Where(v => Text(v, "kind") == "综合").SelectMany(v => Items(Child(v, "types")))
            .Select(v => new VodCategory { Id = Text(v, "name"), Name = Text(v, "name") }).Where(v => v.Id.Length > 0).DistinctBy(v => v.Id).ToList();
        var filters = categories.ToDictionary(c => c.Id, c => themes.Where(v => Text(v, "kind") != "综合").Select(v => new
        { key = Text(v, "kind"), name = Text(v, "kind"), value = Items(Child(v, "types")).Select(e => new { n = Text(e, "name"), v = Text(e, "name") }).ToArray() }).ToArray());
        return new CmsResponse { Categories = categories, Filters = JsonSerializer.SerializeToElement(filters), List = BaiduCards(site, data) };
    }
    private async Task<CmsResponse> BaiduCategoryAsync(SourceSite site, string category, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken token)
    {
        page = Math.Max(1, page);
        var cursorKey = JsonSerializer.Serialize(new { category, filters = filters?.OrderBy(v => v.Key, StringComparer.Ordinal).ToArray(), page });
        var state = State(site);
        state.Cursors.TryGetValue(cursorKey, out var cursor);
        var themes = new List<object> { new { kind = "综合", names = new[] { category } } };
        if (filters is not null) themes.AddRange(filters.Select(p => (object)new { kind = p.Key, names = new[] { p.Value } }));
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var data = await BaiduRequestAsync(site, "/feedapi/v1/videoserver/playlets/list", new { data = new
        {
            extRequest = new { flow_tabid = "13" }, from = "feed", page = "channel_video_landing", pd = "feed", refreshIndex = page,
            cursor = cursor ?? "", theme = "", timestamp, version = Md5(timestamp.ToString(CultureInfo.InvariantCulture) + "v2"), themes
        } }, token).ConfigureAwait(false);
        var next = Text(data, "freshCursor");
        if (next.Length > 0)
        {
            if (state.Cursors.Count > 256) state.Cursors.Clear();
            state.Cursors[JsonSerializer.Serialize(new { category, filters = filters?.OrderBy(v => v.Key, StringComparer.Ordinal).ToArray(), page = page + 1 })] = next;
        }
        var response = Page(BaiduCards(site, data), page, 12);
        if (next.Length > 0) response.PageCount = page + 1;
        return response;
    }
    private async Task<CmsResponse> BaiduSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        page = Math.Max(1, page);
        var data = await BaiduRequestAsync(site, "/feedapi/v1/videoserver/playlets/search", new
        {
            query = keyword, page, attribute = BaiduSearchAttributes, fe_page_type = "search",
            extra = new { tab_id = "216", flow_tabid = "13", shortplay_source = "feed", from = "feed", tab_type = "搜索", sub_template = "playlet_search_result" }
        }, token).ConfigureAwait(false);
        var results = Child(data, "itemList");
        if (results.ValueKind != JsonValueKind.Array) return Page(BaiduCards(site, data), page, 12);
        var cards = new List<VodItem>();
        foreach (var entry in Items(results))
        {
            var id = Text(entry, "collId", "collection_id", "res_id", "nid");
            if (id.StartsWith("sv_", StringComparison.Ordinal)) id = id[(id.LastIndexOf('_') + 1)..];
            var title = Text(entry, "title");
            if (id.Length == 0 || title.Length == 0) continue;
            cards.Add(Card(site, id, title, Text(entry, "img"), Text(entry, "updateStatus", "label")));
        }
        return Page(cards.DistinctBy(c => c.Id, StringComparer.Ordinal).ToList(), page, 12);
    }
    private async Task<JsonElement> BaiduDetailPageAsync(SourceSite site, string id, int page, CancellationToken token)
    {
        var result = await BaiduRequestAsync(site, "/searchbox", new { data = new
        {
        extRequest = new { tLog = new { channel_id = "13", collection_nid_src = id, needStatistic = 1, pd = "feed", playlet_type = "playlet_theme",
            sub_pd = "channel_video_landing", sub_template = "playlet_theme", tab_id_src = "13" }, collection_nid_src = id, tab_channel_id = "13", flow_tabid = "" },
        device_static_score = "0.8779328", video_play_score = "100", playserver_params = new { ps = 100, srs = "1", ps2k = 100 }, page = "collection_detail_landing",
        hdid = State(site).DeviceId, info = new { apinfo = "0" }, clickId = State(site).DeviceId, resource_id = "5377", sc_tab = "heji", coll_id = id,
        offset_id = "", pd = "feed", from = "feed", offline = "0", pn = page
        } }, token, detail: true).ConfigureAwait(false);
        var data = Child(result, "451").ValueKind == JsonValueKind.Object ? Child(result, "451") : result;
        if (Child(data, "items").ValueKind != JsonValueKind.Array || Text(data, "collNum").Length == 0)
            throw new InvalidDataException("百度详情接口未返回 collNum/items（cmd=451），当前上游响应无法提供剧集列表。");
        return data;
    }
    private static SpiderPlayResult BaiduMedia(SourceSite site, string id)
    {
        if (id.Length is 0 or > 32768) throw new InvalidDataException("百度短剧的剧集地址无效，请重新打开详情。");
        try
        {
            var url = Utf8(Convert.FromBase64String(id));
            return Direct(site, url, new Dictionary<string, string> { ["User-Agent"] = NativeSiteToolkit.BrowserUserAgent });
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("百度短剧的剧集地址格式已变更，请重新打开详情。", ex);
        }
    }
    private static List<(string Name, string Id)> BaiduEpisodes(JsonElement data, int offset)
    {
        var episodes = new List<(string, string)>();
        foreach (var entry in Items(Child(data, "items")))
        {
            var item = Child(entry, "data");
            var info = Child(Child(Child(item, "prefetch"), "videoPrefetch"), "prefetchInfo");
            var address = Items(info).Select(v => Text(v, "url")).LastOrDefault(v =>
                Uri.TryCreate(v, UriKind.Absolute, out var uri) && Public(uri));
            if (address is null)
            {
                var direct = Text(item, "playUrl", "play_url", "videoUrl", "video_url");
                if (Uri.TryCreate(direct, UriKind.Absolute, out var uri) && Public(uri) &&
                    PlayUrlResolver.IsDirectMediaUrl(direct)) address = direct;
            }
            if (address is not null) episodes.Add((Text(item, "title", "position") is { Length: > 0 } title ? title : (offset + episodes.Count + 1).ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(Encoding.UTF8.GetBytes(address))));
        }
        return episodes;
    }
    private async Task<VodItem> BaiduDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var data = await BaiduDetailPageAsync(site, id, 0, token).ConfigureAwait(false);
        var item = Card(site, id, Text(data, "resourceTitle", "title", "collName"), Text(data, "cover", "img"), Text(data, "updateDescription", "totalPlayCnt"));
        item.Actor = Text(Child(data, "author"), "authorName"); item.Content = Text(data, "description");
        if (!int.TryParse(Text(data, "collNum"), out var count) || count is <= 0 or > 5000)
            throw new InvalidDataException("百度短剧未返回有效的剧集总数。");
        var episodes = new List<(string Name, string Id)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // cmd=451 can return ten episodes even when ps=100. Follow the server's offset.
        var offset = 0;
        while (true)
        {
            var size = Child(data, "items").GetArrayLength();
            var page = BaiduEpisodes(data, offset);
            if (size == 0 || page.Count != size || page.Any(e => !seen.Add(e.Id)))
                throw new InvalidDataException("百度短剧返回空页、重复剧集或缺少播放地址，无法获取完整列表。");
            episodes.AddRange(page);
            if (episodes.Count == count) break;
            var next = int.TryParse(Text(data, "nextPn"), out var pn) ? pn : offset + size;
            if (next != offset + size || next >= count || Text(data, "hasMore") == "0")
                throw new InvalidDataException("百度短剧返回的分页位置与集数不符，无法获取完整列表。");
            offset = next;
            data = await BaiduDetailPageAsync(site, id, offset, token).ConfigureAwait(false);
        }
        Lines(item, [("百度短剧", episodes)]);
        return item;
    }
}
