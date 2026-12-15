using System.Text.Json;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

// Public 36DJ and DJ92CC previews. Only the track number crosses into history and the playlist.
internal sealed partial class DjMusicProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private static readonly Uri Root = new("https://www.36dj.com/");
    private static readonly (string Id, string Name)[] Sections =
        [("html/new", "最新舞曲"), ("xc", "串烧舞曲"), ("zw", "中文舞曲"), ("yw", "英文舞曲"), ("my", "慢摇舞曲")];

    internal static bool Supports(SourceSite? site) => site is { Type: 3 } &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Header.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        (site is { Key: "HB36DJ", Api: "csp_HB36DJCAT" } && site.Name.Contains("摇滚") || IsLunHui(site));
    public bool CanHandle(SourceSite site) => Supports(site);

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, "", 1, cancellationToken);

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!Supports(site)) throw new InvalidDataException("舞曲站点已变更。");
        if (IsLunHui(site)) return await LunHuiListAsync(site, categoryId, page, cancellationToken).ConfigureAwait(false);
        if (page is < 1 or > 5000 || (categoryId.Length == 0 ? page != 1 : !Sections.Any(x => x.Id == categoryId)))
            throw new InvalidDataException("舞曲分类或页码无效。");
        var path = categoryId.Length == 0 ? "" : categoryId + "/" + (page == 1 ? "" : $"index_{page}.html");
        var html = await PublicCatalog.ReadAsync(http, new Uri(Root, path), cancellationToken).ConfigureAwait(false);
        using var doc = await PublicCatalog.ParseVisibleAsync(html, cancellationToken).ConfigureAwait(false);
        var response = new CmsResponse { Page = page, PageCount = page, HomeCategoryName = "舞曲推荐" };
        if (categoryId.Length == 0)
            response.Categories = Sections.Select(x => new VodCategory { Id = x.Id, Name = x.Name }).ToList();
        var seen = new HashSet<string>();
        foreach (var link in doc.QuerySelectorAll("a[href]"))
        {
            var href = link.GetAttribute("href")!;
            if (categoryId.Length > 0 && page < 5000 && href == $"/{categoryId}/index_{page + 1}.html") response.PageCount = page + 1;
            if (!href.StartsWith("/play/", StringComparison.Ordinal) || !href.EndsWith(".html", StringComparison.Ordinal)) continue;
            var id = href[6..^5];
            if (PublicCatalog.NumericId(id) && link.TextContent.Trim() is { Length: > 0 } name && seen.Add(id))
                response.List.Add(Card(site, id, name));
        }
        if (page == 1 && response.List.Count == 0) throw new InvalidDataException("舞曲列表暂不可用。");
        return response;
    }

    private static VodItem Card(SourceSite site, string id, string title) => new()
        { SiteKey = site.Key, SiteName = site.Name, Id = id, Name = title, TypeName = "舞曲" };

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("此站提供舞曲榜单。");

    private async Task<(VodItem Item, string Path)> TrackAsync(SourceSite site, string id, CancellationToken token)
    {
        if (!Supports(site) || !PublicCatalog.NumericId(id)) throw new InvalidDataException("舞曲编号无效。");
        if (IsLunHui(site)) return await LunHuiTrackAsync(site, id, token).ConfigureAwait(false);
        var html = await PublicCatalog.ReadAsync(http, new Uri(Root, $"play/{id}.html"), token).ConfigureAwait(false);
        using var doc = await PublicCatalog.ParseVisibleAsync(html, token).ConfigureAwait(false);
        var path = PublicCatalog.Field(PublicCatalog.ObjectAt(html, "var info ="), "playurl").ToString();
        if (doc.QuerySelector("h1")?.TextContent.Trim() is not { Length: > 0 } title ||
            !Regex.IsMatch(path, @"\A(?:[a-zA-Z0-9_-]{1,48}/){1,6}[a-zA-Z0-9_-]{1,95}\.m4a\z", RegexOptions.NonBacktracking))
            throw new InvalidDataException("此曲暂未提供公开试听。");
        var item = Card(site, id, title);
        item.PlayFrom = "36DJ";
        item.PlayUrl = "试听$dj36:" + id;
        return (item, path);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        (await TrackAsync(site, id, cancellationToken).ConfigureAwait(false)).Item;

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!Supports(site)) throw new InvalidDataException("舞曲站点已变更。");
        if (IsLunHui(site)) return await PlayLunHuiAsync(site, id, token).ConfigureAwait(false);
        if (!id.StartsWith("dj36:", StringComparison.Ordinal)) throw new InvalidDataException("舞曲播放标识无效。");
        var (song, path) = await TrackAsync(site, id[5..], token).ConfigureAwait(false);
        var response = await PublicCatalog.ReadAsync(http,
            new Uri(Root, "js/lb/a.js?_=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), token).ConfigureAwait(false);
        var session = Regex.Match(response, @"\bvar\s+vsid\s*=\s*'([a-zA-Z0-9_-]{12,96})'", RegexOptions.NonBacktracking);
        if (!session.Success) throw new InvalidDataException("未取得公开试听会话。");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(new Uri(Root, $"play/{song.Id}.html"));
        return new SpiderPlayResult("https://tn2.72djapp.cn/36djwma7/" + path + "?vsid=" + session.Groups[1].Value,
            headers, 0, 0, ContentType: "audio/mp4", ReplaceHeaders: true) { UseHttpProxy = true, MusicTitle = song.Name };
    }
}
