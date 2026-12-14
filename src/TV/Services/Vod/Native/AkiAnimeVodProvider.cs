using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

// The public category form returns a numeric database ID and a separate, case-sensitive
// detail path. Only the latter identifies an episode. Never run the site's player code.
internal sealed partial class AkiAnimeVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    // The public form reports the whole archive, but explicitly returns code 2
    // beyond page 20. Do not loop through the remaining inaccessible pages.
    private const int LastPublicPage = 20;
    private static readonly Uri Root = new("https://www.akianime.cc/");

    public bool CanHandle(SourceSite site) =>
        site.Type == 3 && site.Ext.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null &&
        site.Api.Equals("csp_HBAkiAnimeCAT", StringComparison.OrdinalIgnoreCase) &&
        site.Key.Equals("aki", StringComparison.OrdinalIgnoreCase) && site.Name.Contains("Aki动漫", StringComparison.OrdinalIgnoreCase);

    private static string Cover(string? value) =>
        Uri.TryCreate(Root, value, out var uri) && uri.Scheme == "https" && uri.IdnHost == Root.IdnHost &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.AbsolutePath.StartsWith("/upload/vod/", StringComparison.Ordinal)
            ? uri.AbsoluteUri : "";

    private static async Task<IDocument> PageAsync(SourceHttpClient http, string path, CancellationToken token)
    {
        var html = await PublicCatalog.ReadAsync(http, new Uri(Root, path), token).ConfigureAwait(false);
        return await new HtmlParser().ParseDocumentAsync(html, token).ConfigureAwait(false);
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        using var doc = await PageAsync(http, "/", cancellationToken).ConfigureAwait(false);
        var result = new CmsResponse
        {
            Page = 1, PageCount = 1, HomeCategoryName = "推荐",
            Categories = [new() { Id = "20", Name = "新旧番剧" }, new() { Id = "21", Name = "动漫剧场" }]
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in doc.QuerySelectorAll("a.public-list-exp[href]"))
        {
            var id = CardPath().Match(link.GetAttribute("href") ?? "").Groups[1].Value;
            var name = CollapseSpaces(link.GetAttribute("title"));
            if (id.Length == 0 || name.Length == 0 || !seen.Add(id)) continue;
            result.List.Add(new VodItem
            {
                SiteKey = site.Key, SiteName = site.Name, Id = id, Name = name,
                Picture = Cover(link.QuerySelector("img")?.GetAttribute("data-src")),
                Remarks = CollapseSpaces(link.QuerySelector(".public-list-prb")?.TextContent)
            });
        }
        if (result.List.Count == 0) throw new InvalidDataException("Aki 动漫首页没有返回番剧。");
        return result;
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (categoryId is not ("20" or "21") || page is < 1 or > LastPublicPage) throw new InvalidDataException("分类或页码无效。");
        var headers = CreateBrowserHeaders(new Uri(Root, "/bgmshow/" + categoryId + "-----------.html"), includeOrigin: true);
        headers["X-Requested-With"] = "XMLHttpRequest";
        var response = await http.PostFormAsync(new Uri(Root, "/index.php/ds_api/vod").AbsoluteUri, new Dictionary<string, string>
        {
            ["type"] = categoryId, ["by"] = "time", ["page"] = page.ToString(CultureInfo.InvariantCulture)
        }, headers, 2 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.HasCloudflareChallenge)
            throw new HttpRequestException($"番剧分类暂不可用（HTTP {(int)response.StatusCode}）。");
        using var json = JsonDocument.Parse(response.Payload.Content);
        var data = json.RootElement;
        if (ReadJsonInt(data, "code") != 1 || PublicCatalog.Field(data, "list").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("未取得番剧分类。");
        var result = new CmsResponse { Page = page, PageCount = Math.Clamp(ReadJsonInt(data, "pagecount"), page, LastPublicPage) };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in PublicCatalog.Items(data, "list"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = CardPath().Match(ReadJsonString(row, "url")).Groups[1].Value;
            var name = CollapseSpaces(ReadJsonString(row, "vod_name"));
            if (id.Length == 0 || name.Length == 0 || !seen.Add(id)) continue;
            result.List.Add(new VodItem
            {
                Id = id, SiteKey = site.Key, SiteName = site.Name, Name = name, Picture = Cover(ReadJsonString(row, "vod_pic")),
                Actor = ReadJsonString(row, "vod_actor"), Remarks = ReadJsonString(row, "vod_remarks"), Blurb = ReadJsonString(row, "vod_blurb")
            });
        }
        if (result.List.Count == 0 && (page == 1 || PublicCatalog.Field(data, "list").GetArrayLength() > 0))
            throw new InvalidDataException("番剧分类未返回有效条目。");
        return result;
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        var result = new CmsResponse { Page = page, PageCount = 1 };
        if (page != 1 || string.IsNullOrWhiteSpace(keyword) || keyword.Length > 160) return result;
        var term = Uri.EscapeDataString(keyword.Trim()).Replace("%20", "+", StringComparison.Ordinal);
        using var doc = await PageAsync(http, "/bgmsearch/" + term + "-------------.html", cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in doc.QuerySelectorAll(".search-list"))
        {
            var href = row.QuerySelector(".detail-info a[href^='/bgmdetail/']")?.GetAttribute("href") ?? "";
            var id = CardPath().Match(href).Groups[1].Value;
            if (id.Length > 0 && seen.Add(id) && Metadata(row, site, id) is { Name.Length: > 0 } item)
                result.List.Add(item);
        }
        if (result.List.Count == 0 && doc.Title?.Contains("搜索结果", StringComparison.Ordinal) != true)
            throw new InvalidDataException("站点暂未返回搜索结果。");
        return result;
    }

    private static VodItem Metadata(IParentNode row, SourceSite site, string id)
    {
        var tags = row.QuerySelectorAll(".detail-info .slide-info-remarks").Select(t => CollapseSpaces(t.TextContent)).ToArray();
        string People(string role)
        {
            var group = row.QuerySelectorAll(".detail-info .partition").FirstOrDefault(g =>
                g.QuerySelector("strong")?.TextContent.Contains(role, StringComparison.Ordinal) == true);
            return group is null ? "" : string.Join("、", group.QuerySelectorAll("a").Select(a => CollapseSpaces(a.TextContent)).Where(t => t.Length > 0));
        }
        return new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Id = id,
            Name = CollapseSpaces(row.QuerySelector(".detail-info .slide-info-title")?.TextContent),
            Picture = Cover(row.QuerySelector(".detail-pic img")?.GetAttribute("data-src")),
            Remarks = tags.ElementAtOrDefault(0) ?? "", Year = tags.ElementAtOrDefault(1) ?? "", Area = tags.ElementAtOrDefault(2) ?? "",
            Director = People("导演"), Actor = People("演员"), TypeName = "动漫"
        };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var path = "/bgmdetail/" + id + ".html";
        if (!CardPath().IsMatch(path)) throw new InvalidDataException("番剧编号无效。");
        using var doc = await PageAsync(http, path, cancellationToken).ConfigureAwait(false);
        var item = Metadata(doc, site, id);
        if (item.Name.Length == 0) throw new InvalidDataException("番剧详情不可用。");
        item.Content = CollapseSpaces(doc.QuerySelector("meta[name='description']")?.GetAttribute("content"));
        var names = doc.QuerySelectorAll(".anthology-tab a.swiper-slide").Select(a =>
            SanitizeLabel(string.Concat(a.ChildNodes.OfType<IText>().Select(t => t.TextContent)))).ToArray();
        var lines = new List<(int Sid, string Name, string Episodes)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var groups = doc.QuerySelectorAll(".anthology-list-box");
        for (var i = 0; i < Math.Min(32, groups.Length); i++)
        {
            var episodes = new List<string>();
            var line = 0;
            foreach (var link in groups[i].QuerySelectorAll("a[href^='/bgmplay/']").Take(4000))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = EpisodePath().Match(link.GetAttribute("href") ?? "");
                var label = SanitizeLabel(link.TextContent);
                if (!match.Success || match.Groups[1].Value != id || label.Length == 0) continue;
                var sid = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                if (line != 0 && line != sid || !seen.Add(match.Value)) continue;
                line = sid;
                episodes.Add($"{label}$aki:{id}-{sid}-{match.Groups[3].Value}");
            }
            if (episodes.Count > 0)
                lines.Add((line, FirstNonEmpty(names.ElementAtOrDefault(i), "线路 " + line), string.Join('#', episodes)));
        }
        // Match the site's default play button, retaining all source labels and their own episode numbers.
        var ordered = lines.OrderBy(l => l.Sid).ToArray();
        item.PlayFrom = string.Join("$$$", ordered.Select(l => l.Name));
        item.PlayUrl = string.Join("$$$", ordered.Select(l => l.Episodes));
        return item;
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!id.StartsWith("aki:", StringComparison.Ordinal) || id.Length > 40) throw new InvalidDataException("分集编号无效。");
        var path = "/bgmplay/" + id[4..] + ".html";
        var match = EpisodePath().Match(path);
        if (!match.Success) throw new InvalidDataException("分集编号无效。");
        var page = new Uri(Root, path);
        var data = PublicCatalog.ObjectAt(await PublicCatalog.ReadAsync(http, page, token).ConfigureAwait(false), "var player_aaaa=");
        // "link" is the series landing episode (usually 1-1), not the current episode.
        var landing = EpisodePath().Match(ReadJsonString(data, "link"));
        if (ReadJsonString(data, "flag") != "play" || !landing.Success || landing.Groups[1].Value != match.Groups[1].Value ||
            ReadJsonString(data, "id") != match.Groups[1].Value || ReadJsonString(data, "sid") != match.Groups[2].Value ||
            ReadJsonString(data, "nid") != match.Groups[3].Value || ReadJsonInt(data, "points", -1) != 0 ||
            ReadJsonInt(data, "trysee", -1) != 0 || ReadJsonInt(data, "need_login") != 0 ||
            ReadJsonInt(data, "preview") != 0 || ReadJsonInt(data, "encrypt", -1) != 0)
            throw new InvalidDataException("该线路未提供当前分集的公开完整版。");
        var url = ReadJsonString(data, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 ||
            (ReadJsonString(data, "from"), uri.IdnHost) is not
                (("bfzym3u8", "v.fengbao14.com" or "v.fengbao15.com" or "c1.ddbbffcdn.com") or
                 ("lzm3u8", "v.lzcdn31.com" or "v.lzv40.com")) ||
            !PublicCatalog.Media(url, uri.IdnHost, out _))
            throw new InvalidDataException("此线路没有可直连的媒体地址，请切换其他线路。");
        return new SpiderPlayResult(uri.AbsoluteUri, CreateBrowserHeaders(page), 0, 0, ReplaceHeaders: true)
            { UseHttpProxy = true };
    }

    [GeneratedRegex(@"\A/bgmdetail/([0-9A-Za-z]{4,20})\.html\z", RegexOptions.CultureInvariant)]
    private static partial Regex CardPath();

    [GeneratedRegex(@"\A/bgmplay/([0-9A-Za-z]{4,20})-([1-9][0-9]{0,2})-([1-9][0-9]{0,4})\.html\z", RegexOptions.CultureInvariant)]
    private static partial Regex EpisodePath();
}
