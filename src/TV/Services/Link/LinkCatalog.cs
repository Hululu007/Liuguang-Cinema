using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Vod;
using TV.Services.Spider;

namespace TV.Services.Link;

/// <summary>Read only the supported fields. No deserialization of host commands or playback requests.</summary>
internal static class LinkCatalog
{
    internal static CmsResponse Parse(JsonElement data, SourceSite site, string operation, string value)
    {
        if (data.ValueKind != JsonValueKind.Object) throw LinkSession.Unavailable("手机返回了无效的目录。");
        static string Str(JsonElement item, string name, int max = 512)
        {
            var text = item.String(name).Trim();
            return text.Length <= max ? text : "";
        }
        static int Number(JsonElement item, string field) =>
            item.TryGetProperty(field, out var prop) && prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out var n) ? Math.Max(n, 0) : 0;
        var result = new CmsResponse
        {
            FromLinkedDevice = true,
            Page = Number(data, "page"), PageCount = Number(data, "pagecount"),
            Limit = Number(data, "limit"), Total = Number(data, "total")
        };
        if (data.TryGetProperty("filters", out var filters) && filters.ValueKind == JsonValueKind.Object &&
            filters.GetRawText().Length <= 128 * 1024) result.Filters = filters.Clone();
        if (data.TryGetProperty("class", out var classes) && classes.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in classes.EnumerateArray().Take(256))
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = Str(entry, "type_id");
                var label = Str(entry, "type_name", 120);
                if (id.Length != 0 && label.Length != 0) result.Categories.Add(new VodCategory { Id = id, Name = label });
            }
        }
        var episodes = (operation is "detail" or "search") && LinkEpisode.Endpoint(site,"","id") != null
            ? LinkIdentity.Digest(site) : "";
        if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray().Take(512))
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = Str(entry, "vod_id", 8192);
                var name = Str(entry, "vod_name");
                if (id.Length == 0 || name.Length == 0 || operation == "detail" && id != value) continue;
                var item = new VodItem
                {
                    SiteKey = site.Key, SiteName = site.Name, Id = id, Name = name, FromLinkedDevice = true,
                    Picture = PublicUrl(Str(entry, "vod_pic", 4096)),
                    WidePicture = PublicUrl(Str(entry, "vod_pic_slide", 4096)),
                    TypeId = Str(entry, "type_id"), TypeName = Str(entry, "type_name"),
                    Year = Str(entry, "vod_year"), Area = Str(entry, "vod_area"), SiteRating = Str(entry, "vod_score"),
                    Actor = Str(entry, "vod_actor", 2048), Director = Str(entry, "vod_director"),
                    Content = Str(entry, "vod_content", 32768), Remarks = Str(entry, "vod_remarks")
                };
                if (operation == "detail" || operation == "search" && entry.TryGetProperty("vod_play_url",out _))
                {
                    item.PlayFrom = Str(entry, "vod_play_from", 8192);
                    item.PlayUrl = Str(entry, "vod_play_url", 1024 * 1024);
                    var before = operation == "search" ? item.PlayUrl.Count(c => c == '#') : -1;
                    SanitizeLines(item, episodes);
                    if (before >= 0 && (before == 0 || before != item.PlayUrl.Count(c => c == '#') ||
                        item.PlayFrom != Str(entry, "vod_play_from", 8192)))
                    {
                        // A truncated or partially rejected result still needs a real detail request.
                        item.PlayUrl = item.PlayFrom = "";
                    }
                }
                result.List.Add(item);
            }
        }
        if (operation == "home" && result.Categories.Count == 0 &&
            (result.List.Count == 0 || SpiderVodClient.IsLoadingPlaceholderOnly(result)))
            throw LinkSession.Unavailable("手机没有返回有效分类或片单。");
        if (operation == "detail" && result.List.Count != 1) throw LinkSession.Unavailable("手机返回的作品与当前选择不一致。");
        return result;
    }

    internal static Dictionary<string,string> MediaHeaders(SourceSite? site, bool linked)
    {
        var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (site is null) return result;
        foreach (var (key, value) in site.GetHeaders())
        {
            if (!linked) result[key] = value;
            else AddPublicHeader(result,key,value);
        }
        return result;
    }

    internal static void AddPublicHeader(Dictionary<string,string> result, string key, string value)
    {
        // The catalog chooses the CDN. Never forward cookies, credentials,
        // arbitrary headers or a signed referrer to another host.
        if (value.Length > 512 || value.Any(char.IsControl)) return;
        if (key.Equals("User-Agent",StringComparison.OrdinalIgnoreCase)) result["User-Agent"] = value;
        else if (key.Equals("Referer",StringComparison.OrdinalIgnoreCase) && PublicUrl(value) is { Length: > 0 } url)
            result["Referer"] = new Uri(url).GetLeftPart(UriPartial.Authority) + "/";
    }

    internal static string PublicUrl(string raw)
    {
        if (raw.Length == 0 || raw.Any(char.IsControl) || raw.Contains('|') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !SourceHttpClient.IsPublicHttpAddress(uri) ||
            uri.IsLoopback || !uri.IsDefaultPort || DnsResolverService.IsLocalOrLanHost(uri.IdnHost) ||
            uri.HostNameType == UriHostNameType.Dns && !uri.IdnHost.Contains('.')) return "";
        return uri.AbsoluteUri;
    }

    private static void SanitizeLines(VodItem item, string digest)
    {
        var names = new List<string>();
        var groups = new List<string>();
        foreach (var line in PlaybackParsing.ParseLines(item).Take(64))
        {
            var episodes = new List<string>();
            foreach (var episode in line.Episodes.Take(5000))
            {
                if (episode.Name.Length > 256 || episode.Name.Any(char.IsControl)) continue;
                if (digest.Length == 64 && line.Name.Length is > 0 and <= 256 && !line.Name.Any(char.IsControl) &&
                    episode.Url.StartsWith(LinkEpisode.Marker,StringComparison.Ordinal) &&
                    episode.Url[LinkEpisode.Marker.Length..] is var id && LinkEpisode.ValidId(id))
                {
                    episodes.Add(episode.Name + "$" + LinkEpisode.Marker + digest + ":" + id);
                    continue;
                }
                var url = PublicUrl(episode.Url);
                if (url.Length == 0 || !PlayUrlResolver.IsDirectMediaUrl(url) || url.Contains("$$$", StringComparison.Ordinal)) continue;
                episodes.Add(episode.Name + "$" + url);
            }
            if (episodes.Count == 0) continue;
            names.Add(line.Name);
            groups.Add(string.Join('#', episodes));
        }
        item.PlayFrom = string.Join("$$$", names);
        item.PlayUrl = string.Join("$$$", groups);
    }
}
