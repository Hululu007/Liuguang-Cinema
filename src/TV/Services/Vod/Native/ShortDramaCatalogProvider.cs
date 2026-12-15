using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;
using static TV.Services.Vod.Native.PublicCatalog;

namespace TV.Services.Vod.Native;

// Only public web catalogs. Do not import app sessions, device signatures,
// player scripts, repository cookies or raw media links into saved episodes.
internal sealed class ShortDramaCatalogProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private enum Catalog { None, Hema, HemaComic, HongguoComic }
    private static readonly Uri Hema = new("https://www.kuaikaw.cn/");
    private static readonly Uri Hongguo = new("https://hongguoduanju.com/");

    private static Catalog Identify(SourceSite site)
    {
        if (site.Type != 3 || site.Header.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            site.Ext.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return Catalog.None;
        return (site.Api, site.Key, site.Name) switch
        {
            ("csp_HBHeMaCAT", "hema", "河马|软件") => Catalog.Hema,
            ("csp_ManJuAiHeMaGuard", "ManJuAiHeMa", "🍉漫短┃小马🍉") => Catalog.HemaComic,
            ("csp_ManJuAiHongGuoGuard", "ManJuAiHongGuo", "🍉漫短┃小红🍉") => Catalog.HongguoComic,
            _ => Catalog.None
        };
    }

    public bool CanHandle(SourceSite site) => Supports(site);
    internal static bool Supports(SourceSite site) => Identify(site) != Catalog.None;

    private static (string Id, string Name)[] Sections(Catalog catalog) => catalog switch
    {
        Catalog.Hema => [("0", "全部"), ("1129", "都市"), ("917", "喜剧"), ("444", "古装"),
            ("445-470", "悬疑"), ("714-1126", "家庭"), ("837", "亲情"), ("916", "穿越")],
        Catalog.HemaComic => [("1115-1589", "漫剧"), ("1646-1650", "2D漫"), ("1648-1652", "3D漫"),
            ("1694-1695", "小说漫"), ("1647-1651", "沙雕漫"), ("1696-1697", "仿真人动态漫")],
        Catalog.HongguoComic => [("comic-drama", "漫剧"), ("hot-comic-drama", "热播榜"), ("new-comic-drama", "新剧榜")],
        _ => throw new InvalidDataException("短剧站点配置已变更。")
    };

    private static bool Valid(Catalog catalog, string id) => catalog == Catalog.HongguoComic
        ? id is { Length: 19 } && id[0] != '0' && id.All(char.IsAsciiDigit)
        : catalog != Catalog.None && NumericId(id);

    internal static Uri? TitlePage(SourceSite site, string id)
    {
        var catalog = Identify(site);
        if (!Valid(catalog, id)) return null;
        return catalog == Catalog.HongguoComic ? new Uri(Hongguo, "/detail?series_id=" + id) : new Uri(Hema, "/drama/" + id);
    }

    private async Task<JsonElement> LoadAsync(Uri uri, CancellationToken token)
    {
        var html = await ReadAsync(http, uri, token).ConfigureAwait(false);
        var red = uri.Host == Hongguo.Host;
        var marker = red ? "_ROUTER_DATA = " : "<script id=\"__NEXT_DATA__\" type=\"application/json\">";
        if (html.IndexOf(marker, StringComparison.Ordinal) != html.LastIndexOf(marker, StringComparison.Ordinal))
            throw new InvalidDataException("原站页面包含多个数据源。");
        var state = ObjectAt(html, marker);
        var data = red ? Field(state, "loaderData") : Field(Field(state, "props"), "pageProps");
        if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("原站未提供公开的目录数据。");
        return data;
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var categories = Sections(Identify(site));
        var home = await GetCategoryAsync(site, categories[0].Id, 1, cancellationToken).ConfigureAwait(false);
        home.Categories = categories.Select(c => new VodCategory { Id = c.Id, Name = c.Name }).ToList();
        home.HomeCategoryId = categories[0].Id;
        return home;
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("此站点仅支持分类浏览。");
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        var catalog = Identify(site);
        var section = Sections(catalog).FirstOrDefault(c => c.Id == categoryId);
        if (page is < 1 or > 5000 || section.Id == null) throw new InvalidDataException("无效的短剧分类或页码。");
        var red = catalog == Catalog.HongguoComic;
        var ranking = red && section.Id != "comic-drama";
        var uri = red ? new Uri(Hongguo, (ranking ? "rank/" : "category/") + categoryId + (page == 1 ? "" : $"?page={page}"))
            : new Uri(Hema, "browse" + (categoryId == "0" && page == 1 ? "" : "/" + categoryId) + (page == 1 ? "" : "/" + page));
        var root = await LoadAsync(uri, cancellationToken).ConfigureAwait(false);
        int count;
        IEnumerable<JsonElement> books;
        if (red)
        {
            var data = Field(root, ranking ? "rank_" + categoryId + "/page" : "category_$");
            var listing = ranking ? Field(data, "content") : data;
            var paging = Field(listing, "pagination");
            var matches = ranking
                ? ReadJsonString(data, "rankKey") == (categoryId == "hot-comic-drama" ? "comic" : "comic-new")
                : ReadJsonString(Field(data, "categoryRoute"), "contentType") == "comic-drama";
            if (!matches || Field(listing, "isSuccess").ValueKind != JsonValueKind.True ||
                ReadJsonInt(paging, "pageNum") != page || ReadJsonString(data, "canonicalUrl") != uri.AbsoluteUri)
                throw new InvalidDataException("红果漫剧栏目或页码不匹配。");
            books = Items(listing, ranking ? "rankList" : "recommendList");
            count = ReadJsonInt(paging, "totalPages");
        }
        else
        {
            if (ReadJsonString(root, "typeName") != section.Name || ReadJsonInt(root, "page") != page ||
                ReadJsonString(root, "typeThreeId") != (categoryId == "0" && page == 1 ? "" : categoryId))
                throw new InvalidDataException("河马剧场栏目或页码不匹配。");
            books = Items(root, "bookList");
            count = ReadJsonInt(root, "pages");
        }
        var list = books.Take(100).Select(row => Card(site, catalog, row, ranking))
            .OfType<VodItem>().DistinctBy(i => i.Id).ToList();
        if (list.Count == 0 && page <= Math.Max(1, count)) throw new InvalidDataException("此页没有可识别的作品。");
        return new CmsResponse { Page = page, PageCount = Math.Clamp(count, page, 5000), Limit = list.Count, List = list };
    }

    private static string PosterUrl(string art, bool red, string id)
    {
        if (!Uri.TryCreate(art, UriKind.Absolute, out var cover) || cover.Scheme != "https" || !cover.IsDefaultPort ||
            cover.UserInfo.Length != 0 || cover.Fragment.Length != 0) return "";
        if (red) return cover.IdnHost is "p3-novel.byteimg.com" or "p6-novel.byteimg.com" &&
            cover.Query.Length == 0 && cover.AbsolutePath.StartsWith("/novel-pic/", StringComparison.Ordinal) ? art : "";
        if (cover.IdnHost != "seoali.zqkanshu.com" || !cover.AbsolutePath.StartsWith("/cppartner/", StringComparison.Ordinal) ||
            !cover.AbsolutePath.EndsWith("/" + id + ".jpg", StringComparison.Ordinal)) return "";
        if (cover.Query.Length == 0) return art;
        const string resize = "&imageView2/0/w/200/h/267";
        return cover.Query.StartsWith("?t=", StringComparison.Ordinal) && cover.Query.EndsWith(resize, StringComparison.Ordinal) &&
            NumericId(cover.Query[3..^resize.Length]) ? art : "";
    }

    private static VodItem? Card(SourceSite site, Catalog catalog, JsonElement row, bool ranking = false)
    {
        var red = catalog == Catalog.HongguoComic;
        var id = ReadJsonString(row, red ? (ranking ? "seriesId" : "series_id") : "bookId");
        var name = ReadJsonString(row, red ? (ranking ? "title" : "series_name") : "bookName").Trim();
        if (!Valid(catalog, id) || name.Length is 0 or > 200 || Field(row, "reservationOnly").ValueKind == JsonValueKind.True)
            return null;
        var tags = red ? Items(row, "tags").Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString() ?? "")
            : Items(row, "bookTypeThree").Select(t => ReadJsonString(t, "name"));
        var genres = tags.Where(t => t.Length is > 0 and <= 32).Distinct().Take(24).ToArray();
        if (catalog == Catalog.HemaComic && !genres.Contains("漫剧")) return null;
        var count = ReadJsonInt(row, red ? (ranking ? "episodeCount" : "episode_cnt") : "totalChapterNum");
        var art = ReadJsonString(row, red ? (ranking ? "cover" : "series_cover") : "coverWap");
        return new VodItem
        {
            Id = id, Name = name, SiteKey = site.Key, SiteName = site.Name, Picture = PosterUrl(art, red, id),
            Remarks = count is > 0 and <= 5000 ? $"{count} 集" : "", TypeName = string.Join(" · ", genres.Take(3)),
            Content = ReadJsonString(row, red ? (ranking ? "description" : "series_intro") : "introduction").Trim(),
            Actor = red ? "" : string.Join("、", new[] { ReadJsonString(row, "actor"), ReadJsonString(row, "actress") }
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct())
        };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var uri = TitlePage(site, id) ?? throw new InvalidDataException("作品编号无效。");
        var root = await LoadAsync(uri, cancellationToken).ConfigureAwait(false);
        var catalog = Identify(site);
        var red = catalog == Catalog.HongguoComic;
        var data = Field(root, "detail_page");
        if (red && Field(data, "isSuccess").ValueKind != JsonValueKind.True) throw new InvalidDataException("红果未返回作品详情。");
        var item = Card(site, catalog, red ? Field(data, "seriesDetail") : Field(root, "bookInfoVo"));
        if (item == null || item.Id != id) throw new InvalidDataException("作品详情与所选剧集不符。");
        if (red) return item; // The web player declares protectedPlayback.
        var episodes = FreeChapters(root).Select(x => $"第{x.Number}集" + "$" + id + "-" + x.Id).ToArray();
        if (episodes.Length > 0)
        {
            item.PlayFrom = "公开分集";
            item.PlayUrl = string.Join('#', episodes);
            item.Remarks = string.IsNullOrEmpty(item.Remarks) ? $"公开 {episodes.Length} 集" : $"{item.Remarks} · 公开 {episodes.Length} 集";
        }
        return item;
    }

    private static IEnumerable<(int Number, string Id, Uri Video)> FreeChapters(JsonElement data)
    {
        var seen = new HashSet<string>();
        var numbers = new HashSet<int>();
        foreach (var chapter in Items(data, "chapterList").Take(5000))
        {
            if (Field(chapter, "isCharge").ValueKind != JsonValueKind.String || ReadJsonString(chapter, "isCharge") != "0") continue;
            var id = ReadJsonString(chapter, "chapterId");
            var number = ReadJsonInt(chapter, "chapterIndex");
            var media = ReadJsonString(Field(chapter, "chapterVideoVo"), "mp4");
            if (!NumericId(id) || number is < 1 or > 5000 ||
                !Uri.TryCreate(media, UriKind.Absolute, out var url) || url.Scheme != "https" || !url.IsDefaultPort ||
                url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
                url.IdnHost != "dzzt-video.cbread.cn" || !url.AbsolutePath.EndsWith(".mp4", StringComparison.Ordinal) ||
                !url.Segments[^1].StartsWith(id + ".", StringComparison.Ordinal) || !seen.Add(id) || !numbers.Add(number)) continue;
            yield return (number, id, url);
        }
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var catalog = Identify(site);
        var parts = id.Split('-', 2);
        if (catalog is not (Catalog.Hema or Catalog.HemaComic) || parts.Length != 2 ||
            !NumericId(parts[1]) || TitlePage(site, parts[0]) is not { } page)
            throw new InvalidDataException("无效的公开分集。");
        var data = await LoadAsync(page, token).ConfigureAwait(false);
        // The publisher can withdraw or change access between visits.
        if (Card(site, catalog, Field(data, "bookInfoVo"))?.Id == parts[0] &&
            FreeChapters(data).FirstOrDefault(e => e.Id == parts[1]).Video is { } video)
            return new SpiderPlayResult(video.AbsoluteUri, CreateBrowserHeaders(Hema), 0, 0,
                ContentType: "video/mp4", ReplaceHeaders: true) { UseHttpProxy = true };
        throw new InvalidDataException("该集已不在原站的免费分集内。");
    }
}
