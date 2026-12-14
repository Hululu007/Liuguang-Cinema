using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>
/// Universal native C# adapter for widely used Android TVBox JSON/HTTP protocols:
/// 1. AppYsV2 / AppV2 / AppGet / AppQi / AppRJ / App3Q / AppFox / AppMao mobile CMS APIs (/api.php/app/*, /xgapp.php/v1..v3/*, /api.php/v1.vod/*)
/// 2. AList v3 directory/media servers (csp_AList / csp_AListGuard)
/// 3. CloudShare Catalogs (csp_Market with `ext.categories`, csp_Local with remote `share.json`)
/// 4. 360Kan Public Video API (csp_Kan360 / csp_360 / csp_SP360 / csp_360kan)
/// </summary>
public sealed class UniversalProtocolVodProvider(SourceHttpClient http, CloudDriveService? cloud = null) : INativePlaybackProvider
{
    private static readonly HashSet<string> AppApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_AppYsV2", "csp_AppYsV2Guard",
        "csp_AppYs", "csp_AppYsGuard",
        "csp_AppV2", "csp_AppV2Guard",
        "csp_AppGet", "csp_AppGetGuard",
        "csp_AppQi", "csp_AppQiGuard",
        "csp_AppRJ", "csp_AppRJGuard",
        "csp_App3Q", "csp_App3QGuard",
        "csp_AppFox", "csp_AppFoxGuard",
        "csp_AppMao", "csp_AppMaoGuard"
    };

    private static readonly HashSet<string> AListApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_AList", "csp_AListGuard", "csp_AListV3"
    };

    private static readonly HashSet<string> Kan360ApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_Kan360", "csp_Kan360Guard", "csp_Y360Amns", "csp_360", "csp_SP360", "csp_360kan"
    };

    private static readonly HashSet<string> M3UApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_HBOttLiveCAT"
    };

    public static bool Supports(SourceSite site) =>
        IsM3USite(site) || IsAppApiSite(site) || IsAListSite(site) || IsCloudCatalogSite(site) || IsKan360Site(site);

    public bool CanHandle(SourceSite site) => Supports(site);

    private static bool IsAppApiSite(SourceSite site) =>
        site.Type == 3 && AppApiNames.Contains(site.Api) && ResolveAppEndpoint(site) is not null;

    private static bool IsAListSite(SourceSite site) =>
        site.Type == 3 && AListApiNames.Contains(site.Api) && ParseAListDrives(site).Count > 0;

    private static bool IsKan360Site(SourceSite site) =>
        site.Type == 3 && Kan360ApiNames.Contains(site.Api);

    // A live repository may publish its channel list as a plain M3U/M3U8 file. The whole
    // catalog and playback path stays in C#: fetch the playlist, parse EXTINF metadata and
    // return the validated stream URL without any external player script.
    private static bool IsM3USite(SourceSite site) =>
        site.Type == 3 && M3UApiNames.Contains(site.Api) && TryM3UAddress(site.Ext, out _);

    private static bool TryM3UAddress(JsonElement ext, out Uri address)
    {
        address = null!;
        var raw = ext.ValueKind switch
        {
            JsonValueKind.String => ext.GetString(),
            JsonValueKind.Object => NativeSiteToolkit.ReadJsonStringAny(ext, "url", "siteUrl", "api", "host"),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(raw) ||
            !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
            !SourceHttpClient.IsPublicHttpAddress(uri)) return false;
        if (!uri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) &&
            !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return false;
        address = uri;
        return true;
    }

    public static bool IsCloudCatalogSite(SourceSite site)
    {
        if (site.Type != 3) return false;
        if (site.Api.Equals("csp_Market", StringComparison.OrdinalIgnoreCase) &&
            site.Ext.ValueKind == JsonValueKind.Object &&
            site.Ext.TryGetProperty("categories", out var cats) &&
            cats.ValueKind == JsonValueKind.Array && cats.GetArrayLength() > 0)
            return true;
        if ((site.Api.Equals("csp_Local", StringComparison.OrdinalIgnoreCase) ||
             site.Api.Equals("csp_PanList", StringComparison.OrdinalIgnoreCase)) &&
            site.Ext.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(site.Ext.GetString()?.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" &&
            uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        IsM3USite(site) ? M3UHomeAsync(site, cancellationToken)
        : IsAListSite(site) ? AListHomeAsync(site, cancellationToken)
        : IsCloudCatalogSite(site) ? CloudCatalogHomeAsync(site, cancellationToken)
        : IsKan360Site(site) ? Kan360HomeAsync(site, cancellationToken)
        : AppHomeAsync(site, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        IsM3USite(site) ? M3UCategoryAsync(site, categoryId, page, cancellationToken)
        : IsAListSite(site) ? AListCategoryAsync(site, categoryId, page, cancellationToken)
        : IsCloudCatalogSite(site) ? CloudCatalogCategoryAsync(site, categoryId, page, cancellationToken)
        : IsKan360Site(site) ? Kan360CategoryAsync(site, categoryId, page, cancellationToken)
        : AppCategoryAsync(site, categoryId, page, cancellationToken);

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        IsM3USite(site) ? M3USearchAsync(site, keyword, page, cancellationToken)
        : IsAListSite(site) ? AListSearchAsync(site, keyword, page, cancellationToken)
        : IsCloudCatalogSite(site) ? CloudCatalogSearchAsync(site, keyword, page, cancellationToken)
        : IsKan360Site(site) ? Kan360SearchAsync(site, keyword, page, cancellationToken)
        : AppSearchAsync(site, keyword, page, cancellationToken);

    public Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        IsM3USite(site) ? M3UDetailAsync(site, id, cancellationToken)
        : IsAListSite(site) ? AListDetailAsync(site, id, cancellationToken)
        : IsCloudCatalogSite(site) ? CloudCatalogDetailAsync(site, id, cancellationToken)
        : IsKan360Site(site) ? Kan360DetailAsync(site, id, cancellationToken)
        : AppDetailAsync(site, id, cancellationToken);

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token) =>
        IsM3USite(site) ? M3UPlayAsync(site, id, token)
        : IsAListSite(site) ? AListPlayAsync(site, id, token)
        : IsCloudCatalogSite(site) ? CloudCatalogPlayAsync(site, id, token)
        : IsKan360Site(site) ? Kan360PlayAsync(site, flag, id, token)
        : AppPlayAsync(site, flag, id, token);

    #region AppYsV2 / AppV2 / xgapp Protocol

    private static string? ResolveAppEndpoint(SourceSite site)
    {
        string? raw = null;
        if (site.Ext.ValueKind == JsonValueKind.String)
            raw = site.Ext.GetString()?.Split("$$$", 2)[0].Split('|', 2)[0].Trim();
        else if (site.Ext.ValueKind == JsonValueKind.Object)
            raw = NativeSiteToolkit.ReadJsonStringAny(site.Ext, "url", "api", "siteUrl", "host", "site");

        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
            return null;
        return uri.AbsoluteUri.TrimEnd('/');
    }

    private static bool IsXgAppEndpoint(string endpoint) =>
        endpoint.Contains("xgapp.php", StringComparison.OrdinalIgnoreCase) ||
        endpoint.Contains("/v1.vod", StringComparison.OrdinalIgnoreCase) ||
        endpoint.Contains("/v2.vod", StringComparison.OrdinalIgnoreCase) ||
        endpoint.Contains("/v3.vod", StringComparison.OrdinalIgnoreCase);

    private static string AppUrl(string endpoint, string suffix)
    {
        var baseClean = endpoint.TrimEnd('/');
        if (baseClean.EndsWith("/api.php/app", StringComparison.OrdinalIgnoreCase) ||
            baseClean.EndsWith("/xgapp.php/v1", StringComparison.OrdinalIgnoreCase) ||
            baseClean.EndsWith("/xgapp.php/v2", StringComparison.OrdinalIgnoreCase) ||
            baseClean.EndsWith("/xgapp.php/v3", StringComparison.OrdinalIgnoreCase) ||
            baseClean.EndsWith(".vod", StringComparison.OrdinalIgnoreCase))
        {
            return baseClean + suffix;
        }
        return baseClean + "/api.php/app" + suffix;
    }

    private async Task<JsonDocument> FetchAppJsonAsync(SourceSite site, string url, Dictionary<string, string> headers, CancellationToken token)
    {
        var exchange = await http.GetExchangeAsync(url, headers, cancellationToken: token).ConfigureAwait(false);
        var text = SourceHttpClient.DecodeText(exchange.Payload.Content);
        if (NativeSiteToolkit.IsBrowserChallenge(exchange, text))
            throw new SiteVerificationRequiredException(
                site.Key,
                site.Name,
                exchange.Payload.FinalUri,
                SiteVerificationKind.BrowserChallenge,
                "站点启用了安全验证，请先完成浏览器验证。");
        if ((int)exchange.StatusCode is < 200 or >= 300)
        {
            if (site.Type == 3 && site.EffectiveJar.Length > 0 &&
                exchange.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
                throw new SiteAdapterMismatchException($"App 接口协议不匹配（HTTP {(int)exchange.StatusCode}）。");
            throw new HttpRequestException($"App 接口返回 HTTP {(int)exchange.StatusCode}。", null, exchange.StatusCode);
        }
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            if (site.Type == 3 && site.EffectiveJar.Length > 0)
                throw new SiteAdapterMismatchException("App 接口返回非 JSON 响应。");
            throw new InvalidDataException("站点响应格式无法识别。");
        }
        return JsonDocument.Parse(trimmed);
    }

    private async Task<CmsResponse> AppHomeAsync(SourceSite site, CancellationToken token)
    {
        var endpoint = ResolveAppEndpoint(site) ?? throw new InvalidDataException("App 接口地址无效。");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());
        var navUrl = IsXgAppEndpoint(endpoint) ? AppUrl(endpoint, "/nav?token=") : AppUrl(endpoint, "/nav?token=");
        using var doc = await FetchAppJsonAsync(site, navUrl, headers, token).ConfigureAwait(false);
        var root = doc.RootElement;
        var categories = new List<VodCategory>();
        var list = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array ? arr
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array ? data
            : root.ValueKind == JsonValueKind.Array ? root
            : default;

        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = NativeSiteToolkit.ReadJsonStringAny(entry, "type_id", "id");
                var name = NativeSiteToolkit.ReadJsonStringAny(entry, "type_name", "name");
                if (id.Length > 0 && name.Length > 0 && !name.Contains("伦理", StringComparison.Ordinal))
                    categories.Add(new VodCategory { Id = id, Name = name });
            }
        }

        List<VodItem> items = [];
        try
        {
            using var indexDoc = await FetchAppJsonAsync(site, AppUrl(endpoint, "/index_video?token="), headers, token).ConfigureAwait(false);
            items = ExtractAppVodList(indexDoc.RootElement, site);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }

        if (items.Count == 0 && categories.Count > 0)
        {
            var first = await AppCategoryAsync(site, categories[0].Id, 1, token).ConfigureAwait(false);
            items = first.List;
        }

        return new CmsResponse
        {
            Categories = categories,
            List = items,
            Page = 1,
            PageCount = 1,
            Total = items.Count
        };
    }

    private async Task<CmsResponse> AppCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken token)
    {
        var endpoint = ResolveAppEndpoint(site) ?? throw new InvalidDataException("App 接口地址无效。");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());
        page = Math.Max(1, page);
        var url = AppUrl(endpoint, $"/video?tid={Uri.EscapeDataString(categoryId)}&pg={page.ToString(CultureInfo.InvariantCulture)}&token=");
        using var doc = await FetchAppJsonAsync(site, url, headers, token).ConfigureAwait(false);
        var items = ExtractAppVodList(doc.RootElement, site);
        var pageCount = doc.RootElement.ValueKind == JsonValueKind.Object
            ? NativeSiteToolkit.ReadJsonInt(doc.RootElement, "pagecount", items.Count > 0 ? page + 1 : page)
            : (items.Count > 0 ? page + 1 : page);
        return new CmsResponse { List = items, Page = page, PageCount = Math.Max(page, pageCount), Total = items.Count };
    }

    private async Task<CmsResponse> AppSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        var endpoint = ResolveAppEndpoint(site) ?? throw new InvalidDataException("App 接口地址无效。");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());
        page = Math.Max(1, page);
        var url = AppUrl(endpoint, $"/search?text={Uri.EscapeDataString(keyword)}&pg={page.ToString(CultureInfo.InvariantCulture)}");
        using var doc = await FetchAppJsonAsync(site, url, headers, token).ConfigureAwait(false);
        var items = ExtractAppVodList(doc.RootElement, site);
        return new CmsResponse { List = items, Page = page, PageCount = items.Count > 0 ? page + 1 : page, Total = items.Count };
    }

    private async Task<VodItem> AppDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var endpoint = ResolveAppEndpoint(site) ?? throw new InvalidDataException("App 接口地址无效。");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());
        var url = AppUrl(endpoint, $"/video_detail?id={Uri.EscapeDataString(id)}&token=");
        using var doc = await FetchAppJsonAsync(site, url, headers, token).ConfigureAwait(false);
        var data = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : doc.RootElement;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("vod_info", out var vodInfo) && vodInfo.ValueKind == JsonValueKind.Object) data = vodInfo;

        var item = ParseAppVod(data, site) ?? new VodItem { Id = id, SiteKey = site.Key, SiteName = site.Name, Name = id };
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("vod_url_with_player", out var players) && players.ValueKind == JsonValueKind.Array)
        {
            var fromList = new List<string>();
            var urlList = new List<string>();
            foreach (var p in players.EnumerateArray())
            {
                var name = NativeSiteToolkit.FirstNonEmpty(
                    NativeSiteToolkit.ReadJsonString(p, "name"),
                    NativeSiteToolkit.ReadJsonString(p, "code"),
                    $"线路{fromList.Count + 1}");
                var parseApi = NativeSiteToolkit.ReadJsonString(p, "parse_api");
                var epRaw = NativeSiteToolkit.ReadJsonString(p, "url");
                if (epRaw.Length == 0) continue;
                if (parseApi.Length > 0 && Uri.TryCreate(parseApi, UriKind.Absolute, out var parseUri) && SourceHttpClient.IsPublicHttpAddress(parseUri))
                {
                    var rewritten = string.Join('#', epRaw.Split('#', StringSplitOptions.RemoveEmptyEntries).Select(seg =>
                    {
                        var idx = seg.IndexOf('$');
                        if (idx < 0) return $"播放${parseApi}@@@{seg}";
                        return $"{seg[..idx]}${parseApi}@@@{seg[(idx + 1)..]}";
                    }));
                    epRaw = rewritten;
                }
                fromList.Add(NativeSiteToolkit.SanitizeLabel(name));
                urlList.Add(epRaw);
            }
            if (fromList.Count > 0)
            {
                item.PlayFrom = string.Join("$$$", fromList);
                item.PlayUrl = string.Join("$$$", urlList);
            }
        }
        return item;
    }

    private async Task<SpiderPlayResult> AppPlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());
        if (id.Contains("@@@", StringComparison.Ordinal))
        {
            var parts = id.Split("@@@", 2);
            var parseApi = parts[0].Trim();
            var mediaId = parts[1].Trim();
            if (!Uri.TryCreate(parseApi, UriKind.Absolute, out var parseUri) || !SourceHttpClient.IsPublicHttpAddress(parseUri))
                throw new InvalidDataException("解析接口地址未通过公网安全校验。");
            if (PlayUrlResolver.IsDirectMediaUrl(mediaId))
                return new SpiderPlayResult(mediaId, headers, 0, 0);
            try
            {
                var encoded = Uri.EscapeDataString(mediaId);
                var requestUrl = parseApi.EndsWith('=') || parseApi.EndsWith('/')
                    ? parseApi + encoded
                    : parseApi + (parseApi.Contains('?') ? (parseApi.EndsWith('&') ? "url=" : "&url=") : "?url=") + encoded;
                var raw = await http.GetStringAsync(requestUrl, headers, token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var resolved = NativeSiteToolkit.ReadJsonStringAny(doc.RootElement, "url", "playurl");
                if (resolved.Length == 0 && doc.RootElement.TryGetProperty("data", out var dataObj))
                    resolved = NativeSiteToolkit.ReadJsonStringAny(dataObj, "url", "playurl");
                if (resolved.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return new SpiderPlayResult(resolved, headers, PlayUrlResolver.IsDirectMediaUrl(resolved) ? 0 : 1, 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Diagnostics.Log($"[UniversalProtocol] AppPlay parse fallback: {ex.GetType().Name}");
            }
            id = mediaId;
        }
        return new SpiderPlayResult(id, headers, PlayUrlResolver.IsDirectMediaUrl(id) ? 0 : 1, 0);
    }

    private static List<VodItem> ExtractAppVodList(JsonElement root, SourceSite site)
    {
        var items = new List<VodItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddArray(JsonElement arr)
        {
            if (arr.ValueKind != JsonValueKind.Array) return;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("vlist", out var vlist) && vlist.ValueKind == JsonValueKind.Array)
                {
                    AddArray(vlist);
                    continue;
                }
                var item = ParseAppVod(el, site);
                if (item is not null && seen.Add(item.Id)) items.Add(item);
            }
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            AddArray(root);
            return items;
        }
        if (root.ValueKind != JsonValueKind.Object) return items;

        if (root.TryGetProperty("list", out var list)) AddArray(list);
        if (items.Count == 0 && root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array) AddArray(data);
            else if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("list", out var nested)) AddArray(nested);
        }
        return items;
    }

    private static VodItem? ParseAppVod(JsonElement el, SourceSite site)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var id = NativeSiteToolkit.ReadJsonStringAny(el, "vod_id", "id");
        var name = NativeSiteToolkit.ReadJsonStringAny(el, "vod_name", "name");
        if (id.Length == 0 || name.Length == 0) return null;
        return new VodItem
        {
            Id = id,
            SiteKey = site.Key,
            SiteName = site.Name,
            Name = name,
            Picture = NativeSiteToolkit.ReadJsonStringAny(el, "vod_pic", "pic"),
            Remarks = NativeSiteToolkit.ReadJsonStringAny(el, "vod_remarks", "remarks"),
            Year = NativeSiteToolkit.ReadJsonStringAny(el, "vod_year", "year"),
            Area = NativeSiteToolkit.ReadJsonStringAny(el, "vod_area", "area"),
            Actor = NativeSiteToolkit.ReadJsonStringAny(el, "vod_actor", "actor"),
            Director = NativeSiteToolkit.ReadJsonStringAny(el, "vod_director", "director"),
            TypeName = NativeSiteToolkit.ReadJsonStringAny(el, "type_name", "vod_class"),
            Content = PlaybackParsing.StripHtml(NativeSiteToolkit.ReadJsonStringAny(el, "vod_content", "vod_blurb")),
            PlayFrom = NativeSiteToolkit.ReadJsonString(el, "vod_play_from"),
            PlayUrl = NativeSiteToolkit.ReadJsonString(el, "vod_play_url")
        };
    }

    #endregion

    #region AList v3 Protocol

    private sealed record AListDrive(string Name, Uri Server, string RootPath, string Password);

    private static readonly string[] VideoExtensions = [".mp4", ".mkv", ".avi", ".mov", ".flv", ".ts", ".m2ts", ".m3u8", ".webm", ".wmv", ".rmvb", ".mpg", ".mpeg", ".m4v", ".iso"];

    private static List<AListDrive> ParseAListDrives(SourceSite site)
    {
        var drives = new List<AListDrive>();
        void TryAdd(string? name, string? serverRaw, string? password = null)
        {
            if (string.IsNullOrWhiteSpace(serverRaw)) return;
            if (!Uri.TryCreate(serverRaw.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
                return;
            var root = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
            var path = string.IsNullOrWhiteSpace(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            drives.Add(new AListDrive(string.IsNullOrWhiteSpace(name) ? uri.Host : name.Trim(), root, path, password ?? string.Empty));
        }

        if (site.Ext.ValueKind == JsonValueKind.String)
        {
            var text = site.Ext.GetString()?.Trim() ?? string.Empty;
            if (text.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    ReadAListDrivesFromJson(doc.RootElement, TryAdd);
                    return drives;
                }
                catch (JsonException) { }
            }
            foreach (var part in text.Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var idx = part.IndexOf('$');
                if (idx > 0) TryAdd(part[..idx], part[(idx + 1)..]);
                else TryAdd(null, part);
            }
        }
        else if (site.Ext.ValueKind == JsonValueKind.Object)
        {
            ReadAListDrivesFromJson(site.Ext, TryAdd);
        }
        return drives;
    }

    private static void ReadAListDrivesFromJson(JsonElement root, Action<string?, string?, string?> add)
    {
        if (root.TryGetProperty("drives", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in arr.EnumerateArray())
            {
                add(NativeSiteToolkit.ReadJsonString(entry, "name"),
                    NativeSiteToolkit.ReadJsonStringAny(entry, "server", "url"),
                    NativeSiteToolkit.ReadJsonString(entry, "password"));
            }
        }
        else
        {
            add(NativeSiteToolkit.ReadJsonString(root, "name"),
                NativeSiteToolkit.ReadJsonStringAny(root, "server", "url"),
                NativeSiteToolkit.ReadJsonString(root, "password"));
        }
    }

    private async Task<CmsResponse> AListHomeAsync(SourceSite site, CancellationToken token)
    {
        var drives = ParseAListDrives(site);
        var categories = drives.Select((d, idx) => new VodCategory { Id = $"{idx}|{d.RootPath}", Name = d.Name }).ToList();
        var items = drives.Count > 0 ? (await AListCategoryAsync(site, categories[0].Id, 1, token).ConfigureAwait(false)).List : [];
        return new CmsResponse { Categories = categories, List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    private async Task<CmsResponse> AListCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken token)
    {
        var drives = ParseAListDrives(site);
        var parts = categoryId.Split('|', 2);
        var driveIdx = parts.Length > 0 && int.TryParse(parts[0], out var idx) && idx >= 0 && idx < drives.Count ? idx : 0;
        var path = parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : drives[driveIdx].RootPath;
        var drive = drives[driveIdx];
        var body = JsonSerializer.Serialize(new { path, password = drive.Password, page = Math.Max(1, page), per_page = 60, refresh = false });
        var exchange = await http.PostJsonAsync(new Uri(drive.Server, "/api/fs/list").AbsoluteUri, body, NativeSiteToolkit.CreateBrowserHeaders(drive.Server), cancellationToken: token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(exchange.Payload.Content);
        var items = new List<VodItem>();
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in content.EnumerateArray())
            {
                var name = NativeSiteToolkit.ReadJsonString(entry, "name");
                var isDir = entry.TryGetProperty("is_dir", out var dirEl) && dirEl.ValueKind == JsonValueKind.True;
                if (name.Length == 0) continue;
                if (!isDir && !IsVideoFileName(name)) continue;
                var fullPath = path.TrimEnd('/') + "/" + name;
                var thumb = NativeSiteToolkit.ReadJsonString(entry, "thumb");
                items.Add(new VodItem
                {
                    Id = $"{driveIdx}|{(isDir ? "dir" : "file")}|{fullPath}",
                    SiteKey = site.Key,
                    SiteName = site.Name,
                    Name = name,
                    Picture = thumb,
                    Remarks = isDir ? "文件夹" : "视频"
                });
            }
        }
        return new CmsResponse { List = items, Page = page, PageCount = items.Count >= 60 ? page + 1 : page, Total = items.Count };
    }

    private async Task<CmsResponse> AListSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        var drives = ParseAListDrives(site);
        var items = new List<VodItem>();
        for (var i = 0; i < Math.Min(drives.Count, 3); i++)
        {
            var drive = drives[i];
            try
            {
                var body = JsonSerializer.Serialize(new { parent = drive.RootPath, keywords = keyword, scope = 0, page = Math.Max(1, page), per_page = 30, password = drive.Password });
                var exchange = await http.PostJsonAsync(new Uri(drive.Server, "/api/fs/search").AbsoluteUri, body, NativeSiteToolkit.CreateBrowserHeaders(drive.Server), cancellationToken: token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(exchange.Payload.Content);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in content.EnumerateArray())
                    {
                        var name = NativeSiteToolkit.ReadJsonString(entry, "name");
                        var parent = NativeSiteToolkit.ReadJsonString(entry, "parent");
                        var isDir = entry.TryGetProperty("is_dir", out var dirEl) && dirEl.ValueKind == JsonValueKind.True;
                        if (name.Length == 0 || (!isDir && !IsVideoFileName(name))) continue;
                        var fullPath = parent.TrimEnd('/') + "/" + name;
                        items.Add(new VodItem
                        {
                            Id = $"{i}|{(isDir ? "dir" : "file")}|{fullPath}",
                            SiteKey = site.Key,
                            SiteName = site.Name,
                            Name = name,
                            Remarks = drive.Name
                        });
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return new CmsResponse { List = items, Page = page, PageCount = 1, Total = items.Count };
    }

    private async Task<VodItem> AListDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var drives = ParseAListDrives(site);
        var parts = id.Split('|', 3);
        if (parts.Length < 3 || !int.TryParse(parts[0], out var driveIdx) || driveIdx < 0 || driveIdx >= drives.Count)
            throw new InvalidDataException("AList 资源标识无效。");
        var kind = parts[1];
        var path = parts[2];
        var drive = drives[driveIdx];
        var title = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? drive.Name;
        var episodes = new List<string>();

        if (kind == "file")
        {
            episodes.Add($"{NativeSiteToolkit.SanitizeLabel(title)}${driveIdx}|{path}");
        }
        else
        {
            var body = JsonSerializer.Serialize(new { path, password = drive.Password, page = 1, per_page = 200, refresh = false });
            var exchange = await http.PostJsonAsync(new Uri(drive.Server, "/api/fs/list").AbsoluteUri, body, NativeSiteToolkit.CreateBrowserHeaders(drive.Server), cancellationToken: token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(exchange.Payload.Content);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in content.EnumerateArray())
                {
                    var name = NativeSiteToolkit.ReadJsonString(entry, "name");
                    var isDir = entry.TryGetProperty("is_dir", out var dirEl) && dirEl.ValueKind == JsonValueKind.True;
                    if (isDir || !IsVideoFileName(name)) continue;
                    var fullPath = path.TrimEnd('/') + "/" + name;
                    episodes.Add($"{NativeSiteToolkit.SanitizeLabel(name)}${driveIdx}|{fullPath}");
                }
            }
        }

        return new VodItem
        {
            Id = id,
            SiteKey = site.Key,
            SiteName = site.Name,
            Name = title,
            PlayFrom = episodes.Count > 0 ? drive.Name : string.Empty,
            PlayUrl = string.Join('#', episodes)
        };
    }

    private async Task<SpiderPlayResult> AListPlayAsync(SourceSite site, string id, CancellationToken token)
    {
        var drives = ParseAListDrives(site);
        var parts = id.Split('|', 2);
        if (parts.Length < 2 || !int.TryParse(parts[0], out var driveIdx) || driveIdx < 0 || driveIdx >= drives.Count)
            throw new InvalidDataException("AList 播放标识无效。");
        var drive = drives[driveIdx];
        var body = JsonSerializer.Serialize(new { path = parts[1], password = drive.Password });
        var exchange = await http.PostJsonAsync(new Uri(drive.Server, "/api/fs/get").AbsoluteUri, body, NativeSiteToolkit.CreateBrowserHeaders(drive.Server), cancellationToken: token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(exchange.Payload.Content);
        var rawUrl = doc.RootElement.TryGetProperty("data", out var data) ? NativeSiteToolkit.ReadJsonString(data, "raw_url") : string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new InvalidDataException("AList 未返回直链地址。");
        return new SpiderPlayResult(rawUrl, NativeSiteToolkit.CreateBrowserHeaders(drive.Server), 0, 0);
    }

    private static bool IsVideoFileName(string name) =>
        VideoExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    #endregion

    #region CloudShare Catalog Protocol (csp_Market / csp_Local share.json)

    private sealed record CloudCatalogEntry(string CategoryKey, string CategoryName, string Title, string ShareUrl, string Remarks);

    private sealed record CloudCatalogCache(List<CloudCatalogEntry> Entries, DateTimeOffset ExpiresAt);
    private readonly ConditionalWeakTable<SourceSite, CloudCatalogCache> _cloudCatalogCache = new();

    private async Task<List<CloudCatalogEntry>> LoadCloudCatalogAsync(SourceSite site, CancellationToken token)
    {
        if (_cloudCatalogCache.TryGetValue(site, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Entries;

        var entries = new List<CloudCatalogEntry>();

        // Pattern A: csp_Market with ext.categories = [{ name, url }]
        if (site.Ext.ValueKind == JsonValueKind.Object &&
            site.Ext.TryGetProperty("categories", out var catArr) && catArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in catArr.EnumerateArray())
            {
                var name = NativeSiteToolkit.ReadJsonStringAny(item, "name", "title");
                var url = NativeSiteToolkit.ReadJsonStringAny(item, "url", "link");
                if (name.Length == 0 || url.Length == 0 || !CloudShareLink.TryParse(url, out var parsed)) continue;
                var provider = CloudSearchDetail.ProviderName(parsed.Provider);
                entries.Add(new CloudCatalogEntry(provider, $"{provider}合集", name, parsed.ToShareUrl(), provider));
            }
        }
        // Pattern B: csp_Local / remote share.json = { shares: { quark: [...], uc: [...], ali: [...], baidu: [...] } }
        else if (site.Ext.ValueKind == JsonValueKind.String &&
                 Uri.TryCreate(site.Ext.GetString()?.Trim(), UriKind.Absolute, out var jsonUri) &&
                 jsonUri.Scheme is "http" or "https")
        {
            var raw = await http.GetStringAsync(jsonUri.AbsoluteUri, NativeSiteToolkit.CreateBrowserHeaders(jsonUri, site.GetHeaders()), token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw.TrimStart('\uFEFF'));
            if (doc.RootElement.TryGetProperty("shares", out var shares) && shares.ValueKind == JsonValueKind.Object)
            {
                ParseShareBucket(shares, "quark", "夸克合集", "https://pan.quark.cn/s/", entries);
                ParseShareBucket(shares, "uc", "UC合集", "https://drive.uc.cn/s/", entries);
                ParseShareBucket(shares, "ali", "阿里云盘", "https://www.alipan.com/s/", entries);
                ParseShareBucket(shares, "baidu", "百度网盘", "https://pan.baidu.com/s/", entries);
            }
        }

        if (entries.Count > 0)
            _cloudCatalogCache.AddOrUpdate(site, new CloudCatalogCache(entries, DateTimeOffset.UtcNow.AddMinutes(10)));
        return entries;
    }

    private static void ParseShareBucket(JsonElement shares, string prop, string categoryName, string urlPrefix, List<CloudCatalogEntry> dest)
    {
        if (!shares.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String) continue;
            var line = el.GetString()?.Trim() ?? string.Empty;
            if (line.Length == 0 || line.StartsWith("self", StringComparison.OrdinalIgnoreCase)) continue;
            var space = line.IndexOf(' ');
            var token = space > 0 ? line[..space].Trim() : line;
            var label = space > 0 ? line[(space + 1)..].Trim() : token;
            if (token.Length < 4) continue;
            // Strip trailing flag digits like " 1" or " 0"
            if (label.EndsWith(" 1", StringComparison.Ordinal) || label.EndsWith(" 0", StringComparison.Ordinal))
                label = label[..^2].Trim();
            var fullUrl = token.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? token : urlPrefix + token;
            if (!CloudShareLink.TryParse(fullUrl, out var parsed)) continue;
            var shareUrl = parsed.ToShareUrl();
            var cleanTitle = label.Replace('|', '·').Trim();
            if (cleanTitle.Length == 0) cleanTitle = categoryName;
            dest.Add(new CloudCatalogEntry(prop, categoryName, cleanTitle, shareUrl, CloudSearchDetail.ProviderName(parsed.Provider)));
        }
    }

    private async Task<CmsResponse> CloudCatalogHomeAsync(SourceSite site, CancellationToken token)
    {
        var entries = await LoadCloudCatalogAsync(site, token).ConfigureAwait(false);
        var categories = entries
            .GroupBy(e => e.CategoryKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => new VodCategory { Id = g.Key, Name = g.First().CategoryName })
            .ToList();
        var items = entries.Take(60).Select(e => ToCloudCatalogVod(site, e)).ToList();
        return new CmsResponse
        {
            HomeCategoryName = site.Tool == SourceTool.Files ? "共享文件" : "网盘合集",
            Categories = categories,
            List = items,
            Page = 1,
            PageCount = 1,
            Total = entries.Count
        };
    }

    private async Task<CmsResponse> CloudCatalogCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken token)
    {
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var entries = await LoadCloudCatalogAsync(site, token).ConfigureAwait(false);
        var items = entries
            .Where(e => e.CategoryKey.Equals(categoryId, StringComparison.OrdinalIgnoreCase))
            .Select(e => ToCloudCatalogVod(site, e))
            .ToList();
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    private async Task<CmsResponse> CloudCatalogSearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        if (page > 1 || string.IsNullOrWhiteSpace(keyword)) return new CmsResponse { Page = page, PageCount = 1 };
        var entries = await LoadCloudCatalogAsync(site, token).ConfigureAwait(false);
        var kw = keyword.Trim();
        var items = entries
            .Where(e => e.Title.Contains(kw, StringComparison.OrdinalIgnoreCase) || e.CategoryName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            .Select(e => ToCloudCatalogVod(site, e))
            .ToList();
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    private Task<VodItem> CloudCatalogDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        if (cloud is null)
            throw new InvalidOperationException("云盘服务尚未就绪。");
        var parts = id.Split('|', 2);
        var shareUrl = parts[0];
        var title = parts.Length > 1 ? parts[1] : site.Name;
        return CloudSearchDetail.ReadAsync(cloud, site, id, shareUrl, title, token);
    }

    private async Task<SpiderPlayResult> CloudCatalogPlayAsync(SourceSite site, string id, CancellationToken token)
    {
        if (cloud is not null && await NativeSiteToolkit.TryResolveDirectCloudShareAsync(cloud, id, token).ConfigureAwait(false) is { } direct)
            return direct;
        return new SpiderPlayResult(id, NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders()), 1, 0);
    }

    private static VodItem ToCloudCatalogVod(SourceSite site, CloudCatalogEntry entry) => new()
    {
        Id = $"{entry.ShareUrl}|{entry.Title}",
        SiteKey = site.Key,
        SiteName = site.Name,
        Name = entry.Title,
        Remarks = entry.Remarks,
        TypeName = entry.CategoryName
    };

    #endregion

    #region M3U Live Catalog (csp_HBOttLiveCAT)

    private sealed record M3UChannel(string Name, Uri Stream, string Group, string Logo);
    private sealed record M3UCatalog(List<M3UChannel> Channels, DateTimeOffset ExpiresAt);
    private readonly ConditionalWeakTable<SourceSite, M3UCatalog> _m3uCatalogs = new();

    private async Task<List<M3UChannel>> LoadM3UAsync(SourceSite site, CancellationToken token)
    {
        if (!TryM3UAddress(site.Ext, out var address))
            throw new InvalidDataException("M3U 直播地址无效。");
        if (_m3uCatalogs.TryGetValue(site, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Channels;
        var headers = NativeSiteToolkit.CreateBrowserHeaders(address, site.GetHeaders());
        var raw = await http.GetStringAsync(address.AbsoluteUri, headers, token).ConfigureAwait(false);
        var channels = ParseM3U(raw);
        if (channels.Count == 0)
            throw new InvalidDataException("M3U 播放列表未提供可用频道。");
        _m3uCatalogs.AddOrUpdate(site, new M3UCatalog(channels, DateTimeOffset.UtcNow.AddMinutes(5)));
        return channels;
    }

    private static List<M3UChannel> ParseM3U(string raw)
    {
        var channels = new List<M3UChannel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? title = null, group = null, logo = null, extendedGroup = null;
        foreach (var rawLine in raw.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                group = ReadM3UAttribute(line, "group-title");
                logo = ReadM3UAttribute(line, "tvg-logo");
                var comma = line.LastIndexOf(',');
                title = comma >= 0 && comma + 1 < line.Length ? line[(comma + 1)..].Trim() : string.Empty;
                if (title.Length == 0) title = ReadM3UAttribute(line, "tvg-name");
                continue;
            }
            if (line.StartsWith("#EXTGRP", StringComparison.OrdinalIgnoreCase))
            {
                var colon = line.IndexOf(':');
                if (colon >= 0 && colon + 1 < line.Length) extendedGroup = line[(colon + 1)..].Trim();
                continue;
            }
            if (line.StartsWith('#')) continue;
            if (title is null) continue;
            if (!Uri.TryCreate(line, UriKind.Absolute, out var stream) ||
                stream.Scheme is not ("http" or "https") || stream.UserInfo.Length != 0) { title = null; continue; }
            var name = NativeSiteToolkit.SanitizeLabel(title);
            if (name.Length == 0) name = stream.Host;
            var channelGroup = !string.IsNullOrWhiteSpace(group) ? group : !string.IsNullOrWhiteSpace(extendedGroup) ? extendedGroup : "直播";
            if (seen.Add(stream.AbsoluteUri))
                channels.Add(new M3UChannel(name, stream, NativeSiteToolkit.SanitizeLabel(channelGroup), logo ?? string.Empty));
            title = null;
        }
        return channels;
    }

    private static string ReadM3UAttribute(string line, string name)
    {
        var marker = name + "=";
        var index = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return string.Empty;
        var start = index + marker.Length;
        if (start >= line.Length) return string.Empty;
        if (line[start] is '"' or '\'')
        {
            var quote = line[start];
            var end = line.IndexOf(quote, start + 1);
            return end > start ? line[(start + 1)..end].Trim() : string.Empty;
        }
        var finish = line.IndexOfAny([' ', ','], start);
        return (finish < 0 ? line[start..] : line[start..finish]).Trim();
    }

    private static VodItem ToM3UVod(SourceSite site, M3UChannel channel) => new()
    {
        Id = channel.Stream.AbsoluteUri,
        SiteKey = site.Key,
        SiteName = site.Name,
        Name = channel.Name,
        Picture = channel.Logo,
        TypeName = channel.Group,
        Remarks = "直播"
    };

    private async Task<CmsResponse> M3UHomeAsync(SourceSite site, CancellationToken token)
    {
        var channels = await LoadM3UAsync(site, token).ConfigureAwait(false);
        var categories = channels.Select(channel => channel.Group)
            .Where(group => group.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(group => new VodCategory { Id = group, Name = group })
            .ToList();
        var items = channels.Select(channel => ToM3UVod(site, channel)).ToList();
        return new CmsResponse
        {
            HomeCategoryName = "直播频道",
            Categories = categories,
            List = items,
            Page = 1,
            PageCount = 1,
            Total = items.Count
        };
    }

    private async Task<CmsResponse> M3UCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken token)
    {
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var channels = await LoadM3UAsync(site, token).ConfigureAwait(false);
        var items = channels
            .Where(channel => channel.Group.Equals(categoryId, StringComparison.OrdinalIgnoreCase))
            .Select(channel => ToM3UVod(site, channel)).ToList();
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    private async Task<CmsResponse> M3USearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        if (page > 1 || string.IsNullOrWhiteSpace(keyword)) return new CmsResponse { Page = page, PageCount = 1 };
        var channels = await LoadM3UAsync(site, token).ConfigureAwait(false);
        var query = keyword.Trim();
        var items = channels
            .Where(channel => channel.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                channel.Group.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(channel => ToM3UVod(site, channel)).ToList();
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    private async Task<VodItem> M3UDetailAsync(SourceSite site, string id, CancellationToken token)
    {
        if (!Uri.TryCreate(id, UriKind.Absolute, out var stream) ||
            stream.Scheme is not ("http" or "https") || stream.UserInfo.Length != 0 ||
            !SourceHttpClient.IsPublicHttpAddress(stream))
            throw new InvalidDataException("直播频道地址无效。");
        var channels = await LoadM3UAsync(site, token).ConfigureAwait(false);
        var channel = channels.FirstOrDefault(item => item.Stream.AbsoluteUri.Equals(stream.AbsoluteUri, StringComparison.Ordinal));
        var item = ToM3UVod(site, channel ?? new M3UChannel(stream.Host, stream, "直播", string.Empty));
        item.PlayFrom = "直播";
        item.PlayUrl = $"{NativeSiteToolkit.SanitizeLabel(item.Name)}${stream.AbsoluteUri}";
        return item;
    }

    private static Task<SpiderPlayResult> M3UPlayAsync(SourceSite site, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(id, UriKind.Absolute, out var stream) ||
            stream.Scheme is not ("http" or "https") || stream.UserInfo.Length != 0 ||
            !SourceHttpClient.IsPublicHttpAddress(stream))
            throw new InvalidDataException("直播流地址未通过公网校验。");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(stream, site.GetHeaders());
        return Task.FromResult(new SpiderPlayResult(stream.AbsoluteUri, headers, 0, 0));
    }

    #endregion

    #region 360Kan Public Video API (csp_Kan360 / csp_SP360)

    private static readonly VodCategory[] Kan360Categories =
    [
        new() { Id = "1", Name = "电影" },
        new() { Id = "2", Name = "电视剧" },
        new() { Id = "4", Name = "动漫" },
        new() { Id = "3", Name = "综艺" }
    ];

    private static readonly Dictionary<string, string> Kan360PlatformNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["qq"] = "腾讯视频", ["qiyi"] = "爱奇艺", ["youku"] = "优酷", ["imgo"] = "芒果TV",
        ["bilibili1"] = "哔哩哔哩", ["sohu"] = "搜狐", ["leshi"] = "乐视", ["m1905"] = "1905电影网", ["douyin"] = "抖音"
    };

    private async Task<CmsResponse> Kan360HomeAsync(SourceSite site, CancellationToken token)
    {
        var resp = await Kan360CategoryAsync(site, "1", 1, token).ConfigureAwait(false);
        resp.HomeCategoryName = "360热门";
        resp.Categories = [.. Kan360Categories];
        return resp;
    }

    private async Task<CmsResponse> Kan360CategoryAsync(SourceSite site, string categoryId, int page, CancellationToken token)
    {
        page = Math.Max(1, page);
        var cat = string.IsNullOrWhiteSpace(categoryId) ? "1" : categoryId;
        var url = $"https://api.web.360kan.com/v1/filter/list?catid={Uri.EscapeDataString(cat)}&size=24&pageno={page.ToString(CultureInfo.InvariantCulture)}";
        var headers = NativeSiteToolkit.CreateBrowserHeaders(new Uri("https://www.360kan.com/"), site.GetHeaders());
        var raw = await http.GetStringAsync(url, headers, token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var items = new List<VodItem>();
        var total = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            total = NativeSiteToolkit.ReadJsonInt(data, "total");
            if (data.TryGetProperty("movies", out var movies) && movies.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in movies.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    var id = NativeSiteToolkit.ReadJsonString(m, "id");
                    var title = NativeSiteToolkit.ReadJsonString(m, "title");
                    if (id.Length == 0 || title.Length == 0) continue;
                    var pic = NativeSiteToolkit.FirstNonEmpty(
                        NativeSiteToolkit.ReadJsonString(m, "cdncover"),
                        NativeSiteToolkit.ReadJsonString(m, "cover"));
                    if (pic.StartsWith("//", StringComparison.Ordinal)) pic = "https:" + pic;
                    var score = NativeSiteToolkit.ReadJsonString(m, "doubanscore");
                    if (!double.TryParse(score, NumberStyles.Float, CultureInfo.InvariantCulture, out var points) ||
                        points is not (> 0 and <= 10)) score = "";
                    string Names(string field, int max) => m.TryGetProperty(field, out var values) && values.ValueKind == JsonValueKind.Array
                        ? string.Join(" / ", values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                            .Select(v => v.GetString()?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Take(max))
                        : NativeSiteToolkit.ReadJsonString(m, field);
                    var upinfo = NativeSiteToolkit.ReadJsonString(m, "upinfo");
                    var remark = upinfo.Length > 0 ? upinfo : (score.Length > 0 && score != "0.00" ? $"豆瓣 {score}" : NativeSiteToolkit.ReadJsonString(m, "pubdate"));
                    items.Add(new VodItem
                    {
                        Id = $"{cat}|{id}",
                        SiteKey = site.Key,
                        SiteName = site.Name,
                        Name = title,
                        Picture = pic,
                        Remarks = remark,
                        Area = Names("area", 2),
                        TypeName = Names("moviecategory", 3),
                        Actor = Names("actor", 8),
                        Director = Names("director", 3),
                        SiteRating = score,
                        Year = NativeSiteToolkit.ReadJsonString(m, "pubdate") is { Length: >= 4 } pd ? pd[..4] : string.Empty,
                        Content = NativeSiteToolkit.ReadJsonString(m, "description")
                    });
                }
            }
        }
        var pageCount = total > 0 ? Math.Max(page, (int)Math.Ceiling(total / 24.0)) : (items.Count >= 24 ? page + 1 : page);
        return new CmsResponse { List = items, Page = page, PageCount = pageCount, Total = total > 0 ? total : items.Count };
    }

    private async Task<CmsResponse> Kan360SearchAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0 || page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var url = $"https://api.so.360kan.com/index?force_v=1&kw={Uri.EscapeDataString(keyword)}&from=&pageno=1&v_ap=1&tab=all";
        var headers = NativeSiteToolkit.CreateBrowserHeaders(new Uri("https://so.360kan.com/"), site.GetHeaders());
        var raw = await http.GetStringAsync(url, headers, token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var items = new List<VodItem>();
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("longData", out var longData) && longData.ValueKind == JsonValueKind.Object &&
            longData.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var catId = NativeSiteToolkit.ReadJsonString(row, "cat_id");
                var enId = NativeSiteToolkit.ReadJsonString(row, "en_id");
                var title = PlaybackParsing.StripHtml(NativeSiteToolkit.ReadJsonString(row, "titleTxt"));
                if (enId.Length == 0 || title.Length == 0) continue;
                var pic = NativeSiteToolkit.ReadJsonString(row, "cover");
                if (pic.StartsWith("//", StringComparison.Ordinal)) pic = "https:" + pic;
                items.Add(new VodItem
                {
                    Id = $"{(catId.Length > 0 ? catId : "1")}|{enId}",
                    SiteKey = site.Key,
                    SiteName = site.Name,
                    Name = title,
                    Picture = pic,
                    Year = NativeSiteToolkit.ReadJsonString(row, "year"),
                    Remarks = NativeSiteToolkit.ReadJsonString(row, "coverInfo"),
                    Content = NativeSiteToolkit.ReadJsonString(row, "description")
                });
            }
        }
        return new CmsResponse { List = items, Page = 1, PageCount = 1, Total = items.Count };
    }

    private async Task<VodItem> Kan360DetailAsync(SourceSite site, string id, CancellationToken token)
    {
        var parts = id.Split('|', 2);
        var cat = parts.Length == 2 ? parts[0] : "1";
        var itemId = parts.Length == 2 ? parts[1] : id;
        var url = $"https://api.web.360kan.com/v1/detail?cat={Uri.EscapeDataString(cat)}&id={Uri.EscapeDataString(itemId)}";
        var headers = NativeSiteToolkit.CreateBrowserHeaders(new Uri("https://www.360kan.com/"), site.GetHeaders());
        var raw = await http.GetStringAsync(url, headers, token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("360影视未返回详情数据。");

        var title = NativeSiteToolkit.ReadJsonString(data, "title");
        var pic = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonString(data, "cdncover"), NativeSiteToolkit.ReadJsonString(data, "cover"));
        if (pic.StartsWith("//", StringComparison.Ordinal)) pic = "https:" + pic;

        var fromList = new List<string>();
        var urlList = new List<string>();

        if (data.TryGetProperty("playlinksdetail", out var pld) && pld.ValueKind == JsonValueKind.Object)
        {
            foreach (var plat in pld.EnumerateObject())
            {
                var lineName = Kan360PlatformNames.GetValueOrDefault(plat.Name, plat.Name);
                var eps = new List<string>();
                if (plat.Value.ValueKind == JsonValueKind.Object &&
                    plat.Value.TryGetProperty("default_url", out var defUrl) && defUrl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(defUrl.GetString()))
                {
                    eps.Add($"正片${defUrl.GetString()!.Trim()}");
                }
                if (eps.Count > 0)
                {
                    fromList.Add(lineName);
                    urlList.Add(string.Join('#', eps));
                }
            }
        }

        if (data.TryGetProperty("allepidetail", out var allEp) && allEp.ValueKind == JsonValueKind.Object)
        {
            foreach (var plat in allEp.EnumerateObject())
            {
                if (plat.Value.ValueKind != JsonValueKind.Array) continue;
                var lineName = Kan360PlatformNames.GetValueOrDefault(plat.Name, plat.Name);
                var eps = new List<string>();
                foreach (var ep in plat.Value.EnumerateArray())
                {
                    var epUrl = NativeSiteToolkit.ReadJsonString(ep, "url");
                    var epNum = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonString(ep, "playlink_num"), $"第{eps.Count + 1}集");
                    if (epUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        eps.Add($"{NativeSiteToolkit.SanitizeLabel(epNum)}${epUrl}");
                }
                if (eps.Count > 0)
                {
                    var idx = fromList.IndexOf(lineName);
                    if (idx >= 0) urlList[idx] = string.Join('#', eps);
                    else { fromList.Add(lineName); urlList.Add(string.Join('#', eps)); }
                }
            }
        }

        string JoinArr(string prop) =>
            data.TryGetProperty(prop, out var a) && a.ValueKind == JsonValueKind.Array
                ? string.Join(" / ", a.EnumerateArray().Select(e => e.GetString()?.Trim()).Where(s => !string.IsNullOrEmpty(s)))
                : string.Empty;

        return new VodItem
        {
            Id = id,
            SiteKey = site.Key,
            SiteName = site.Name,
            Name = title.Length > 0 ? title : itemId,
            Picture = pic,
            Year = NativeSiteToolkit.ReadJsonString(data, "pubdate") is { Length: >= 4 } pd ? pd[..4] : string.Empty,
            Area = JoinArr("area"),
            TypeName = JoinArr("moviecategory"),
            Director = JoinArr("director"),
            Actor = JoinArr("actor"),
            SiteRating = NativeSiteToolkit.ReadJsonString(data, "doubanscore"),
            Content = NativeSiteToolkit.ReadJsonString(data, "description"),
            PlayFrom = string.Join("$$$", fromList),
            PlayUrl = string.Join("$$$", urlList)
        };
    }

    private static Task<SpiderPlayResult> Kan360PlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());
        // Check if site ext supplies a parser prefix (e.g. ext.fishjx)
        if (site.Ext.ValueKind == JsonValueKind.Object &&
            site.Ext.TryGetProperty("fishjx", out var jxArr) && jxArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var jx in jxArr.EnumerateArray())
            {
                var prefix = jx.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(prefix) && prefix.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new SpiderPlayResult(prefix + Uri.EscapeDataString(id), headers, 1, 0));
            }
        }
        return Task.FromResult(new SpiderPlayResult(id, headers, 1, 0));
    }

    #endregion
}
