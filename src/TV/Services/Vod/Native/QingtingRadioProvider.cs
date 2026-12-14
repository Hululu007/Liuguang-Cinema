using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>Public live radio. Do not interpret on-demand albums or paid programmes as stations.</summary>
internal sealed class QingtingRadioProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Root = "https://www.qtfm.cn";
    private const string Prefix = "qt-radio:";
    private const int PageSize = 12;
    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        (site.Api.Equals("csp_QTfmAmns", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_MusicAiQingTingGuard", StringComparison.OrdinalIgnoreCase));

    public bool CanHandle(SourceSite site) => Supports(site);

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        DirectoryAsync(site, "", 1, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!PublicCatalog.NumericId(categoryId) || categoryId.Length > 5 || page is < 1 or > 500)
            throw new InvalidDataException("电台分类或页码无效。");
        return DirectoryAsync(site, categoryId, page, cancellationToken);
    }

    private static string Cover(string source)
    {
        if (source.StartsWith("//", StringComparison.Ordinal)) source = "https:" + source;
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || !uri.IsDefaultPort ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.IdnHost is not ("pic.qtfm.cn" or "pic.qingting.fm")) return "";
        return new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
    }

    private async Task<CmsResponse> DirectoryAsync(SourceSite site, string category, int page, CancellationToken token)
    {
        var home = category.Length == 0;
        var path = home ? "/radiopage" : $"/radiopage/{category}/{page}";
        var html = await PublicCatalog.ReadAsync(http, new Uri(Root + path), token).ConfigureAwait(false);
        var state = PublicCatalog.Field(PublicCatalog.ObjectAt(html, "window.__initStores="), "RadioPageStore");
        if (state.ValueKind != JsonValueKind.Object ||
            !home && (ReadJsonString(state, "cid") != category || ReadJsonInt(state, "page") != page))
            throw new InvalidDataException("电台目录与所选分类不一致，请刷新。");

        var result = new CmsResponse { Page = page, PageCount = 1 };
        if (home)
        {
            var categories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in PublicCatalog.Items(state, "classes").Concat(PublicCatalog.Items(state, "regions")).Take(100))
            {
                var id = ReadJsonString(group, "id");
                var name = ReadJsonString(group, "title");
                if (id.Length <= 5 && PublicCatalog.NumericId(id) && name.Length != 0 && categories.Add(id))
                    result.Categories.Add(new VodCategory { Id = id, Name = name });
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in PublicCatalog.Items(state, home ? "radioPlaying" : "contents").Take(100))
        {
            var target = ReadJsonString(item, "to");
            if (home ? !target.StartsWith("/radios/", StringComparison.Ordinal) : ReadJsonString(item, "type") != "channel_live") continue;
            var id = home ? target[8..].TrimEnd('/') : ReadJsonString(item, "id");
            var name = ReadJsonStringAny(item, "channelTitle", "name", "title");
            if (!PublicCatalog.NumericId(id) || name.Length == 0 || !seen.Add(id)) continue;
            var now = ReadJsonStringAny(PublicCatalog.Field(item, "nowplaying"), "title", "name");
            result.List.Add(new VodItem
            {
                Id = id, Name = name, SiteKey = site.Key, SiteName = site.Name,
                Picture = Cover(ReadJsonString(item, "imgUrl")), TypeName = ReadJsonString(item, "category"),
                Remarks = now, Content = PlaybackParsing.StripHtml(ReadJsonString(item, "desc"))
            });
        }
        if (home && result.List.Count == 0 && result.Categories.Count == 0) throw new InvalidDataException("暂未获取到电台目录。");
        result.Total = home ? result.List.Count : Math.Clamp(ReadJsonInt(state, "count"), result.List.Count, 500 * PageSize);
        if (!home) result.PageCount = Math.Max(1, (result.Total + PageSize - 1) / PageSize);
        return result;
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (page != 1 || keyword.Length == 0) return new CmsResponse { Page = page, PageCount = 1 };
        if (PublicCatalog.NumericId(keyword))
        {
            var item = await GetDetailAsync(site, keyword, cancellationToken).ConfigureAwait(false);
            return new CmsResponse { List = [item], Total = 1, Page = 1, PageCount = 1 };
        }
        var index = await GetHomeAsync(site, cancellationToken).ConfigureAwait(false);
        var region = index.Categories.Where(c => keyword.Contains(c.Name, StringComparison.OrdinalIgnoreCase))
            .MaxBy(c => c.Name.Length);
        if (region is not null)
        {
            var local = await GetCategoryAsync(site, region.Id, 1, cancellationToken).ConfigureAwait(false);
            index.List.AddRange(local.List);
        }
        var list = index.List.Where(x => x.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            x.Remarks.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            x.TypeName.Contains(keyword, StringComparison.OrdinalIgnoreCase)).DistinctBy(x => x.Id).ToList();
        return new CmsResponse { List = list, Total = list.Count, Page = 1, PageCount = 1 };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (!PublicCatalog.NumericId(id)) throw new InvalidDataException("电台编号无效。");
        // The server-rendered /radios pages can all contain the same example album.
        // Only a matching result from the station API can populate the player and history.
        var json = await PublicCatalog.ReadAsync(http, new Uri("https://rapi.qingting.fm/channels/" + id), cancellationToken).ConfigureAwait(false);
        var doc = JsonSerializer.Deserialize<JsonElement>(json);
        var data = PublicCatalog.Field(doc, "Data");
        var name = ReadJsonString(data, "title");
        if (ReadJsonString(doc, "Success") != "ok" || ReadJsonString(data, "id") != id || name.Length == 0 ||
            ReadJsonString(data, "content_type") != "channel" || ReadJsonInt(data, "channel_type") != 1)
            throw new InvalidDataException("未找到对应的直播电台。");
        var onAir = ReadJsonInt(data, "status") == 99 && ReadJsonInt(data, "sale_type") == 0;
        return new VodItem
        {
            Id = id, Name = name, SiteKey = site.Key, SiteName = site.Name,
            Picture = Cover(ReadJsonString(data, "cover")), TypeName = ReadJsonString(data, "top_category_title"),
            Content = PlaybackParsing.StripHtml(ReadJsonString(data, "description")),
            Remarks = onAir ? ReadJsonStringAny(PublicCatalog.Field(data, "nowplaying"), "title", "name") : "暂不可收听",
            PlayFrom = onAir ? "蜻蜓 FM" : "", PlayUrl = onAir ? "收听直播$" + Prefix + id : ""
        };
    }

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!id.StartsWith(Prefix, StringComparison.Ordinal) || !PublicCatalog.NumericId(id[Prefix.Length..]))
            throw new InvalidDataException("电台播放标识无效。");
        var channel = id[Prefix.Length..];
        var headers = CreateBrowserHeaders(new Uri($"{Root}/radios/{channel}/"));
        return Task.FromResult(new SpiderPlayResult($"https://lhttp.qingting.fm/live/{channel}/64k.mp3", headers,
            0, 0, ContentType: "audio/mpeg", ReplaceHeaders: true));
    }
}
