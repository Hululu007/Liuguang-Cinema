using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

// The browser handles the site's verification flow. Play-source identifiers from
// the metadata endpoint are not direct media and must not be promoted to episodes.
internal sealed class HuaziCatalogProvider(SourceHttpClient http) : INativeVodProvider
{
    private const string Root = "https://www.huazidm.com/";
    internal static bool Supports(SourceSite site) =>
        site is { Type: 3, Key: "huazi", Api: "csp_HBAnimeHuaziCAT" } && site.Name.Contains("花子") &&
        site.Header.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    public bool CanHandle(SourceSite site) => Supports(site);
    public static Uri? TitlePage(SourceSite site, string id) =>
        Supports(site) && PublicCatalog.NumericId(id) ? new Uri(Root + "vod/" + id) : null;

    private static VodItem? Card(SourceSite site, JsonElement row)
    {
        var id = ReadJsonString(row, "vodId");
        var title = ReadJsonString(row, "vodName");
        if (title.Length == 0 || TitlePage(site, id) == null) return null;
        var cover = ReadJsonString(row, "vodPic");
        if (!Uri.TryCreate(cover, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IdnHost != "p.qpic.cn" || !uri.IsDefaultPort || uri.UserInfo.Length != 0) cover = "";
        return new VodItem
        {
            Id = id, Name = title, SiteKey = site.Key, SiteName = site.Name, Picture = cover,
            Year = ReadJsonString(row, "vodYear"), Area = ReadJsonString(row, "vodArea"),
            Remarks = ReadJsonString(row, "vodRemarks"), TypeName = ReadJsonString(row, "vodClass"),
            Actor = ReadJsonString(row, "vodActor"), Director = ReadJsonString(row, "vodDirector"),
            Content = PlaybackParsing.StripHtml(ReadJsonStringAny(row, "vodContent", "vodBlurb"))
        };
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, "", 1, cancellationToken);

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (categoryId is not ("" or "all" or "week") || page is < 1 or > 5000) throw new InvalidDataException("花子分类或页码无效。");
        var hot = categoryId == "week";
        if (hot && page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var url = new Uri(Root + (hot ? "api/home/week-hot?limit=12" : $"api/videos?page={page}&pageSize=24"));
        using var doc = JsonDocument.Parse(await PublicCatalog.ReadAsync(http, url, cancellationToken).ConfigureAwait(false));
        var items = PublicCatalog.Items(doc.RootElement, "list").Select(row => Card(site, row)).OfType<VodItem>().DistinctBy(x => x.Id).ToList();
        if (page == 1 && items.Count == 0) throw new InvalidDataException("花子目录未返回作品。");
        var total = Math.Clamp(ReadJsonInt(doc.RootElement, "total"), items.Count, 120000);
        var result = new CmsResponse { Page = page, PageCount = hot ? 1 : Math.Max(1, (total + 23) / 24), List = items, Total = total };
        if (categoryId.Length == 0)
            result.Categories = [new() { Id = "all", Name = "全部" }, new() { Id = "week", Name = "本周热门" }];
        return result;
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        SpiderVodClient.SearchHuaziAsync(site, keyword, page, http, cancellationToken);

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (TitlePage(site, id) == null) throw new InvalidDataException("花子作品编号无效。");
        var json = await PublicCatalog.ReadAsync(http, new Uri(Root + "api/videos/" + id), cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var item = Card(site, PublicCatalog.Field(doc.RootElement, "data"));
        return item?.Id == id ? item : throw new InvalidDataException("花子未返回匹配的详情。");
    }
}
