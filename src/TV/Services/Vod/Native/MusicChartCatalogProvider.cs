using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

// These pages publish song metadata. The website handles playback and entitlement.
// Do not treat song IDs, player pages or HTML media placeholders as a stream.
internal sealed partial class MusicChartCatalogProvider(SourceHttpClient http) : INativeVodProvider
{
    private static readonly (string Key, string Name)[] Kuwo =
        [("16", "热歌榜"), ("93", "飙升榜"), ("17", "新歌榜")];
    private static readonly (string Key, string Name)[] Kugou =
        [("6666", "飙升榜"), ("8888", "TOP500"), ("52144", "短视频热歌榜"), ("24971", "DJ 热歌榜")];

    internal static bool Supports(SourceSite site) => site.Type == 3 &&
        site.Ext.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null &&
        site.Api.ToLowerInvariant() is "csp_kugouamns" or "csp_kuwoamns" or "csp_musicaikuwoguard";
    public bool CanHandle(SourceSite site) => Supports(site);
    private static bool IsKugou(SourceSite site) => site.Api.Equals("csp_KuGouAmns", StringComparison.OrdinalIgnoreCase);
    internal static Uri? SongPage(SourceSite site, string id)
    {
        if (!Supports(site)) return null;
        if (IsKugou(site))
            return id.Length is >= 4 and <= 32 && id.All(char.IsAsciiLetterOrDigit)
                ? new Uri("https://www.kugou.com/mixsong/" + id + ".html") : null;
        return PublicCatalog.NumericId(id) ? new Uri("https://www.kuwo.cn/play_detail/" + id) : null;
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, "", 1, cancellationToken);

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        var kg = IsKugou(site);
        var charts = kg ? Kugou : Kuwo;
        var chart = categoryId.Length == 0 ? charts[0] : charts.FirstOrDefault(c => c.Key == categoryId);
        if (chart.Key is null || page is < 1 or > 100) throw new InvalidDataException("榜单或页码无效。");
        var result = new CmsResponse { Page = page, PageCount = 1, HomeCategoryName = chart.Name };
        if (page > 1 && !kg) return result;
        foreach (var other in charts.Skip(1)) result.Categories.Add(new VodCategory { Id = other.Key, Name = other.Name });
        var url = kg ? new Uri(FormattableString.Invariant($"https://www.kugou.com/yy/rank/home/{page}-{chart.Key}.html?from=rank"))
            : new Uri("https://m.kuwo.cn/newh5app/ranklist_detail/" + chart.Key);
        var html = await PublicCatalog.ReadAsync(http, url, cancellationToken).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, cancellationToken).ConfigureAwait(false);
        var songs = kg ? KugouSongs(doc) : KuwoSongs(doc, html);
        result.List = songs.Take(100).Where(s => s.Name.Length > 0 && SongPage(site, s.Id) != null)
            .DistinctBy(s => s.Id).Select(s => Card(site, s)).ToList();
        if (result.List.Count == 0 && page == 1) throw new InvalidDataException("暂未读到榜单中的歌曲。");
        if (kg) result.PageCount = page < 100 && result.List.Count == 22 ? page + 1 : page;
        return result;
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("此站提供公开榜单，不支持站内搜索。");

    private sealed record Song(string Id, string Name, string Artist, string Cover = "");
    private static VodItem Card(SourceSite site, Song song) => new()
    {
        SiteKey = site.Key, SiteName = site.Name, Id = song.Id, Name = song.Name, Director = song.Artist,
        Picture = song.Cover, TypeName = "音乐", Remarks = "仅目录"
    };

    private static string Cover(string? address, string suffix) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" &&
        url.IsDefaultPort && url.UserInfo.Length == 0 && url.IdnHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(url) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri : "";

    private static IEnumerable<Song> KugouSongs(IDocument doc)
    {
        foreach (var link in doc.QuerySelectorAll("a.pc_temp_songname[href]"))
        {
            if (!Uri.TryCreate(link.GetAttribute("href"), UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.Host != "www.kugou.com" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.AbsolutePath is not { Length: > 14 } path || !path.StartsWith("/mixsong/", StringComparison.Ordinal) ||
                !path.EndsWith(".html", StringComparison.Ordinal)) continue;
            var title = CollapseSpaces(link.GetAttribute("title")).Split(" - ", 2, StringSplitOptions.TrimEntries);
            yield return new(path[9..^5], title[^1], title.Length > 1 ? title[0] : "");
        }
    }

    // Match only literal row numbers and IDs from the public server-rendered list.
    // Never execute page scripts, and never pair IDs and titles by array order alone.
    [GeneratedRegex(@"\b[A-Za-z0-9_$]+\[(\d{1,3})\]=\{id:([0-9]{1,14}),name:", RegexOptions.CultureInvariant)]
    private static partial Regex RowId();
    [GeneratedRegex(@",pic:""([^""]{1,600})""", RegexOptions.CultureInvariant)]
    private static partial Regex RowImage();
    [GeneratedRegex(@",artist_name:""([^""\\]{1,200})""", RegexOptions.CultureInvariant)]
    private static partial Regex RowArtist();

    private static IEnumerable<Song> KuwoSongs(IDocument doc, string html)
    {
        var rows = doc.QuerySelectorAll(".singersMusicList");
        var start = html.IndexOf("window.__NUXT__=", StringComparison.Ordinal);
        if (start < 0) yield break;
        foreach (Match match in RowId().Matches(html, start))
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index < 0 || index >= rows.Length) continue;
            var row = rows[index];
            var name = CollapseSpaces(row.QuerySelector(".wordBody_title")?.TextContent);
            var end = html.IndexOf('}', match.Index, Math.Min(1536, html.Length - match.Index));
            var length = Math.Max(0, end - match.Index);
            var picture = RowImage().Match(html, match.Index, length).Groups[1].Value;
            var artist = CollapseSpaces(RowArtist().Match(html, match.Index, length).Groups[1].Value);
            if (artist.Length == 0)
                artist = CollapseSpaces(row.QuerySelector(".wordBody_body .small")?.TextContent).Split('-', 2)[0].Trim();
            yield return new(match.Groups[2].Value, name, artist, Cover(picture.Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase), ".kuwo.cn"));
        }
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var uri = SongPage(site, id) ?? throw new InvalidDataException("歌曲编号无效。");
        var html = await PublicCatalog.ReadAsync(http, uri, cancellationToken).ConfigureAwait(false);
        using var doc = await new HtmlParser().ParseDocumentAsync(html, cancellationToken).ConfigureAwait(false);
        if (IsKugou(site))
        {
            var row = PublicCatalog.ObjectAt(html, "dataFromSmarty = [");
            var name = ReadJsonString(row, "song_name");
            if (ReadJsonString(row, "encode_album_audio_id") != id || name.Length == 0)
                throw new InvalidDataException("酷狗未返回所选歌曲。");
            return Card(site, new(id, name, ReadJsonString(row, "author_name"),
                Cover(doc.QuerySelector(".albumImg img")?.GetAttribute("src"), ".kugou.com")));
        }
        var title = CollapseSpaces(doc.QuerySelector("#songinfo-name")?.GetAttribute("value"));
        if (title.Length == 0 || !html.Contains("musicrid:\"MUSIC_" + id + "\"", StringComparison.Ordinal))
            throw new InvalidDataException("酷我未返回所选歌曲。");
        var item = Card(site, new(id, title, CollapseSpaces(doc.QuerySelector(".artist_name .name")?.TextContent)));
        item.Content = CollapseSpaces(doc.QuerySelector(".song_info .album_name")?.TextContent);
        var date = CollapseSpaces(doc.QuerySelector(".song_info .time")?.TextContent);
        if (date.Length >= 4 && date[..4].All(char.IsAsciiDigit)) item.Year = date[..4];
        return item;
    }
}
