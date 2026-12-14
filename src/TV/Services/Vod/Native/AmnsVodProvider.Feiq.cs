using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

public sealed partial class AmnsVodProvider
{
    private static readonly byte[] FeiqKey = Encoding.ASCII.GetBytes("zNuZTzWqOliEgJAL");
    internal static string FeiqEncrypt(string text)
    {
        using var aes = Aes.Create(); aes.Key = FeiqKey;
        return Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(text), FeiqKey, PaddingMode.PKCS7));
    }
    internal static string FeiqDecrypt(string text)
    {
        if (text.Length > 12 * 1024 * 1024) throw new InvalidDataException("飞球加密响应过大。");
        using var aes = Aes.Create(); aes.Key = FeiqKey;
        try { return Utf8(aes.DecryptCbc(Convert.FromBase64String(text.Trim().Trim('"')), FeiqKey, PaddingMode.PKCS7)); }
        catch (Exception error) when (error is FormatException or CryptographicException or DecoderFallbackException)
        { throw new InvalidDataException("飞球响应未通过标准 AES-CBC 解密，未退回外部解密程序。", error); }
    }
    private Dictionary<string, string> FeiqHeaders(SourceSite site)
    {
        var id = State(site).DeviceId;
        return Fields("authorization", "", "imei", id, "device", "1", "platform", "fqzb", "api-version", "11", "User-Agent", "okhttp/4.2.2", "base", FeiqEncrypt(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["im-uid"] = "", ["invit-code"] = "", ["version"] = "2.3.6", ["os-ver"] = Environment.OSVersion.Version.ToString(),
            ["imid"] = "", ["phone-model"] = "Windows desktop", ["imtoken"] = "", ["dun-imei"] = "", ["imei"] = id, ["device"] = "1"
        })));
    }
    private async Task EnsureFeiqAsync(SourceSite site, CancellationToken token)
    {
        var state = State(site);
        if (state.FeiqApi.Length > 0 && state.FeiqPlayer.Length > 0) return;
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.FeiqApi.Length > 0 && state.FeiqPlayer.Length > 0) return;
            var declaration = await RequestTextAsync(site, "https://pullcfg.butueaa.cn/domain/master/raw/18", null, null, "GET", token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(FeiqDecrypt(declaration));
            var api = Items(doc.RootElement).Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .FirstOrDefault(v => Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https");
            if (api is null) throw new InvalidDataException("飞球地址声明未提供可用的 HTTP 接口。");
            var response = await RequestTextAsync(site, api.TrimEnd('/') + "/v191/domain", null, FeiqHeaders(site), "GET", token).ConfigureAwait(false);
            using var domains = JsonDocument.Parse(FeiqDecrypt(response));
            var player = Items(Child(Child(domains.RootElement, "data"), "openim_zb_api_list")).Select(v => v.ToString()).FirstOrDefault(v => Uri.TryCreate(v, UriKind.Absolute, out _));
            if (player is null) throw new InvalidDataException("飞球未提供直播解析接口。");
            state.FeiqApi = api.TrimEnd('/'); state.FeiqPlayer = player.TrimEnd('/');
        }
        finally { state.Gate.Release(); }
    }
    private async Task<JsonElement> FeiqRequestAsync(SourceSite site, string path, Dictionary<string, string> body, CancellationToken token, bool plaintext = false, bool play = false)
    {
        await EnsureFeiqAsync(site, token).ConfigureAwait(false);
        var value = FeiqEncrypt(JsonSerializer.Serialize(body));
        var text = await RequestTextAsync(site, (play ? State(site).FeiqPlayer : State(site).FeiqApi) + path, Fields("data", value), FeiqHeaders(site), play ? "FORM" : "GET", token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(plaintext && text.TrimStart().StartsWith('{') ? text : FeiqDecrypt(text));
        return document.RootElement.Clone();
    }
    private static VodItem FeiqCard(SourceSite site, JsonElement item, string sport, bool playing)
    {
        var title = Text(item, "home_name") + " VS " + Text(item, "away_name");
        var match = Text(item, "match_id", "id");
        var id = match.Length == 0 || sport.Length == 0 ? "" : sport + "@" + match;
        var info = (Text(item, "alias_name") + " " + Text(item, "match_date", "date")).Trim();
        return Card(site, id, title, Text(item, "home_logo", "away_logo"),
            playing ? info : ("待开赛 " + info).TrimEnd());
    }
    private async Task<CmsResponse> FeiqCategoryAsync(SourceSite site, string category, int page, CancellationToken token)
    {
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var root = await FeiqRequestAsync(site, "/v220/schedule", Fields("sport_id", category, "tab", "0", "hot", "0"), token, plaintext: true).ConfigureAwait(false);
        var groups = Items(Required(Required(root, "data", JsonValueKind.Object), "list", JsonValueKind.Array));
        var result = groups.Where(v => Text(v, "tab") is "matching" or "notStarted")
            .OrderByDescending(v => Text(v, "tab") == "matching")
            .SelectMany(v => Items(Child(v, "list")).Select(e => FeiqCard(site, e, category, Text(v, "tab") == "matching")))
            .Where(card => card.Id.Length > 0).DistinctBy(card => card.Id).ToList();
        return new CmsResponse { Page = 1, PageCount = 1, List = result, Total = result.Count };
    }
    private async Task<CmsResponse> FeiqSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        var root = await FeiqRequestAsync(site, "/v171/search/getlist", Fields("text", keyword, "type", "2", "page", Math.Max(0, page - 1).ToString(CultureInfo.InvariantCulture), "page_size", "18"), token).ConfigureAwait(false);
        var result = new List<VodItem>();
        foreach (var group in Items(Required(Required(root, "data", JsonValueKind.Object), "matches", JsonValueKind.Array)))
            foreach (var item in Items(Child(group, "list")))
                if (int.TryParse(Text(item, "match_status"), out var status) && status is >= 1 and < 8)
                    result.Add(FeiqCard(site, item, Text(item, "sport_id"), status > 1));
        return Page(result.Where(card => card.Id.Length > 0).DistinctBy(card => card.Id).ToList(), Math.Max(1, page), 18);
    }
    private async Task<VodItem> FeiqDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var parts = id.Split('@', 2);
        if (id == "0") return Card(site, id, "", remarks: "待开赛");
        if (parts.Length != 2 || parts.Any(p => p.Length is < 1 or > 64 || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            throw new InvalidDataException("飞球赛事标识无效。");
        var root = await FeiqRequestAsync(site, "/v171/matchs_live", Fields("sport_id", parts[0], "match_id", parts[1], "page", "0", "page_size", "18"), token).ConfigureAwait(false);
        var rooms = Items(Required(root, "data", JsonValueKind.Array)).Where(v => Text(v, "chatroom_id").Length != 0)
            .Reverse().DistinctBy(v => Text(v, "chatroom_id"));
        // Preserve the match title and teams from this source's schedule. An empty room list
        // is a legitimate pre-match state, and will be checked again when the card is opened.
        var item = Card(site, id, "");
        Lines(item, [("FeiLive", rooms.Select(v => (Text(v, "chatroom_id") == "888888888" ? "赛事原声" : Text(v, "user_nickname"), Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { room_id = Text(v, "chatroom_id"), sport_id = parts[0], match_id = parts[1] }))))))]);
        return item;
    }
    private async Task<SpiderPlayResult> FeiqPlayAsync(SourceSite site, string id, CancellationToken token)
    {
        if (id.Length > 16384) throw new InvalidDataException("飞球剧集标识过长。");
        using var document = JsonDocument.Parse(Utf8(Convert.FromBase64String(id)));
        var fields = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.Ordinal);
        if (!fields.ContainsKey("room_id") || !fields.ContainsKey("match_id") || !fields.ContainsKey("sport_id")) throw new InvalidDataException("飞球直播间标识无效。");
        var room = await FeiqRequestAsync(site, "/v131/room", fields, token).ConfigureAwait(false);
        var flows = Items(Required(Required(room, "data", JsonValueKind.Object), "play_flow", JsonValueKind.Array)).ToArray();
        foreach (var flow in flows)
        {
            if (Text(flow, "login_status") == "1") continue;
            fields["code_id"] = Text(flow, "code_id");
            var root = await FeiqRequestAsync(site, "/v230/play/url", fields, token, play: true).ConfigureAwait(false);
            var address = Text(Required(root, "data", JsonValueKind.Object), "play_url");
            if (Uri.TryCreate(address, UriKind.Absolute, out var live) && live.Scheme is "rtmp" or "rtmps")
            {
                if (!Public(new UriBuilder(live) { Scheme = "https", Port = -1 }.Uri)) throw new InvalidDataException("飞球返回的 RTMP 地址不是有效的公共媒体地址。");
                // The retained decoder supports RTMP directly; no external proxy or converter is involved.
                return new SpiderPlayResult(live.AbsoluteUri, site.GetHeaders(), 0, 0,
                    ContentType: fields["room_id"] == "888888888" ? "audio/x-flv" : null);
            }
            return Direct(site, address);
        }
        throw new InvalidOperationException(flows.Length == 0 ? "飞球未返回有效直播线路，可能已结束。" : "飞球当前所有线路均要求站点登录，软件尚未接入该站认证。");
    }
}
