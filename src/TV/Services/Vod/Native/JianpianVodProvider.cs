using System.Runtime.CompilerServices;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>The configured Jianpian site-list HTTP protocol, implemented entirely in C#.</summary>
public sealed class JianpianVodProvider(SourceHttpClient http) : INativePlaybackProvider, ICategoryFilterVodProvider
{
    private const string UserAgent = "Mozilla/5.0 (Linux; Android 7.1.2; V2049A Build/UP1A.231005.007; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/81.0.4044.117 Mobile Safari/537.36;webank/h5face;webank/1.0;netType:NETWORK_WIFI;appVersion:422;packageName:com.jp3.xg3";
    private sealed class EndpointState(SourceSite site, string[] addresses)
    {
        internal JsonElement Ext { get; } = site.Ext;
        internal JsonElement Header { get; } = site.Header;
        internal string Key { get; } = site.Key;
        internal string Api { get; } = site.Api;
        internal string Name { get; } = site.Name;
        internal string[] Addresses { get; } = addresses;
        internal string? Selected;
    }
    private static readonly HashSet<string> ApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_Jianpian", "csp_JianpianCAT", "csp_JPJGuard", "csp_WexAiJianPianGuard", "csp_JPianAmns"
    };
    private readonly ConditionalWeakTable<SourceSite, EndpointState> _endpoints = new();
    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        ApiNames.Contains(site.Api) && Addresses(site).Length > 0;
    public bool CanHandle(SourceSite site) => Supports(site);

    private static string[] Addresses(SourceSite site)
    {
        var ext = site.Ext;
        // Existing identities that publish the native /api/dyTag contract but
        // list no host. A user-supplied header or another ext never leaves its site.
        if (site.Header.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            const string publicOrigin = "https://www.zxfmj.com";
            if (ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return (site.Api, site.Key) switch
                {
                    ("csp_JPJGuard", "荐片") or ("csp_Jianpian", "Jianpian") when site.Name.Contains("荐片") => [publicOrigin],
                    ("csp_WexAiJianPianGuard", "賤賤") when site.Name.Contains("贱片") => [publicOrigin],
                    _ => []
                };
            }
            if (ext.ValueKind == JsonValueKind.String && site.Name.Contains("荐片"))
            {
                if (site.Api == "csp_JPianAmns" && site.Key == "JPian" && ext.GetString() == site.Key)
                    return [publicOrigin];
                if (site.Api == "csp_JianpianCAT" && site.Key == "jianpian" && ext.GetString()?.TrimEnd('/') == "https://zxfmj.com")
                    return ["https://zxfmj.com", publicOrigin];
            }
        }
        var values = new List<string>();
        void Read(JsonElement value, int depth = 0)
        {
            if (depth > 3 || values.Count >= 32) return;
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var part in value.EnumerateArray().Take(8)) Read(part, depth + 1);
            else if (value.ValueKind == JsonValueKind.String)
                values.AddRange((value.GetString() ?? "").Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Take(32 - values.Count));
        }
        if (ext.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "site", "url", "siteUrl", "host", "api" })
                if (ext.TryGetProperty(key, out var value)) Read(value);
        }
        else Read(ext);
        return values.Select(v => v.Trim().TrimEnd('/')).Where(v => Uri.TryCreate(v, UriKind.Absolute, out var uri) &&
            MediaRequestHeaders.IsHttpAddress(uri) && uri.Fragment.Length == 0).Distinct(StringComparer.Ordinal).Take(8).ToArray();
    }

    private async Task<JsonElement> RequestAsync(SourceSite site, string path, CancellationToken token)
    {
        if (!_endpoints.TryGetValue(site, out var state) || !state.Ext.Equals(site.Ext) ||
            !state.Header.Equals(site.Header) || state.Api != site.Api || state.Key != site.Key || state.Name != site.Name)
        {
            state = new(site, Addresses(site));
            _endpoints.AddOrUpdate(site, state);
        }
        Exception? failure = null;
        var candidates = new[] { Volatile.Read(ref state.Selected) }.Concat(state.Addresses).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        for (var i = 0; i < candidates.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var address = candidates[i];
            try
            {
                var headers = new Dictionary<string, string>(site.GetHeaders(), StringComparer.OrdinalIgnoreCase);
                headers.TryAdd("User-Agent", UserAgent);
                // A stalled primary must leave time for an announced mirror.
                var response = await http.GetExchangeAsync(address + path, headers, maxBytes: 8 * 1024 * 1024,
                    cancellationToken: token, scopeRedirectHeaders: true,
                    requestTimeout: i + 1 < candidates.Length ? TimeSpan.FromSeconds(3) : null).ConfigureAwait(false);
                var text = SourceHttpClient.DecodeText(response.Payload.Content);
                if (NativeSiteToolkit.IsBrowserChallenge(response, text))
                    throw new SiteVerificationRequiredException(site.Key, site.Name, response.Payload.FinalUri,
                        SiteVerificationKind.BrowserChallenge, "站点需要完成浏览器验证。");
                if ((int)response.StatusCode is < 200 or >= 300)
                    throw new HttpRequestException("剑片接口请求失败。", null, response.StatusCode);
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("data", out _))
                    throw new SiteAdapterMismatchException("剑片接口响应不符合已验证的 HTTP 协议。");
                Volatile.Write(ref state.Selected, address);
                return document.RootElement.Clone();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && i + 1 < candidates.Length)
            { failure = new TimeoutException("荐片线路响应超时。"); }
            catch (Exception error) when (error is HttpRequestException or JsonException or IOException or TimeoutException && !token.IsCancellationRequested)
            { failure = error; }
        }
        if (failure is not null) throw failure;
        throw new SiteAdapterMismatchException("仓库未提供剑片 HTTP 接口地址。");
    }

    private static string Text(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return value.ValueKind == JsonValueKind.Array
            ? string.Join(",", value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Object ? Text(v, "name") : v.ToString()).Where(v => v.Length > 0))
            : value.ToString();
    }
    private static string Image(string path) => path.StartsWith("//", StringComparison.Ordinal) ? "https:" + path :
        path.StartsWith('/') ? "https://img.cqkgy.com" + path : path;

    private static List<VodItem> Cards(SourceSite site, JsonElement root, string category)
    {
        var result = new List<VodItem>();
        var data = root.GetProperty("data");
        if (data.ValueKind == JsonValueKind.Object)
            data = data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array ? list :
                data.TryGetProperty("dataList", out list) ? list : default;
        if (data.ValueKind != JsonValueKind.Array)
            throw new SiteAdapterMismatchException("剑片接口未返回已验证的目录结构。");
        void Add(JsonElement entry)
        {
            var id = Text(entry, "id"); var title = Text(entry, "title");
            if (id.Length == 0 || title.Length == 0) return;
            var type = category;
            if (type == "0" && entry.TryGetProperty("top_category", out var top) && Text(top, "id") is { Length: > 0 } topId) type = topId;
            var picture = Image(Text(entry, type == "67" ? "cover_image" : "path"));
            if (picture.Length == 0) picture = Image(Text(entry, "thumbnail"));
            var score = Text(entry, "score");
            result.Add(new VodItem
            {
                Id = string.Join("$$$", id, title, picture, type), Name = title, Picture = picture,
                WidePicture = Image(Text(entry, "tvimg")),
                SiteRating = double.TryParse(score, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var rating) && rating is > 0 and <= 10 ? score : "",
                Remarks = Text(entry, "mask"), SiteKey = site.Key, SiteName = site.Name
            });
        }
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("dataList", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in children.EnumerateArray()) { if (child.ValueKind == JsonValueKind.Object) Add(child); }
            }
            else Add(item);
        }
        return result;
    }
    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) => new()
    {
        Categories = [new() { Id = "1", Name = "电影" }, new() { Id = "2", Name = "电视剧" }, new() { Id = "3", Name = "动漫" },
            new() { Id = "4", Name = "综艺" }, new() { Id = "67", Name = "短剧" }],
        List = Cards(site, await RequestAsync(site, "/api/dyTag/list?category_id=88", cancellationToken).ConfigureAwait(false), "2")
    };
    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, categoryId, page, null, cancellationToken);
    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        string Value(string key, string fallback = "") => Uri.EscapeDataString(filters?.GetValueOrDefault(key) ?? fallback);
        var path = categoryId == "67" ? $"/api/crumb/shortList?fcate_pid=67&sort=update&page={page}&category_id={Value("category_id")}" :
            $"/api/crumb/list?fcate_pid={Uri.EscapeDataString(categoryId)}&category_id={Value("category_id")}&area={Value("area")}&year={Value("year")}&type={Value("type")}&sort={Value("sort", "hot")}&page={page}";
        var list = Cards(site, await RequestAsync(site, path, cancellationToken).ConfigureAwait(false), categoryId);
        // Both list and shortList return 15 items per page. Older servers return 24.
        var limit = list.Count > 15 ? 24 : 15;
        return new CmsResponse { Page = page, PageCount = list.Count < limit ? page : page + 1, Limit = limit, List = list };
    }
    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        var list = Cards(site, await RequestAsync(site, $"/api/v2/search/videoV2?key={Uri.EscapeDataString(keyword)}&category_id=88&page={page}&pageSize=20", cancellationToken).ConfigureAwait(false), "0");
        return new CmsResponse { Page = page, PageCount = list.Count < 20 ? page : page + 1, Limit = 20, List = list };
    }
    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var parts = id.Split("$$$", StringSplitOptions.None);
        if (parts.Length != 4) throw new InvalidDataException("剑片资源标识无效。");
        var shortDrama = parts[3] == "67";
        var response = await RequestAsync(site, (shortDrama ? "/api/detail?vid=" : "/api/video/detailv2?id=") + Uri.EscapeDataString(parts[0]), cancellationToken).ConfigureAwait(false);
        var data = response.GetProperty("data");
        if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("剑片接口未提供详情。");
        var names = new List<string>(); var urls = new List<string>();
        static string Episodes(JsonElement source)
        {
            if (source.ValueKind == JsonValueKind.String) return source.GetString() ?? "";
            if (source.ValueKind != JsonValueKind.Array) return "";
            return string.Join("#", source.EnumerateArray().Select((entry, index) =>
            {
                var url = Text(entry, "url");
                if (url.Length == 0) return "";
                var title = NativeSiteToolkit.FirstNonEmpty(Text(entry, "source_name"), Text(entry, "title"), (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                return title + "$" + (url.StartsWith("ftp", StringComparison.OrdinalIgnoreCase) ? "tvbox-xg:" + url : url);
            }).Where(v => v.Length > 0));
        }
        if (shortDrama && data.TryGetProperty("playlist", out var playlist) && Episodes(playlist) is { Length: > 0 } shortEpisodes)
        { names.Add("常规线路"); urls.Add(shortEpisodes); }
        else if (!shortDrama && data.TryGetProperty("source_list_source", out var groups) && groups.ValueKind == JsonValueKind.Array)
            foreach (var group in groups.EnumerateArray())
                if (Text(group, "name") is { Length: > 0 } name && group.TryGetProperty("source_list", out var source) && Episodes(source) is { Length: > 0 } episodes)
                { names.Add(name); urls.Add(episodes); }
        return new VodItem { Id = id, Name = parts[1], Picture = Image(parts[2]), SiteKey = site.Key, SiteName = site.Name,
            Content = PlaybackParsing.StripHtml(Text(data, "description")), Year = Text(data, "year"), Area = Text(data, "area"),
            Actor = Text(data, "actors"), Director = Text(data, "directors"), PlayFrom = string.Join("$$$", names), PlayUrl = string.Join("$$$", urls) };
    }
    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(VodClientRouter.NativeDirectPlay(site, id));
    }
}
