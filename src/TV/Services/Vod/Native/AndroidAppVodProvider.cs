using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>Portable GetApp/QiJi protocol; uses repository-supplied AES parameters, never loads an Android library.</summary>
public sealed class AndroidAppVodProvider(SourceHttpClient http) : INativePlaybackProvider, ICategoryFilterVodProvider
{
    private sealed record Profile(string Address, string Key, string Iv, string Version, string Token, bool Qi, string Init, string UserAgent, string Search);
    private static readonly string[] AddressExtensions = [".txt", ".json", ".conf"];
    private static readonly HashSet<string> ApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_AppGet", "csp_HBgetappCAT", "csp_AppGetGuard", "csp_AppGetAmns",
        "csp_AppQi", "csp_HBAppQiCAT", "csp_AppQiGuard", "csp_AppQiAmns"
    };
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, string Address)> _addresses = new();
    private readonly string _device = Guid.NewGuid().ToString("N");

    // Guard the extra CAT/AMNS class names behind a fully parsed plaintext profile, so an
    // encrypted FishGuard ext still reaches the router's confirmed-unadaptable notice.
    public static bool Supports(SourceSite site) => site.Type == 3 && ApiNames.Contains(site.Api) && TryProfile(site, out _);
    public bool CanHandle(SourceSite site) => Supports(site);

    private static bool TryProfile(SourceSite site, out Profile profile)
    {
        profile = null!;
        string address, key, iv, version = "", token = "", init = "", userAgent = "okhttp/3.14.9", search = "searchList";
        if (site.Ext.ValueKind == JsonValueKind.String)
        {
            var parts = (site.Ext.GetString() ?? "").Split('|');
            if (parts.Length < 2) return false;
            address = parts[0].Trim(); key = parts[1]; iv = key;
            if (parts.Length > 2) version = parts[2];
            if (parts.Length > 3) token = parts[3];
        }
        else if (site.Ext.ValueKind == JsonValueKind.Object)
        {
            address = NativeSiteToolkit.ReadJsonStringAny(site.Ext, "url", "host", "siteUrl", "site");
            key = NativeSiteToolkit.ReadJsonStringAny(site.Ext, "key", "aesKey", "dataKey", "appkey");
            iv = NativeSiteToolkit.ReadJsonStringAny(site.Ext, "iv", "aesIv", "dataIv", "appiv");
            if (iv.Length == 0) iv = key;
            version = NativeSiteToolkit.ReadJsonStringAny(site.Ext, "version", "versionCode");
            token = NativeSiteToolkit.ReadJsonString(site.Ext, "token");
            init = NativeSiteToolkit.ReadJsonString(site.Ext, "init");
            userAgent = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonStringAny(site.Ext, "ua", "userAgent"), userAgent);
            search = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonString(site.Ext, "search"), search);
        }
        else return false;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !MediaRequestHeaders.IsHttpAddress(uri) ||
            uri.UserInfo.Length != 0 || Encoding.UTF8.GetByteCount(key) is not (16 or 24 or 32) || Encoding.UTF8.GetByteCount(iv) != 16) return false;
        if (init.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(init, "^initV[0-9]{1,4}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(search, "^[a-zA-Z0-9_]{1,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return false;
        profile = new(address, key, iv, version, token, site.Api.Contains("AppQi", StringComparison.OrdinalIgnoreCase), init, userAgent, search);
        return true;
    }

    internal static string Decrypt(string cipher, string key, string iv)
    {
        if (cipher.Length > 8 * 1024 * 1024) throw new InvalidDataException("加密响应过大。");
        try
        {
            using var aes = Aes.Create();
            aes.Key = Encoding.UTF8.GetBytes(key); aes.IV = Encoding.UTF8.GetBytes(iv);
            var bytes = Convert.FromBase64String(cipher);
            return new UTF8Encoding(false, true).GetString(aes.DecryptCbc(bytes, aes.IV, PaddingMode.PKCS7));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or DecoderFallbackException or ArgumentException)
        { throw new InvalidDataException("App 接口响应解密失败，请核对仓库提供的协议参数。", ex); }
    }

    private static string Encrypt(string plain, string key, string iv)
    {
        using var aes = Aes.Create(); aes.Key = Encoding.UTF8.GetBytes(key); aes.IV = Encoding.UTF8.GetBytes(iv);
        return Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(plain), aes.IV, PaddingMode.PKCS7));
    }

    private async Task<string> AddressAsync(Profile profile, CancellationToken token)
    {
        var uri = new Uri(profile.Address);
        // Remote address documents are explicit files, never guessed from slash counts.
        if (!AddressExtensions.Any(e => uri.AbsolutePath.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            return profile.Address.TrimEnd('/');
        if (_addresses.TryGetValue(profile.Address, out var cached) && cached.Expires > DateTimeOffset.UtcNow) return cached.Address;
        var response = await http.GetBytesAsync(profile.Address, maxBytes: 64 * 1024, cancellationToken: token).ConfigureAwait(false);
        var raw = SourceHttpClient.DecodeText(response.Content).Trim().Trim('\uFEFF');
        var segments = raw.Split(['\r', '\n', '|'], StringSplitOptions.RemoveEmptyEntries);
        string candidate = segments.Length > 0 ? segments[0].Trim() : string.Empty;
        if (raw.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(raw);
            candidate = NativeSiteToolkit.ReadJsonStringAny(doc.RootElement, "url", "host", "api", "siteUrl");
        }
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var address) || !MediaRequestHeaders.IsHttpAddress(address) || address.UserInfo.Length != 0)
            throw new InvalidDataException("App 地址文件未提供可用接口。");
        if (_addresses.Count > 256) _addresses.Clear();
        _addresses[profile.Address] = (DateTimeOffset.UtcNow.AddMinutes(15), address.AbsoluteUri.TrimEnd('/'));
        return address.AbsoluteUri.TrimEnd('/');
    }

    private async Task<JsonElement> RequestAsync(SourceSite site, string action, object body, CancellationToken token)
    {
        if (!TryProfile(site, out var profile)) throw new InvalidDataException("缺少 App 协议参数。");
        var endpoint = await AddressAsync(profile, token).ConfigureAwait(false);
        var primaryPath = profile.Qi ? "/api.php/qijiappapi.index/" : "/api.php/getappapi.index/";
        var fallbackPath = profile.Qi ? "/api.php/getappapi.index/" : "/api.php/qijiappapi.index/";
        var headers = new Dictionary<string, string>(site.GetHeaders(), StringComparer.OrdinalIgnoreCase);
        headers.TryAdd("User-Agent", profile.UserAgent);
        headers["app-user-device-id"] = _device;
        headers["app-version-code"] = profile.Version;
        headers["app-api-verify-time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        headers["app-ui-mode"] = "light";
        if (action == "vodParse") headers["app-api-verify-sign"] = Encrypt(headers["app-api-verify-time"], profile.Key, profile.Iv);
        if (profile.Token.Length > 0) headers["app-user-token"] = profile.Token;
        var jsonBody = JsonSerializer.SerializeToElement(body);
        var fields = jsonBody.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, p.Value.ToString())).ToArray();
        var response = await http.PostFormAsync(endpoint + primaryPath + action, fields, headers,
            cancellationToken: token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            var alternate = await http.PostFormAsync(endpoint + fallbackPath + action, fields, headers,
                cancellationToken: token).ConfigureAwait(false);
            if (alternate.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
                response = alternate;
        }
        var rawText = SourceHttpClient.DecodeText(response.Payload.Content);
        if (NativeSiteToolkit.IsBrowserChallenge(response, rawText))
            throw new SiteVerificationRequiredException(
                site.Key,
                site.Name,
                response.Payload.FinalUri,
                SiteVerificationKind.BrowserChallenge,
                "站点启用了安全验证，请先完成浏览器验证。");
        if ((int)response.StatusCode is < 200 or >= 300)
        {
            if (site.Type == 3 && site.EffectiveJar.Length > 0 &&
                response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
                throw new SiteAdapterMismatchException($"App 接口协议不匹配（HTTP {(int)response.StatusCode}）。");
            throw new HttpRequestException("App 接口请求失败：" + (int)response.StatusCode, null, response.StatusCode);
        }
        var trimmed = rawText.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            if (site.Type == 3 && site.EffectiveJar.Length > 0)
                throw new SiteAdapterMismatchException("App 接口返回非 JSON 响应。");
            throw new InvalidDataException("站点响应格式无法识别。");
        }
        using var wrapper = JsonDocument.Parse(trimmed);
        var data = wrapper.RootElement;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("data", out var value))
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var cipher = value.GetString();
                if (string.IsNullOrWhiteSpace(cipher))
                    return JsonSerializer.SerializeToElement(new { });
                using var decoded = JsonDocument.Parse(Decrypt(cipher, profile.Key, profile.Iv));
                return decoded.RootElement.Clone();
            }
            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return value.Clone();
        }
        return data.Clone();
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        if (!TryProfile(site, out var profile)) throw new InvalidDataException("缺少 App 协议参数。");
        var root = await RequestAsync(site, profile.Init.Length > 0 ? profile.Init : profile.Qi ? "initV120" : "initV119", new { }, cancellationToken).ConfigureAwait(false);
        var categories = Array(root, "type_list").Select(c => new VodCategory
        { Id = NativeSiteToolkit.ReadJsonStringAny(c, "type_id", "id"), Name = NativeSiteToolkit.ReadJsonStringAny(c, "type_name", "name") }).Where(c => c.Id.Length > 0).ToList();
        var items = Items(root, "recommend_list", site);
        if (items.Count == 0) items = Array(root, "type_list").SelectMany(t => Items(t, "recommend_list", site)).DistinctBy(v => v.Id).Take(100).ToList();
        if (items.Count == 0) items = Items(root, "banner_list", site);
        return new CmsResponse { Categories = categories, List = items, Page = 1, PageCount = 1 };
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, categoryId, page, null, cancellationToken);

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken)
    {
        var body = filters?.ToDictionary(k => k.Key, v => (object)v.Value) ?? new Dictionary<string, object>();
        body["type_id"] = categoryId;
        var root = await RequestAsync(site, "typeFilterVodList?page=" + Math.Max(1, page).ToString(CultureInfo.InvariantCulture), body, cancellationToken).ConfigureAwait(false);
        return Page(root, "recommend_list", site, page);
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        if (!TryProfile(site, out var profile)) throw new InvalidDataException("缺少 App 协议参数。");
        var root = await RequestAsync(site, profile.Search, new { type_id = 0, keywords = keyword, page = Math.Max(1, page) }, cancellationToken).ConfigureAwait(false);
        return Page(root, "search_list", site, page);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var root = await RequestAsync(site, "vodDetail", new { vod_id = id }, cancellationToken).ConfigureAwait(false);
        var vod = root.TryGetProperty("vod", out var v) && v.ValueKind == JsonValueKind.Object ? v : root;
        var item = ParseItem(vod, site);
        if (item.Id.Length == 0 || item.Name.Length == 0) throw new InvalidDataException("App 接口未返回有效的视频详情。");
        var flags = new List<string>(); var urls = new List<string>();
        var lines = Array(root, "vod_play_list").ToArray();
        if (lines.Length == 0) lines = Array(vod, "vod_play_list").ToArray();
        foreach (var line in lines)
        {
            var info = line.TryGetProperty("player_info", out var p) && p.ValueKind == JsonValueKind.Object ? p : line;
            var flag = NativeSiteToolkit.ReadJsonStringAny(info, "show", "name", "from");
            var episodes = new List<string>();
            foreach (var episode in Array(line, "urls"))
            {
                var url = NativeSiteToolkit.ReadJsonString(episode, "url");
                if (url.Length == 0) continue;
                var parseApi = NativeSiteToolkit.ReadJsonString(episode, "parse_api_url");
                if (Uri.TryCreate(parseApi, UriKind.Absolute, out var parsed) && MediaRequestHeaders.IsHttpAddress(parsed))
                { url = parseApi; parseApi = ""; }
                else parseApi = NativeSiteToolkit.ReadJsonString(info, "parse");
                var episodeToken = NativeSiteToolkit.ReadJsonString(episode, "token");
                var playHeaders = new Dictionary<string, string>(site.GetHeaders(), StringComparer.OrdinalIgnoreCase);
                if (info.TryGetProperty("headers", out var lineHeaders)) foreach (var header in HeaderValueParser.Parse(lineHeaders)) playHeaders[header.Key] = header.Value;
                var ua = NativeSiteToolkit.ReadJsonString(info, "user_agent");
                if (ua.Length > 0) playHeaders["User-Agent"] = ua;
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { url, parseApi, token = episodeToken, headers = playHeaders })));
                episodes.Add(NativeSiteToolkit.SanitizeLabel(NativeSiteToolkit.ReadJsonString(episode, "name")) + "$lgapp:" + encoded);
            }
            if (episodes.Count == 0) continue;
            flags.Add(NativeSiteToolkit.SanitizeLabel(flag.Length > 0 ? flag : $"线路{flags.Count + 1}"));
            urls.Add(string.Join('#', episodes));
        }
        if (flags.Count > 0) { item.PlayFrom = string.Join("$$$", flags); item.PlayUrl = string.Join("$$$", urls); }
        return item;
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        var url = id;
        var headers = site.GetHeaders();
        if (id.StartsWith("lgapp:", StringComparison.Ordinal))
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(id[6..]));
            url = NativeSiteToolkit.ReadJsonString(doc.RootElement, "url");
            if (doc.RootElement.TryGetProperty("headers", out var suppliedHeaders)) headers = HeaderValueParser.Parse(suppliedHeaders);
            var parseApi = NativeSiteToolkit.ReadJsonString(doc.RootElement, "parseApi");
            if (!PlayUrlResolver.IsDirectMediaUrl(url) && parseApi.Length > 0)
            {
                if (!TryProfile(site, out var profile)) throw new InvalidDataException("缺少播放协议参数。");
                var data = await RequestAsync(site, "vodParse", new { parse_api = parseApi, url = Encrypt(url, profile.Key, profile.Iv), token = NativeSiteToolkit.ReadJsonString(doc.RootElement, "token") }, token).ConfigureAwait(false);
                if (data.TryGetProperty("json", out var json))
                {
                    if (json.ValueKind == JsonValueKind.Object) data = json;
                    else if (json.ValueKind == JsonValueKind.String) { using var inner = JsonDocument.Parse(json.GetString()!); data = inner.RootElement.Clone(); }
                }
                url = NativeSiteToolkit.ReadJsonString(data, "url");
            }
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !MediaRequestHeaders.IsHttpAddress(uri))
            throw new InvalidDataException("App 接口未返回可用的播放地址。");
        return new SpiderPlayResult(url, headers, PlayUrlResolver.IsDirectMediaUrl(url) ? 0 : 1, 0);
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : JsonSerializer.SerializeToElement(System.Array.Empty<int>()).EnumerateArray();
    private static List<VodItem> Items(JsonElement root, string name, SourceSite site) => Array(root, name)
        .Where(v => v.ValueKind == JsonValueKind.Object).Select(v => ParseItem(v, site)).Where(v => v.Id.Length > 0).ToList();
    private static CmsResponse Page(JsonElement root, string name, SourceSite site, int page)
    {
        var items = Items(root, name, site); page = Math.Max(1, page);
        return new CmsResponse { List = items, Page = page, PageCount = Math.Max(page, NativeSiteToolkit.ReadJsonInt(root, "pagecount", items.Count > 0 ? page + 1 : page)), Total = items.Count };
    }
    private static VodItem ParseItem(JsonElement value, SourceSite site) => new()
    {
        Id = NativeSiteToolkit.ReadJsonStringAny(value, "vod_id", "id"), SiteKey = site.Key, SiteName = site.Name,
        Name = NativeSiteToolkit.ReadJsonStringAny(value, "vod_name", "name"), Picture = NativeSiteToolkit.ReadJsonStringAny(value, "vod_pic", "pic"),
        Remarks = NativeSiteToolkit.ReadJsonStringAny(value, "vod_remarks", "remarks"),
        Content = PlaybackParsing.StripHtml(NativeSiteToolkit.ReadJsonString(value, "vod_content")), Actor = NativeSiteToolkit.ReadJsonString(value, "vod_actor"),
        Director = NativeSiteToolkit.ReadJsonString(value, "vod_director"), Year = NativeSiteToolkit.ReadJsonString(value, "vod_year"),
        PlayFrom = NativeSiteToolkit.ReadJsonString(value, "vod_play_from"), PlayUrl = NativeSiteToolkit.ReadJsonString(value, "vod_play_url")
    };
}
