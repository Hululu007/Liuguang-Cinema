using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;
using static TV.Services.Vod.Native.PublicCatalog;

namespace TV.Services.Vod.Native;

/// <summary>Visitor-visible AcFun recommendations, search, parts and HLS renditions.</summary>
internal sealed class AcFunVodProvider(SourceHttpClient http) : IQualityVodProvider
{
    private static readonly Uri Home = new("https://www.acfun.cn/");
    private const string Prefix = "acfun:";
    internal static bool Supports(SourceSite site) => site.Type == 3 && site.Api.Equals("csp_HBACFunCAT", StringComparison.OrdinalIgnoreCase);
    public bool CanHandle(SourceSite site) => Supports(site);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var html = await ReadAsync(http, Home, cancellationToken).ConfigureAwait(false);
        const string marker = "bigPipe.onPageletArrive(";
        var parser = new HtmlParser();
        var list = new List<VodItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int start = 0;
        for (var n = 0; n < 32 && list.Count < 80; n++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = html.IndexOf(marker, start, StringComparison.Ordinal);
            if (index < 0) break;
            start = index + marker.Length;
            var content = ReadJsonString(ObjectAt(html[index..], marker), "html");
            if (!content.Contains("/v/ac", StringComparison.Ordinal)) continue;
            using var doc = await parser.ParseDocumentAsync(content, cancellationToken).ConfigureAwait(false);
            foreach (var anchor in doc.QuerySelectorAll("a[href^='/v/ac']"))
            {
                var id = new string(anchor.GetAttribute("href")![5..].TakeWhile(char.IsAsciiDigit).ToArray());
                var image = anchor.QuerySelector("img");
                var name = FirstNonEmpty(image?.GetAttribute("alt"), anchor.GetAttribute("title"),
                    anchor.ParentElement?.GetAttribute("data-title"), anchor.TextContent.Trim());
                if (!NumericId(id) || name.Length == 0 || !seen.Add(id)) continue;
                list.Add(new VodItem
                {
                    Id = id, Name = name, Picture = ExtractImageUrl(image, Home), SiteKey = site.Key, SiteName = site.Name,
                    Remarks = anchor.QuerySelector(".video-time")?.TextContent.Trim() ?? ""
                });
                if (list.Count >= 80) break;
            }
        }
        if (list.Count == 0) throw new InvalidDataException("A 站未返回推荐视频，请使用关键词搜索。");
        return new CmsResponse { List = list, HomeCategoryName = "今日推荐", Page = 1, PageCount = 1, Total = list.Count };
    }
    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        page > 1 ? Task.FromResult(new CmsResponse { Page = page, PageCount = 1 }) : GetHomeAsync(site, cancellationToken);

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 1000);
        if (string.IsNullOrWhiteSpace(keyword)) return new CmsResponse { Page = page, PageCount = 1 };
        var uri = new Uri(Home, "rest/pc-direct/search/video?keyword=" + Uri.EscapeDataString(keyword.Trim()) + "&pCursor=" + page);
        var root = JsonSerializer.Deserialize<JsonElement>(await ReadAsync(http, uri, cancellationToken).ConfigureAwait(false));
        if (ReadJsonInt(root, "result", -1) != 0) throw new InvalidDataException("A 站搜索暂时不可用。");
        var list = new List<VodItem>();
        foreach (var item in Items(root, "videoList").Take(100))
        {
            var id = ReadJsonStringAny(item, "contentId", "id");
            var name = PlaybackParsing.StripHtml(ReadJsonStringAny(item, "title", "emTitle"));
            if (!NumericId(id) || name.Length == 0) continue;
            list.Add(new VodItem { Id = id, Name = name, SiteKey = site.Key, SiteName = site.Name,
                Picture = ReadJsonString(item, "coverUrl"), Remarks = ReadJsonString(item, "userName") });
        }
        return new CmsResponse { List = list, Page = page, PageCount = Math.Clamp(ReadJsonInt(root, "pageNum", 1), 1, 1000),
            Total = ReadJsonInt(root, "totalNum", list.Count) };
    }

    private static Uri PartUri(string id, int index)
    {
        if (!NumericId(id) || index is < 1 or > 500) throw new InvalidDataException("A 站投稿编号或分集无效。");
        return new Uri(Home, "v/ac" + id + (index == 1 ? "" : "_" + index));
    }

    private async Task<JsonElement> VideoAsync(string id, int index, CancellationToken token)
    {
        var html = await ReadAsync(http, PartUri(id, index), token).ConfigureAwait(false);
        var video = ObjectAt(html, "window.videoInfo =");
        if (ReadJsonString(video, "dougaId") != id) throw new InvalidDataException("未找到该 A 站投稿的公开信息。");
        return video;
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var video = await VideoAsync(id, 1, cancellationToken).ConfigureAwait(false);
        var parts = Items(video, "videoList").Take(500).ToArray();
        if (parts.Length == 0) parts = [Field(video, "currentVideoInfo")];
        var episodes = new List<string>();
        for (int i = 0; i < parts.Length; i++)
        {
            var partId = ReadJsonString(parts[i], "id");
            if (!NumericId(partId)) continue;
            var label = parts.Length == 1 ? "正片" : "P" + (i + 1) + "  " + ReadJsonString(parts[i], "title");
            episodes.Add(label.Replace('$', '＄').Replace('#', '＃') + "$" + Prefix + id + ":" + (i + 1) + ":" + partId);
        }
        return new VodItem
        {
            Id = id, Name = FirstNonEmpty(ReadJsonString(video, "title"), "A 站 ac" + id),
            SiteKey = site.Key, SiteName = site.Name, Picture = ReadJsonString(video, "coverUrl"),
            Actor = ReadJsonString(Field(video, "user"), "name"), TypeName = ReadJsonString(Field(video, "channel"), "name"),
            Content = PlaybackParsing.StripHtml(ReadJsonString(video, "description")),
            PlayFrom = episodes.Count == 0 ? "" : "AcFun", PlayUrl = string.Join('#', episodes)
        };
    }

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token) =>
        ResolvePlayAsync(site, flag, id, new QualityOption("自动", 0), false, token);

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, QualityOption quality, bool forDownload, CancellationToken token)
    {
        var keys = id.Split(':');
        if (keys.Length != 4 || keys[0] != "acfun" || !int.TryParse(keys[2], out int part) || !NumericId(keys[3]))
            throw new InvalidDataException("A 站分集标识无效。");
        var video = await VideoAsync(keys[1], part, token).ConfigureAwait(false);
        var current = Field(video, "currentVideoInfo");
        if (ReadJsonString(current, "id") != keys[3]) throw new InvalidDataException("该投稿的分集已经变化，请刷新详情。");
        var raw = ReadJsonString(current, "ksPlayJson");
        if (raw.Length == 0) throw new InvalidDataException("A 站未向访客提供该分集的公开线路。");
        var manifest = JsonSerializer.Deserialize<JsonElement>(raw);
        var variants = new Dictionary<int, (Uri MediaUri, QualityOption Format)>();
        foreach (var variant in Items(manifest, "adaptationSet").SelectMany(s => Items(s, "representation")).Take(40))
        {
            var label = ReadJsonString(variant, "qualityLabel");
            if (!int.TryParse(new string(label.TakeWhile(char.IsAsciiDigit).ToArray()), out int height) ||
                height is < 120 or > 8640 || !Media(ReadJsonString(variant, "url"), ".acfun.cn", out var media)) continue;
            var frame = label.EndsWith("P60", StringComparison.OrdinalIgnoreCase) ? 60 : 0;
            if (variants.TryGetValue(height, out var existing) && (existing.Format.FrameRate ?? 0) >= frame) continue;
            variants[height] = (media!, new QualityOption(height + (frame > 0 ? "P60" : "P"), height)
                { FrameRate = frame > 0 ? frame : null });
        }
        if (variants.Count == 0) throw new InvalidDataException("A 站没有返回可用的 HTTPS 播放线路。");
        var choices = variants.Values.Select(v => v.Format).OrderByDescending(v => v.Height).ToArray();
        var selected = quality.RequestsOriginal ? choices[0] :
            choices.FirstOrDefault(q => q.Height <= (quality.Height > 0 ? quality.Height : 1080)) ?? choices[^1];
        return new SpiderPlayResult(variants[selected.Height].MediaUri.AbsoluteUri, CreateBrowserHeaders(PartUri(keys[1], part)),
            0, 0, ReplaceHeaders: true)
        {
            ProviderQualities = choices, ResolvedQuality = selected, UseHttpProxy = true
        };
    }
}
