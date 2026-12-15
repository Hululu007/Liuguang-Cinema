using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

// Never use a room number as a permanent event ID. A broadcaster reuses the
// same room throughout the day. Only resolve a current, matching live event.
internal sealed class SportsRoomProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Coffee = "https://kafeizhibo.cc/";
    private const string Kqt = "https://kanqiutong.cc/";
    private const string RoomApi = "https://aapi20.xbncs.com/api/room/";
    private enum Service { None, Coffee, Kqt }

    private static Service Identify(SourceSite site)
    {
        if (site.Type != 3 || site.Header.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return Service.None;
        // Two opaque selectors share one class. A changed selector must be
        // reviewed again. Neither the selector nor a repository header is sent.
        if (site.Api == "csp_HBSportAiCAT" && site.Ext.ValueKind == JsonValueKind.String &&
            site.Ext.GetString() is { Length: 28 or 32 } tag)
            return (site.Key, site.Name, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tag)))) switch
            {
                ("kqt", "看球通|体育", "4fca5d688d5b8130bfea694ff4a9c773ebc2b3d86fbf8e6dc8a85da6b33d786a") => Service.Kqt,
                ("kafei", "咖啡|体育", "0e9625b2b8c60ace2303864e823f837b8cc4d8c81b21e0f5ae1039a7fb2a55e0") => Service.Coffee,
                _ => Service.None
            };
        if (site.Ext.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return Service.None;
        return (site.Key, site.Api, site.Name) switch
        {
            ("KafLive", "csp_KafLiveAmns", "🏆┃咖啡┃体育") or
            ("SportAiKaFei", "csp_SportAiKaFeiGuard", "🌐咖啡┃体育🌐") => Service.Coffee,
            ("SportAiKanQiuTong", "csp_SportAiKanQiuTongGuard", "🌐球通┃体育🌐") => Service.Kqt,
            _ => Service.None
        };
    }

    internal static bool Supports(SourceSite site) => Identify(site) != Service.None;
    public bool CanHandle(SourceSite site) => Supports(site);
    private static (string Match, string Room) Event(string id)
    {
        if (id is { Length: > 2 and <= 29 } && id.Split('-') is [var match, var room] &&
            PublicCatalog.NumericId(match) && PublicCatalog.NumericId(room)) return (match, room);
        throw new InvalidDataException("赛事编号无效。");
    }

    internal static Uri? TitlePage(SourceSite site, string id)
    {
        if (!Supports(site)) return null;
        try
        {
            var (_, room) = Event(id);
            return new Uri((Identify(site) == Service.Coffee ? Coffee + "pc/room/" : Kqt + "live/room/") + room);
        }
        catch (InvalidDataException) { return null; }
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var result = await GetCategoryAsync(site, "all", 1, cancellationToken).ConfigureAwait(false);
        result.HomeCategoryId = "all";
        result.HomeCategoryName = "直播中";
        result.Categories =
        [
            new VodCategory { Id = "all", Name = "直播中" },
            new VodCategory { Id = "1", Name = "足球" },
            new VodCategory { Id = "2", Name = "篮球" }
        ];
        return result;
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("赛事不参与影视搜索。");

    private async Task<JsonElement> DataAsync(string url, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await PublicCatalog.ReadAsync(http, new Uri(url), token).ConfigureAwait(false));
        token.ThrowIfCancellationRequested();
        var root = document.RootElement;
        var data = PublicCatalog.Field(root, "data");
        if (ReadJsonInt(root, "code") != 200 || data.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new InvalidDataException("原站没有返回赛事列表。");
        return data.Clone();
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        var service = Identify(site);
        if (service == Service.None || categoryId is not ("all" or "1" or "2") || page is < 1 or > 99)
            throw new InvalidDataException("赛事分类或页码无效。");
        if (service == Service.Coffee)
        {
            if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
            var rooms = await CoffeeRoomsAsync(cancellationToken).ConfigureAwait(false);
            var cards = rooms.Where(r => categoryId == "all" || r.Sport == categoryId)
                .DistinctBy(r => r.Match).Select(r => r.Card(site)).ToList();
            return new CmsResponse { Page = 1, PageCount = 1, List = cards, Total = cards.Count, Limit = cards.Count };
        }

        var nav = categoryId == "all" ? "" : categoryId;
        var data = await DataAsync($"{RoomApi}page?roomType=&navId={nav}&roomId=&word=&page={page}&pageSize=30", cancellationToken).ConfigureAwait(false);
        if (PublicCatalog.Field(data, "list").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("原站未提供看球通直播间。");
        var rows = PublicCatalog.Items(data, "list").Take(30).Select(row => KqtCard(site, row)).OfType<VodItem>().DistinctBy(r => r.Id).ToList();
        return new CmsResponse
        {
            Page = page, PageCount = rows.Count == 0 ? page : Math.Clamp(ReadJsonInt(data, "pages"), page, 99),
            Limit = 30, Total = Math.Clamp(ReadJsonInt(data, "total"), 0, 2970), List = rows
        };
    }

    private static bool Label(string text, int max) => text.Length > 0 && text.Length <= max &&
        !text.Any(char.IsControl) && text.IndexOfAny(['#', '$']) < 0;

    // Cover images have separate, fixed roots. No avatars or nested URLs.
    private static string Image(string path, string root)
    {
        if (!path.StartsWith(root, StringComparison.Ordinal) || !path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            return "";
        var file = path[root.Length..^4];
        return file.Length is > 0 and <= 100 && file.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? root + file + ".jpg" : "";
    }

    private static VodItem? KqtCard(SourceSite site, JsonElement row)
    {
        var match = ReadJsonString(row, "matchId");
        var room = ReadJsonString(row, "roomId");
        var title = ReadJsonString(row, "title");
        if (!PublicCatalog.NumericId(match) || !PublicCatalog.NumericId(room) || !Label(title, 128) ||
            ReadJsonInt(row, "state") != 1) return null;
        return new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Id = match + "-" + room, Name = title,
            TypeName = ReadJsonString(row, "leagueName"), Remarks = ReadJsonString(row, "nickName"),
            Picture = Image(ReadJsonString(row, "cover"), "https://stkqing.bobac222.com/kqt//tv/")
        };
    }

    private sealed record Room(string Match, string Number, string Title, string Sport, string League, string Cover,
        string Channel, Uri? Media)
    {
        public string Pair => Match + "-" + Number;
        public VodItem Card(SourceSite site) => new()
        {
            SiteKey = site.Key, SiteName = site.Name, Id = Pair, Name = Title,
            TypeName = League, Remarks = League, Picture = Cover
        };
    }

    private static Uri? Stream(string address)
    {
        if (address.Length > 384 || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 ||
            !uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal) || !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal))
            return null;
        var file = uri.AbsolutePath[6..^5];
        if (file.Length is 0 or > 80 || !file.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        if (uri.IdnHost == "hdl4.hzzdkj.cn" && uri.Query.Length == 0) return uri;
        // This public audio track carries the broadcaster's temporary CDN URL.
        // Forward it intact only in the current session. Never store it on cards.
        if (uri.IdnHost != "pul-tenm.gkykp.com" || uri.Query.Length == 0) return null;
        var fields = uri.Query[1..].Split('&');
        return fields.Length == 2 &&
            fields.Any(p => p.StartsWith("txSecret=", StringComparison.Ordinal) && p.Length == 41 && p[9..].All(char.IsAsciiHexDigit)) &&
            fields.Any(p => p.StartsWith("txTime=", StringComparison.Ordinal) && p.Length == 15 && p[7..].All(char.IsAsciiHexDigit))
            ? uri : null;
    }

    private async Task<List<Room>> CoffeeRoomsAsync(CancellationToken token)
    {
        var data = await DataAsync(Coffee + "api/v1/archor?type=all", token).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("原站没有返回直播间。");
        var rooms = new List<Room>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in data.EnumerateArray().Take(500))
        {
            token.ThrowIfCancellationRequested();
            var info = PublicCatalog.Field(row, "match_info");
            var room = ReadJsonString(row, "room_id");
            var match = ReadJsonString(row, "match_id");
            var title = ReadJsonString(row, "title");
            var channel = ReadJsonString(row, "name");
            if (ReadJsonString(row, "status") != "live" || ReadJsonString(info, "status") != "live" ||
                !PublicCatalog.NumericId(room) || !PublicCatalog.NumericId(match) || match != ReadJsonString(info, "match_id") ||
                !Label(title, 128) || !Label(channel, 48) || !used.Add(room)) continue;
            var shot = ReadJsonString(row, "screenshot").Split('?', 2)[0];
            rooms.Add(new Room(match, room, title, ReadJsonString(info, "type"), ReadJsonString(info, "league_name"),
                Image(Coffee.TrimEnd('/') + shot, Coffee + "static/screenshots/"), channel, Stream(ReadJsonString(row, "stream_url"))));
        }
        return rooms;
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var (match, room) = Event(id);
        if (Identify(site) == Service.Kqt)
        {
            // The broadcaster may require attention/login after a preview.
            // Respect its own playback UI. Do not extract pull/push addresses.
            var data = await DataAsync(RoomApi + "detail?roomId=" + room, cancellationToken).ConfigureAwait(false);
            if (KqtCard(site, data) is { } card && card.Id == id && ReadJsonInt(data, "isEnable") == 1) return card;
        }
        else if (Identify(site) == Service.Coffee)
        {
            var rooms = await CoffeeRoomsAsync(cancellationToken).ConfigureAwait(false);
            var current = rooms.FirstOrDefault(r => r.Pair == id);
            if (current != null)
            {
                var detail = current.Card(site);
                var streams = rooms.Where(r => r.Match == match && r.Sport == current.Sport && r.Media != null)
                    .DistinctBy(r => r.Channel).ToList();
                detail.PlayFrom = string.Join("$$$", streams.Select(r => r.Channel));
                detail.PlayUrl = string.Join("$$$", streams.Select(r => "直播$" + r.Pair));
                return detail;
            }
        }
        throw new InvalidDataException("比赛已结束或直播间已切场，请刷新赛程。");
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (Identify(site) != Service.Coffee) throw new InvalidDataException("请在原站观看比赛。");
        _ = Event(id);
        var rooms = await CoffeeRoomsAsync(token).ConfigureAwait(false);
        var live = rooms.FirstOrDefault(r => r.Pair == id && r.Channel == flag);
        if (live?.Media is not { } address) throw new InvalidDataException("该场直播线路已下线，请刷新赛程。");
        return new SpiderPlayResult(address.AbsoluteUri, CreateBrowserHeaders(new Uri(Coffee)), 0, 0,
            ContentType: "application/vnd.apple.mpegurl", ReplaceHeaders: true) { UseHttpProxy = true };
    }
}
