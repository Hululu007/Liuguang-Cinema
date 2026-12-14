using System.Globalization;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>4K 指南 uses a WordPress book catalog, not a MacCMS video template.</summary>
internal sealed class ZhinanVodProvider(SourceHttpClient http, CloudDriveService cloud) : INativeVodProvider
{
    private static readonly Uri Origin = new("https://4kzn.com/");
    private static readonly (string Slug, string Title)[] Sections =
    [
        ("dianying", "电影"), ("zuixin-juji", "剧集"), ("top250", "豆瓣 Top 250"),
        ("xiliehj", "系列合集"), ("manwei", "漫威"), ("mztkn", "柯南剧场版")
    ];

    internal static bool Supports(SourceSite site)
    {
        if (site.Type != 3 || site.Header.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return false;
        return (site.Api, site.Key) switch
        {
            ("csp_AiNewZhiNan4KGuard", "原盘") => site.Name.Contains("原盘", StringComparison.Ordinal) &&
                site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined,
            ("csp_ZhinanAmns", "Zhinan") => site.Name.Contains("原盘", StringComparison.Ordinal) &&
                site.Ext.ValueKind == JsonValueKind.String && site.Ext.GetString() == site.Key,
            ("csp_4KZhinan", "指南") => site.Name.Contains("指南", StringComparison.Ordinal) &&
                site.Ext.ValueKind == JsonValueKind.Object && site.Ext.EnumerateObject().Count() == 1 &&
                PublicCatalog.Field(site.Ext, "site") is { ValueKind: JsonValueKind.Array } urls && urls.GetArrayLength() == 1 &&
                urls[0].ValueKind == JsonValueKind.String && urls[0].GetString()?.TrimEnd('/') is "https://4kzn.cc" or "https://4kzn.com",
            _ => false
        };
    }

    public bool CanHandle(SourceSite site) => Supports(site);
    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        IndexAsync(site, "zuixin", "", 1, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!Sections.Any(x => x.Slug == categoryId)) throw new InvalidDataException("指南分类无效。");
        return IndexAsync(site, categoryId, "", page, cancellationToken);
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(keyword) ? Task.FromResult(new CmsResponse { Page = page, PageCount = 1 }) :
            IndexAsync(site, "", keyword.Trim(), page, cancellationToken);

    private async Task<CmsResponse> IndexAsync(SourceSite site, string slug, string term, int page, CancellationToken token)
    {
        if (page is < 1 or > 10000) throw new InvalidDataException("指南页码无效。");
        var section = term.Length > 0 ? "" : "/books/" + slug;
        var path = section + (page > 1 ? FormattableString.Invariant($"/page/{page}") : "");
        if (term.Length > 0) path += "?post_type=book&s=" + Uri.EscapeDataString(term);
        var html = await PublicCatalog.ReadAsync(http, new Uri(Origin, path), token).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, token).ConfigureAwait(false);
        var response = new CmsResponse { Page = page, PageCount = page };
        if (slug == "zuixin")
        {
            response.HomeCategoryName = "最新影视";
            response.Categories = Sections.Select(s => new VodCategory { Id = s.Slug, Name = s.Title }).ToList();
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in doc.QuerySelectorAll(".book-item"))
        {
            token.ThrowIfCancellationRequested();
            var title = card.QuerySelector(".item-title a[href]");
            var link = title?.GetAttribute("href") ?? card.QuerySelector(".item-image")?.GetAttribute("href");
            var image = card.QuerySelector(".item-image img");
            var name = CollapseSpaces(title?.TextContent ?? image?.GetAttribute("alt"));
            if (name.Length == 0 || !TryBook(link, out var id) || !seen.Add(id)) continue;
            response.List.Add(new VodItem
            {
                Id = id, SiteKey = site.Key, SiteName = site.Name, Name = name,
                Picture = Cover(image), Remarks = CollapseSpaces(card.QuerySelector(".item-body .text-muted")?.TextContent)
            });
        }
        if (response.List.Count == 0 && term.Length == 0 && page == 1)
            throw new InvalidDataException("指南目录暂时不可用。");
        var prefix = section + "/page/";
        foreach (var link in doc.QuerySelectorAll("a[href*='/page/']"))
        {
            if (!Uri.TryCreate(Origin, link.GetAttribute("href"), out var uri) || uri.Scheme != Origin.Scheme ||
                uri.Authority != Origin.Authority || !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (int.TryParse(uri.AbsolutePath.AsSpan(prefix.Length).TrimEnd('/'), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n is > 0 and <= 10000) response.PageCount = Math.Max(response.PageCount, n);
        }
        return response;
    }

    private static bool TryBook(string? link, out string id)
    {
        id = "";
        if (!Uri.TryCreate(Origin, link, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0 ||
            !uri.IsDefaultPort || uri.IdnHost is not ("4kzn.com" or "4kzn.cc") ||
            !uri.AbsolutePath.StartsWith("/book/", StringComparison.Ordinal) ||
            !uri.AbsolutePath.EndsWith(".html", StringComparison.Ordinal) ||
            !PublicCatalog.NumericId(uri.AbsolutePath[6..^5])) return false;
        id = uri.AbsolutePath;
        return true;
    }

    private static string Cover(IElement? image)
    {
        var src = image?.GetAttribute("data-src") ?? image?.GetAttribute("src");
        return Uri.TryCreate(src, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.UserInfo.Length == 0 && uri.IsDefaultPort && uri.IdnHost is "img.alicdn.com" or "img.hddtool.com" or "4kzn.com" &&
            !uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? uri.AbsoluteUri : "";
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!TryBook(id, out var path)) throw new InvalidDataException("指南详情地址无效。");
        var html = await PublicCatalog.ReadAsync(http, new Uri(Origin, path), cancellationToken).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, cancellationToken).ConfigureAwait(false);
        var item = new VodItem { Id = id, Name = CollapseSpaces(doc.QuerySelector("h1.site-name")?.TextContent),
            Picture = Cover(doc.QuerySelector(".book-cover img")) };
        if (item.Name.Length == 0) throw new InvalidDataException("未找到指南影片。");
        var body = doc.QuerySelector(".site-content .panel-body.single");
        if (body != null)
        {
            foreach (var br in body.QuerySelectorAll("br")) br.Replace(doc.CreateTextNode("\n"));
            var plot = new List<string>();
            foreach (var paragraph in body.QuerySelectorAll("p"))
            foreach (var raw in paragraph.TextContent.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = CollapseSpaces(raw);
                var split = line.IndexOfAny([':', '：']);
                if (split is < 1 or > 12)
                {
                    if (line.Length > 10 && !line.Contains("://", StringComparison.Ordinal)) plot.Add(line);
                    continue;
                }
                var value = line[(split + 1)..].Trim();
                switch (line[..split].Trim())
                {
                    case "导演": item.Director = value; break;
                    case "主演": item.Actor = value; break;
                    case "类型": item.TypeName = value; break;
                    case "制片国家/地区": item.Area = value; break;
                    case "首播" or "上映日期" when value.Length >= 4 && value[..4].All(char.IsAsciiDigit):
                        item.Year = value[..4]; break;
                }
            }
            item.Content = string.Join("\n", plot);
        }
        // Do not consider links in comments, ads or recommendations.
        var rows = doc.QuerySelectorAll(".book-info .site-go a[href]").Select(x => x.GetAttribute("href"))
            .Where(x => x is not null && CloudShareLink.TryParse(x, out _)).Distinct().Take(24);
        return await WoggNativeProvider.AttachSharesAsync(site, item, rows, cloud, cancellationToken).ConfigureAwait(false);
    }
}
