using System.Text.Json;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;
using static TV.Services.Vod.Native.PublicCatalog;

namespace TV.Services.Vod.Native;

/// <summary>Official public highlights, organized by the show labels in the latest video index.</summary>
internal sealed class WweHighlightsProvider(SourceHttpClient http) : INativePlaybackProvider
{
    private static readonly Uri Origin = new("https://www.wwe.com/");
    private const string Prefix = "wwe:";
    private const string Section = "/videos/";

    internal static bool Supports(SourceSite site) => site is { Type: 3 } &&
        site.Api.Equals("csp_SportAiWweGuard", StringComparison.OrdinalIgnoreCase) &&
        site.Ext.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

    public bool CanHandle(SourceSite site) => Supports(site);

    private static bool IsVideoPath(string path) => path.Length is > 8 and <= 264 &&
        path.StartsWith(Section, StringComparison.Ordinal) && path[Section.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static string Picture(JsonElement clip)
    {
        var image = ReadJsonString(clip, "image");
        return image.StartsWith("/f/styles/", StringComparison.Ordinal) &&
            Uri.TryCreate(Origin, image, out var url) && url.Host == Origin.Host && url.AbsolutePath.StartsWith("/f/styles/", StringComparison.Ordinal)
            ? url.AbsoluteUri : "";
    }

    private static (VodItem Item, Uri Stream)? ReadClip(SourceSite site, JsonElement clip)
    {
        var id = ReadJsonString(clip, "path");
        var title = CollapseSpaces(ReadJsonString(clip, "title"));
        // Never substitute network subscriptions, restricted territories, or an
        // adjacent clip in the page's autoplay playlist for a public highlight.
        if (title.Length == 0 || !IsVideoPath(id) || !NumericId(ReadJsonString(clip, "nid")) ||
            Field(clip, "wwe_network").ValueKind != JsonValueKind.False ||
            Field(clip, "countries") is not { ValueKind: JsonValueKind.Array } countries || countries.GetArrayLength() != 0 ||
            ReadJsonString(clip, "country_logic").Length != 0) return null;
        var file = ReadJsonString(clip, "file");
        if (file.StartsWith("//", StringComparison.Ordinal)) file = "https:" + file;
        if (!Media(file, ".wwe.com", out var address) || address?.IdnHost != "vod.wwe.com" ||
            !address.AbsolutePath.StartsWith("/vod/", StringComparison.Ordinal)) return null;
        return (new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Id = id, Name = title, Picture = Picture(clip),
            Content = CollapseSpaces(ReadJsonString(clip, "description")),
            TypeName = CollapseSpaces(ReadJsonString(clip, "show_name"))
        }, address);
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        CatalogAsync(site, "", 1, "", cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        CatalogAsync(site, categoryId, page, "", cancellationToken);

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        CatalogAsync(site, "", page, keyword.Trim(), cancellationToken);

    private async Task<CmsResponse> CatalogAsync(SourceSite site, string category, int page, string query, CancellationToken token)
    {
        // The public listing can repeat the first 50 clips on the next page.
        var response = new CmsResponse { Page = page, PageCount = 1, HomeCategoryName = "最新集锦" };
        if (page != 1) return response;
        var text = await ReadAsync(http, new Uri(Origin, "videos"), token).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(text, token).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in doc.QuerySelectorAll("a[data-video][data-nid]").Take(100))
        {
            token.ThrowIfCancellationRequested();
            if (el.GetAttribute("data-video") is not { Length: <= 131072 } raw) continue;
            var clip = Items(ObjectAt(raw, ""), "playlist").FirstOrDefault();
            if (ReadJsonString(clip, "nid") != el.GetAttribute("data-nid") ||
                ReadClip(site, clip) is not { } video || !seen.Add(video.Item.Id)) continue;
            var item = video.Item;
            var show = item.TypeName;
            if (show.Length is > 0 and <= 48 && groups.Add(show))
                response.Categories.Add(new VodCategory { Id = show, Name = show });
            if (category.Length > 0 && category != show ||
                query.Length > 0 && !(item.Name + " " + show + " " + item.Content).Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            item.Remarks = el.GetAttribute("data-duration") ?? "";
            response.List.Add(item);
        }
        if (seen.Count == 0) throw new InvalidDataException("WWE 暂无可用公开集锦。");
        return response;
    }

    private async Task<(VodItem Item, Uri Stream)> LoadAsync(SourceSite site, string path, CancellationToken token)
    {
        if (!IsVideoPath(path)) throw new InvalidDataException("WWE 集锦编号无效。");
        var html = await ReadAsync(http, new Uri(Origin, path), token).ConfigureAwait(false);
        var landing = ObjectAt(html, "\"WWEVideoLanding\":");
        var clip = Items(Field(landing, "initialVideo"), "playlist").FirstOrDefault();
        if (ReadJsonString(clip, "nid") != ReadJsonString(landing, "initialVideoId") ||
            ReadClip(site, clip) is not { } video || video.Item.Id != path)
            throw new InvalidDataException("原站未公开所选集锦。");
        video.Item.PlayFrom = "WWE";
        video.Item.PlayUrl = "播放$" + Prefix + path;
        return video;
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        (await LoadAsync(site, id, cancellationToken).ConfigureAwait(false)).Item;

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        if (!id.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("WWE 播放标识无效。");
        var clip = await LoadAsync(site, id[Prefix.Length..], token).ConfigureAwait(false);
        return new SpiderPlayResult(clip.Stream.AbsoluteUri, CreateBrowserHeaders(Origin), 0, 0,
            ContentType: "application/vnd.apple.mpegurl", ReplaceHeaders: true) { UseHttpProxy = true };
    }
}
