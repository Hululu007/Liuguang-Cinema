using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>Anonymous public recommendations and room-number lookup. Refresh signed HLS URLs at playback.</summary>
internal sealed class BilibiliLiveVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Api = "https://api.live.bilibili.com";
    private const string RoomPrefix = "bili-room:";
    private static readonly Dictionary<string, string> PublicHeaders = CreateBrowserHeaders(new Uri("https://live.bilibili.com/"));
    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        (site.Api.Equals("csp_BiliveAmns", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_LiveAiBiLiGuard", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_HBLiveAiCAT", StringComparison.OrdinalIgnoreCase) &&
         site.Key.Equals("livebili", StringComparison.OrdinalIgnoreCase));

    public bool CanHandle(SourceSite site) => Supports(site);

    private async Task<JsonElement> ReadAsync(string path, CancellationToken token)
    {
        var result = await http.SendTrustedApiAsync(new Uri(Api + path), PublicHeaders, null, 2 * 1024 * 1024,
            TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
        if ((int)result.StatusCode is < 200 or >= 300)
            throw new HttpRequestException($"直播接口返回 HTTP {(int)result.StatusCode}。");
        var doc = JsonSerializer.Deserialize<JsonElement>(result.Payload.Content);
        var code = ReadJsonInt(doc, "code", -1);
        if (code != 0 || !doc.TryGetProperty("data", out var data))
            throw new InvalidDataException($"直播接口暂未返回数据（{code}）。");
        return data;
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        RecommendationsAsync(site, "", cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        page > 1 ? Task.FromResult(new CmsResponse { Page = page, PageCount = 1 }) : GetHomeAsync(site, cancellationToken);

    private async Task<CmsResponse> RecommendationsAsync(SourceSite site, string query, CancellationToken token)
    {
        var data = await ReadAsync("/room/v1/room/get_user_recommend?page=1&page_size=30", token).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("直播推荐列表格式已变化。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<VodItem>();
        foreach (var entry in data.EnumerateArray().Take(80))
        {
            var room = ReadJsonString(entry, "roomid");
            var name = ReadJsonString(entry, "uname");
            var title = ReadJsonString(entry, "title");
            if (!ValidRoom(room) || !seen.Add(room) || !Matches(name, title, query)) continue;
            list.Add(new VodItem
            {
                Id = room, Name = FirstNonEmpty(title, name, "直播间 " + room), Remarks = name,
                Picture = ReadJsonStringAny(entry, "user_cover", "system_cover", "face"),
                SiteKey = site.Key, SiteName = site.Name
            });
        }
        return new CmsResponse { HomeCategoryName = "推荐直播", List = list, Page = 1, PageCount = 1, Total = list.Count };
    }

    private static bool Matches(string name, string title, string query) =>
        name.Contains(query, StringComparison.OrdinalIgnoreCase) || title.Contains(query, StringComparison.OrdinalIgnoreCase);
    private static bool ValidRoom(string value) => value.Length is > 0 and <= 14 && value.All(char.IsAsciiDigit) && value[0] != '0';

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (page > 1 || keyword.Length == 0) return new CmsResponse { Page = page, PageCount = 1 };
        if (!ValidRoom(keyword)) return await RecommendationsAsync(site, keyword, cancellationToken).ConfigureAwait(false);
        var item = await GetDetailAsync(site, keyword, cancellationToken).ConfigureAwait(false);
        return new CmsResponse { List = [item], Page = 1, PageCount = 1, Total = 1 };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!ValidRoom(id)) throw new InvalidDataException("无效的直播间号。");
        var data = await ReadAsync("/room/v1/Room/get_info?room_id=" + id, cancellationToken).ConfigureAwait(false);
        var room = ReadJsonString(data, "room_id");
        if (!ValidRoom(room)) throw new InvalidDataException("没有找到直播间。");
        var live = ReadJsonInt(data, "live_status") == 1;
        var detail = new VodItem
        {
            Id = id, Name = FirstNonEmpty(ReadJsonString(data, "title"), "直播间 " + room),
            SiteKey = site.Key, SiteName = site.Name, TypeName = ReadJsonString(data, "area_name"),
            Picture = ReadJsonStringAny(data, "user_cover", "keyframe"),
            Remarks = live ? "直播中" : "未开播",
            Content = live ? PlaybackParsing.StripHtml(ReadJsonString(data, "description")) : "该直播间当前没有开播。"
        };
        if (live)
        {
            detail.PlayFrom = "哔哩哔哩直播";
            detail.PlayUrl = "进入直播间$" + RoomPrefix + room;
        }
        return detail;
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!id.StartsWith(RoomPrefix, StringComparison.Ordinal) || !ValidRoom(id[RoomPrefix.Length..]))
            throw new InvalidDataException("直播间标识无效。");
        var room = id[RoomPrefix.Length..];
        var data = await ReadAsync("/room/v1/Room/playUrl?cid=" + room + "&quality=4&platform=h5", token).ConfigureAwait(false);
        if (data.TryGetProperty("durl", out var urls) && urls.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in urls.EnumerateArray())
            {
                if (!Uri.TryCreate(ReadJsonString(entry, "url"), UriKind.Absolute, out var uri) ||
                    uri.Scheme != "https" || !uri.IsDefaultPort || !SourceHttpClient.IsPublicHttpAddress(uri) ||
                    !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                    !uri.IdnHost.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase) &&
                    !uri.IdnHost.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)) continue;
                var headers = CreateBrowserHeaders(new Uri("https://live.bilibili.com/" + room));
                return new SpiderPlayResult(uri.AbsoluteUri, headers, 0, 0, ReplaceHeaders: true);
            }
        }
        throw new InvalidDataException("直播间暂未提供公开的 HTTPS 播放线路。");
    }
}
