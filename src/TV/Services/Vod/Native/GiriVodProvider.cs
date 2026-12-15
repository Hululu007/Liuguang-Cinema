using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

internal sealed class GiriVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Api = "https://m3u8.girigirilove.com/api.php/Vod/";
    private const int Size = 20;
    private static readonly string[] Restrictions = ["group_id", "vod_copyright", "vod_points", "vod_points_play", "vod_trysee"];

    public bool CanHandle(SourceSite site) => Supports(site);
    internal static bool Supports(SourceSite site) =>
        site is { Type: 3, Key: "giri", Api: "csp_HBAnimeGiriCAT" } && site.Name.Contains("吉里") &&
        site.Header.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    private async Task<JsonElement> FetchAsync(SourceSite site, string path, CancellationToken token)
    {
        if (!CanHandle(site)) throw new InvalidDataException("吉里站点配置无效。");
        using var doc = JsonDocument.Parse(await PublicCatalog.ReadAsync(http, new Uri(Api + path), token).ConfigureAwait(false));
        var info = PublicCatalog.Field(doc.RootElement, "info");
        if (ReadJsonInt(doc.RootElement, "code") != 1 || info.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("吉里未返回有效数据。");
        return info.Clone();
    }

    private static VodItem? Card(SourceSite site, JsonElement row)
    {
        var id = ReadJsonString(row, "vod_id");
        var title = ReadJsonString(row, "vod_name");
        if (!PublicCatalog.NumericId(id) || string.IsNullOrWhiteSpace(title)) return null;
        var image = ReadJsonString(row, "vod_pic");
        if (!Uri.TryCreate(image, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IdnHost != "jpg.girigirilove.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0) image = "";
        return new VodItem
        {
            Id = id, SiteKey = site.Key, SiteName = site.Name, Name = title, Picture = image,
            Year = ReadJsonString(row, "vod_year"), Area = ReadJsonString(row, "vod_area"),
            Remarks = ReadJsonString(row, "vod_remarks"), TypeName = ReadJsonString(row, "vod_class"),
            Actor = ReadJsonString(row, "vod_actor"), Director = ReadJsonString(row, "vod_director"),
            Content = PlaybackParsing.StripHtml(ReadJsonStringAny(row, "vod_content", "vod_blurb"))
        };
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var home = await GetCategoryAsync(site, "all", 1, cancellationToken).ConfigureAwait(false);
        home.Categories = [new() { Id = "all", Name = "全部动漫" }];
        home.HomeCategoryId = "all";
        home.HomeCategoryName = "全部动漫";
        return home;
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        categoryId == "all" ? ListAsync(site, page, "", cancellationToken) : throw new InvalidDataException("吉里分类无效。");

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(keyword) || keyword.Length > 128 ? throw new InvalidDataException("搜索词无效。") :
            ListAsync(site, page, "&vod_name=" + Uri.EscapeDataString(keyword.Trim()), cancellationToken);

    private async Task<CmsResponse> ListAsync(SourceSite site, int page, string query, CancellationToken token)
    {
        if (page is < 1 or > 5000) throw new InvalidDataException("吉里页码无效。");
        var offset = (page - 1) * Size;
        var info = await FetchAsync(site, $"get_list?limit={Size}&offset={offset}{query}", token).ConfigureAwait(false);
        if (ReadJsonInt(info, "offset", -1) != offset || PublicCatalog.Field(info, "rows").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("吉里未返回对应分页。");
        var items = PublicCatalog.Items(info, "rows").Select(row => Card(site, row)).OfType<VodItem>().DistinctBy(i => i.Id).ToList();
        var total = Math.Clamp(ReadJsonInt(info, "total"), items.Count, 5000 * Size);
        if (items.Count == 0 && page == 1 && (query.Length == 0 || total > 0)) throw new InvalidDataException("吉里目录为空。");
        return new CmsResponse { Page = page, Limit = Size, Total = total, PageCount = Math.Max(1, (total + Size - 1) / Size), List = items };
    }

    internal static bool IsMediaOrigin(Uri uri) =>
        uri.Scheme == "https" && uri.IsDefaultPort && uri.IdnHost == "akua.girigirilove.com" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static bool Media(string address, out Uri? uri) =>
        Uri.TryCreate(address, UriKind.Absolute, out uri) && IsMediaOrigin(uri) && !address.Contains('$') && uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!PublicCatalog.NumericId(id)) throw new InvalidDataException("吉里作品编号无效。");
        var data = await FetchAsync(site, "get_detail?vod_id=" + id, cancellationToken).ConfigureAwait(false);
        var item = Card(site, data);
        if (item?.Id != id) throw new InvalidDataException("吉里未返回匹配的详情。");
        if (ReadJsonInt(data, "vod_status") != 1 ||
            Restrictions.Any(k => ReadJsonString(data, k) != "0") ||
            ReadJsonString(data, "vod_pwd").Length != 0 || ReadJsonString(data, "vod_pwd_play").Length != 0)
            return item;
        var flags = ReadJsonString(data, "vod_play_from").Split("$$$");
        var lines = ReadJsonString(data, "vod_play_url").Split("$$$");
        var names = new List<string>();
        var groups = new List<string>();
        if (flags.Length != lines.Length) return item;
        for (int i = 0; i < flags.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (flags[i] is not ("chs" or "cht")) continue;
            var episodes = new List<string>();
            foreach (var pair in lines[i].Split('#'))
            {
                var split = pair.IndexOf('$');
                if (split > 0 && Media(pair[(split + 1)..], out var media)) episodes.Add(pair[..split] + "$" + media!.AbsoluteUri);
            }
            if (episodes.Count == 0) continue;
            names.Add(flags[i] == "chs" ? "简中" : "繁中");
            groups.Add(string.Join('#', episodes));
        }
        item.PlayFrom = string.Join("$$$", names);
        item.PlayUrl = string.Join("$$$", groups);
        return item;
    }

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanHandle(site) || !Media(id, out var media)) throw new InvalidDataException("吉里播放地址无效。");
        return Task.FromResult(new SpiderPlayResult(media!.AbsoluteUri, CreateBrowserHeaders(new Uri("https://ani.girigirilove.com/")),
            0, 0, ContentType: "application/vnd.apple.mpegurl", ReplaceHeaders: true) { UseHttpProxy = true });
    }
}
