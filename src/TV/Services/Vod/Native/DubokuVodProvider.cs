using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>Read the public independent video catalogue and its embedded MacCMS data, never page scripts.</summary>
internal sealed partial class DubokuVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private static readonly Uri Root = new("https://www.dbku.tv/");
    private static readonly Dictionary<string, string> Categories = new(StringComparer.Ordinal)
    {
        ["2"] = "连续剧", ["1"] = "电影", ["3"] = "综艺", ["4"] = "动漫"
    };

    public bool CanHandle(SourceSite site) => site.Type == 3 &&
        (site.Api.Equals("csp_DubokuCAT", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_WexAiDuBoKuGuard", StringComparison.OrdinalIgnoreCase));

    private async Task<IDocument> PageAsync(string path, CancellationToken token)
    {
        var html = await PublicCatalog.ReadAsync(http, new Uri(Root, path), token).ConfigureAwait(false);
        return await new HtmlParser().ParseDocumentAsync(html, token).ConfigureAwait(false);
    }

    private static string Cover(IElement? element)
    {
        var img = ExtractImageUrl(element, Root);
        return Uri.TryCreate(img, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.IdnHost is "image.tmdb.org" or "www.dbku.tv"
            ? uri.AbsoluteUri : "";
    }

    private async Task<CmsResponse> CatalogAsync(SourceSite site, string path, int page, CancellationToken token)
    {
        using var doc = await PageAsync(path, token).ConfigureAwait(false);
        if (doc.QuerySelector("input[name='verify'], img.verify_img") != null)
            throw new InvalidOperationException("站点要求完成访问验证，暂时不能搜索。");
        var result = new CmsResponse { Page = page, PageCount = page };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in doc.QuerySelectorAll("a[data-original][href^='/voddetail/']").Take(300))
        {
            var match = CardPath().Match(link.GetAttribute("href") ?? "");
            var id = match.Groups[1].Value;
            var name = CollapseSpaces(link.GetAttribute("title"));
            if (!PublicCatalog.NumericId(id) || name.Length == 0 || !seen.Add(id)) continue;
            result.List.Add(new VodItem
            {
                SiteKey = site.Key, SiteName = site.Name, Name = name, Id = id, Picture = Cover(link),
                Remarks = CollapseSpaces(link.QuerySelector(".pic-text, .pic-tag")?.TextContent)
            });
        }
        foreach (var link in doc.QuerySelectorAll(".myui-page a[href]"))
            if (int.TryParse(PageNumber().Match(link.GetAttribute("href") ?? "").Groups[1].Value, out var last))
                result.PageCount = Math.Max(result.PageCount, Math.Min(last, 500));
        return result;
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var result = await CatalogAsync(site, "/", 1, cancellationToken).ConfigureAwait(false);
        result.Categories = Categories.Select(p => new VodCategory { Id = p.Key, Name = p.Value }).ToList();
        return result;
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!Categories.ContainsKey(categoryId) || page is < 1 or > 500) throw new InvalidDataException("分类或页码无效。");
        return CatalogAsync(site, page == 1 ? $"/vodtype/{categoryId}.html" : $"/vodshow/{categoryId}--------{page}---.html",
            page, cancellationToken);
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length is 0 or > 200 || page is < 1 or > 500)
            return Task.FromResult(new CmsResponse { Page = page, PageCount = 1 });
        return CatalogAsync(site, $"/vodsearch/-------------.html?wd={Uri.EscapeDataString(keyword)}&page={page}", page, cancellationToken);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!PublicCatalog.NumericId(id)) throw new InvalidDataException("影片编号无效。");
        using var doc = await PageAsync($"/voddetail/{id}.html", cancellationToken).ConfigureAwait(false);
        var detail = doc.QuerySelector(".myui-content__detail") ?? throw new InvalidDataException("没有找到对应影片。");
        if (detail.QuerySelector("#rating")?.GetAttribute("data-id") is { Length: > 0 } actual && actual != id)
            throw new InvalidDataException("详情页与所选影片不一致。");
        string Label(string label)
        {
            var tag = detail.QuerySelectorAll("p.data span.text-muted")
                .FirstOrDefault(el => el.TextContent.Trim().TrimEnd('：', ':') == label);
            if (tag == null) return "";
            var fields = new List<string>();
            for (var element = tag.NextElementSibling; element?.LocalName == "a"; element = element.NextElementSibling)
                fields.Add(CollapseSpaces(element.TextContent));
            return string.Join("、", fields);
        }
        var item = new VodItem
        {
            Id = id, SiteKey = site.Key, SiteName = site.Name, Name = CollapseSpaces(detail.QuerySelector("h1")?.TextContent),
            Picture = Cover(doc.QuerySelector(".myui-content__thumb img, .myui-vodlist__thumb.picture img")),
            TypeName = Label("分类"), Year = Label("年份"), Area = Label("地区"), Actor = Label("主演"), Director = Label("导演"),
            Content = CollapseSpaces(doc.QuerySelector(".text-collapse .data, .text-collapse .sketch")?.TextContent)
        };
        var streams = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in doc.QuerySelectorAll(".myui-content__list a[href^='/vodplay/']").Take(4000))
        {
            var match = EpisodePath().Match(anchor.GetAttribute("href") ?? "");
            var label = SanitizeLabel(anchor.TextContent);
            if (!match.Success || match.Groups[1].Value != id || label.Length == 0 || !seen.Add(match.Value)) continue;
            var line = match.Groups[2].Value;
            if (!streams.TryGetValue(line, out var episodes)) streams.Add(line, episodes = []);
            episodes.Add($"{label}$dbku:{id}-{line}-{match.Groups[3].Value}");
        }
        item.PlayFrom = string.Join("$$$", streams.Keys.Select(k => streams.Count == 1 ? "独播库" : "独播库 " + k));
        item.PlayUrl = string.Join("$$$", streams.Values.Select(episodes => string.Join('#', episodes)));
        return item;
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!id.StartsWith("dbku:", StringComparison.Ordinal) || id.Length > 38)
            throw new InvalidDataException("播放编号无效。");
        var path = "/vodplay/" + id[5..] + ".html";
        var match = EpisodePath().Match(path);
        if (!match.Success) throw new InvalidDataException("播放编号无效。");
        var page = new Uri(Root, path);
        var html = await PublicCatalog.ReadAsync(http, page, token).ConfigureAwait(false);
        var data = PublicCatalog.ObjectAt(html, "var player_data =");
        if (ReadJsonString(data, "flag") != "play" || ReadJsonString(data, "id") != match.Groups[1].Value ||
            ReadJsonString(data, "sid") != match.Groups[2].Value || ReadJsonString(data, "nid") != match.Groups[3].Value ||
            ReadJsonInt(data, "points", -1) != 0 || ReadJsonInt(data, "preview") != 0 ||
            ReadJsonInt(data, "need_login") != 0 || ReadJsonString(data, "from") != "vidjs25")
            throw new InvalidDataException("该集未提供可直接播放的公开线路。");
        var media = DecodeMacUrl(ReadJsonString(data, "url"), ReadJsonInt(data, "encrypt"));
        if (!PublicCatalog.Media(media, ".dbokutv.com", out var uri) || uri?.IdnHost != "vid.dbokutv.com")
            throw new InvalidDataException("播放页没有返回受支持的媒体地址。");
        return new SpiderPlayResult(uri.AbsoluteUri, CreateBrowserHeaders(page), 0, 0, ReplaceHeaders: true)
            { UseHttpProxy = true };
    }

    [GeneratedRegex(@"\A/voddetail/([1-9][0-9]{0,13})\.html\z", RegexOptions.CultureInvariant)]
    private static partial Regex CardPath();

    [GeneratedRegex(@"\A/vodplay/([1-9][0-9]{0,13})-([1-9][0-9]{0,2})-([1-9][0-9]{0,5})\.html\z", RegexOptions.CultureInvariant)]
    private static partial Regex EpisodePath();

    [GeneratedRegex(@"-{2,}([1-9][0-9]{0,2})---\.html(?:\?|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex PageNumber();
}
