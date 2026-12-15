using System.Collections.Concurrent;
using AngleSharp.Html.Parser;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>
/// Native provider for 💡聚剧┃四盘 (csp_Seedhub / csp_SeedhubGuard) backed by seedhub.cc.
/// Surfaces Cloudflare browser challenges cleanly via SiteVerificationRequiredException for user verification,
/// and resolves Quark/UC/Ali/Baidu share links natively via CloudDriveService.
/// </summary>
public sealed partial class SeedhubVodProvider(SourceHttpClient http, CloudDriveService cloud,
    Func<Uri, string, TimeSpan, CancellationToken, Task<string?>>? readBrowser = null) : INativePlaybackProvider
{
    private static readonly Uri[] Origins =
    [
        new("https://www.seedhub.cc/")
    ];

    private static readonly VodCategory[] DefaultCategories =
    [
        new() { Id = "1", Name = "电影" },
        new() { Id = "2", Name = "剧集" },
        new() { Id = "3", Name = "动漫" }
    ];

    public static bool Supports(SourceSite site) => site.Type == 3 &&
        (site.Api.Equals("csp_SeedhubGuard", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_Seedhub", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_SeedHubAmns", StringComparison.OrdinalIgnoreCase));

    public bool CanHandle(SourceSite site) => Supports(site);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var (doc, pageUri) = await FetchHtmlAsync(site, "/", cancellationToken).ConfigureAwait(false);
        return new CmsResponse
        {
            HomeCategoryName = "最新资源",
            Categories = [.. DefaultCategories],
            List = ParseCards(doc, pageUri, site),
            Page = 1,
            PageCount = 1
        };
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        var path = $"/categories/{Uri.EscapeDataString(categoryId)}/movies/?page={page}";
        var (doc, pageUri) = await FetchHtmlAsync(site, path, cancellationToken).ConfigureAwait(false);
        var items = ParseCards(doc, pageUri, site);
        return new CmsResponse { List = items, Page = page, PageCount = items.Count > 0 ? page + 1 : page, Total = items.Count };
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0) return new CmsResponse { Page = page, PageCount = 1 };
        page = Math.Max(1, page);
        var path = $"/s/{Uri.EscapeDataString(keyword)}/" + (page == 1 ? "" : $"?page={page}");
        var (doc, pageUri) = await FetchHtmlAsync(site, path, cancellationToken).ConfigureAwait(false);
        var items = ParseCards(doc, pageUri, site);
        return new CmsResponse { List = items, Page = page, PageCount = items.Count > 0 ? page + 1 : page, Total = items.Count };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var path = id.StartsWith('/') ? id : $"/movies/{id}/";
        if (!MovieIdRegex().IsMatch(path)) throw new InvalidDataException("SeedHub 影片编号无效。");
        var (doc, pageUri) = await FetchHtmlAsync(site, path, cancellationToken).ConfigureAwait(false);
        var title = doc.QuerySelector("h1")?.TextContent.Trim() ?? string.Empty;
        var pic = NativeSiteToolkit.ExtractImageUrl(doc.QuerySelector(".movie-poster img, img.poster, .cover img"), pageUri);
        var desc = NativeSiteToolkit.CollapseSpaces(doc.QuerySelector(".movie-intro, .intro, .summary, article p")?.TextContent);

        var lineNames = new List<string>();
        var lineUrls = new List<string>();
        await NativeSiteToolkit.AppendCloudShareLinesAsync(cloud, doc, lineNames, lineUrls, cancellationToken).ConfigureAwait(false);

        return new VodItem
        {
            Id = id,
            SiteKey = site.Key,
            SiteName = site.Name,
            Name = title,
            Picture = pic,
            Content = desc,
            PlayFrom = string.Join("$$$", lineNames),
            PlayUrl = string.Join("$$$", lineUrls)
        };
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (await NativeSiteToolkit.TryResolveDirectCloudShareAsync(cloud, id, token).ConfigureAwait(false) is { } direct)
            return direct;
        return new SpiderPlayResult(id, NativeSiteToolkit.CreateBrowserHeaders(), 1, 0);
    }

    // A browser verification belongs to one WebView2 profile and HTTPS
    // origin. Keep only a routing hint here. Cookies stay inside WebView2.
    private sealed record BrowserVisit(Uri Origin, long At);
    private readonly ConcurrentDictionary<string, BrowserVisit> _visited = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsBrowserOrigin(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        return host is "seedhub.cc" or "sidhub.cc" or "seeduck.cc" or "hubdog.cc" or "seedog.cc";
    }

    internal bool ConfirmBrowserCatalog(Uri requested, Uri displayed, IEnumerable<string> links)
    {
        if (readBrowser is null || !IsBrowserOrigin(requested) || !IsBrowserOrigin(displayed) ||
            !NativeSiteToolkit.IsSameSiteOrUpgrade(requested, displayed) ||
            !links.Take(120).Where(p => p != null && p.Length <= 80 && MovieIdRegex().IsMatch(p))
                .Distinct(StringComparer.Ordinal).Skip(1).Any()) return false;
        _visited[SiteSessionStore.NormalizeOrigin(requested)] =
            new BrowserVisit(new Uri(displayed, "/"), Environment.TickCount64);
        return true;
    }

    private static SiteVerificationRequiredException NeedCatalog(SourceSite site, Uri origin) =>
        new(site.Key, site.Name, new Uri(origin, "/"), SiteVerificationKind.SeedCatalog,
            "请在原站完成验证，影片目录出现后会自动返回。");

    private async Task<(IDocument Document, Uri FinalUri)> FetchHtmlAsync(SourceSite site, string relativePath,
        CancellationToken token)
    {
        var origins = NativeSiteToolkit.MergeConfiguredOrigins(site, Origins).ToArray();
        if (readBrowser is not null)
        {
            foreach (var declared in origins)
            {
                var key = SiteSessionStore.NormalizeOrigin(declared);
                if (!_visited.TryGetValue(key, out var visit)) continue;
                if (Environment.TickCount64 - visit.At >= (long)TimeSpan.FromHours(6).TotalMilliseconds)
                {
                    _visited.TryRemove(new(key, visit));
                    continue;
                }
                var target = new Uri(visit.Origin, relativePath);
                if (!MediaRequestHeaders.SameOrigin(visit.Origin, target)) throw new InvalidDataException("站点路径无效。");
                token.ThrowIfCancellationRequested();
                var html = await readBrowser(target, "body", TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(html)) throw new HttpRequestException("SeedHub 页面加载超时，请稍后刷新。");
                var doc = await new HtmlParser().ParseDocumentAsync(html, token).ConfigureAwait(false);
                if (IsChallengePage(doc))
                {
                    _visited.TryRemove(new(key, visit));
                    throw NeedCatalog(site, declared);
                }
                EnsureCatalog(doc, target);
                return (doc, target);
            }
        }
        try
        {
            var result = await NativeSiteToolkit.FetchHtmlAsync(http, site, origins, relativePath, "SeedHub", token,
                minHtmlLength: 400).ConfigureAwait(false);
            if (IsBrowserOrigin(result.FinalUri))
            {
                if (readBrowser != null && IsChallengePage(result.Document)) throw NeedCatalog(site, result.FinalUri);
                EnsureCatalog(result.Document, result.FinalUri);
            }
            return result;
        }
        catch (SiteVerificationRequiredException ex) when (readBrowser != null &&
            ex.Kind == SiteVerificationKind.BrowserChallenge && IsBrowserOrigin(ex.TargetUri))
        {
            throw NeedCatalog(site, ex.TargetUri);
        }
    }

    private static bool IsChallengePage(IDocument doc) =>
        doc.QuerySelector("#challenge-form, #challenge-running, #cf-challenge-running, #challenge-stage, #cf-error-details") != null ||
        doc.Title?.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) == true ||
        doc.Title?.Contains("Attention Required", StringComparison.OrdinalIgnoreCase) == true ||
        doc.Title?.Contains("请稍候", StringComparison.Ordinal) == true ||
        doc.Title?.Contains("安全验证", StringComparison.Ordinal) == true;

    private static void EnsureCatalog(IDocument doc, Uri target)
    {
        if (target.AbsolutePath == "/" && !doc.QuerySelectorAll("a[href*='/movies/']")
                .Any(a => TryMovieLink(target, a, out _)))
            throw new InvalidDataException("SeedHub 未返回影片目录，请稍后刷新。");
    }

    private static bool TryMovieLink(Uri page, IElement element, out string id)
    {
        id = "";
        if (!Uri.TryCreate(page, element.GetAttribute("href")?.Trim(), out var url) ||
            !NativeSiteToolkit.IsSameSiteOrUpgrade(page, url) || url.UserInfo.Length > 0) return false;
        var m = MovieIdRegex().Match(url.AbsolutePath);
        if (!m.Success) return false;
        id = m.Groups[1].Value;
        return true;
    }

    private static List<VodItem> ParseCards(IDocument doc, Uri pageUri, SourceSite site)
    {
        var items = new List<VodItem>();
        // Some layouts use separate links for the poster and the title.
        // Merge only links with an identical movie ID on this site.
        var cards = new Dictionary<string, (string Title, string Picture)>(StringComparer.Ordinal);
        foreach (var a in doc.QuerySelectorAll("a[href*='/movies/']"))
        {
            if (!TryMovieLink(pageUri, a, out var id)) continue;
            cards.TryGetValue(id, out var current);
            var image = a.QuerySelector("img");
            var title = NativeSiteToolkit.FirstNonEmpty(a.GetAttribute("title"),
                NativeSiteToolkit.CollapseSpaces(a.TextContent), current.Title, image?.GetAttribute("alt"));
            if (title is "点击查看海报" or "海报") title = "";
            var picture = NativeSiteToolkit.FirstNonEmpty(current.Picture, NativeSiteToolkit.ExtractImageUrl(image ?? a, pageUri));
            cards[id] = (title.TrimStart('#', ' '), picture);
        }
        foreach (var (id, data) in cards)
        {
            if (data.Title.Length == 0) continue;
            items.Add(new VodItem { Id = id, SiteKey = site.Key, SiteName = site.Name, Name = data.Title, Picture = data.Picture });
        }
        return items;
    }

    [GeneratedRegex(@"\A/movies/([0-9]{1,16})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MovieIdRegex();
}
