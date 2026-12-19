using System.Globalization;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Playback;

/// <summary>腾讯视频聚合弹幕源：公开搜索 → 分集列表 → dm.video.qq.com 分段弹幕并发拉取。</summary>
internal sealed class TencentDanmakuSource(SourceHttpClient http) : IAggregateDanmakuSource
{
    public string Id => "tencent";
    public string DisplayName => "腾讯视频";

    private const string SearchUrl = "https://pbaccess.video.qq.com/trpc.videosearch.mobile_search.MultiTerminalSearch/MbSearch?vplatform=2";
    private const string PageDataUrl = "https://pbaccess.video.qq.com/trpc.universal_backend_service.page_server_rpc.PageServer/GetPageData?video_appid=3000010&vplatform=2";
    private const string BarrageBaseUrl = "https://dm.video.qq.com/barrage/base/";
    private const string BarrageSegmentUrl = "https://dm.video.qq.com/barrage/segment/";
    private const int MaxParallelSegments = 6;
    private const int MaxSegmentsToFetch = 60;

    private static readonly IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Origin"] = "https://v.qq.com",
        ["Referer"] = "https://v.qq.com/",
        ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
    };

    internal sealed record TencentCandidate(
        string Cid,
        string Title,
        string? Year,
        string? TypeName,
        List<AggregateEpisode> EmbeddedEpisodes,int Total=0);

    public async Task<AggregateDanmakuResult> MatchAndLoadAsync(MediaIdentity identity, string episodeName, int episodeIndex, CancellationToken token)
    {
        var wanted = identity.CleanTitle.Length >= 2 ? identity.CleanTitle : identity.BaseTitle;
        if (wanted.Length < 2) throw new DanmakuNotMatchedException("无法从当前标题识别节目名称。");

        var queries = new List<string> { wanted };
        if (identity.BaseTitle.Length >= 2 && !identity.BaseTitle.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            queries.Add(identity.BaseTitle);

        TencentCandidate? best = null;
        var bestScore = 0d;
        foreach (var query in queries)
        {
            foreach (var candidate in await SearchAsync(query, token).ConfigureAwait(false))
            {
                var score = AggregateDanmakuMatching.ScoreSeries(identity, candidate.Title, out _, candidate.Year, candidate.TypeName,candidate.Total);
                if (candidate.EmbeddedEpisodes.Count > 0) score += 40;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
            if (bestScore >= AggregateDanmakuMatching.StrongMatchScore) break;
        }

        if (best is null || bestScore < AggregateDanmakuMatching.MinAcceptedScore)
            throw new DanmakuNotMatchedException("没有标题相符的节目。");

        var episodes = best.EmbeddedEpisodes;
        var wantedNumber = identity.EpisodeNumber ?? MediaMatching.EpisodeNumber(episodeName) ?? (episodeIndex >= 0 ? episodeIndex + 1 : 1);
        var episode = FindMatchingEpisode(episodes, identity, episodeName, episodeIndex, wantedNumber);

        // Search cards typically embed up to 24 episodes; fetch full episode catalog when needed.
        if (episode is null || (wantedNumber > episodes.Count && episodes.Count >= 20))
        {
            var fullEpisodes = await LoadFullEpisodesAsync(best.Cid, token).ConfigureAwait(false);
            if (fullEpisodes.Count > 0)
            {
                episodes = fullEpisodes;
                episode = AggregateDanmakuMatching.SelectEpisode(episodes, identity, episodeName, episodeIndex);
            }
        }

        episode ??= AggregateDanmakuMatching.SelectEpisode(episodes, identity, episodeName, episodeIndex)
            ?? throw new DanmakuNotMatchedException("节目下没有可用的分集。");

        var comments = await LoadCommentsAsync(episode.Id, token).ConfigureAwait(false);
        if (comments.Length == 0) throw new DanmakuNotMatchedException("该分集暂无弹幕。");
        return new AggregateDanmakuResult(DisplayName, best.Title, episode.Title, comments);
    }

    private static AggregateEpisode? FindMatchingEpisode(
        List<AggregateEpisode> episodes,
        MediaIdentity identity,
        string episodeName,
        int episodeIndex,
        int wantedNumber)
    {
        if (episodes.Count == 0) return null;
        if (identity.IsMovie && !identity.EpisodeNumber.HasValue) return episodes[0];
        foreach (var ep in episodes)
        {
            if (MediaMatching.IsSpecialEpisodeTitle(ep.Title) && identity.SpecialTag is null) continue;
            if ((ep.Number.HasValue && ep.Number.Value == wantedNumber) || MediaMatching.EpisodeNumber(ep.Title) == wantedNumber)
                return ep;
        }
        return wantedNumber <= episodes.Count && episodeIndex >= 0 && episodeIndex < episodes.Count
            ? AggregateDanmakuMatching.SelectEpisode(episodes, identity, episodeName, episodeIndex)
            : null;
    }

    private async Task<List<TencentCandidate>> SearchAsync(string query, CancellationToken token)
    {
        var body = JsonSerializer.Serialize(new
        {
            version = "25042201",
            clientType = 1,
            filterValue = "",
            uuid = Guid.NewGuid().ToString("D"),
            retry = 0,
            query,
            pagenum = 0,
            isPrefetch = true,
            pagesize = 12,
            queryFrom = 0,
            searchDatakey = "",
            transInfo = "",
            isneedQc = true,
            preQid = "",
            adClientInfo = "",
            extraInfo = new { isNewMarkLabel = "1", multi_terminal_pc = "1" }
        });

        var exchange = await http.PostJsonAsync(SearchUrl, body, Headers, maxBytes: 4 * 1024 * 1024,
            cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        if ((int)exchange.StatusCode < 200 || (int)exchange.StatusCode >= 300)
            throw new HttpRequestException($"腾讯视频搜索返回 HTTP {(int)exchange.StatusCode}。", null, exchange.StatusCode);

        return ParseSearch(exchange.Payload.Content);
    }

    private static IEnumerable<JsonElement> Cards(JsonElement root)
    {
        // A MainNeed placeholder may refer to a separate block of official shows.
        // Prefer those series cards to same-title clips in the ordinary result list.
        if (TryWalk(root, out var blocks, "data", "areaBoxList") && blocks.ValueKind == JsonValueKind.Array)
            foreach (var block in blocks.EnumerateArray().Take(6))
                if (TryWalk(block, out var rows, "itemList") && rows.ValueKind == JsonValueKind.Array)
                    foreach (var row in rows.EnumerateArray().Take(20)) yield return row;
        if (TryWalk(root, out var items, "data", "normalList", "itemList") && items.ValueKind == JsonValueKind.Array)
            foreach (var card in items.EnumerateArray().Take(32)) yield return card;
    }

    private static bool IsId(string id) => id.Length is > 0 and <= 48 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool Trailer(JsonElement row) => row.ValueKind == JsonValueKind.Object &&
        (row.TryGetProperty("isTrailer", out var flag) || row.TryGetProperty("is_trailer", out flag)) &&
        (flag.ValueKind == JsonValueKind.True || ReadScalar(flag) is "1" or "true");

    internal static List<TencentCandidate> ParseSearch(byte[] payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var list = new List<TencentCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in Cards(doc.RootElement))
        {
            if (!TryWalk(card, out var vi, "videoInfo") || vi.ValueKind != JsonValueKind.Object) continue;
            var title = PlaybackParsing.StripHtml(Text(vi, "title"));
            if (title.Length == 0) continue;
            var cid = TryWalk(card, out var docId, "doc", "id") ? ReadScalar(docId) : string.Empty;
            if (!IsId(cid)) continue;

            var year = Text(vi, "year");
            if (year == "0") year = string.Empty;
            var typeName = Text(vi, "typeName");

            var embedded = new List<AggregateEpisode>();
            if (vi.TryGetProperty("episodeSites", out var sites) && sites.ValueKind == JsonValueKind.Array)
            {
                foreach (var site in sites.EnumerateArray())
                {
                    if (!TryWalk(site, out var epList, "episodeInfoList") || epList.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var ep in epList.EnumerateArray().Take(500))
                    {
                        var vid = Text(ep, "id");
                        var epTitle = Text(ep, "title");
                        if (!IsId(vid) || Trailer(ep) || MediaMatching.IsSpecialEpisodeTitle(epTitle)) continue;
                        var num = int.TryParse(epTitle, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : MediaMatching.EpisodeNumber(epTitle);
                        var display = epTitle.Length == 0 ? $"第{embedded.Count + 1}集" : epTitle.All(char.IsAsciiDigit) ? $"第{epTitle}集" : epTitle;
                        embedded.Add(new AggregateEpisode(vid, display, num));
                    }
                    if (embedded.Count > 0) break;
                }
            }

            if (embedded.Count == 0 && (!IsLongFormType(typeName) ||
                vi.TryGetProperty("videoDoc", out var video) && video.ValueKind == JsonValueKind.Object &&
                (!vi.TryGetProperty("coverDoc", out var cover) || cover.ValueKind != JsonValueKind.Object))) continue;
            if (!seen.Add(cid)) continue;
            list.Add(new TencentCandidate(cid, title, year, typeName.Length>0 ? typeName : Text(vi,"type"),embedded,
                CommentEdition.Total(Text(vi,"updateInfo"))));
        }
        return list;
    }

    private async Task<List<AggregateEpisode>> LoadFullEpisodesAsync(string cid, CancellationToken token)
    {
        var body = JsonSerializer.Serialize(new
        {
            page_params = new
            {
                req_from = "web_vsite",
                page_id = "vsite_episode_list",
                page_type = "detail_operation",
                id_type = "1",
                page_size = "100",
                cid,
                vid = "",
                lid = "",
                page_num = "",
                page_context = "",
                detail_page_type = "1"
            },
            has_cache = 1
        });

        var exchange = await http.PostJsonAsync(PageDataUrl, body, Headers, maxBytes: 4 * 1024 * 1024,
            cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        if ((int)exchange.StatusCode < 200 || (int)exchange.StatusCode >= 300) return [];

        using var doc = JsonDocument.Parse(exchange.Payload.Content);
        var episodes = new List<AggregateEpisode>();
        if (!TryWalk(doc.RootElement, out var modules, "data", "module_list_datas") || modules.ValueKind != JsonValueKind.Array)
            return episodes;

        foreach (var mod in modules.EnumerateArray())
        {
            if (!mod.TryGetProperty("module_datas", out var modDatas) || modDatas.ValueKind != JsonValueKind.Array) continue;
            foreach (var md in modDatas.EnumerateArray())
            {
                if (!TryWalk(md, out var itemDatas, "item_data_lists", "item_datas") || itemDatas.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in itemDatas.EnumerateArray())
                {
                    if (!item.TryGetProperty("item_params", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                    var vid = Text(p, "vid");
                    if (!IsId(vid) || Trailer(p)) continue;
                    var epTitle = Text(p, "title");
                    if (epTitle.Length == 0) epTitle = Text(p, "play_title");
                    var num = int.TryParse(epTitle, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : MediaMatching.EpisodeNumber(epTitle);
                    var display = int.TryParse(epTitle, out _) ? $"第{epTitle}集" : (epTitle.Length > 0 ? epTitle : $"第{episodes.Count + 1}集");
                    episodes.Add(new AggregateEpisode(vid, display, num));
                }
            }
        }
        return episodes;
    }

    private async Task<DanmakuEntry[]> LoadCommentsAsync(string vid, CancellationToken token)
    {
        var basePayload = await http.GetBytesAsync(BarrageBaseUrl + Uri.EscapeDataString(vid), Headers,
            maxBytes: 2 * 1024 * 1024, cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        using var baseDoc = JsonDocument.Parse(basePayload.Content);
        if (!baseDoc.RootElement.TryGetProperty("segment_index", out var segIndex) || segIndex.ValueKind != JsonValueKind.Object)
            return [];

        var segmentNames = new List<(long StartMs, string Name)>();
        foreach (var prop in segIndex.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var name = Text(prop.Value, "segment_name");
            if (!ValidSegmentPath(name)) continue;
            var startMs = long.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0L;
            segmentNames.Add((startMs, name));
        }
        if (segmentNames.Count == 0) return [];
        segmentNames.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));

        // Evenly sample segments across the full episode when a long movie has >60 30s segments.
        var selectedSegments = SelectEvenly(segmentNames, MaxSegmentsToFetch);
        using var gate = new SemaphoreSlim(MaxParallelSegments, MaxParallelSegments);
        var tasks = selectedSegments.Select(async seg =>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var url = $"{BarrageSegmentUrl}{Uri.EscapeDataString(vid)}/{seg.Name}";
                var resp = await http.GetBytesAsync(url, Headers, maxBytes: 2 * 1024 * 1024,
                    cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                return ParseSegment(resp.Content);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { return new List<DanmakuEntry>(); }
            finally { gate.Release(); }
        }).ToArray();

        var parts = await Task.WhenAll(tasks).ConfigureAwait(false);
        var all = new List<DanmakuEntry>(parts.Sum(p => p.Count));
        foreach (var part in parts) all.AddRange(part);
        return DanmakuService.NormalizeAndDownsample(all);
    }

    internal static bool ValidSegmentPath(string name)
    {
        if (name.Length is 0 or > 240) return false;
        var components = name.Split('/');
        return components.Length <= 8 && components.All(part => part.Length is > 0 and <= 160 && part[0] != '.' &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
    }

    internal static List<DanmakuEntry> ParseSegment(byte[] utf8Json)
    {
        var result = new List<DanmakuEntry>();
        using var doc = JsonDocument.Parse(utf8Json);
        if (!doc.RootElement.TryGetProperty("barrage_list", out var list) || list.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in list.EnumerateArray())
        {
            var text = Text(item, "content");
            if (string.IsNullOrWhiteSpace(text)) continue;
            var offsetText = Text(item, "time_offset");
            if (!double.TryParse(offsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var offsetMs) ||
                !double.IsFinite(offsetMs) || offsetMs < 0)
                continue;

            var rgb = 0xFFFFFFu;
            var mode = DanmakuMode.Scroll;
            var styleRaw = Text(item, "content_style");
            if (styleRaw.Length > 2 && styleRaw[0] == '{')
            {
                try
                {
                    using var styleDoc = JsonDocument.Parse(styleRaw);
                    var style = styleDoc.RootElement;
                    if (AggregateDanmakuMatching.TryParseColor(Text(style, "color"), out var parsedRgb))
                        rgb = parsedRgb;
                    if (int.TryParse(Text(style, "position"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pos))
                        mode = pos switch { 1 => DanmakuMode.Top, 2 => DanmakuMode.Bottom, _ => DanmakuMode.Scroll };
                }
                catch (JsonException) { }
            }

            var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Length == 0) continue;
            if (clean.Length > 100) clean = clean[..100];
            result.Add(new DanmakuEntry(offsetMs / 1000.0, clean, rgb, mode));
        }
        return result;
    }

    private static List<T> SelectEvenly<T>(List<T> source, int maxCount)
    {
        if (source.Count <= maxCount) return source;
        var result = new List<T>(maxCount);
        var step = (double)(source.Count - 1) / (maxCount - 1);
        for (var i = 0; i < maxCount; i++)
            result.Add(source[(int)Math.Round(i * step)]);
        return result;
    }

    private static bool IsLongFormType(string typeName) =>
        typeName.Contains("电影", StringComparison.Ordinal) ||
        typeName.Contains("电视剧", StringComparison.Ordinal) ||
        typeName.Contains("动漫", StringComparison.Ordinal) ||
        typeName.Contains("综艺", StringComparison.Ordinal) ||
        typeName.Contains("纪录片", StringComparison.Ordinal);

    private static bool TryWalk(JsonElement root, out JsonElement target, params string[] path)
    {
        target = root;
        foreach (var seg in path)
        {
            if (target.ValueKind != JsonValueKind.Object || !target.TryGetProperty(seg, out target))
                return false;
        }
        return true;
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? ReadScalar(value) : string.Empty;

    private static string ReadScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Number => value.GetRawText(),
        _ => string.Empty
    };
}
