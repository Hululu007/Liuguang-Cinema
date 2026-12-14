using System.Text.Json;
using TV.Models;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>A downloaded MacCMS page is a finite snapshot. Its upstream page count and API are not recoverable.</summary>
internal sealed class LocalCmsCatalogProvider : INativePlaybackProvider
{
    private static Uri? Address(SourceSite site) =>
        site.Type == 3 && site.Api.Equals("csp_HBcms10CAT", StringComparison.OrdinalIgnoreCase) &&
        site.Ext.ValueKind == JsonValueKind.String && Uri.TryCreate(site.Ext.GetString(), UriKind.Absolute, out var uri) &&
        uri.IsFile && uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && LocalRepositoryStorage.IsManagedFile(uri)
        ? uri : null;

    internal static bool Supports(SourceSite site) => Address(site) != null;
    public bool CanHandle(SourceSite site) => Supports(site);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var uri = Address(site) ?? throw new InvalidDataException("仅能读取已导入仓库中的 CMS 目录。");
        var bytes = await LocalRepositoryStorage.ReadAsync(uri, 4 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var response = JsonSerializer.Deserialize<CmsResponse>(SourceHttpClient.DecodeText(bytes).TrimStart('\uFEFF'), JsonUtil.Options)
            ?? throw new InvalidDataException("没有找到 CMS 目录。");
        var list = new List<VodItem>();
        foreach (var item in response.List)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Name)) continue;
            item.SiteKey = site.Key;
            item.SiteName = site.Name;
            if (!Uri.TryCreate(item.Picture, UriKind.Absolute, out var image) || !SourceHttpClient.IsPublicHttpAddress(image))
                item.Picture = "";
            item.Content = PlaybackParsing.StripHtml(item.Content);
            item.Blurb = PlaybackParsing.StripHtml(item.Blurb);
            // Local snapshots may contain arbitrary strings. Permit only public direct media.
            var lines = (item.PlayUrl ?? "").Split("$$$", StringSplitOptions.None);
            var names = (item.PlayFrom ?? "").Split("$$$", StringSplitOptions.None);
            var valid = new List<string>();
            var labels = new List<string>();
            for (int i = 0; i < Math.Min(32, lines.Length); i++)
            {
                var episodes = lines[i].Split('#', StringSplitOptions.RemoveEmptyEntries).Take(2000)
                    .Where(ep => IsMedia(ep[(ep.IndexOf('$') + 1)..])).ToArray();
                if (episodes.Length == 0) continue;
                valid.Add(string.Join('#', episodes));
                labels.Add(NativeSiteToolkit.FirstNonEmpty(names.ElementAtOrDefault(i), "直连"));
            }
            if (valid.Count > 0)
            {
                item.PlayUrl = string.Join("$$$", valid);
                item.PlayFrom = string.Join("$$$", labels);
            }
            else
            {
                item.PlayUrl = "";
                item.Remarks = "仅目录";
                item.Content = "该仓库只附带一页影片目录，没有可播放的直链。可用片名搜索其他站点。";
            }
            list.Add(item);
        }
        if (list.Count == 0) throw new InvalidDataException("仓库文件没有可识别的 CMS 条目。");
        return new CmsResponse
        {
            HomeCategoryName = "仓库快照", Page = 1, PageCount = 1, Total = list.Count, List = list,
            Categories = list.Where(i => !string.IsNullOrEmpty(i.TypeId) && !string.IsNullOrEmpty(i.TypeName))
                .DistinctBy(i => i.TypeId).Select(i => new VodCategory { Id = i.TypeId, Name = i.TypeName }).ToList()
        };
    }

    private async Task<CmsResponse> FilterAsync(SourceSite site, int page, Func<VodItem, bool> include, CancellationToken token)
    {
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        var response = await GetHomeAsync(site, token).ConfigureAwait(false);
        response.List = response.List.Where(include).ToList();
        response.Total = response.List.Count;
        return response;
    }
    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        FilterAsync(site, page, i => categoryId.Length == 0 || i.TypeId == categoryId, cancellationToken);
    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        FilterAsync(site, page, i => i.Name.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase), cancellationToken);

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        (await GetHomeAsync(site, cancellationToken).ConfigureAwait(false)).List.Find(i => i.Id == id)
        ?? throw new InvalidDataException("当前快照中没有这部影片。");

    private static bool IsMedia(string id) => Uri.TryCreate(id, UriKind.Absolute, out var uri) &&
        SourceHttpClient.IsPublicHttpAddress(uri) && !DnsResolverService.IsLocalOrLanHost(uri.IdnHost.TrimEnd('.')) &&
        PlayUrlResolver.IsDirectMediaUrl(id);

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsMedia(id)) throw new InvalidDataException("该快照未提供可用的媒体直链。");
        return Task.FromResult(new SpiderPlayResult(id, new Dictionary<string, string>(), 0, 0, ReplaceHeaders: true));
    }
}
