using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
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
            var html = await FetchTextAsync(site, $"{BaseUrl}subject/{subjectId}", cancellationToken).ConfigureAwait(false);
            var items = ParsePlayLinks(site, html, id);
            return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
        }

        var typeId = id.StartsWith("api_", StringComparison.OrdinalIgnoreCase) ? id[4..] : id;
        if (!DigitsOnlyRegex().IsMatch(typeId)) typeId = "2";
        var url = $"{BaseUrl}list/mip-data?typeId={typeId}&page={page.ToString(CultureInfo.InvariantCulture)}&callback=jsonp";
        var raw = await FetchTextAsync(site, url, cancellationToken).ConfigureAwait(false);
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
                if (vid.Length == 0 || name.Length == 0) continue;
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
            PageCount = itemsList.Count > 0 ? page + 1 : page,
            Total = itemsList.Count
        };
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0 || page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var html = await FetchTextAsync(site, $"{BaseUrl}search/index?key={Uri.EscapeDataString(keyword)}", cancellationToken).ConfigureAwait(false);
        var items = ParsePlayLinks(site, html, "search");
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var vid = ExtractVideoId(id);
        var html = await FetchTextAsync(site, $"{BaseUrl}play/{vid}", cancellationToken).ConfigureAwait(false);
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
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var mediaUri) ||
            !MediaRequestHeaders.IsHttpAddress(mediaUri) || !SourceHttpClient.IsPublicHttpAddress(mediaUri))
        {
            var vid = ExtractVideoId(candidate);
            var html = await FetchTextAsync(site, $"{BaseUrl}play/{vid}", token).ConfigureAwait(false);
            var mp4 = ExtractMp4Url(html);
            if (!Uri.TryCreate(mp4, UriKind.Absolute, out mediaUri) ||
                !MediaRequestHeaders.IsHttpAddress(mediaUri) || !SourceHttpClient.IsPublicHttpAddress(mediaUri))
                throw new InvalidDataException("兔小贝未能解析出有效视频地址。");
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = NativeSiteToolkit.BrowserUserAgent,
            ["Referer"] = PlayReferer
        };
        return new SpiderPlayResult(mediaUri.AbsoluteUri, headers, 0, 0);
    }

    private async Task<string> FetchTextAsync(SourceSite site, string url, CancellationToken token)
    {
        var headers = new Dictionary<string, string>(site.GetHeaders(), StringComparer.OrdinalIgnoreCase);
        headers.TryAdd("User-Agent", NativeSiteToolkit.BrowserUserAgent);
        headers["Referer"] = BaseUrl;
        var response = await http.GetExchangeAsync(url, headers, maxBytes: 4 * 1024 * 1024,
            cancellationToken: token, scopeRedirectHeaders: true).ConfigureAwait(false);
        if ((int)response.StatusCode is < 200 or >= 300)
            throw new HttpRequestException("兔小贝页面请求失败。", null, response.StatusCode);
        return SourceHttpClient.DecodeText(response.Payload.Content);
    }

    private static List<VodItem> ParsePlayLinks(SourceSite site, string html, string tag)
    {
        var items = new List<VodItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in PlayAnchorRegex().Matches(html))
        {
            var vid = match.Groups[1].Value;
            if (!seen.Add(vid)) continue;
            var body = match.Groups[2].Value;
            var img = NormalizeImageUrl(MatchGroup(ImgSrcRegex(), body) ?? string.Empty);
            var rawTitle = MatchGroup(TitleAttrRegex(), body) ?? MatchGroup(AltAttrRegex(), body) ?? StripTags(body);
            var title = CleanTitle(WebUtility.HtmlDecode(rawTitle));
            if (title.Length == 0) continue;
            items.Add(new VodItem
            {
                Id = $"{vid}|||{tag}",
                Name = title,
                Picture = img,
                SiteKey = site.Key,
                SiteName = site.Name
            });
            if (items.Count >= 60) break;
        }
        return items;
    }

    private static string ExtractVideoId(string raw)
    {
        var part = raw.Split("|||", 2)[0].Trim();
        var match = DigitsRegex().Match(part);
        if (!match.Success) throw new InvalidDataException("兔小贝视频编号无效。");
        return match.Value;
    }

    private static string ExtractMp4Url(string html) =>
        MatchGroup(VideoSrcRegex(), html) ?? MatchGroup(Mp4FallbackRegex(), html) ?? string.Empty;

    private static string NormalizeImageUrl(string url)
    {
        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith('/')) return BaseUrl.TrimEnd('/') + url;
        return url;
    }

    private static string CleanTitle(string raw)
    {
        var title = WebUtility.HtmlDecode(raw).Trim();
        var sep = title.IndexOfAny(['-', '_', '—', '|']);
        if (sep > 1) title = title[..sep].Trim();
        return title;
    }

    private static string StripTags(string html) => HtmlTagRegex().Replace(html, " ").Trim();

    private static string? MatchGroup(Regex regex, string input)
    {
        var match = regex.Match(input);
        return match.Success && match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"^jsonp\(([\s\S]*)\);?$", RegexOptions.CultureInvariant)]
    private static partial Regex JsonpRegex();

    [GeneratedRegex(@"<a\b[^>]*href=""(?:https?://[^""]+)?/play/(\d+)(?:\.html)?""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex PlayAnchorRegex();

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

    [GeneratedRegex(@"(?:data-src|src)=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex(@"title=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex TitleAttrRegex();

    [GeneratedRegex(@"alt=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex AltAttrRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
