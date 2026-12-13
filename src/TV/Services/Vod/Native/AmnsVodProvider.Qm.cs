using System.Text;
using System.Text.Json;
using TV.Models;

namespace TV.Services.Vod.Native;

public sealed partial class AmnsVodProvider
{
    internal static string QmDigest(IReadOnlyDictionary<string, string> fields) => Md5(string.Concat(fields.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)) + "d3dGiJc651gSQ8w1");
    internal static string QmEncodeParameters(string json)
    {
        const string source = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz+/";
        const string target = "MUlErYWbdJ9saI0oy_HGitgNA8Fk3hfRqC4pmBOuc6Kx5T-2zSZ1VvjQ7DwnLePX";
        return new string(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).Select(c => source.IndexOf(c) is var i && i >= 0 ? target[i] : c).ToArray());
    }
    private Dictionary<string, string> QmHeaders(SourceSite site)
    {
        var device = State(site).DeviceId;
        // App-owned random identifiers; never reuse the reference package's device identifiers.
        var payload = Fields("static_score", "0.8", "uuid", device, "device-id", device, "mac", "", "sourceuid", device[..16],
            "refresh-type", "0", "model", "Windows desktop", "wlb-imei", "", "client-id", device[..16], "brand", "Windows",
            "oaid", "", "oaid-no-cache", "", "sys-ver", Environment.OSVersion.Version.ToString(), "trusted-id", "", "phone-level", "H",
            "imei", "", "wlb-uid", device[..16], "session-id", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var encoded = QmEncodeParameters(JsonSerializer.Serialize(payload));
        var headers = Fields("authorization", "", "reg", "", "is-white", "", "User-Agent", "webviewversion/0", "net-env", "1",
            "channel", "va-vivo_lf", "platform", "android", "application-id", "com.duoduo.read", "app-version", "10001", "qm-params", encoded, "no-permiss", "3");
        headers["sign"] = Md5("AUTHORIZATION=app-version=10001application-id=com.duoduo.readchannel=va-vivo_lfis-white=net-env=1platform=androidqm-params=" + encoded + "reg=d3dGiJc651gSQ8w1");
        return headers;
    }
    private async Task EnsureQmAsync(SourceSite site, CancellationToken token)
    {
        var state = State(site);
        if (state.QmCatalog.Length > 0 && state.QmPlayer.Length > 0) return;
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.QmCatalog.Length > 0 && state.QmPlayer.Length > 0) return;
            var result = await RequestAsync(site, "https://neptune.qmplaylet.com/playlet-domain-android.json", null, QmHeaders(site), "GET", token).ConfigureAwait(false);
            var data = Required(result, "data", JsonValueKind.Object);
            var catalog = Text(data, "bc"); var player = Text(data, "ks");
            if (!Uri.TryCreate(catalog, UriKind.Absolute, out var c) || c.Scheme != "https" || !Public(c) || !Uri.TryCreate(player, UriKind.Absolute, out var p) || p.Scheme != "https" || !Public(p))
                throw new InvalidDataException("喵喵地址声明未提供可用的 HTTPS 接口。");
            state.QmCatalog = catalog.TrimEnd('/'); state.QmPlayer = player.TrimEnd('/');
        }
        finally { state.Gate.Release(); }
    }
    private async Task<JsonElement> QmRequestAsync(SourceSite site, string path, Dictionary<string, string> fields, bool player, CancellationToken token)
    {
        await EnsureQmAsync(site, token).ConfigureAwait(false);
        fields["sign"] = QmDigest(fields);
        var state = State(site);
        var root = await RequestAsync(site, (player ? state.QmPlayer : state.QmCatalog) + path, fields, QmHeaders(site), "GET", token).ConfigureAwait(false);
        return Required(root, "data", JsonValueKind.Object);
    }
    private static List<VodItem> QmCards(SourceSite site, JsonElement data, bool search = false) => Items(Required(data, "list", JsonValueKind.Array))
        .Select(v => Card(site, Text(v, search ? "id" : "playlet_id"), Text(v, "title"), Text(v, "image_link"), Text(v, "total_episode_num", "total_num")))
        .Where(v => v.Id.Length > 0 && v.Name.Length > 0).ToList();
    private async Task<CmsResponse> QmHomeAsync(SourceSite site, CancellationToken token)
    {
        var data = await QmRequestAsync(site, "/api/v1/playlet/index", Fields("tag_id", "0", "next_id", "0", "playlet_privacy", "1", "operation", "1"), false, token).ConfigureAwait(false);
        return new CmsResponse
        {
            Categories = Items(Child(data, "tag_items")).Select(v => new VodCategory { Id = Text(v, "tag_id"), Name = Text(v, "tag_name") }).Where(v => v.Id.Length > 0 && v.Name.Length > 0).ToList(),
            List = QmCards(site, data)
        };
    }
    private async Task<CmsResponse> QmCategoryAsync(SourceSite site, string category, int page, CancellationToken token)
    {
        page = Math.Max(1, page);
        var data = await QmRequestAsync(site, "/api/v1/playlet/index", Fields("tag_id", category, "next_id", page.ToString(System.Globalization.CultureInfo.InvariantCulture), "playlet_privacy", "1", "operation", category == "0" ? "1" : "0"), false, token).ConfigureAwait(false);
        return Page(QmCards(site, data), page, 20);
    }
    private async Task<CmsResponse> QmSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        page = Math.Max(1, page);
        var data = await QmRequestAsync(site, "/api/v1/playlet/search", Fields("extend", "", "page", page.ToString(System.Globalization.CultureInfo.InvariantCulture), "wd", keyword,
            "read_preference", "0", "track_id", State(site).DeviceId[..16] + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), false, token).ConfigureAwait(false);
        return Page(QmCards(site, data, true), page, 20);
    }
    private async Task<VodItem> QmDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var data = await QmRequestAsync(site, "/player/api/v1/playlet/info", Fields("playlet_id", id), true, token).ConfigureAwait(false);
        var item = Card(site, id, Text(data, "title", "playlet_title"), Text(data, "image_link"));
        item.Content = Text(data, "intro");
        Lines(item, [("免费分享", Items(Required(data, "play_list", JsonValueKind.Array)).Select(v => (Text(v, "sort"), Text(v, "video_url"))))]);
        return item;
    }
}
