using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using TV.Models;
using TV.Services.Http;
using TV.Services.Cloud;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

// Fixed public indexes shared by several repositories. No repository cookies, JavaScript,
// account data or user-provided origins are used for the index pages. Share contents
// go through the standard cloud client, independently of the public index.
internal sealed class PublicIndexProvider(SourceHttpClient http, CloudDriveService? cloud = null) : INativePlaybackProvider
{
    private enum Index { None, Mai, Han, Snail, Share, Bot, Port, Series, Whale, Bus, Kk, Wabi, Tangdou }
    private static Index Identify(SourceSite site)
    {
        if (site.Type != 3 || site.Header.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return Index.None;
        if (site.Ext.ValueKind == JsonValueKind.Object && site.Api == "csp_HBleiJingCAT" && site.Key == "雷静" &&
            site.Name.Contains("雷静", StringComparison.Ordinal) && site.Ext.TryGetProperty("leijck", out _) &&
            site.Ext.EnumerateObject().All(p => p.Name is "leijck" or "tyitoken")) return Index.Whale;
        if (site.Ext.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return Index.None;
        return (site.Api, site.Key) switch
        {
            ("csp_HBTangDouCAT", "HBXingKong4K") when site.Name == "糖豆|网站" => Index.Tangdou,
            ("csp_HBWaBiBaBuCAT", "wbbb") when site.Name == "歪比|网站" => Index.Wabi,
            ("csp_DMbusAmns", "DMbus") when site.Name.Contains("贝斯") && site.Name.Contains("动漫") => Index.Bus,
            ("csp_SoKaKaGuard", "SoKaKa") when site.Name.Contains("卡卡") => Index.Kk,
            ("csp_MaiDuiDuiGuard", "粤迷") or ("csp_HBMaiDuiDuiCAT", "yuemi") when site.Name.Contains("粤迷") => Index.Mai,
            ("csp_WexAiHanXiaoQuanGuard", "WexHanXiaoQuan") when site.Name.Contains("韩剧") => Index.Han,
            ("csp_HxqAmns", "Hxq") when site.Name.Contains("韩剧") && site.Name.Contains("秒播") => Index.Han,
            ("csp_HBHanQuanCAT", "hanquan") when site.Name.Contains("韩圈") => Index.Han,
            ("csp_SheQuwonAmns", "SheQuwon") or ("csp_AiNewWoNiu4KGuard", "蜗牛") when site.Name.Contains("蜗牛") => Index.Snail,
            ("csp_SheQu123Amns", "SheQu123") when site.Name.Contains("123") => Index.Share,
            ("csp_AiPan1MeGuard", "AiPan1Me") when site.Name.Contains("盘迷") => Index.Share,
            ("csp_AiBotAmns", "AiBot") or ("csp_WexAiIkanBotGuard", "WexAiIkanBot") when site.Name.Contains("爱看") => Index.Bot,
            ("csp_HBDianYingGCAT", "dyg") when site.Name.Contains("电影港") => Index.Port,
            ("csp_HBMeijuMiCAT", "meijumi") when site.Name.Contains("美剧") => Index.Series,
            _ => Index.None
        };
    }

    public bool CanHandle(SourceSite site) => Supports(site);
    internal static bool Supports(SourceSite site) => Identify(site) != Index.None;
    internal static bool CanSearch(SourceSite site) => Identify(site) is Index.Snail or Index.Bus or Index.Kk or Index.Tangdou;
    internal static bool CatalogOnly(SourceSite site) => Identify(site) is Index.Mai or Index.Han or Index.Share or Index.Bot or Index.Snail or Index.Whale or Index.Bus or Index.Wabi;
    private static Uri Origin(Index index) => new(index switch
    {
        Index.Tangdou => "https://www.tangdoutv.com/",
        Index.Wabi => "https://wbbb1.com/",
        Index.Bus => "https://dmbus.cc/",
        Index.Kk => "https://www.kkpans.com/",
        Index.Whale => "https://www.leijing.xyz/",
        Index.Mai => "https://www.mddcloud.com.cn/",
        Index.Han => "https://www.hanxiaoquan.com/",
        Index.Snail => "https://wn4k.com/",
        Index.Share => "https://pan1.me/",
        Index.Bot => "https://www.ikanbot.com/",
        Index.Port => "https://www.dygangs.net/",
        Index.Series => "https://www.meijumi.net/",
        _ => throw new InvalidDataException("站点不匹配。")
    });

    private static (string Id, string Title)[] Sections(Index index) => index switch
    {
        Index.Tangdou => [("movie", "电影"), ("series", "剧集")],
        Index.Wabi => [("1", "电影"), ("2", "剧集"), ("3", "动漫"), ("4", "综艺")],
        Index.Bus => [("1", "国产动漫"), ("2", "日本动漫"), ("3", "欧美动漫"), ("4", "动漫电影")],
        Index.Kk => [("hot", "热门"), ("categories/short-drama", "短剧"), ("categories/top-250", "Top 250")],
        Index.Whale => [("42204681950354", "电影"), ("42204684250355", "剧集"), ("42212287587456", "影视原盘"),
                        ("42204792950357", "动漫"), ("42204697150356", "纪录"), ("42210356650363", "综艺")],
        Index.Mai => [("820fb1eaf0f411e78c9a246e967656d2", "电视剧"), ("ff8080816775403b01677d06c9e00d36", "综艺"),
                      ("ff80808180abdd5d0180cbbc438330d9", "VIP 尊享")],
        Index.Han => [("hot", "热门"), ("uptodate", "今日更新")],
        Index.Snail => [("1", "电影"), ("2", "连续剧"), ("3", "综艺"), ("4", "动漫")],
        Index.Share => [("index", "全部"), ("forum-59", "短剧")],
        Index.Bot => [("movie-热门", "热门电影"), ("tv-热门", "热门剧集"), ("movie-最新", "最新电影"), ("movie-经典", "经典电影")],
        Index.Port => [("ys", "最新电影"), ("bd", "经典高清"), ("gy", "国配电影"), ("gp", "经典港片"), ("dsj", "国剧"),
                       ("dsj1", "日韩剧"), ("yx", "美剧"), ("zy", "综艺"), ("dmq", "动漫"), ("jilupian", "纪录片")],
        Index.Series => [("usa", "美剧"), ("usa/xuanyi", "灵异惊悚"), ("usa/mohuan", "魔幻科幻"), ("usa/zuian", "动作谍战"),
                         ("usa/qinggan", "剧情历史"), ("usa/xiju", "喜剧"), ("usa/yiwu", "律政医务"), ("usa/katong", "动画")],
        _ => []
    };

    private static string Listing(Index index, string category, int page) => index switch
    {
        Index.Tangdou => page == 1 ? $"/{category}" : $"/{category}/page/{page}",
        Index.Wabi => $"/type/{category}.html",
        Index.Bus => page == 1 ? $"/list-{category}.html" : $"/list-{category}-{page}.html",
        Index.Kk => "/" + category + (page == 1 ? "" : $"?page={page}"),
        Index.Whale => "/?tagId=" + category + (page == 1 ? "" : $"&page={page}"),
        Index.Mai => "/tab/" + category,
        Index.Han => "/" + category,
        Index.Snail => page == 1 ? $"/vodtype/{category}/" : $"/vodtype/{category}-{page}/",
        Index.Share => page == 1 ? $"/?{category}.htm" : $"/?{category}-{page}.htm",
        Index.Bot => $"/hot/index-{category}" + (page == 1 ? "" : $"-p-{page}") + ".html",
        Index.Port => $"/{category}/" + (page == 1 ? "" : $"index_{page}.htm"),
        Index.Series => $"/{category}/" + (page == 1 ? "" : $"page/{page}/"),
        _ => throw new InvalidDataException()
    };

    private static bool Valid(Index index, string id) => id.Length is > 0 and <= 80 && index switch
    {
        Index.Tangdou => id != "archive" && char.IsAsciiLetterOrDigit(id[0]) &&
            char.IsAsciiLetterOrDigit(id[^1]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'),
        Index.Mai => id.Length == 32 && id.All(char.IsAsciiHexDigit),
        Index.Han => id.Length is >= 12 and <= 48 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
        Index.Port => Regex.IsMatch(id, @"\A[a-zA-Z0-9]{1,14}/[0-9]{8}/[0-9]{1,10}\z", RegexOptions.NonBacktracking),
        Index.None => false,
        _ => PublicCatalog.NumericId(id)
    };
    internal static Uri? TitlePage(SourceSite site, string id)
    {
        var index = Identify(site);
        if (!Valid(index, id)) return null;
        return new Uri(Origin(index), index switch
        {
            Index.Tangdou => $"movie/{id}",
            Index.Wabi => $"detail/{id}.html", Index.Bus => $"v/{id}.html", Index.Kk => $"resources/{id}",
            Index.Whale => $"thread?topicId={id}",
            Index.Mai => $"video/{id}.html", Index.Han => $"hxqdramas/{id}", Index.Share => $"?thread-{id}.htm",
            Index.Snail => $"voddetail/{id}/", Index.Bot => $"play/{id}", Index.Port => $"{id}.htm",
            Index.Series => $"{id}.html", _ => throw new InvalidDataException()
        });
    }

    private static string? Extract(Index index, string path)
    {
        var (prefix, suffix) = index switch
        {
            Index.Tangdou => ("/movie/", ""),
            Index.Wabi => ("/detail/", ".html"), Index.Bus => ("/v/", ".html"), Index.Kk => ("/resources/", ""),
            Index.Whale => ("/thread?topicId=", ""),
            Index.Mai => ("/video/", ".html"), Index.Han => ("/hxqdramas/", ""), Index.Snail => ("/voddetail/", "/"),
            Index.Share => ("/?thread-", ".htm"), Index.Bot => ("/play/", ""), Index.Port => ("/", ".htm"),
            Index.Series => ("/", ".html"), _ => throw new InvalidDataException()
        };
        if (path.Length <= prefix.Length + suffix.Length || !path.StartsWith(prefix, StringComparison.Ordinal) ||
            !path.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var id = path[prefix.Length..^suffix.Length];
        return Valid(index, id) ? id : null;
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        ReadAsync(site, "", 1, null, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        ReadAsync(site, categoryId, page, null, cancellationToken);

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        if (!CanSearch(site)) throw new NotSupportedException("本站仅支持分类浏览。");
        if (string.IsNullOrWhiteSpace(keyword) || keyword.Length > 128) throw new InvalidDataException("搜索词无效。");
        return ReadAsync(site, "", page, Uri.EscapeDataString(keyword.Trim()), cancellationToken);
    }

    private sealed record Summary(string Title, string Picture, string Remarks);
    // Some publishers display titles on the list and require a signed-in browser on detail.
    // Preserve only bounded, immutable public card data, isolated by the exact site instance.
    private readonly ConditionalWeakTable<SourceSite, Dictionary<(Index, string), Summary>> _cards = new();
    private static string Cover(Index index, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(Origin(index), raw, out var uri) ||
            !SourceHttpClient.IsPublicHttpAddress(uri) || !uri.IsDefaultPort) return "";
        var host = uri.IdnHost;
        if (index == Index.Tangdou && (!uri.AbsolutePath.StartsWith("/api/client/images/", StringComparison.Ordinal) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)) return "";
        if (host != Origin(index).Host && !(index switch
        {
            Index.Wabi => PublicCatalog.Poster(uri),
            Index.Bus => host.EndsWith(".qpic.cn", StringComparison.Ordinal) || host == "pic.rmb.bdstatic.com",
            Index.Mai => host.EndsWith(".mddcloud.com.cn", StringComparison.Ordinal) || host.EndsWith(".myqcloud.com", StringComparison.Ordinal),
            Index.Han => host.EndsWith(".hanxiaoquan.com", StringComparison.Ordinal),
            Index.Snail or Index.Bot => host.EndsWith(".doubanio.com", StringComparison.Ordinal),
            Index.Port => host == "www.66tutup.com",
            Index.Series => host == "tututu.wujinyuzhou.top",
            _ => false
        })) return "";
        return uri.Scheme == "https" ? uri.AbsoluteUri : new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
    }
    private static string Text(string? value) => value?.Trim() ?? "";
    private static VodItem Card(SourceSite site, string id, Summary card) => new()
    {
        SiteKey = site.Key, SiteName = site.Name, Id = id, Name = card.Title, Picture = card.Picture, Remarks = card.Remarks
    };

    private async Task<CmsResponse> ReadAsync(SourceSite site, string category, int page, string? search, CancellationToken token)
    {
        var index = Identify(site);
        var origin = Origin(index);
        var sections = Sections(index);
        bool home = category == "" && search == null;
        if (page is < 1 or > 5000 || home && page != 1 || category != "" && !sections.Any(x => x.Id == category))
            throw new InvalidDataException("目录或页码无效。");
        var result = new CmsResponse { Page = page, PageCount = page };
        if (page > 1 && index is Index.Mai or Index.Han or Index.Wabi) return result;
        if (home) result.Categories = sections.Select(x => new VodCategory { Id = x.Id, Name = x.Title }).ToList();
        string PathFor(int p) => search == null ? home ? "/" : Listing(index, category, p) : index switch
        {
            Index.Tangdou => p == 1 ? "/?q=" + search : $"/page/{p}?q={search}",
            Index.Bus => p == 1 ? "/s----------.html?wd=" + search : $"/s-{search}---------{p}.html",
            Index.Kk => p == 1 ? "/?search=" + search : $"/?page={p}&search={search}&sort=relevance",
            _ => p == 1 ? "/vodsearch/-------------/?wd=" + search : $"/vodsearch/{search}----------{p}---/"
        };
        var html = await PublicCatalog.ReadAsync(http, new Uri(origin, PathFor(page)), token).ConfigureAwait(false);
        // The same public directory is served as HTML or a single JSON string
        // depending on the response's negotiated representation.
        if (index == Index.Wabi && html.AsSpan().TrimStart().StartsWith("\"", StringComparison.Ordinal))
            html = JsonSerializer.Deserialize<string>(html) ?? "";
        using var doc = await PublicCatalog.ParseVisibleAsync(html, token).ConfigureAwait(false);
        var seen = new HashSet<string>();
        var next = new Uri(origin, PathFor(page + 1));
        foreach (var link in doc.QuerySelectorAll("a[href]"))
        {
            token.ThrowIfCancellationRequested();
            var href = link.GetAttribute("href");
            if (index == Index.Tangdou)
            {
                var rawPath = href?.Split('?', 2)[0];
                if (rawPath == null || rawPath.Contains("..", StringComparison.Ordinal) ||
                    rawPath.IndexOfAny(['\\', '%']) >= 0) continue;
            }
            if (!Uri.TryCreate(origin, href, out var url) || url.Host != origin.Host ||
                !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Fragment.Length != 0) continue;
            if (!home && index is not (Index.Mai or Index.Han or Index.Wabi) && page < 5000 && (url == next || index == Index.Share && url.Query.Split('&')[0] == next.Query))
                result.PageCount = page + 1;
            var id = Extract(index, index is Index.Share or Index.Whale ? url.PathAndQuery : url.AbsolutePath);
            if (id == null || seen.Contains(id)) continue;
            if (index == Index.Bus && !link.HasAttribute("data-bg")) continue;
            if (index == Index.Wabi && !link.ClassList.Contains("module-poster-item")) continue;
            if (index == Index.Tangdou && (!link.ClassList.Contains("movie-card") || url.Query.Length > 0)) continue;
            var image = link.QuerySelector("img");
            var title = index switch
            {
                Index.Share or Index.Whale => Text(link.TextContent),
                Index.Tangdou => Text(link.QuerySelector("h3")?.TextContent),
                _ => Text(image?.GetAttribute("alt"))
            };
            if (title.Length == 0) title = Text(link.GetAttribute("title"));
            if (title.Length is 0 or > 300 || index is Index.Series or Index.Port && image == null) continue;
            var picture = Cover(index, index == Index.Wabi ? image?.GetAttribute("data-original") : link.GetAttribute("data-bg") ?? image?.GetAttribute("data-src") ?? image?.GetAttribute("src"));
            var remark = index switch { Index.Wabi => ".module-item-note", Index.Tangdou => ".card-year", _ => ".video-meta" };
            var summary = new Summary(title, picture, Text(link.QuerySelector(remark)?.TextContent));
            seen.Add(id);
            result.List.Add(Card(site, id, summary));
            if (index is Index.Share or Index.Bot or Index.Mai or Index.Wabi)
            {
                var cache = _cards.GetOrCreateValue(site);
                lock (cache)
                {
                    if (cache.Count >= 600) cache.Remove(cache.Keys.First());
                    cache[(index, id)] = summary;
                }
            }
        }
        if (page == 1 && result.List.Count == 0 && (search == null || doc.QuerySelector(".mac_search, form.search_from, #home-search") == null))
            throw new InvalidDataException("页面未返回可识别的公开目录。");
        return result;
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var index = Identify(site);
        var page = TitlePage(site, id) ?? throw new InvalidDataException("站点条目标识无效。");
        Summary? summary = null;
        if (_cards.TryGetValue(site, out var cards))
            lock (cards) cards.TryGetValue((index, id), out summary);
        if (index is Index.Bot or Index.Share or Index.Wabi)
        {
            // These detail pages require browser verification or membership.
            if (summary == null) throw new InvalidDataException("请从站点目录重新打开这条记录。");
            return Card(site, id, summary with { Remarks = "仅目录" });
        }
        var html = await PublicCatalog.ReadAsync(http, page, cancellationToken).ConfigureAwait(false);
        using var doc = await PublicCatalog.ParseVisibleAsync(html, cancellationToken).ConfigureAwait(false);
        var title = index switch
        {
            Index.Tangdou => doc.QuerySelector(".detail-content h1")?.TextContent,
            Index.Bus => doc.QuerySelector("h1.v_title a")?.TextContent,
            Index.Kk => doc.QuerySelector("h1[itemprop=name]")?.TextContent,
            Index.Whale => doc.QuerySelector(".topicBox .title")?.TextContent,
            Index.Mai => doc.QuerySelector("img.seoImage")?.GetAttribute("alt") ?? summary?.Title,
            Index.Han => doc.QuerySelector("h1.series-title")?.TextContent,
            Index.Snail => doc.QuerySelector("h1.premium-title, h1.mobile-detail-title")?.TextContent,
            Index.Port => doc.QuerySelector(".title a")?.TextContent,
            _ => doc.QuerySelector("h1.entry-title")?.TextContent
        };
        if (string.IsNullOrWhiteSpace(title)) throw new InvalidDataException("暂时无法读取站点详情。");
        var cover = Cover(index, doc.QuerySelector("meta[property='og:image']")?.GetAttribute("content") ??
            doc.QuerySelector("#dede_content img, .detail-poster-wrapper img, .detail-poster img")?.GetAttribute("src"));
        var result = Card(site, id, new Summary(title.Trim(), cover.Length > 0 ? cover : summary?.Picture ?? "", "仅目录"));
        result.Content = Text(doc.QuerySelector(".detail-desc-text")?.TextContent ??
            doc.QuerySelector("meta[name=description]")?.GetAttribute("content"));
        if (index == Index.Kk)
        {
            var share = doc.QuerySelector("a[itemprop=contentUrl]")?.GetAttribute("href");
            if (Uri.TryCreate(share, UriKind.Absolute, out var target) && target.Scheme == "https" &&
                target.IsDefaultPort && target.UserInfo.Length == 0 && CloudShareLink.TryParse(share, out var link))
            {
                if (cloud != null)
                {
                    var files = await CloudSearchDetail.ReadAsync(cloud, site, id, link.ToShareUrl(), result.Name, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    files.Picture = result.Picture;
                    if (string.IsNullOrWhiteSpace(files.Content)) files.Content = result.Content;
                    return files;
                }
                result.PlayFrom = CloudSearchDetail.ProviderName(link.Provider);
                result.PlayUrl = "打开分享$" + link.ToShareUrl();
                result.Remarks = result.PlayFrom;
            }
        }
        if (index == Index.Whale)
        {
            // Never copy user-posted URLs, access codes or arbitrary markup into local metadata.
            result.Content = "";
            result.Remarks = "天翼云盘";
        }
        if (index == Index.Port)
        {
            var intro = doc.QuerySelectorAll("#dede_content div").SkipWhile(x =>
                !string.Concat(x.TextContent.Where(c => !char.IsWhiteSpace(c))).Contains("简介"))
                .Skip(1).Select(x => Text(x.TextContent)).FirstOrDefault(x => x.Length >= 10 && !x.Contains("magnet:"));
            result.Content = intro ?? "";
        }
        if (index == Index.Tangdou)
        {
            result.Content = Text(doc.QuerySelector(".synopsis-panel p")?.TextContent);
            result.Year = doc.QuerySelectorAll(".detail-tags > *").Select(x => Text(x.TextContent))
                .FirstOrDefault(x => x.Length == 4 && x.All(char.IsAsciiDigit)) ?? "";
            foreach (var credit in doc.QuerySelectorAll(".detail-content .credit-line"))
            {
                var line = Text(credit.TextContent);
                if (line.StartsWith("导演", StringComparison.Ordinal)) result.Director = line[2..].Trim();
                if (line.StartsWith("主演", StringComparison.Ordinal)) result.Actor = line[2..].Trim();
            }
        }
        if (index is Index.Port or Index.Series or Index.Tangdou)
        {
            var links = doc.QuerySelectorAll(index switch
            {
                Index.Port => "#dede_content a[href]",
                Index.Tangdou => ".resource-row .resource-actions a[href]",
                _ => "#xiabu a[href], .entry-content-2 a[href]"
            });
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var episodes = new List<string>();
            foreach (var link in links)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var raw = Text(link.GetAttribute("href"));
                var hash = Hash(raw);
                if (hash.Length == 0 || !seen.Add(hash)) continue;
                var label = Text(index == Index.Tangdou ? link.Closest(".resource-row")?.QuerySelector("h3")?.TextContent :
                    link.TextContent).Replace('#', '＃').Replace('$', '＄');
                if (index == Index.Tangdou && label.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) label = label[..^8];
                if (label.Length is 0 or > 80 || label.Contains("magnet:", StringComparison.OrdinalIgnoreCase)) label = "磁力";
                episodes.Add($"{episodes.Count + 1} · {label}$magnet:?xt=urn:btih:{hash}");
            }
            if (episodes.Count > 0)
            {
                result.PlayFrom = "磁力";
                result.PlayUrl = string.Join('#', episodes);
                result.Remarks = $"{episodes.Count} 条磁力";
            }
        }
        return result;
    }

    private static string Hash(string raw)
    {
        const string prefix = "magnet:?xt=urn:btih:";
        if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
        var hash = raw[prefix.Length..].Split('&', 2)[0];
        return hash.Length == 40 && hash.All(char.IsAsciiHexDigit) ? hash : "";
    }

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Identify(site) == Index.Han && site.Api == "csp_HxqAmns" && AmnsVodProvider.SavedEpisode(site, id) is { } saved)
            return Task.FromResult(saved);
        if (Identify(site) is not (Index.Series or Index.Port or Index.Tangdou) || Hash(id) is not { Length: > 0 } hash)
            throw new InvalidDataException("无可用的磁力条目。");
        return Task.FromResult(new SpiderPlayResult("magnet:?xt=urn:btih:" + hash, new Dictionary<string, string>(), 0, 0));
    }
}
