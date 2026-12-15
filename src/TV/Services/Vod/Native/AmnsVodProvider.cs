using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>Explicit C# mappings for the supplied AMNS protocols; no executable adapter fallback.</summary>
public sealed partial class AmnsVodProvider : IQualityVodProvider, ICategoryFilterVodProvider, IDisposable
{
    private readonly SourceHttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConditionalWeakTable<SourceSite, Session> _sessions = new();
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Managed-only semaphore: AvailableWaitHandle is never used. Weak sessions are collected after requests unwind; disposing the gate concurrently would race Release.")]
    private sealed class Session
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly string DeviceId = Guid.NewGuid().ToString("N");
        internal readonly CookieContainer BaiduCookies = new();
        internal string QmCatalog = "", QmPlayer = "", YifanApi = "", FeiqApi = "", FeiqPlayer = "", AiguaToken = "", AiguaAuth = "", AiguaOrigin = "";
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Cursors = new(StringComparer.Ordinal);
    }
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase) { "Bddj", "Qmdj", "Aiyf", "AiGua", "FeiqLive", "Hxq", "Hema", "TSty" };
    public AmnsVodProvider(SourceHttpClient http)
    {
        _ownsHttp = !http.HasCustomHandler;
        _http = _ownsHttp ? new SourceHttpClient(null, null, false, publicOnly: true) : http;
    }
    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        _sessions.Clear();
    }
    private static string Name(SourceSite site)
    {
        if (!site.Api.StartsWith("csp_", StringComparison.OrdinalIgnoreCase)) return "";
        // These adapters share a public catalogue. The generic sports hub also serves
        // several unrelated apps, so require the specific site declaration.
        if (site.Api.Equals("csp_SportAiFeiQiuGuard", StringComparison.OrdinalIgnoreCase) ||
            site.Api.Equals("csp_HBSportAiCAT", StringComparison.OrdinalIgnoreCase) &&
            site.Key.Equals("feiqiu", StringComparison.OrdinalIgnoreCase) && site.Name.Contains("飞球", StringComparison.Ordinal) &&
            site.Ext.ValueKind == JsonValueKind.String && site.Ext.GetString() is { Length: 32 } selector &&
            selector.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))
            return "feiqlive";
        if (site.Api.Equals("csp_HBQimaoCAT", StringComparison.OrdinalIgnoreCase) &&
            site.Key.Equals("qimao", StringComparison.OrdinalIgnoreCase) && site.Name.Contains("七猫", StringComparison.Ordinal) &&
            !site.Name.Contains('漫')) return "qmdj";
        var name = site.Api[4..];
        if (name.EndsWith("Amns", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.ToLowerInvariant();
    }
    internal static bool IsFeiqLive(SourceSite site) => site.Type == 3 && Name(site) == "feiqlive";
    internal static bool NeedsCatalogMapping(SourceSite site) => Name(site) is "hxq" or "hema" or "tsty";
    internal static bool CanUseCatalogRule(SourceSite site) => NeedsCatalogMapping(site) || Name(site) == "bddj";
    internal static bool Supports(SourceSite site) => site.Type == 3 && Names.Contains(Name(site)) &&
        // A different repository's csp_Hxq is not csp_HxqAmns. Do not
        // replace its own catalog with the AMNS unavailable notice.
        (!NeedsCatalogMapping(site) || site.Api.EndsWith("Amns", StringComparison.OrdinalIgnoreCase) ||
         string.IsNullOrWhiteSpace(site.EffectiveJar));
    public bool CanHandle(SourceSite site) => Supports(site);
    private Session State(SourceSite site) => _sessions.GetValue(site, _ => new());
    internal static SiteUnavailableException Boundary(SourceSite site) => Name(site) switch
    {
        "hxq" => new("韩剧的设备校验、请求签名和响应解密依赖 hxqSign 的三种模式，当前无法生成已验证的签名和解密密钥。", "amns-hxq-signature"),
        "hema" => new("盒马协议需要风控设备会话、匿名用户会话及 MyCrypto.awSign 签名；当前没有可验证的 Windows/C# 会话实现。", "amns-hema-session"),
        "tsty" => new("富强还通过 Android 动态组件解密播放数据，当前 C# 未验证其密钥、签名和完整解密流程。", "amns-tsty-signature"),
        _ => new("该站点协议尚未映射到 C#。", "csharp-playback-unavailable")
    };
    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) => Name(site) switch
    {
        "bddj" => BaiduHomeAsync(site, cancellationToken), "qmdj" => QmHomeAsync(site, cancellationToken),
        "aiyf" => YifanHomeAsync(site, cancellationToken), "aigua" => AiguaHomeAsync(site, cancellationToken),
        "feiqlive" => Task.FromResult(new CmsResponse { Categories = [new() { Id = "1", Name = "足球" }, new() { Id = "2", Name = "篮球" }, new() { Id = "101", Name = "电竞" }, new() { Id = "3", Name = "其他" }] }),
        _ => Task.FromException<CmsResponse>(Boundary(site))
    };
    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, categoryId, page, null, cancellationToken);
    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken) => Name(site) switch
    {
        "bddj" => BaiduCategoryAsync(site, categoryId, page, filters, cancellationToken), "qmdj" => QmCategoryAsync(site, categoryId, page, cancellationToken),
        "aiyf" => YifanCategoryAsync(site, categoryId, page, filters, cancellationToken), "aigua" => AiguaCategoryAsync(site, categoryId, page, filters, cancellationToken),
        "feiqlive" => FeiqCategoryAsync(site, categoryId, page, cancellationToken), _ => Task.FromException<CmsResponse>(Boundary(site))
    };
    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) => Name(site) switch
    {
        "bddj" => BaiduSearchAsync(site, keyword, page, cancellationToken), "qmdj" => QmSearchAsync(site, keyword, page, cancellationToken),
        "aiyf" => YifanSearchAsync(site, keyword, page, cancellationToken), "aigua" => AiguaSearchAsync(site, keyword, page, cancellationToken),
        "feiqlive" => FeiqSearchAsync(site, keyword, page, cancellationToken), _ => Task.FromException<CmsResponse>(Boundary(site))
    };
    public Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) => Name(site) switch
    {
        "bddj" => BaiduDetailAsync(site, id, cancellationToken), "qmdj" => QmDetailAsync(site, id, cancellationToken),
        "aiyf" => YifanDetailAsync(site, id, cancellationToken), "aigua" => AiguaDetailAsync(site, id, cancellationToken),
        "feiqlive" => FeiqDetailAsync(site, id, cancellationToken), _ => Task.FromException<VodItem>(Boundary(site))
    };
    internal static SpiderPlayResult? SavedEpisode(SourceSite site, string id)
    {
        // A saved episode can already contain a public media URL. Do not send
        // catalog credentials to that URL or treat an opaque ID as a web page.
        if (CanUseCatalogRule(site) &&
            Uri.TryCreate(id, UriKind.Absolute, out var media) && PlayUrlResolver.IsDirectMediaUrl(id))
            return Direct(site, media.AbsoluteUri, new Dictionary<string, string> { ["User-Agent"] = NativeSiteToolkit.BrowserUserAgent });
        return null;
    }
    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (SavedEpisode(site, id) is { } saved) return saved;
        return Name(site) switch
        {
            "bddj" => BaiduMedia(site, id),
            "qmdj" => Direct(site, id, new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" }),
            "aiyf" => await YifanPlayAsync(site, id, token).ConfigureAwait(false),
            "aigua" => Direct(site, id, new Dictionary<string, string> { ["Referer"] = flag.Contains('超') ? "https://aigua8.com/" : State(site).AiguaOrigin }),
            "feiqlive" => await FeiqPlayAsync(site, id, token).ConfigureAwait(false), _ => throw Boundary(site)
        };
    }
    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, QualityOption quality, bool forDownload, CancellationToken token) =>
        Name(site) == "aiyf" ? YifanPlayAsync(site, id, token, quality) : ResolvePlayAsync(site, flag, id, token);
    private static SpiderPlayResult Direct(SourceSite site, string address, IReadOnlyDictionary<string, string>? headers = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !Public(uri))
            throw new InvalidDataException("站点未返回可用的公共媒体地址，外部本机代理不能用于 C# 播放。");
        return new SpiderPlayResult(uri.AbsoluteUri, headers ?? site.GetHeaders(), 0, 0)
            { UseHttpProxy = true, ReplaceHeaders = CanUseCatalogRule(site) };
    }
    private static Dictionary<string, string> Fields(params string[] pairs)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < pairs.Length; i += 2) fields.Add(pairs[i], pairs[i + 1]);
        return fields;
    }
    private static string Query(string address, IReadOnlyDictionary<string, string> fields) => address + (address.Contains('?') ? "&" : "?") +
        string.Join("&", fields.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351", Justification = "Exact legacy upstream wire signature, not local credential storage or a selectable security algorithm.")]
    private static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Utf8(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes);
    private static bool Public(Uri uri) => SourceHttpClient.IsPublicHttpAddress(uri) && !DnsResolverService.IsLocalOrLanHost(uri.Host);
    private static string Text(JsonElement item, params string[] names) => NativeSiteToolkit.ReadJsonStringAny(item, names);
    private static JsonElement Child(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var child) ? child : default;
    private static readonly JsonElement EmptyArray = JsonSerializer.SerializeToElement(Array.Empty<object>());
    private static JsonElement.ArrayEnumerator Items(JsonElement item) => (item.ValueKind == JsonValueKind.Array ? item : EmptyArray).EnumerateArray();
    private static JsonElement Required(JsonElement item, string key, JsonValueKind kind)
    {
        var result = Child(item, key);
        return result.ValueKind == kind ? result : throw new InvalidDataException("站点响应缺少有效的 " + key + "，请更新协议或重试。");
    }
    private static CmsResponse Page(List<VodItem> items, int page, int size) => new() { Page = page, PageCount = items.Count < size ? page : page + 1, Limit = size, List = items };
    private static VodItem Card(SourceSite site, string id, string title, string poster = "", string remarks = "") =>
        new() { Id = id, Name = PlaybackParsing.StripHtml(title), Picture = poster, Remarks = remarks, SiteKey = site.Key, SiteName = site.Name };
    private static void Lines(VodItem item, IEnumerable<(string Name, IEnumerable<(string Name, string Id)> Episodes)> lines)
    {
        var values = lines.Select(line => (line.Name, Episodes: line.Episodes.Where(e => e.Id.Length > 0).ToArray())).Where(line => line.Episodes.Length > 0).ToArray();
        item.PlayFrom = string.Join("$$$", values.Select(v => v.Name));
        item.PlayUrl = string.Join("$$$", values.Select(v => string.Join("#", v.Episodes.Select(e => e.Name.Replace('$', ' ').Replace('#', ' ') + "$" + e.Id))));
    }
    private async Task<string> RequestTextAsync(SourceSite site, string address, IReadOnlyDictionary<string, string>? fields,
        IReadOnlyDictionary<string, string>? headers, string method, CancellationToken token, CookieContainer? cookies = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !Public(uri))
            throw new InvalidDataException("站点协议地址无效。");
        var h = new Dictionary<string, string>(headers ?? site.GetHeaders(), StringComparer.OrdinalIgnoreCase);
        h.TryAdd("User-Agent", SourceHttpClient.DefaultUserAgent);
        if (cookies?.GetCookies(uri)["BAIDUCUID"] is { } cuid) h["Cookie"] = "BAIDUCUID=" + cuid.Value;
        var response = method switch
        {
            "FORM" => await _http.PostFormAsync(address, fields ?? new Dictionary<string, string>(), h, 8 * 1024 * 1024, token).ConfigureAwait(false),
            "JSON" => await _http.PostJsonAsync(address, JsonSerializer.Serialize(fields), h, 8 * 1024 * 1024, token).ConfigureAwait(false),
            _ => await _http.GetExchangeAsync(fields?.Count > 0 ? Query(address, fields) : address, h, maxBytes: 8 * 1024 * 1024, cancellationToken: token).ConfigureAwait(false)
        };
        var text = SourceHttpClient.DecodeText(response.Payload.Content);
        if (NativeSiteToolkit.IsBrowserChallenge(response, text))
            throw new SiteVerificationRequiredException(site.Key, site.Name, response.Payload.FinalUri, SiteVerificationKind.BrowserChallenge, "站点需要浏览器验证。");
        if ((int)response.StatusCode is < 200 or >= 300) throw new HttpRequestException("站点接口请求失败：HTTP " + (int)response.StatusCode, null, response.StatusCode);
        if (cookies is not null && response.Payload.FinalUri == uri)
            foreach (var header in response.SetCookies)
                if (header.StartsWith("BAIDUCUID=", StringComparison.OrdinalIgnoreCase))
                    try { cookies.SetCookies(uri, header); } catch (CookieException) { }
        return text;
    }
    private async Task<JsonElement> RequestAsync(SourceSite site, string address, IReadOnlyDictionary<string, string>? fields,
        IReadOnlyDictionary<string, string>? headers, string method, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await RequestTextAsync(site, address, fields, headers, method, token).ConfigureAwait(false));
        return document.RootElement.Clone();
    }
}
