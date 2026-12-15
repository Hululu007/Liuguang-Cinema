using System.Globalization;
using System.Text.Json;
using AngleSharp.Dom;
using TV.Models;
using TV.Services.Http;
using TV.Services.Playback;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

// These public sites publish MacCMS pages with different URL grammars.
// Bind each one to its actual repository identity. Never infer a host from the
// display name, run page scripts or import credentials or player configuration.
internal sealed partial class PublishedMacCmsProvider(SourceHttpClient http) : INativePlaybackProvider
{
    // All five published feeds return code 2 beyond page 20 despite reporting the entire database size.
    private const int PublicPageLimit = 20;
    private enum Directory { None, Miku, Reju, Hanju, Factory, Ole }

    private static Directory Identify(SourceSite site)
    {
        if (site.Type != 3 || site.Ext.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            site.Header.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return Directory.None;
        return (site.Key, site.Api, site.Name) switch
        {
            ("Olyy", "csp_OlyyAmns", "🌍┃欧乐┃墙外") => Directory.Ole,
            ("dmmiku", "csp_YsjCAT", "异世界|动漫") => Directory.Miku,
            ("rjtv", "csp_HBReJuTVCAT", "热剧|日韩") => Directory.Reju,
            ("hanjudada", "csp_HBHanJuDaCAT", "韩剧|网站") => Directory.Hanju,
            ("nfgc", "csp_HBNfgcCAT", "奈飞|网站") => Directory.Factory,
            _ => Directory.None
        };
    }

    public bool CanHandle(SourceSite site) => Supports(site);
    internal static bool Supports(SourceSite site) => Identify(site) != Directory.None;
    internal static bool CanSearch(SourceSite site) => Identify(site) is Directory.Reju or Directory.Factory or Directory.Miku or Directory.Ole;
    internal static bool CatalogOnly(SourceSite site) => Identify(site) is Directory.Miku or Directory.Hanju;

    private static Uri Root(Directory directory) => new(directory switch
    {
        Directory.Ole => "https://www.olehdtv.com/",
        Directory.Reju => "https://www.rjtvv.com/",
        Directory.Factory => "https://netflixgc.tv/",
        Directory.Miku => "https://www.dmmiku.com/",
        Directory.Hanju => "https://hanjudada.com/",
        _ => throw new InvalidDataException("站点配置已变更，请刷新仓库。")
    });

    private static string DetailPath(Directory directory) => directory switch
    {
        Directory.Miku or Directory.Ole => "/index.php/vod/detail/id/",
        Directory.Factory => "/voddetail/",
        Directory.Hanju => "/hanju/",
        _ => "/detail/"
    };

    internal static Uri? TitlePage(SourceSite site, string id)
    {
        var kind = Identify(site);
        return kind != Directory.None && ValidTitle(kind, id) ? new Uri(Root(kind), DetailPath(kind) + id + ".html") : null;
    }

    private static bool ValidTitle(Directory kind, string id) =>
        PublicCatalog.NumericId(id) && !(kind == Directory.Miku && id == "2965"); // site client download

    private static string? Between(string? path, string prefix)
    {
        if (path == null || path.Length <= prefix.Length + 5 || path.Length > 96 ||
            !path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith(".html", StringComparison.Ordinal)) return null;
        return path[prefix.Length..^5];
    }

    private static (string Id, string Name)[] Sections(Directory kind) => kind switch
    {
        Directory.Ole => [("1", "电影"), ("2", "连续剧"), ("3", "综艺"), ("4", "动漫")],
        Directory.Miku => [("22", "新番"), ("20", "完结")],
        Directory.Reju => [("20", "韩剧"), ("19", "日剧"), ("21", "泰剧"), ("2", "电影"), ("23", "韩影"), ("25", "日影"), ("24", "泰影")],
        Directory.Factory => [("1", "电影"), ("2", "连续剧"), ("3", "漫剧"), ("24", "纪录片"), ("23", "综艺")],
        _ => []
    };

    private static async Task<IDocument> ParseAsync(SourceHttpClient client, Uri address, CancellationToken token)
    {
        var body = await PublicCatalog.ReadAsync(client, address, token).ConfigureAwait(false);
        if (body.Contains("系统安全验证", StringComparison.Ordinal) || body.Contains("访问验证", StringComparison.Ordinal))
            throw new InvalidDataException("请在原站完成验证。");
        return await PublicCatalog.ParseVisibleAsync(body, token).ConfigureAwait(false);
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var kind = Identify(site);
        var root = Root(kind);
        var sections = Sections(kind);
        if (kind == Directory.Hanju)
        {
            using var doc = await ParseAsync(http, root, cancellationToken).ConfigureAwait(false);
            sections = doc.QuerySelectorAll("a[href^='/vodtype/']")
                .Select(a => (Id: Between(a.GetAttribute("href"), "/vodtype/") ?? "", Name: a.TextContent.Trim()))
                .Where(s => PublicCatalog.NumericId(s.Id) && s.Name.Length == 7 &&
                    s.Name.EndsWith("年韩剧", StringComparison.Ordinal) && s.Name[..4].All(char.IsAsciiDigit))
                .DistinctBy(s => s.Id).OrderByDescending(s => s.Name, StringComparer.Ordinal).Take(60).ToArray();
        }
        if (sections.Length == 0) throw new InvalidDataException("没有找到公开分类。");
        var home = await GetCategoryAsync(site, sections[0].Id, 1, cancellationToken).ConfigureAwait(false);
        home.HomeCategoryId = sections[0].Id;
        home.HomeCategoryName = sections[0].Name;
        home.Categories = sections.Select(x => new VodCategory { Id = x.Id, Name = x.Name }).ToList();
        return home;
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        var kind = Identify(site);
        if (page is < 1 or > 5000 || kind == Directory.Factory && page > PublicPageLimit || !PublicCatalog.NumericId(categoryId) ||
            (kind == Directory.Hanju ? categoryId.Length > 4 || page != 1 : !Sections(kind).Any(s => s.Id == categoryId)))
            throw new InvalidDataException("分类或页码无效。");
        return kind == Directory.Factory ? FactoryListAsync(site, categoryId, page, cancellationToken) :
            ReadCardsAsync(site, kind, categoryId, "", page, cancellationToken);
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        if (!CanSearch(site)) throw new NotSupportedException("此站只支持分类浏览。");
        if (page is < 1 or > 5000 || string.IsNullOrWhiteSpace(keyword) || keyword.Length > 100 || keyword.Any(char.IsControl))
            throw new InvalidDataException("关键词或页码无效。");
        return ReadCardsAsync(site, Identify(site), "", Uri.EscapeDataString(keyword.Trim()), page, cancellationToken);
    }

    private static string Listing(Directory kind, string category, string word, int page)
    {
        if (word.Length > 0)
        {
            if (kind is Directory.Miku or Directory.Ole)
                return page == 1 ? "/index.php/vod/search.html?wd=" + word : $"/index.php/vod/search/page/{page}/wd/{word}.html";
            return page == 1 ? "/vodsearch/-------------.html?wd=" + word : $"/vodsearch/{word}----------{page}---.html";
        }
        return kind switch
        {
            Directory.Ole => $"/index.php/vod/show/id/{category}/page/{page}.html",
            Directory.Miku => $"/index.php/vod/type/id/{category}" + (page > 1 ? $"/page/{page}" : "") + ".html",
            Directory.Hanju => $"/vodtype/{category}.html",
            _ => page == 1 ? $"/type/{category}.html" : $"/vodshow/{category}--------{page}---.html"
        };
    }

    private static string Cover(Directory kind, string? raw)
    {
        const string wrapper = "https://image.baidu.com/search/down?url=";
        if (raw == null || raw.Length > 1024) return "";
        if (kind == Directory.Factory && raw.StartsWith(wrapper, StringComparison.Ordinal))
            raw = raw[wrapper.Length..];
        if (!Uri.TryCreate(Root(kind), raw, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || !SourceHttpClient.IsPublicHttpAddress(uri) ||
            uri.HostNameType != UriHostNameType.Dns || !uri.AbsolutePath.StartsWith("/vod/", StringComparison.Ordinal) &&
            !uri.AbsolutePath.StartsWith("/upload/vod/", StringComparison.Ordinal)) return "";
        if (kind == Directory.Ole && uri.IdnHost != "static.olelive.com") return "";
        if (kind != Directory.Ole && uri.IdnHost != Root(kind).IdnHost &&
            (kind is Directory.Miku or Directory.Reju || !PublicCatalog.Poster(uri))) return "";
        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".webp" or ".png" ?
            uri.AbsoluteUri : "";
    }

    private async Task<CmsResponse> ReadCardsAsync(SourceSite site, Directory kind, string category, string word, int page, CancellationToken token)
    {
        using var doc = await ParseAsync(http, new Uri(Root(kind), Listing(kind, category, word, page)), token).ConfigureAwait(false);
        var selector = kind switch
        {
            Directory.Miku or Directory.Ole => word.Length == 0 ? ".vodlist_item a.vodlist_thumb" : ".searchlist_item a.vodlist_thumb",
            Directory.Hanju => ".img-list a.lianzai-img",
            Directory.Factory => ".search-list .detail-info a[href^='/voddetail/']",
            _ => ".hl-item-pic a.hl-item-thumb, .hl-list-item a.hl-item-thumb"
        };
        var rows = new List<VodItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in doc.QuerySelectorAll(selector))
        {
            token.ThrowIfCancellationRequested();
            if (kind == Directory.Ole && link.QuerySelectorAll("em").Any(e => e.TextContent.Contains("VIP", StringComparison.OrdinalIgnoreCase))) continue;
            var id = Between(link.GetAttribute("href"), DetailPath(kind));
            if (id == null || !ValidTitle(kind, id)) continue;
            var title = (link.GetAttribute("title") ?? link.QuerySelector(".slide-info-title")?.TextContent)?.Trim();
            if (string.IsNullOrEmpty(title) || title.Length > 250 || !seen.Add(id)) continue;
            var scope = kind == Directory.Factory ? link.Closest(".search-list") ?? link : link;
            var image = kind switch
            {
                Directory.Factory => scope.QuerySelector(".detail-pic img")?.GetAttribute("data-src"),
                Directory.Hanju => link.QuerySelector("img")?.GetAttribute("src"),
                _ => link.GetAttribute("data-original")
            };
            rows.Add(new VodItem
            {
                Id = id, SiteKey = site.Key, SiteName = site.Name, Name = title, Picture = Cover(kind, image),
                Remarks = scope.QuerySelector(".remarks, .pic_text, .slide-info-remarks, i:not([class])")?.TextContent.Trim() ?? "",
                Actor = kind == Directory.Hanju ? link.QuerySelector("p")?.TextContent.Trim() ?? "" : ""
            });
        }
        if (rows.Count == 0 && (word.Length == 0 || page == 1 && doc.QuerySelector("form") == null))
            throw new InvalidDataException("原站未返回可识别的目录。");
        var next = Listing(kind, category, word, page + 1);
        var hasMore = kind != Directory.Hanju && rows.Count > 0 && page < 5000 &&
            doc.QuerySelectorAll("a[href]").Any(a => string.Equals(a.GetAttribute("href"), next, StringComparison.OrdinalIgnoreCase));
        return new CmsResponse { Page = page, PageCount = hasMore ? page + 1 : page, Limit = rows.Count, List = rows };
    }

    private async Task<CmsResponse> FactoryListAsync(SourceSite site, string category, int page, CancellationToken token)
    {
        var root = Root(Directory.Factory);
        var headers = CreateBrowserHeaders(new Uri(root, "/vodshow/" + category + "-----------.html"));
        headers["X-Requested-With"] = "XMLHttpRequest";
        var fields = new Dictionary<string, string>
        {
            ["type"] = category, ["class"] = "", ["area"] = "", ["year"] = "", ["lang"] = "",
            ["version"] = "", ["state"] = "", ["letter"] = "", ["time"] = "", ["level"] = "0",
            ["weekday"] = "", ["by"] = "time", ["page"] = page.ToString(CultureInfo.InvariantCulture)
        };
        var exchange = await http.PostPublicDirectoryAsync(new Uri(root, "/index.php/ds_api/vod"), headers, fields, token).ConfigureAwait(false);
        if ((int)exchange.StatusCode != 200) throw new HttpRequestException($"目录服务暂时不可用（HTTP {(int)exchange.StatusCode}）。");
        using var json = JsonDocument.Parse(exchange.Payload.Content);
        var body = json.RootElement;
        if (ReadJsonInt(body, "code") != 1 || ReadJsonInt(body, "page") != page || PublicCatalog.Field(body, "list").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("原站未返回对应分页。");
        var list = new List<VodItem>();
        foreach (var row in PublicCatalog.Items(body, "list"))
        {
            var id = ReadJsonString(row, "vod_id");
            var name = ReadJsonString(row, "vod_name").Trim();
            if (!PublicCatalog.NumericId(id) || name.Length is 0 or > 250 ||
                ReadJsonString(row, "url") != "/voddetail/" + id + ".html") continue;
            list.Add(new VodItem
            {
                Id = id, SiteKey = site.Key, SiteName = site.Name, Name = name, Picture = Cover(Directory.Factory, ReadJsonString(row, "vod_pic")),
                Remarks = ReadJsonString(row, "vod_remarks"), Actor = ReadJsonString(row, "vod_actor"),
                Director = ReadJsonString(row, "vod_director"), Year = ReadJsonString(row, "vod_year"),
                Area = ReadJsonString(row, "vod_area"), Content = PlaybackParsing.StripHtml(ReadJsonString(row, "vod_blurb"))
            });
        }
        if (list.Count == 0 && page == 1) throw new InvalidDataException("原站没有返回可识别的影片。");
        var pages = Math.Clamp(ReadJsonInt(body, "pagecount"), page, PublicPageLimit);
        var limit = Math.Clamp(ReadJsonInt(body, "limit"), 1, 200);
        return new CmsResponse
        {
            Page = page, PageCount = pages, Limit = limit,
            Total = Math.Clamp(ReadJsonInt(body, "total"), 0, pages * limit),
            List = list.DistinctBy(i => i.Id).ToList()
        };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var uri = TitlePage(site, id) ?? throw new InvalidDataException("作品编号无效。");
        var kind = Identify(site);
        using var doc = await ParseAsync(http, uri, cancellationToken).ConfigureAwait(false);
        var (titleSelector, imageSelector, imageField, descriptionSelector) = kind switch
        {
            Directory.Ole => (".content_detail h2.title", ".detail_list_box a.vodlist_thumb", "data-original", ".content_desc.full_text"),
            Directory.Miku => (".content_detail h2.title", ".detail_list_box a.vodlist_thumb", "data-original", ".content_desc span"),
            Directory.Reju => (".hl-dc-title", ".hl-dc-pic .hl-item-thumb", "data-original", ".hl-content-text"),
            Directory.Hanju => (".detail-title h1", ".detail-pic img", "src", ".tjuqing"),
            _ => (".detail-info .slide-info-title", ".detail-pic img", "data-src", ".slide-info-desc")
        };
        var picture = doc.QuerySelector(imageSelector);
        var heading = doc.QuerySelector(titleSelector)?.TextContent.Trim();
        var title = kind == Directory.Hanju ? picture?.GetAttribute("alt")?.Trim() : heading;
        if (string.IsNullOrWhiteSpace(title) || title.Length > 250 || string.IsNullOrEmpty(heading) ||
            !heading.StartsWith(title, StringComparison.Ordinal)) throw new InvalidDataException("原站未返回匹配的详情。");
        var description = FirstNonEmpty(doc.QuerySelector(descriptionSelector)?.TextContent,
            doc.QuerySelector("meta[name='description']")?.GetAttribute("content")).Trim();
        var remarks = doc.QuerySelector(".detail-info .slide-info-remarks, .content_detail .pic_text")?.TextContent.Trim() ?? "";
        if (kind == Directory.Hanju)
        {
            remarks = heading[title.Length..].Trim();
            var score = doc.QuerySelector(".m-score-badge")?.TextContent;
            if (!string.IsNullOrEmpty(score) && remarks.EndsWith(score, StringComparison.Ordinal))
                remarks = remarks[..^score.Length].Trim();
        }
        var item = new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Id = id, Name = title, Picture = Cover(kind, picture?.GetAttribute(imageField)),
            Content = description == "暂无" ? "" : description, Remarks = remarks
        };
        if (CatalogOnly(site)) return item;
        if (kind == Directory.Ole) AddOlePlaylists(doc, item);
        else AddPlaylists(kind, doc, item);
        return item;
    }
}
