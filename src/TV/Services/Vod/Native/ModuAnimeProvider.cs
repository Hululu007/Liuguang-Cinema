using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

// The publisher also serves unrelated categories. Keep the repository's anime scope
// at every entry point, including search results, direct IDs and restored episodes.
internal sealed class ModuAnimeProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Api = "https://www.mdzyapi.com/api.php/provide/vod/?ac=detail&";
    private static readonly string[] Genres = ["国产动漫", "日韩动漫", "欧美动漫", "港台动漫", "动漫电影"];
    private static bool Category(string value) => value is "1" or "2" or "3" or "4" or "5";

    public bool CanHandle(SourceSite site) => Supports(site);
    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Header.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        (site.Api, site.Key) is ("csp_DMmoduAmns", "DMmodu") or ("csp_AnimeAiMoDuGuard", "AnimeAiMoDu") &&
        site.Name.Contains("魔都", StringComparison.Ordinal) && site.Name.Contains("动漫", StringComparison.Ordinal);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var result = await GetCategoryAsync(site, "1", 1, cancellationToken).ConfigureAwait(false);
        result.Categories = Genres.Select((name, i) => new VodCategory { Id = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), Name = name }).ToList();
        result.HomeCategoryId = "1";
        result.HomeCategoryName = Genres[0];
        return result;
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!Category(categoryId)) throw new InvalidDataException("动漫分类无效。");
        return ReadAsync(site, "t=" + categoryId, page, categoryId, null, cancellationToken);
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword) || keyword.Length > 128) throw new InvalidDataException("搜索词无效。");
        return ReadAsync(site, "wd=" + Uri.EscapeDataString(keyword.Trim()), page, null, null, cancellationToken);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!PublicCatalog.NumericId(id)) throw new InvalidDataException("动漫编号无效。");
        var result = await ReadAsync(site, "ids=" + id, 1, null, id, cancellationToken).ConfigureAwait(false);
        return result.List.FirstOrDefault() ?? throw new InvalidDataException("未取得匹配的动漫详情。");
    }

    private async Task<CmsResponse> ReadAsync(SourceSite site, string query, int page, string? category, string? id, CancellationToken token)
    {
        if (!CanHandle(site) || page is < 1 or > 5000) throw new InvalidDataException("动漫站点或页码无效。");
        var body = await PublicCatalog.ReadAsync(http, new Uri(Api + query + "&pg=" + page), token).ConfigureAwait(false);
        var data = JsonSerializer.Deserialize<CmsResponse>(body.TrimStart('\uFEFF'), JsonUtil.Options)
            ?? throw new InvalidDataException("动漫目录不可用。");
        var result = new CmsResponse { Page = page, PageCount = Math.Clamp(data.PageCount, page, 5000), Limit = data.Limit };
        foreach (var item in data.List)
        {
            token.ThrowIfCancellationRequested();
            if (item == null || !Category(item.TypeId) || !PublicCatalog.NumericId(item.Id) || string.IsNullOrWhiteSpace(item.Name) ||
                category != null && item.TypeId != category || id != null && item.Id != id) continue;
            item.SiteKey = site.Key;
            item.SiteName = site.Name;
            item.Content = PlaybackParsing.StripHtml(item.Content);
            item.Blurb = PlaybackParsing.StripHtml(item.Blurb);
            if (!Uri.TryCreate(item.Picture, UriKind.Absolute, out var picture) || picture.Scheme != "https" ||
                picture.IdnHost != "www.mdzypic.com" || !picture.IsDefaultPort || picture.UserInfo.Length > 0) item.Picture = "";
            var episodes = new List<string>();
            if (id != null && item.PlayFrom == "modum3u8")
            {
                foreach (var pair in (item.PlayUrl ?? "").Split('#', StringSplitOptions.RemoveEmptyEntries))
                {
                    var split = pair.IndexOf('$');
                    if (split <= 0 || !Media(pair[(split + 1)..], out var media)) continue;
                    episodes.Add(pair[..split] + "$" + media!.AbsoluteUri);
                }
            }
            item.PlayFrom = episodes.Count == 0 ? "" : "魔都";
            item.PlayUrl = string.Join('#', episodes);
            result.List.Add(item);
        }
        if (category != null && page == 1 && result.List.Count == 0) throw new InvalidDataException("未取得对应分类。");
        return result;
    }

    private static bool Media(string address, out Uri? uri) =>
        Uri.TryCreate(address, UriKind.Absolute, out uri) && !address.Contains('$') && IsPlaylist(uri);

    internal static bool IsPlaylist(Uri uri) => IsCdn(uri, "play.") && uri.Query.Length == 0 &&
        uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    internal static bool IsTransportSegment(Uri uri) => (IsCdn(uri, "bf.") || IsCdn(uri, "play.")) &&
        uri.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);

    private static bool IsCdn(Uri uri, string prefix) =>
        uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.IdnHost.StartsWith(prefix, StringComparison.Ordinal) &&
        uri.IdnHost[prefix.Length..] is "modujx10.com" or "modujx11.com" or "modujx12.com" or "modujx13.com" or
            "modujx14.com" or "modujx15.com" or "modujx16.com" or "modujx17.com";

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanHandle(site) || !Media(id, out var media)) throw new InvalidDataException("动漫播放地址无效。");
        return Task.FromResult(new SpiderPlayResult(media!.AbsoluteUri, NativeSiteToolkit.CreateBrowserHeaders(new Uri("https://moduzy.com/")),
            0, 0, ContentType: "application/vnd.apple.mpegurl", ReplaceHeaders: true) { UseHttpProxy = true });
    }
}
