using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>Public charts, searches and player embeds, without account sessions or a local download route.</summary>
internal sealed class NetEaseMusicProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Root = "https://music.163.com";
    private const string Prefix = "netease:";
    private const int PageSize = 24;
    private static readonly Dictionary<string, string> Charts = new(StringComparer.Ordinal)
    {
        ["19723756"] = "飙升榜", ["3779629"] = "新歌榜", ["2884035"] = "原创榜", ["3778678"] = "热歌榜"
    };

    internal static bool Supports(SourceSite? site) => site is { Type: 3 } &&
        site.Api.Equals("csp_MusicAi163Guard", StringComparison.OrdinalIgnoreCase);

    public bool CanHandle(SourceSite site) => Supports(site);

    private async Task<JsonElement> ReadAsync(string path, CancellationToken token)
    {
        var data = JsonSerializer.Deserialize<JsonElement>(
            await PublicCatalog.ReadAsync(http, new Uri(Root + path), token).ConfigureAwait(false));
        if (ReadJsonInt(data, "code") != 200) throw new InvalidDataException("音乐目录暂不可用。");
        return data;
    }

    private static Uri? MediaAddress(string source, bool song)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.IdnHost.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase) ||
            song && !uri.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) return null;
        return new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
    }

    private static VodItem? Card(SourceSite site, JsonElement song)
    {
        var id = ReadJsonString(song, "id");
        var name = ReadJsonString(song, "name");
        if (!PublicCatalog.NumericId(id) || name.Length == 0 || ReadJsonInt(song, "status", -1) < 0 ||
            ReadJsonInt(song, "fee", -1) is not (0 or 8)) return null;
        var artists = string.Join("、", PublicCatalog.Items(song, "artists").Take(12)
            .Select(item => ReadJsonString(item, "name")).Where(s => s.Length != 0));
        var album = PublicCatalog.Field(song, "album");
        return new VodItem
        {
            Id = id, Name = name, SiteKey = site.Key, SiteName = site.Name, TypeName = "音乐",
            Actor = artists, Remarks = artists, Content = ReadJsonString(album, "name"),
            Picture = MediaAddress(ReadJsonString(album, "picUrl"), false)?.AbsoluteUri ?? ""
        };
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var response = await GetCategoryAsync(site, "19723756", 1, cancellationToken).ConfigureAwait(false);
        response.Categories = Charts.Select(p => new VodCategory { Id = p.Key, Name = p.Value }).ToList();
        return response;
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!Charts.ContainsKey(categoryId)) throw new InvalidDataException("没有找到对应的音乐榜单。");
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var data = await ReadAsync("/api/playlist/detail?id=" + categoryId, cancellationToken).ConfigureAwait(false);
        var chart = PublicCatalog.Field(data, "result");
        if (ReadJsonString(chart, "id") != categoryId) throw new InvalidDataException("榜单数据不匹配。");
        var list = PublicCatalog.Items(chart, "tracks").Take(250).Select(s => Card(site, s)).OfType<VodItem>()
            .DistinctBy(c => c.Id).ToList();
        return new CmsResponse { List = list, Total = list.Count, Page = 1, PageCount = 1 };
    }

    private async Task<List<VodItem>> SongsAsync(SourceSite site, string[] ids, CancellationToken token)
    {
        if (ids.Length == 0) return [];
        if (ids.Length > PageSize || !ids.All(PublicCatalog.NumericId)) throw new InvalidDataException("歌曲编号无效。");
        var data = await ReadAsync("/api/song/detail/?ids=%5B" + string.Join(',', ids) + "%5D", token).ConfigureAwait(false);
        var songs = PublicCatalog.Items(data, "songs").Take(PageSize).Select(s => Card(site, s)).OfType<VodItem>()
            .DistinctBy(c => c.Id).ToDictionary(c => c.Id, StringComparer.Ordinal);
        return ids.Where(songs.ContainsKey).Select(id => songs[id]).ToList();
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length is 0 or > 200 || page is < 1 or > 100) return new CmsResponse { Page = page, PageCount = 1 };
        var root = await ReadAsync($"/api/search/get/web?s={Uri.EscapeDataString(keyword)}&type=1&offset={(page - 1) * PageSize}&limit={PageSize}",
            cancellationToken).ConfigureAwait(false);
        var result = PublicCatalog.Field(root, "result");
        var ids = PublicCatalog.Items(result, "songs").Take(PageSize).Select(x => Card(site, x)).OfType<VodItem>()
            .Select(c => c.Id).Distinct(StringComparer.Ordinal).ToArray();
        // Fetch album covers in one batch, keeping search order even if the answer is reordered.
        var list = await SongsAsync(site, ids, cancellationToken).ConfigureAwait(false);
        var count = Math.Clamp(ReadJsonInt(result, "songCount"), list.Count, PageSize * 100);
        return new CmsResponse { List = list, Total = count, Page = page, PageCount = Math.Max(1, (count + PageSize - 1) / PageSize) };
    }

    private async Task<VodItem> SongAsync(SourceSite site, string id, CancellationToken token) =>
        (await SongsAsync(site, [id], token).ConfigureAwait(false)).SingleOrDefault()
        ?? throw new InvalidDataException("这首歌曲暂未提供公开试听。");

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var item = await SongAsync(site, id, cancellationToken).ConfigureAwait(false);
        item.PlayFrom = "网易云音乐";
        item.PlayUrl = "播放$" + Prefix + id;
        return item;
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!id.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("歌曲播放标识无效。");
        var song = await SongAsync(site, id[Prefix.Length..], token).ConfigureAwait(false);
        var headers = CreateBrowserHeaders(new Uri(Root + "/song?id=" + song.Id));
        var redirect = await http.ReadPublicMediaRedirectAsync(new Uri(Root + "/song/media/outer/url?id=" + song.Id + ".mp3"),
            headers, token).ConfigureAwait(false);
        var media = MediaAddress(redirect?.AbsoluteUri ?? "", true)
            ?? throw new InvalidDataException("网易云音乐没有提供公开播放地址。");
        return new SpiderPlayResult(media.AbsoluteUri, headers, 0, 0, ContentType: "audio/mpeg", ReplaceHeaders: true)
        {
            UseHttpProxy = true, MusicTitle = song.Name, MusicArtist = song.Actor, MusicAlbum = song.Content, MusicCover = song.Picture
        };
    }
}
