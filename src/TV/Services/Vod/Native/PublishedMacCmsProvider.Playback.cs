using System.Text.Json;
using AngleSharp.Dom;
using TV.Models;
using TV.Services.Playback;
using TV.Services.Spider;
using static TV.Services.Vod.Native.NativeSiteToolkit;

namespace TV.Services.Vod.Native;

internal sealed partial class PublishedMacCmsProvider
{
    private static readonly string[] RestrictedPages = ["试看结束", "购买后观看", "付费观看", "登录后播放", "系统安全验证"];

    // A saved episode contains only the site's own numeric tuple. Request
    // fresh playback data for each selection, including history / next episode.
    private static string PlayPath(Directory kind) => kind == Directory.Reju ? "/play/" : "/vodplay/";
    private static string[] EpisodeParts(string? id)
    {
        if (id is not { Length: > 0 and <= 30 }) return [];
        var parts = id.Split('-');
        return parts.Length == 3 && parts.All(PublicCatalog.NumericId) &&
            parts[1].Length <= 3 && parts[2].Length <= 6 ? parts : [];
    }

    private static void AddPlaylists(Directory kind, IDocument doc, VodItem item)
    {
        var prefix = PlayPath(kind);
        var titles = new List<string>();
        var groups = new List<string>();
        var tabs = kind == Directory.Factory ? doc.QuerySelectorAll(".anthology-tab a.swiper-slide") : null;
        var lists = doc.QuerySelectorAll(kind == Directory.Factory ? ".anthology-list-play" : ".hl-plays-list");
        if (tabs != null && tabs.Length != lists.Length) return;
        var known = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(24, lists.Length); ++i)
        {
            var entries = new List<string>();
            string? sid = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var anchor in lists[i].QuerySelectorAll("a[href]"))
            {
                var tuple = Between(anchor.GetAttribute("href"), prefix);
                var parts = EpisodeParts(tuple);
                var label = anchor.TextContent.Trim();
                if (parts.Length != 3 || parts[0] != item.Id || label.Length is 0 or > 80 ||
                    label.IndexOfAny(['#', '$', '\r', '\n']) >= 0) continue;
                sid ??= parts[1];
                if (sid == parts[1] && seen.Add(parts[2])) entries.Add(label + "$" + tuple);
            }
            if (sid == null || entries.Count == 0 || !known.Add(sid)) continue;
            string lineName;
            if (tabs == null)
            {
                var tab = doc.QuerySelector($"li[data-href^='/play/{item.Id}-{sid}-'] .hl-from-ffm3u8");
                if (tab == null) continue;
                lineName = tab.TextContent.Trim();
            }
            else
            {
                lineName = string.Concat(tabs[i].ChildNodes.OfType<IText>().Select(t => t.TextContent)).Trim();
                if (lineName is not ("蓝光-4" or "蓝光-5")) continue;
            }
            if (lineName.Length is 0 or > 32 || lineName.IndexOfAny(['#', '$', '\r', '\n']) >= 0) continue;
            if (titles.Contains(lineName)) lineName += " " + sid;
            titles.Add(lineName);
            groups.Add(string.Join('#', entries));
        }
        item.PlayFrom = string.Join("$$$", titles);
        item.PlayUrl = string.Join("$$$", groups);
    }

    // Only the ordinary playlist on the publisher's explicitly free detail page.
    // Mobile and desktop repeat the same links, alongside a separate VIP list.
    private static void AddOlePlaylists(IDocument doc, VodItem item)
    {
        var labels = doc.QuerySelectorAll(".content_detail li.data span.text_muted")
            .Where(t => t.TextContent.Trim() == "权限：").ToArray();
        if (labels.Length != 1 || labels[0].NextElementSibling?.TextContent.Trim() != "免费") return;
        var stamp = doc.QuerySelector(".detail_list_box a.vodlist_thumb")?.GetAttribute("dids");
        if (stamp != item.Id) return;
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in doc.QuerySelectorAll("ul.content_playlist a[href]"))
        {
            var episode = Between(link.GetAttribute("href"), $"/index.php/vod/play/id/{item.Id}/sid/1/nid/");
            var name = link.TextContent.Trim();
            if (!PublicCatalog.NumericId(episode) || episode!.Length > 6 || name.Length is 0 or > 80 ||
                name.Contains("VIP", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(['#', '$', '\r', '\n']) >= 0 ||
                !seen.Add(episode)) continue;
            if (name == "立即播放") name = "正片";
            entries.Add(name + "$" + item.Id + "-1-" + episode);
        }
        if (entries.Count == 0) return;
        item.PlayFrom = "欧乐";
        item.PlayUrl = string.Join('#', entries);
    }

    private static bool MediaHost(Directory kind, string provider, Uri uri)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            return false;
        return (kind, provider, uri.IdnHost) switch
        {
            (Directory.Ole, "plyr", "cloud.yuntongclouds.com") => true,
            (Directory.Factory, "wsym3u8", "v14.wsyzym3u8.com" or "v15.wsyzym3u8.com") => true,
            (Directory.Factory or Directory.Reju, "ffm3u8", "vod.ffzy-bofang.com") => true,
            _ => false
        };
    }

    private static bool PublicPlayer(JsonElement data, string[] parts, Directory kind)
    {
        if (data.ValueKind != JsonValueKind.Object || ReadJsonString(data, "id") != parts[0] ||
            ReadJsonString(data, "sid") != parts[1] || ReadJsonString(data, "nid") != parts[2] ||
            ReadJsonString(data, "flag") != "play" || ReadJsonString(data, "server") != "no" ||
            ReadJsonString(data, "points") != "0" ||
            ReadJsonString(data, "trysee") != (kind == Directory.Factory ? "100000" : "0") ||
            ReadJsonString(data, "encrypt") != (kind switch { Directory.Factory => "2", Directory.Ole => "0", _ => "1" })) return false;
        var note = ReadJsonString(data, "note");
        // This field is never decoded, sent, logged or used to authorize a request.
        if (kind == Directory.Ole ? note.Length != 152 || !note.EndsWith("==", StringComparison.Ordinal) ||
            note.Take(150).Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) : note.Length != 0) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
        {
            if (!seen.Add(field.Name) || field.Name is not ("id" or "sid" or "nid" or "flag" or "encrypt" or
                "points" or "note" or "from" or "server" or "trysee" or "url" or "url_next" or "link" or
                "link_next" or "link_pre" or "vod_data")) return false;
            if (field.Name == "vod_data" && (field.Value.ValueKind != JsonValueKind.Object ||
                field.Value.EnumerateObject().Any(p => p.Name is not ("vod_name" or "vod_actor" or "vod_director" or "vod_class"))))
                return false;
        }
        return true;
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        var kind = Identify(site);
        var parts = EpisodeParts(id);
        if (kind is not (Directory.Factory or Directory.Reju or Directory.Ole) || parts.Length != 3)
            throw new InvalidDataException("此条目仅支持在原站查看。");
        var root = Root(kind);
        var path = PlayPath(kind) + id + ".html";
        if (kind == Directory.Ole)
        {
            if (parts[1] != "1") throw new InvalidDataException("无效的欧乐线路。");
            var detail = await GetDetailAsync(site, parts[0], token).ConfigureAwait(false);
            if (!PlaybackParsing.ParseLines(detail).Any(line => line.Episodes.Any(e => e.Url == id)))
                throw new InvalidDataException("该分集未在公开播放列表中。");
            path = $"/index.php/vod/play/id/{parts[0]}/sid/1/nid/{parts[2]}.html";
        }
        var html = await PublicCatalog.ReadAsync(http, new Uri(root, path), token).ConfigureAwait(false);
        const string marker = "var player_aaaa=";
        var data = PublicCatalog.ObjectAt(html, marker);
        if (html.IndexOf(marker, StringComparison.Ordinal) != html.LastIndexOf(marker, StringComparison.Ordinal) ||
            !PublicPlayer(data, parts, kind) ||
            RestrictedPages.Any(html.Contains))
            throw new InvalidDataException("原站没有公开此集的完整播放信息。");
        var provider = ReadJsonString(data, "from");
        var media = DecodeMacUrl(ReadJsonString(data, "url"), ReadJsonInt(data, "encrypt"));
        if (!Uri.TryCreate(media, UriKind.Absolute, out var address) || !MediaHost(kind, provider, address))
            throw new InvalidDataException("此线路需要在原站播放，请选择其他线路。");

        // Factory declares a long viewing window on every public player.
        // Only accept a complete, bounded VOD strictly inside that window.
        if (kind is Directory.Factory or Directory.Ole)
            address = await ConfirmCompleteAsync(address, kind, provider, token).ConfigureAwait(false);
        return new SpiderPlayResult(address.AbsoluteUri, CreateBrowserHeaders(root), 0, 0,
            ContentType: "application/vnd.apple.mpegurl", ReplaceHeaders: true) { UseHttpProxy = true };
    }

    private async Task<Uri> ConfirmCompleteAsync(Uri address, Directory kind, string provider, CancellationToken token)
    {
        for (var level = 0; level < 2; ++level)
        {
            var body = await PublicCatalog.ReadAsync(http, address, token).ConfigureAwait(false);
            if (HlsVodTimeline.Read(body) is { DurationMs: > 0 and < 100_000_000 }) return address;
            if (level > 0 || !body.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal) ||
                body.Contains("#EXT-X-MEDIA:", StringComparison.Ordinal)) break;
            var links = body.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line[0] != '#').Take(2).ToArray();
            if (links.Length != 1 || !Uri.TryCreate(address, links[0], out var variant) ||
                variant.IdnHost != address.IdnHost || !MediaHost(kind, provider, variant)) break;
            address = variant;
        }
        throw new InvalidDataException("原站没有提供可完整播放的点播清单。");
    }
}
