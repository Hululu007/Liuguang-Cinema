using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>The public video index. Keep its article URLs as IDs for existing bookmarks.</summary>
internal sealed partial class FirstAidVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private static readonly Uri Origin = new("https://m.youlai.cn/");
    private static readonly (string Key, string Name)[] Groups =
    [
        ("jjjn", "急救技能"), ("jtsh", "家庭生活"), ("jwzz", "急危重症"), ("cjss", "常见损伤"),
        ("dwzs", "动物致伤"), ("hyjj", "海洋急救"), ("zdjj", "中毒急救"), ("ywsg", "意外事故")
    ];

    public bool CanHandle(SourceSite site) => Supports(site);

    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Api.ToLowerInvariant() is "csp_firstaid" or "csp_firstaidguard" or "csp_firstaidcat";

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        IndexAsync(site, "", "", cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        page > 1 ? Task.FromResult(new CmsResponse { Page = page, PageCount = 1 }) :
            IndexAsync(site, categoryId, "", cancellationToken);

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        page > 1 ? Task.FromResult(new CmsResponse { Page = page, PageCount = 1 }) :
            IndexAsync(site, "", keyword.Trim(), cancellationToken);

    private async Task<CmsResponse> IndexAsync(SourceSite site, string category, string keyword, CancellationToken token)
    {
        var html = await PublicCatalog.ReadAsync(http, new Uri(Origin, "jijiu"), token).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, token).ConfigureAwait(false);
        var result = new CmsResponse { Page = 1, PageCount = 1, HomeCategoryName = "急救指南" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in doc.QuerySelectorAll(".jj-list-wrap"))
        {
            var banner = section.QuerySelector("img.block100")?.GetAttribute("src") ?? "";
            var index = Array.FindIndex(Groups, entry => banner.EndsWith("/title_" + entry.Key + ".png", StringComparison.Ordinal));
            if (index < 0) continue;
            var name = Groups[index].Name;
            var id = "jijiu|" + index;
            result.Categories.Add(new VodCategory { Id = id, Name = name });
            if (category.Length > 0 && id != category) continue;
            foreach (var link in section.QuerySelectorAll(".list-br3 a[href]"))
            {
                var title = CollapseSpaces(link.TextContent);
                var group = CollapseSpaces(link.Closest("dl")?.QuerySelector("dt h5")?.TextContent);
                if (title.Length == 0 || !Uri.TryCreate(Origin, link.GetAttribute("href"), out var article) ||
                    !Article().IsMatch(article.AbsoluteUri) || !seen.Add(article.AbsoluteUri) ||
                    keyword.Length > 0 && !(title + " " + group + " " + name).Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
                result.List.Add(new VodItem
                {
                    Id = article.AbsoluteUri, SiteKey = site.Key, SiteName = site.Name, Name = title,
                    // The section heading is a text banner shared by dozens of entries.
                    // Real cover art is only present on the individual video page.
                    TypeName = name, Remarks = group
                });
            }
        }
        if (result.Categories.Count == 0) throw new InvalidDataException("急救指南目录暂时不可用。");
        return result;
    }

    private static string Image(string? value, string host) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.IdnHost == host ? uri.AbsoluteUri : "";

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!Article().IsMatch(id)) throw new InvalidDataException("急救指南条目地址无效。");
        var html = await PublicCatalog.ReadAsync(http, new Uri(id), cancellationToken).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, cancellationToken).ConfigureAwait(false);
        var title = CollapseSpaces(doc.QuerySelector(".video-title.h1-title")?.TextContent);
        if (title.Length == 0) throw new InvalidDataException("急救指南中没有该条目。");
        var video = doc.QuerySelector("video#video");
        var media = video?.QuerySelector("source[src]")?.GetAttribute("src") ?? video?.GetAttribute("src") ?? "";
        var item = new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Id = id, Name = title,
            Picture = Image(video?.GetAttribute("poster") ?? doc.QuerySelector(".video-cover img")?.GetAttribute("src"), "file.youlai.cn"),
            Actor = CollapseSpaces(doc.QuerySelector("span.doc-name")?.TextContent),
            Content = CollapseSpaces(doc.QuerySelector(".img-text-con")?.TextContent)
        };
        if (Video().IsMatch(media))
        {
            item.PlayFrom = "有来医生";
            item.PlayUrl = SanitizeLabel(title) + "$" + media;
        }
        return item;
    }

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Video().IsMatch(id)) throw new InvalidDataException("该条目未提供公开教学视频。");
        return Task.FromResult(new SpiderPlayResult(id, CreateBrowserHeaders(Origin), 0, 0, ReplaceHeaders: true)
            { UseHttpProxy = true });
    }

    [GeneratedRegex(@"\Ahttps://m\.youlai\.cn/jijiu/article/[0-9a-zA-Z_-]{1,96}\.html\z", RegexOptions.CultureInvariant)]
    private static partial Regex Article();

    [GeneratedRegex(@"\Ahttps://vod\.youlai\.cn/(?:[a-zA-Z0-9_-]{1,96}/){1,6}[a-zA-Z0-9_-]{1,192}\.mp4\z", RegexOptions.CultureInvariant)]
    private static partial Regex Video();
}
