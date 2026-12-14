using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using TV.Services.Playback;
using static TV.Services.Vod.Native.NativeSiteToolkit;
using static TV.Services.Vod.Native.PublicCatalog;

namespace TV.Services.Vod.Native;

/// <summary>Public room directory. Only Huya exposes a playlist in the public room data.</summary>
internal sealed class LiveDirectoryVodProvider : INativePlaybackProvider, IDisposable
{
    private readonly SourceHttpClient _http;
    private readonly bool _ownsClient;
    public LiveDirectoryVodProvider(SourceHttpClient http)
    {
        // Page, playlist and downstream proxy must share the same public DNS policy.
        _ownsClient = !http.HasCustomHandler;
        _http = _ownsClient ? new SourceHttpClient(null, null, false, publicOnly: true) : http;
    }
    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }

    private const string RoomPrefix = "huya-room:";
    private static readonly Uri Huya = new("https://www.huya.com/");
    private static readonly Uri Douyu = new("https://www.douyu.com/");

    private static bool Hub(SourceSite site, string key) =>
        site.Api.Equals("csp_HBLiveAiCAT", StringComparison.OrdinalIgnoreCase) && site.Key.Equals(key, StringComparison.OrdinalIgnoreCase);
    private static bool IsHuya(SourceSite site) => site.Api.Equals("csp_HuyaLiveAmns", StringComparison.OrdinalIgnoreCase) ||
        site.Api.Equals("csp_LiveAiHuYaGuard", StringComparison.OrdinalIgnoreCase) || Hub(site, "livehuya");
    internal static bool Supports(SourceSite site) => site.Type == 3 && (IsHuya(site) ||
        site.Api.Equals("csp_LiveAiDouYuGuard", StringComparison.OrdinalIgnoreCase) || Hub(site, "livedouyu"));
    public bool CanHandle(SourceSite site) => Supports(site);

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        DirectoryAsync(site, 1, "", cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        DirectoryAsync(site, page, "", cancellationToken);

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (page > 1 || keyword.Length == 0) return new CmsResponse { Page = page, PageCount = 1 };
        if (!NumericId(keyword)) return await DirectoryAsync(site, 1, keyword, cancellationToken).ConfigureAwait(false);
        var item = await GetDetailAsync(site, keyword, cancellationToken).ConfigureAwait(false);
        return new CmsResponse { Page = 1, PageCount = 1, Total = 1, List = [item] };
    }

    private async Task<CmsResponse> DirectoryAsync(SourceSite site, int page, string keyword, CancellationToken token)
    {
        var huya = IsHuya(site);
        page = Math.Clamp(page, 1, 1000);
        var uri = huya
            ? new Uri(Huya, "cache.php?m=LiveList&do=getLiveListByPage&gameId=0&tagAll=0&page=" + page)
            : new Uri(Douyu, "gapi/rkc/directory/mixList/0_0/" + page);
        var text = await ReadAsync(_http, uri, token).ConfigureAwait(false);
        var data = Field(JsonSerializer.Deserialize<JsonElement>(text), "data");
        var key = huya ? "datas" : "rl";
        if (Field(data, key).ValueKind != JsonValueKind.Array) throw new InvalidDataException("直播目录格式已变化。");
        var list = new List<VodItem>();
        var seen = new HashSet<string>();
        foreach (var entry in Items(data, key).Take(150))
        {
            if (ReadJsonString(entry, "isRoomPay") is "true" or "1" ||
                ReadJsonString(entry, "isWatchTogetherVip") is "true" or "1") continue;
            var id = ReadJsonString(entry, huya ? "profileRoom" : "rid");
            var title = huya ? ReadJsonStringAny(entry, "introduction", "roomName") : ReadJsonString(entry, "rn");
            var name = ReadJsonString(entry, huya ? "nick" : "nn");
            var game = ReadJsonString(entry, huya ? "gameFullName" : "c2name");
            if (!NumericId(id) || title.Length == 0 || !seen.Add(id) ||
                !string.Join(" ", title, name, game).Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new VodItem
            {
                Id = id, Name = title, TypeName = game, Actor = name,
                Remarks = huya ? name : "仅目录",
                Picture = huya ? ReadJsonString(entry, "screenshot") : ReadJsonStringAny(entry, "rs16", "rs1"),
                SiteKey = site.Key, SiteName = site.Name
            });
        }
        return new CmsResponse
        {
            Page = page, PageCount = keyword.Length > 0 || list.Count == 0 ? 1 :
                Math.Clamp(ReadJsonInt(data, huya ? "totalPage" : "pgcnt", page), page, 1000),
            Total = keyword.Length > 0 ? list.Count : ReadJsonInt(data, huya ? "totalCount" : "ct", list.Count),
            HomeCategoryName = huya ? "热门直播" : "热门直播 · 仅目录", List = list
        };
    }

    private async Task<JsonElement> HuyaRoomAsync(string id, CancellationToken token)
    {
        if (!NumericId(id)) throw new InvalidDataException("直播间编号无效。");
        var text = await ReadAsync(_http, new Uri(Huya, id), token).ConfigureAwait(false);
        var room = Items(ObjectAt(text, "stream:"), "data").FirstOrDefault();
        var info = Field(room, "gameLiveInfo");
        if (!NumericId(ReadJsonString(info, "profileRoom")))
            throw new InvalidDataException("该房间未开播或未提供公开信息。");
        if (ReadJsonString(info, "isSecret") is "1" or "true" || ReadJsonString(info, "isRoomPay") is "1" or "true")
            throw new InvalidDataException("该房间需要专属权限，请使用官方客户端。");
        return room;
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!NumericId(id)) throw new InvalidDataException("直播间编号无效。");
        if (IsHuya(site))
        {
            var room = await HuyaRoomAsync(id, cancellationToken).ConfigureAwait(false);
            var info = Field(room, "gameLiveInfo");
            var live = Streams(room).Any();
            return new VodItem
            {
                Id = id, Name = FirstNonEmpty(ReadJsonStringAny(info, "introduction", "roomName"), "虎牙直播 " + id),
                Picture = ReadJsonString(info, "screenshot"), Actor = ReadJsonString(info, "nick"),
                TypeName = ReadJsonString(info, "gameFullName"), SiteKey = site.Key, SiteName = site.Name,
                Remarks = live ? "直播中" : "暂未提供直播流",
                Content = live ? PlaybackParsing.StripHtml(ReadJsonString(info, "contentIntro")) : "房间没有公开的 HLS 线路。",
                PlayFrom = live ? "虎牙直播" : "", PlayUrl = live ? "进入直播间$" + RoomPrefix + id : ""
            };
        }
        var text = await ReadAsync(_http, new Uri(Douyu, "betard/" + id), cancellationToken).ConfigureAwait(false);
        var data = Field(JsonSerializer.Deserialize<JsonElement>(text), "room");
        if (!NumericId(ReadJsonString(data, "room_id"))) throw new InvalidDataException("未找到该斗鱼直播间。");
        return new VodItem
        {
            Id = id, Name = FirstNonEmpty(ReadJsonString(data, "room_name"), "斗鱼直播 " + id),
            Picture = ReadJsonStringAny(data, "room_src", "room_pic"), Actor = ReadJsonStringAny(data, "nickname", "owner_name"),
            SiteKey = site.Key, SiteName = site.Name, Remarks = "仅目录",
            Content = ReadJsonInt(data, "show_status") == 1
                ? "正在直播。斗鱼的公开页面没有可直接播放的线路，请在官方客户端打开房间 " + id + "。"
                : "该直播间当前没有开播。"
        };
    }

    private static IEnumerable<Uri> Streams(JsonElement room)
    {
        foreach (var entry in Items(room, "gameStreamInfoList").Take(8))
        {
            var host = ReadJsonString(entry, "sHlsUrl");
            var name = ReadJsonString(entry, "sStreamName");
            if (!Uri.TryCreate(host, UriKind.Absolute, out var root) || !SourceHttpClient.IsPublicHttpAddress(root) ||
                !root.IsDefaultPort || !root.IdnHost.EndsWith(".hls.huya.com", StringComparison.OrdinalIgnoreCase) ||
                name.Length is 0 or > 160 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                ReadJsonString(entry, "sHlsUrlSuffix") != "m3u8") continue;
            var path = "https://" + root.IdnHost + root.AbsolutePath.TrimEnd('/') + "/" + name + ".m3u8";
            var query = ReadJsonString(entry, "sHlsAntiCode");
            if (query.Length is > 0 and <= 4096 && Media(path + "?" + query, ".hls.huya.com", out var result))
                yield return result!;
        }
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!IsHuya(site) || !id.StartsWith(RoomPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("未找到对应的公开直播线路。");
        var roomId = id[RoomPrefix.Length..];
        var room = await HuyaRoomAsync(roomId, token).ConfigureAwait(false);
        var headers = CreateBrowserHeaders(new Uri(Huya, roomId));
        foreach (var url in Streams(room).Distinct().Take(3))
        {
            try
            {
                var result = await _http.SendTrustedApiAsync(url, headers, null, 128 * 1024,
                    TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                if (result.StatusCode == System.Net.HttpStatusCode.OK &&
                    HlsManifest.IsMediaPlaylist(SourceHttpClient.DecodeText(result.Payload.Content)))
                    return new SpiderPlayResult(url.AbsoluteUri, headers, 0, 0, ReplaceHeaders: true);
            }
            catch (Exception e) when (!token.IsCancellationRequested &&
                e is OperationCanceledException or HttpRequestException or IOException or InvalidDataException) { }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidDataException("虎牙当前的公开线路均不可用，请稍后刷新房间。");
    }
}
