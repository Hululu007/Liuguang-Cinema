using System.Net;
using System.Text.Json;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Persistence;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

// 97盘搜 publishes a search API at pansoo.net/open-api. No credentials or
// destinations are taken from the repository, including on restored searches.
internal sealed class PanSooVodProvider(SourceHttpClient http, CloudDriveService cloud, DatabaseService? database) : INativeVodProvider
{
    internal const string Setting = "cloud.panSoo.apiKey";
    private const int Limit = 20;
    internal static bool Supports(SourceSite site) =>
        site is { Type: 3, Api: "csp_SoAiPanSooGuard", Key: "SoAiPanSoo" } && site.Name.Contains("九七") &&
        site.Header.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    public bool CanHandle(SourceSite site) => Supports(site);
    internal bool Configured => !string.IsNullOrEmpty(database?.TryGetCachedSetting(Setting));
    internal static bool ValidKey(string value) => value.Length is >= 12 and <= 512 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CmsResponse());

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CmsResponse());

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        if (!Supports(site) || string.IsNullOrWhiteSpace(keyword) || keyword.Length > 128 || page is < 1 or > 5000)
            throw new InvalidDataException("九七盘搜参数无效。");
        var credential = database == null ? null : await database.GetSettingAsync(Setting, cancellationToken).ConfigureAwait(false);
        var key = SecretStore.Unprotect(credential);
        if (!ValidKey(key)) throw new InvalidOperationException("请在设置的网盘页填写九七盘搜 API Key。");
        var result = await QueryAsync(http, site, key, keyword.Trim(), page, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (credential != database?.TryGetCachedSetting(Setting)) throw new InvalidOperationException("九七盘搜密钥已变更，请重新搜索。");
        return result;
    }

    internal static async Task<CmsResponse> QueryAsync(SourceHttpClient http, SourceSite site, string key, string keyword, int page, CancellationToken token)
    {
        var url = new Uri($"https://pansoo.net/open/v1/search?q={Uri.EscapeDataString(keyword)}&page={page}&limit={Limit}");
        var response = await http.SendTrustedApiAsync(url, new Dictionary<string,string> { ["Authorization"] = "Bearer " + key },
            null, 1024 * 1024, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("九七盘搜未授权，请检查个人密钥和权限。");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("九七盘搜达到调用限制，请稍后再试。");
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException($"九七盘搜请求失败（HTTP {(int)response.StatusCode}）。");
        using var doc = JsonDocument.Parse(response.Payload.Content);
        var data = PublicCatalog.Field(doc.RootElement, "data");
        if (PublicCatalog.Field(doc.RootElement, "success").ValueKind != JsonValueKind.True ||
            PublicCatalog.Field(data, "items").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("九七盘搜未返回有效列表。");
        var total = Math.Clamp(ReadJsonInt(data, "total"), 0, Limit * 5000);
        var result = new CmsResponse { Page = page, Total = total, Limit = Limit, PageCount = Math.Max(page, (total + Limit - 1) / Limit) };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in PublicCatalog.Items(data, "items"))
        {
            token.ThrowIfCancellationRequested();
            var title = ReadJsonString(row, "title");
            var address = ReadJsonString(row, "original_url");
            if (title.Length is 0 or > 500 || !Share(address, out var link) || !seen.Add(link!.ToShareUrl())) continue;
            result.List.Add(new VodItem { Id = link.ToShareUrl(), SiteName = site.Name, SiteKey = site.Key, Name = title,
                Remarks = CloudSearchDetail.ProviderName(link.Provider) });
        }
        return result;
    }

    private static bool Share(string value, out CloudShareLink? link)
    {
        link = null;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0 &&
            uri.IsDefaultPort && CloudShareLink.TryParse(value, out link);
    }

    public Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        Supports(site) && Share(id, out var link) ? CloudSearchDetail.ReadAsync(cloud, site, id, link!.ToShareUrl(), null, cancellationToken) :
            throw new InvalidDataException("九七盘搜分享无效。");
}
