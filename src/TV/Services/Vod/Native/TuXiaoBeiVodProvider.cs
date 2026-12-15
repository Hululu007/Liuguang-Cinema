using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>
/// Pure C# native provider for 兔小贝 (csp_TuXiaoBei), serving catalog via bd.tuxiaobei.com
/// and direct MP4 playback without Java/JS execution.
/// </summary>
public sealed partial class TuXiaoBeiVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string BaseUrl = "https://bd.tuxiaobei.com/";
    private const string PlayReferer = "https://www.tuxiaobei.com/";

    private static readonly VodCategory[] DefaultCategories =
    [
        new() { Id = "api_2", Name = "儿歌" },
        new() { Id = "api_3", Name = "故事" },
        new() { Id = "api_4", Name = "国学" },
        new() { Id = "api_25", Name = "启蒙" },
        new() { Id = "sub_17", Name = "兔小贝原创儿歌" },
        new() { Id = "sub_16", Name = "睡前儿歌" },
        new() { Id = "sub_89", Name = "智慧成语故事" },
        new() { Id = "sub_84", Name = "安全教育" }
    ];

    public static bool Supports(SourceSite site) =>
        site.Type == 3 &&
        (site.Api.Equals("csp_TuXiaoBei", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_TuxiaobeiGuard", StringComparison.OrdinalIgnoreCase));

    public bool CanHandle(SourceSite site) => Supports(site);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var initial = await GetCategoryAsync(site, "api_2", 1, cancellationToken).ConfigureAwait(false);
        return new CmsResponse
        {
            HomeCategoryName = "儿歌推荐",
            Categories = DefaultCategories.Select(c => new VodCategory { Id = c.Id, Name = c.Name }).ToList(),
            List = initial.List,
            Page = 1,
            PageCount = initial.PageCount,
            Total = initial.Total
        };
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        var id = string.IsNullOrWhiteSpace(categoryId) ? "api_2" : categoryId.Trim();
        if (id.StartsWith("sub_", StringComparison.OrdinalIgnoreCase))
        {
            if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
            var subjectId = id[4..];
            if (!DigitsOnlyRegex().IsMatch(subjectId)) return new CmsResponse { Page = 1, PageCount = 1 };
            var html = await FetchTextAsync($"{BaseUrl}subject/{subjectId}", cancellationToken).ConfigureAwait(false);
            var items = await ParsePlayLinksAsync(site, html, id, cancellationToken).ConfigureAwait(false);
            return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
        }

        var typeId = id.StartsWith("api_", StringComparison.OrdinalIgnoreCase) ? id[4..] : id;
        if (!DigitsOnlyRegex().IsMatch(typeId)) typeId = "2";
        var url = $"{BaseUrl}list/mip-data?typeId={typeId}&page={page.ToString(CultureInfo.InvariantCulture)}&callback=jsonp";
        var raw = await FetchTextAsync(url, cancellationToken).ConfigureAwait(false);
        var match = JsonpRegex().Match(raw.Trim());
        var jsonText = match.Success ? match.Groups[1].Value : raw.Trim();
        using var document = JsonDocument.Parse(jsonText);
        var itemsList = new List<VodItem>();
        if (document.RootElement.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("items", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var vid = NativeSiteToolkit.ReadJsonString(entry, "video_id");
                var name = NativeSiteToolkit.ReadJsonString(entry, "name");
                if (!PublicCatalog.NumericId(vid) || string.IsNullOrWhiteSpace(name)) continue;
                var img = NormalizeImageUrl(NativeSiteToolkit.ReadJsonString(entry, "image"));
                var remarks = NativeSiteToolkit.FirstNonEmpty(
                    NativeSiteToolkit.ReadJsonString(entry, "duration_string"),
                    NativeSiteToolkit.ReadJsonString(entry, "play_num"));
                itemsList.Add(new VodItem
                {
                    Id = $"{vid}|||{id}",
                    Name = name,
                    Picture = img,
                    Remarks = remarks,
                    TypeName = NativeSiteToolkit.ReadJsonString(entry, "category_name"),
                    SiteKey = site.Key,
                    SiteName = site.Name
                });
            }
        }
        return new CmsResponse
        {
            List = itemsList,
            Page = page,
            PageCount = itemsList.Count > 0 && page < int.MaxValue ? page + 1 : page,
            Total = itemsList.Count
        };
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0 || page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var html = await FetchTextAsync($"{BaseUrl}search/index?key={Uri.EscapeDataString(keyword)}", cancellationToken).ConfigureAwait(false);
        var items = await ParsePlayLinksAsync(site, html, "search", cancellationToken).ConfigureAwait(false);
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var vid = ExtractVideoId(id);
        var html = await FetchTextAsync($"{BaseUrl}play/{vid}", cancellationToken).ConfigureAwait(false);
        var title = CleanTitle(MatchGroup(H1TitleRegex(), html) ?? MatchGroup(HtmlTitleRegex(), html) ?? $"兔小贝视频 {vid}");
        var mp4 = ExtractMp4Url(html);
        var poster = MatchGroup(PosterAttrRegex(), html) ?? MatchGroup(PosterFallbackRegex(), html) ?? string.Empty;
        var playTarget = mp4.Length > 0 ? mp4 : vid;
        return new VodItem
        {
            Id = id,
            Name = title,
            Picture = NormalizeImageUrl(poster),
            PlayFrom = "兔小贝",
            PlayUrl = $"{NativeSiteToolkit.SanitizeLabel(title)}${playTarget}",
            SiteKey = site.Key,
            SiteName = site.Name
        };
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        var candidate = id.Trim();
        if (!IsVideo(candidate, out var mediaUri))
        {
            var vid = ExtractVideoId(candidate);
            var html = await FetchTextAsync($"{BaseUrl}play/{vid}", token).ConfigureAwait(false);
            var mp4 = ExtractMp4Url(html);
            if (!IsVideo(mp4, out mediaUri))
                throw new InvalidDataException("兔小贝未能解析出有效视频地址。");
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = NativeSiteToolkit.BrowserUserAgent,
            ["Referer"] = PlayReferer
        };
        return new SpiderPlayResult(mediaUri!.AbsoluteUri, headers, 0, 0);
    }

    private Task<string> FetchTextAsync(string url, CancellationToken token) =>
        PublicCatalog.ReadAsync(http, new Uri(url), token);

    // The subject and search pages use two links to the same /play/id:
    // the first has only an image, the next the title, type and duration.
    private static async Task<List<VodItem>> ParsePlayLinksAsync(SourceSite site, string html, string tag, CancellationToken token)
    {
        using var document = await PublicCatalog.ParseVisibleAsync(html, token).ConfigureAwait(false);
        var links = new Dictionary<string, VodItem>(StringComparer.Ordinal);
        var root = new Uri(BaseUrl);
        foreach (var link in document.QuerySelectorAll("a[href]"))
        {
            token.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(root, link.GetAttribute("href"), out var target) ||
                target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo.Length > 0 ||
                target.IdnHost is not ("bd.tuxiaobei.com" or "www.tuxiaobei.com") ||
                !target.AbsolutePath.StartsWith("/play/", StringComparison.Ordinal)) continue;
            var vid = target.AbsolutePath[6..];
            if (vid.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) vid = vid[..^5];
            if (!PublicCatalog.NumericId(vid)) continue;
            if (!links.TryGetValue(vid, out var item))
            {
                if (links.Count >= 1000) continue;
                links[vid] = item = new VodItem { Id = $"{vid}|||{tag}", SiteKey = site.Key, SiteName = site.Name };
            }

            var image = link.QuerySelector("mip-img, img");
            if (image != null && string.IsNullOrEmpty(item.Picture))
                item.Picture = NormalizeImageUrl(NativeSiteToolkit.FirstNonEmpty(image.GetAttribute("data-src"), image.GetAttribute("src")));
            var label = link.QuerySelector(".title, .tit")?.TextContent.Trim();
            if (!string.IsNullOrWhiteSpace(label))
                item.Name = label;
            else if (string.IsNullOrWhiteSpace(item.Name))
                item.Name = NativeSiteToolkit.FirstNonEmpty(link.GetAttribute("title"), image?.GetAttribute("title"),
                    image?.GetAttribute("alt"), link.ChildElementCount == 0 ? link.TextContent : null);
            if (link.QuerySelector(".sort") is { } type) item.TypeName = type.TextContent.Trim();
            if (link.QuerySelector(".time") is { } time) item.Remarks = time.TextContent.Trim();
        }
        return links.Values.Where(x => !string.IsNullOrWhiteSpace(x.Name)).ToList();
    }

    private static string ExtractVideoId(string raw)
    {
        var part = raw.Split("|||", 2)[0].Trim();
        return PublicCatalog.NumericId(part) ? part : throw new InvalidDataException("兔小贝视频编号无效。");
    }

    private static bool IsVideo(string value, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.IdnHost == "resource-cdn.tuxiaobei.com" && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.AbsolutePath.StartsWith("/video/", StringComparison.Ordinal) &&
        uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    private static string ExtractMp4Url(string html) =>
        MatchGroup(VideoSrcRegex(), html) ?? MatchGroup(Mp4FallbackRegex(), html) ?? string.Empty;

    private static string NormalizeImageUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(new Uri(BaseUrl), url.Trim(), out var poster) ||
            poster.Scheme != "https" || !poster.IsDefaultPort || poster.UserInfo.Length > 0 ||
            poster.IdnHost is not ("resource-cdn.tuxiaobei.com" or "bd.tuxiaobei.com" or "www.tuxiaobei.com") ||
            poster.AbsolutePath.EndsWith("/web_poster.jpg", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        return poster.AbsoluteUri;
    }

    private static string CleanTitle(string raw)
    {
        var title = WebUtility.HtmlDecode(raw).Trim();
        var sep = title.IndexOfAny(['-', '_', '—', '|']);
        if (sep > 1) title = title[..sep].Trim();
        return title;
    }

    private static string? MatchGroup(Regex regex, string input)
    {
        var match = regex.Match(input);
        return match.Success && match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();

    [GeneratedRegex(@"^jsonp\(([\s\S]*)\);?$", RegexOptions.CultureInvariant)]
    private static partial Regex JsonpRegex();

    [GeneratedRegex(@"<h1[^>]*>([^<]+)</h1>", RegexOptions.IgnoreCase)]
    private static partial Regex H1TitleRegex();

    [GeneratedRegex(@"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"video-src=""(https://resource-cdn\.tuxiaobei\.com/[^""]+\.mp4)""", RegexOptions.IgnoreCase)]
    private static partial Regex VideoSrcRegex();

    [GeneratedRegex(@"(https://resource-cdn\.tuxiaobei\.com/video/[^""'\s]+\.mp4)", RegexOptions.IgnoreCase)]
    private static partial Regex Mp4FallbackRegex();

    [GeneratedRegex(@"poster=""(https://resource-cdn\.tuxiaobei\.com/[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PosterAttrRegex();

    [GeneratedRegex(@"(https://resource-cdn\.tuxiaobei\.com/video/[^""'\s]+\.(?:png|jpg|jpeg|webp))", RegexOptions.IgnoreCase)]
    private static partial Regex PosterFallbackRegex();
}
