using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

/// <summary>Public Tangdou lessons. The Guard adapter is a video feed despite its Music prefix.</summary>
internal sealed class TangDouVodProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private const string Api = "https://api-h5.tangdou.com/mtangdou/";
    private const string Prefix = "tangdou:";
    private static readonly Uri Origin = new("https://www.tangdou.com/videos/");

    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        site.Ext.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null &&
        site.Api.Equals("csp_MusicAiTangDouGuard", StringComparison.OrdinalIgnoreCase);

    public bool CanHandle(SourceSite site) => Supports(site);

    private async Task<JsonElement> ReadAsync(string path, CancellationToken token)
    {
        var json = await PublicCatalog.ReadAsync(http, new Uri(Api + path), token).ConfigureAwait(false);
        var root = JsonSerializer.Deserialize<JsonElement>(json);
        if (ReadJsonInt(root, "code", -1) != 0) throw new InvalidDataException("糖豆暂未提供公开内容。");
        return PublicCatalog.Field(root, "data");
    }

    private static VodItem? Lesson(SourceSite site, JsonElement data)
    {
        var id = ReadJsonString(data, "vid");
        var title = CollapseSpaces(ReadJsonString(data, "title"));
        if (!PublicCatalog.NumericId(id) || title.Length == 0) return null;
        var cover = ReadJsonString(data, "cover");
        var tags = PublicCatalog.Items(data, "tags").Take(6).Select(tag => ReadJsonString(tag, "text"))
            .Where(t => t.Length > 0 && t != "教学").Distinct();
        var seconds = ReadJsonInt(data, "duration");
        return new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Id = id, Name = title,
            TypeName = "舞蹈教学", Director = ReadJsonString(data, "name"), Content = string.Join(" · ", tags),
            Remarks = seconds is > 0 and < 86400 ? $"{seconds / 60}:{seconds % 60:00}" : "",
            Picture = Uri.TryCreate(cover, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.IdnHost is "bimg.tangdou.com" or "aimg.tangdou.com"
                ? uri.AbsoluteUri : ""
        };
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, "", 1, cancellationToken);

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (page is < 1 or > 1000 || categoryId is not ("" or "featured"))
            throw new InvalidDataException("糖豆精选页码或栏目无效。");
        var data = await ReadAsync(FormattableString.Invariant($"home/feed?page={page}&num=32"), cancellationToken).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("糖豆精选目录暂不可用。");
        var cards = data.EnumerateArray().Take(32).Select(row => Lesson(site, row)).OfType<VodItem>()
            .DistinctBy(item => item.Id).ToList();
        // The feed can return 16 rows for a 32-row request. It exposes no total.
        return new CmsResponse { HomeCategoryName = "视频精选", Page = page, List = cards,
            PageCount = page < 1000 && cards.Count != 0 ? page + 1 : page };
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        // No public site-wide search. Keep the query on-device and match the featured feed.
        var hits = new CmsResponse { Page = page, PageCount = 1 };
        if (page != 1 || string.IsNullOrWhiteSpace(keyword)) return hits;
        var query = keyword.Trim();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var part = 1; part <= 2; part++)
        {
            var feed = await GetCategoryAsync(site, "", part, cancellationToken).ConfigureAwait(false);
            foreach (var card in feed.List)
                if (seen.Add(card.Id) && (card.Name + " " + card.Director + " " + card.Content)
                    .Contains(query, StringComparison.OrdinalIgnoreCase)) hits.List.Add(card);
            if (feed.PageCount <= part) break;
        }
        return hits;
    }

    private async Task<(VodItem Card, Uri? Media)> GetLessonAsync(SourceSite site, string id, CancellationToken token)
    {
        if (!PublicCatalog.NumericId(id)) throw new InvalidDataException("糖豆视频编号无效。");
        var data = await ReadAsync("video/play?vid=" + id, token).ConfigureAwait(false);
        if (Lesson(site, data) is not { } card || card.Id != id)
            throw new InvalidDataException("糖豆未返回所选视频。");
        var address = ReadJsonString(data, "play_url");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var media) || media.Scheme != "https" ||
            !media.IsDefaultPort || media.UserInfo.Length > 0 || media.Fragment.Length > 0 ||
            media.IdnHost is not ("aqiniuwx4.tangdou.com" or "aqiniushare.tangdou.com") ||
            !media.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            !media.Segments[^1].StartsWith(id + "_", StringComparison.Ordinal)) return (card, null);
        card.PlayFrom = "糖豆";
        card.PlayUrl = "播放$" + Prefix + card.Id;
        return (card, media);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        (await GetLessonAsync(site, id, cancellationToken).ConfigureAwait(false)).Card;

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!id.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("糖豆播放标识无效。");
        var lesson = await GetLessonAsync(site, id[Prefix.Length..], token).ConfigureAwait(false);
        if (lesson.Media is null) throw new InvalidDataException("该教学视频暂未提供公开播放地址。");
        return new SpiderPlayResult(lesson.Media.AbsoluteUri, CreateBrowserHeaders(Origin), 0, 0,
            ContentType: "video/mp4", ReplaceHeaders: true) { UseHttpProxy = true };
    }
}
