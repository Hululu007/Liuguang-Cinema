using System.Globalization;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using static TV.Services.Vod.Native.PublicCatalog;

namespace TV.Services.Vod.Native;

/// <summary>
/// User-selected public catalogue. The site's player bootstrap is not a media URL.
/// Keep unverified episode links out of playback, download and automatic line selection.
/// </summary>
internal sealed class XifanCatalogProvider(SourceHttpClient http) : INativeVodProvider
{
    private static readonly Uri Origin = new("https://next.xifanacg.com/");
    private static readonly (string Path, string Name, bool Paged)[] Sections =
    [
        ("browse", "全部番剧", true), ("rankings", "排行榜", false),
        ("browse/format/movie", "剧场版", true), ("browse/format/web", "网络动画", true),
        ("browse/status/finished", "已完结", true)
    ];

    public bool CanHandle(SourceSite site) => Supports(site);

    internal static Uri? TitlePage(SourceSite site, string id) =>
        Supports(site) && NumericId(id) ? new Uri(Origin, "anime/" + id) : null;

    private static bool Supports(SourceSite site) =>
        site.Type == 3 && site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Name.Contains("稀饭", StringComparison.Ordinal) && site.Name.Contains("动漫", StringComparison.Ordinal) &&
        (site.Api.ToLowerInvariant(), site.Key.ToLowerInvariant()) is
            ("csp_hbxifancat", "xifan") or ("csp_animexifanguard", "animexifan");

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        ReadIndexAsync(site, "recent", 1, false, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        var section = Sections.FirstOrDefault(x => x.Path == categoryId);
        if (section.Path is null || page is < 1 or > 10000) throw new InvalidDataException("番剧分类或页码无效。");
        if (!section.Paged && page != 1) return Task.FromResult(new CmsResponse { Page = page, PageCount = 1 });
        return ReadIndexAsync(site, section.Path, page, section.Paged, cancellationToken);
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new CmsResponse { Page = page, PageCount = 1 });
    }

    private async Task<CmsResponse> ReadIndexAsync(SourceSite site, string path, int page, bool paged, CancellationToken token)
    {
        var url = new Uri(Origin, page > 1 ? FormattableString.Invariant($"{path}?page={page}") : path);
        var html = await PublicCatalog.ReadAsync(http, url, token).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, token).ConfigureAwait(false);
        var result = new CmsResponse { Page = page, PageCount = page };
        if (path == "recent")
        {
            result.HomeCategoryName = "最近更新";
            result.Categories = Sections.Select(x => new VodCategory { Id = x.Path, Name = x.Name }).ToList();
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var foundList = false;
        foreach (var data in Metadata(doc))
        {
            if (Field(data, "@type").ToString() != "ItemList") continue;
            foundList = true;
            foreach (var row in Items(data, "itemListElement"))
            {
                token.ThrowIfCancellationRequested();
                if (ReadItem(site, Field(row, "item")) is { } item && seen.Add(item.Id)) result.List.Add(item);
            }
        }
        if (!foundList || (page == 1 && result.List.Count == 0))
            throw new InvalidDataException("稀饭动漫目录暂时不可用。");
        if (paged)
        {
            foreach (var link in doc.QuerySelectorAll("a[href]"))
            {
                if (!Uri.TryCreate(Origin, link.GetAttribute("href"), out var next) || next.Authority != Origin.Authority ||
                    next.Scheme != Origin.Scheme || next.AbsolutePath != url.AbsolutePath ||
                    !next.Query.StartsWith("?page=", StringComparison.Ordinal)) continue;
                if (int.TryParse(next.Query.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index is > 0 and <= 10000) result.PageCount = Math.Max(result.PageCount, index);
            }
        }
        return result;
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!NumericId(id)) throw new InvalidDataException("番剧编号无效。");
        var html = await PublicCatalog.ReadAsync(http, new Uri(Origin, "anime/" + id), cancellationToken).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, cancellationToken).ConfigureAwait(false);
        foreach (var data in Metadata(doc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadItem(site, data) is { } item && item.Id == id) return item;
        }
        throw new InvalidDataException("未找到对应的番剧详情。");
    }

    private static IEnumerable<JsonElement> Metadata(IDocument doc)
    {
        foreach (var element in doc.QuerySelectorAll("script[type='application/ld+json']").Take(20))
        {
            JsonDocument data;
            try { data = JsonDocument.Parse(element.TextContent); }
            catch (JsonException) { continue; }
            using (data) yield return data.RootElement;
        }
    }

    private static VodItem? ReadItem(SourceSite site, JsonElement data)
    {
        var type = Field(data, "@type").ToString();
        if (type is not ("Movie" or "TVSeries" or "CreativeWork")) return null;
        var url = Field(data, "url").ToString();
        var prefix = Origin.AbsoluteUri + "anime/";
        var name = Field(data, "name").ToString().Trim();
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || !NumericId(url[prefix.Length..]) ||
            name.Length is 0 or > 400) return null;
        var image = Field(data, "image").ToString();
        var cover = Uri.TryCreate(image, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.IdnHost is "img2.moedot.net" or "img1.moedot.net"
            ? uri.AbsoluteUri : "";
        var published = Field(data, "datePublished").ToString();
        var count = Field(data, "numberOfEpisodes").ToString();
        return new VodItem
        {
            Id = url[prefix.Length..], SiteKey = site.Key, SiteName = site.Name,
            Name = name, Picture = cover, TypeName = type == "Movie" ? "剧场版" : "番剧",
            Year = published.Length >= 4 && published[..4].All(char.IsAsciiDigit) ? published[..4] : "",
            Area = Field(data, "countryOfOrigin").ToString(),
            Content = Field(data, "description").ToString(),
            Remarks = NumericId(count) ? $"全 {count} 集 · 仅目录" : "仅目录",
            SiteRating = Field(Field(data, "aggregateRating"), "ratingValue").ToString()
        };
    }
}
