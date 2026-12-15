using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

internal sealed partial class DjMusicProvider
{
    private static readonly Uri LunHuiRoot = new("https://m.dj92cc.net/");
    private const string LunHuiPrefix = "dj92:";
    private const string TrackPrefix = "/dance/play/id/";

    private static bool IsLunHui(SourceSite site) =>
        site is { Key: "MusicAiLunHui", Api: "csp_MusicAiLunHuiGuard", Name: "🎼轮回┃舞曲🎼" };

    private async Task<CmsResponse> LunHuiListAsync(SourceSite site, string category, int page, CancellationToken token)
    {
        if (page is < 1 or > 5000 || (category.Length == 0 ? page != 1 : category is not ("1" or "2" or "3")))
            throw new InvalidDataException("舞曲分类或页码无效。");
        var uri = category.Length == 0 ? LunHuiRoot : new Uri(LunHuiRoot, $"dance/lists/id/{category}/{page}.html");
        var html = await PublicCatalog.ReadAsync(http, uri, token).ConfigureAwait(false);
        using var doc = await PublicCatalog.ParseVisibleAsync(html, token).ConfigureAwait(false);
        var response = new CmsResponse { Page = page, PageCount = page, HomeCategoryName = "最新上传" };
        if (category.Length == 0)
            response.Categories = [new() { Id = "1", Name = "串烧舞曲" }, new() { Id = "2", Name = "中文单曲" }, new() { Id = "3", Name = "外文单曲" }];
        else if (page < 5000 && doc.QuerySelectorAll("a[title='下一页']").Any(node =>
            Uri.TryCreate(uri, node.GetAttribute("href"), out var next) &&
            next == new Uri(LunHuiRoot, $"dance/lists/id/{category}/{page + 1}.html")))
            response.PageCount = page + 1;

        var seen = new HashSet<string>();
        foreach (var link in doc.QuerySelectorAll(".dance_list a[href]"))
        {
            if (!Uri.TryCreate(uri, link.GetAttribute("href"), out var song) || song.Scheme != "https" ||
                !song.IsDefaultPort || song.IdnHost != LunHuiRoot.IdnHost || song.UserInfo.Length != 0 ||
                song.Query.Length > 0 || song.Fragment.Length > 0) continue;
            var path = song.AbsolutePath;
            if (!path.StartsWith(TrackPrefix, StringComparison.Ordinal) || !path.EndsWith(".html", StringComparison.Ordinal) ||
                path.Length <= TrackPrefix.Length + 5) continue;
            var id = path[TrackPrefix.Length..^5];
            var title = link.TextContent.Trim();
            if (PublicCatalog.NumericId(id) && title.Length is > 0 and <= 300 && seen.Add(id))
                response.List.Add(Card(site, id, title));
        }
        if (page == 1 && response.List.Count == 0) throw new InvalidDataException("轮回舞曲列表暂不可用。");
        return response;
    }

    private async Task<(VodItem Item, string Path)> LunHuiTrackAsync(SourceSite site, string id, CancellationToken token)
    {
        var page = new Uri(LunHuiRoot, $"{TrackPrefix}{id}.html");
        var html = await PublicCatalog.ReadAsync(http, page, token).ConfigureAwait(false);
        using var doc = await PublicCatalog.ParseVisibleAsync(html, token).ConfigureAwait(false);
        var track = doc.QuerySelector("#curDance");
        var title = doc.QuerySelector(".player h1")?.TextContent.Trim();
        var match = Regex.Match(html, @"\bvar\s+danceFilePath\s*=\s*'(m4a/[0-9]{4,18})'\s*;", RegexOptions.NonBacktracking);
        if (track?.GetAttribute("did") != id || track.GetAttribute("isdel") != "0" ||
            string.IsNullOrEmpty(title) || title.Length > 300 || !match.Success || match.NextMatch().Success)
            throw new InvalidDataException("此曲暂未提供公开试听。");
        var item = Card(site, id, title);
        item.PlayFrom = "轮回舞曲";
        item.PlayUrl = "试听$" + LunHuiPrefix + id;
        return (item, match.Groups[1].Value);
    }

    private async Task<SpiderPlayResult> PlayLunHuiAsync(SourceSite site, string id, CancellationToken token)
    {
        if (!id.StartsWith(LunHuiPrefix, StringComparison.Ordinal)) throw new InvalidDataException("舞曲播放标识无效。");
        var (track, path) = await TrackAsync(site, id[LunHuiPrefix.Length..], token).ConfigureAwait(false);
        var page = new Uri(LunHuiRoot, $"{TrackPrefix}{track.Id}.html");
        var headers = NativeSiteToolkit.CreateBrowserHeaders(page);
        // The site's player uses an M4A suffix for both MP3 and MP4 audio.
        // Only accept the declared public media redirect, never the download page.
        var target = await http.ReadPublicMediaRedirectAsync(new Uri($"https://mp4db.dj92cc.net/{path}.m4a"), headers, token)
            .ConfigureAwait(false);
        if (target is not { IdnHost: "aod.tx.xmcdn.com", Query: "", Fragment: "" } ||
            Path.GetExtension(target.AbsolutePath) is not (".m4a" or ".mp3"))
            throw new InvalidDataException("轮回舞曲未提供可用的公开试听地址。");
        var type = target.AbsolutePath.EndsWith(".mp3", StringComparison.Ordinal) ? "audio/mpeg" : "audio/mp4";
        return new SpiderPlayResult(target.AbsoluteUri, NativeSiteToolkit.CreateBrowserHeaders(LunHuiRoot), 0, 0,
            ContentType: type, ReplaceHeaders: true) { UseHttpProxy = true, MusicTitle = track.Name };
    }
}
