using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Playback;

/// <summary>爱奇艺聚合弹幕源：公开搜索 → 分集目录 → cmts.iqiyi.com zlib 压缩分段 XML 弹幕。</summary>
internal sealed class IqiyiDanmakuSource(SourceHttpClient http) : IAggregateDanmakuSource
{
    public string Id => "iqiyi";
    public string DisplayName => "爱奇艺";

    private const string SearchUrl = "https://search.video.iqiyi.com/o?if=html5&pageNum=1&pageSize=10&key=";
    private const string EpisodeListUrl = "https://pcw-api.iqiyi.com/albums/album/avlistinfo?page=1&size=100&aid=";
    private const int MaxParallelParts = 4;
    private const int MaxParts = 24; // 24 * 5min = 120min
    private const int MaxDecompressedChunkBytes = 8 * 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Referer"] = "https://www.iqiyi.com/",
        ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
    };

    private sealed record IqiyiCandidate(
        string AlbumId,
        string Title,
        string? Year,
        string? TypeName,
        List<IqiyiEpisode> EmbeddedEpisodes,int Total=0);

    private sealed record IqiyiEpisode(string TvId, string Title, int? Number, int DurationSeconds);

    public async Task<AggregateDanmakuResult> MatchAndLoadAsync(MediaIdentity identity, string episodeName, int episodeIndex, CancellationToken token)
    {
        var wanted = identity.CleanTitle.Length >= 2 ? identity.CleanTitle : identity.BaseTitle;
        if (wanted.Length < 2) throw new DanmakuNotMatchedException("无法从当前标题识别节目名称。");

        var queries = new List<string> { wanted };
        if (identity.BaseTitle.Length >= 2 && !identity.BaseTitle.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            queries.Add(identity.BaseTitle);

        IqiyiCandidate? best = null;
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
        var picked = FindEpisode(episodes, identity, episodeName, episodeIndex, wantedNumber);

        // Search embeds at most 20 episodes; fetch full album list when needed.
        if ((picked is null || (wantedNumber > episodes.Count && episodes.Count >= 18)) && best.AlbumId.Length > 0)
        {
            var full = await LoadEpisodesAsync(best.AlbumId, token).ConfigureAwait(false);
            if (full.Count > 0)
            {
                episodes = full;
                picked = SelectIqiyiEpisode(episodes, identity, episodeName, episodeIndex);
            }
        }

        picked ??= SelectIqiyiEpisode(episodes, identity, episodeName, episodeIndex)
            ?? throw new DanmakuNotMatchedException("节目下没有可用的分集。");

        if (!identity.Edition.CompatibleLength(picked.DurationSeconds*1000L))
            throw new DanmakuNotMatchedException("同名剧集时长与当前版本不符。");
        var comments = await LoadCommentsAsync(picked.TvId, picked.DurationSeconds, token).ConfigureAwait(false);
        if (comments.Length == 0) throw new DanmakuNotMatchedException("该分集暂无弹幕。");
        return new AggregateDanmakuResult(DisplayName, best.Title, picked.Title, comments);
    }

    private static IqiyiEpisode? FindEpisode(
        IReadOnlyList<IqiyiEpisode> episodes,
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
        return wantedNumber <= episodes.Count ? SelectIqiyiEpisode(episodes, identity, episodeName, episodeIndex) : null;
    }

    private static IqiyiEpisode? SelectIqiyiEpisode(
        IReadOnlyList<IqiyiEpisode> episodes,
        MediaIdentity identity,
        string episodeName,
        int episodeIndex)
    {
        var adapted = episodes.Select(e => new AggregateEpisode(e.TvId, e.Title, e.Number)).ToArray();
        var selected = AggregateDanmakuMatching.SelectEpisode(adapted, identity, episodeName, episodeIndex);
        return selected is null ? null : episodes.FirstOrDefault(e => e.TvId == selected.Id);
    }

    private async Task<List<IqiyiCandidate>> SearchAsync(string query, CancellationToken token)
    {
        var payload = await http.GetBytesAsync(SearchUrl + Uri.EscapeDataString(query), Headers,
            maxBytes: 4 * 1024 * 1024, cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(payload.Content);
        var list = new List<IqiyiCandidate>();
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("docinfos", out var docs) || docs.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in docs.EnumerateArray())
        {
            if (!item.TryGetProperty("albumDocInfo", out var album) || album.ValueKind != JsonValueKind.Object) continue;
            var title = PlaybackParsing.StripHtml(Text(album, "albumTitle"));
            if (title.Length == 0) continue;
            var albumId = Text(album, "albumId");
            var release = Text(album, "releaseDate");
            var channel = Text(album,"channelName") is { Length:>0 } label ? label : Text(album,"channel");
            var count = int.TryParse(Text(album,"totalNumber"),CultureInfo.InvariantCulture,out var total) && total is >0 and <=10000 ? total : 0;

            var embedded = new List<IqiyiEpisode>();
            if (album.TryGetProperty("videoinfos", out var videos) && videos.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in videos.EnumerateArray())
                {
                    var tvId = Text(v, "tvId");
                    if (tvId.Length < 4 || !tvId.All(char.IsAsciiDigit)) continue;
                    var epTitle = Text(v, "itemTitle");
                    if (epTitle.Length == 0) epTitle = Text(v, "subTitle");
                    var order = int.TryParse(Text(v, "itemNumber"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
                        ? n : MediaMatching.EpisodeNumber(epTitle);
                    var duration = ParseDurationSeconds(Text(v, "timeLength"));
                    embedded.Add(new IqiyiEpisode(tvId, epTitle.Length > 0 ? epTitle : $"第{order ?? embedded.Count + 1}集", order, duration));
                }
            }
            if (embedded.Count == 0 && albumId.Length == 0) continue;
            list.Add(new IqiyiCandidate(albumId,title,release,channel,embedded,count));
        }
        return list;
    }

    private async Task<List<IqiyiEpisode>> LoadEpisodesAsync(string albumId, CancellationToken token)
    {
        var payload = await http.GetBytesAsync(EpisodeListUrl + Uri.EscapeDataString(albumId), Headers,
            maxBytes: 4 * 1024 * 1024, cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(payload.Content);
        var list = new List<IqiyiEpisode>();
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("epsodelist", out var eps) || eps.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var ep in eps.EnumerateArray())
        {
            var tvId = Text(ep, "tvId");
            if (tvId.Length < 4 || !tvId.All(char.IsAsciiDigit)) continue;
            var order = int.TryParse(Text(ep, "order"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : (int?)null;
            var name = Text(ep, "shortTitle");
            if (name.Length == 0) name = Text(ep, "name");
            var duration = ParseDurationSeconds(Text(ep, "timeLength"));
            list.Add(new IqiyiEpisode(tvId, name.Length > 0 ? name : $"第{order ?? list.Count + 1}集", order, duration));
        }
        return list;
    }

    private async Task<DanmakuEntry[]> LoadCommentsAsync(string tvId, int durationSeconds, CancellationToken token)
    {
        if (tvId.Length < 4 || !tvId.All(char.IsAsciiDigit)) return [];
        var partCount = durationSeconds > 0
            ? Math.Clamp((int)Math.Ceiling(durationSeconds / 300.0), 1, MaxParts)
            : 12; // 60 minutes default when search card omits duration

        var a = tvId[^4..^2];
        var b = tvId[^2..];
        using var gate = new SemaphoreSlim(MaxParallelParts, MaxParallelParts);

        var tasks = Enumerable.Range(1, partCount).Select(async part =>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var url = $"https://cmts.iqiyi.com/bullet/{a}/{b}/{tvId}_300_{part}.z";
                var exchange = await http.GetExchangeAsync(url, Headers, maxBytes: 4 * 1024 * 1024,
                    cancellationToken: token, requestTimeout: TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                if (exchange.StatusCode != HttpStatusCode.OK || exchange.Payload.Content.Length < 8)
                    return new List<DanmakuEntry>();
                var xml = DecompressZlibBounded(exchange.Payload.Content);
                return ParseBulletXml(xml);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { return new List<DanmakuEntry>(); }
            finally { gate.Release(); }
        }).ToArray();

        var chunks = await Task.WhenAll(tasks).ConfigureAwait(false);
        var all = new List<DanmakuEntry>(chunks.Sum(c => c.Count));
        foreach (var chunk in chunks) all.AddRange(chunk);
        return DanmakuService.NormalizeAndDownsample(all);
    }

    internal static string DecompressZlibBounded(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxDecompressedChunkBytes)
                throw new InvalidDataException("爱奇艺弹幕分片解压体积超过安全上限。");
            output.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    internal static List<DanmakuEntry> ParseBulletXml(string xml)
    {
        var result = new List<DanmakuEntry>();
        if (string.IsNullOrWhiteSpace(xml)) return result;
        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            CheckCharacters = false,
            MaxCharactersInDocument = MaxDecompressedChunkBytes
        });

        string? content = null;
        string? showTime = null;
        string? color = null;
        string? position = null;
        var inBullet = false;

        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "bulletInfo")
                {
                    inBullet = true;
                    content = showTime = color = position = null;
                    if (!reader.Read()) break;
                    continue;
                }
                if (inBullet)
                {
                    switch (reader.LocalName)
                    {
                        case "content": content = reader.ReadElementContentAsString(); continue;
                        case "showTime": showTime = reader.ReadElementContentAsString(); continue;
                        case "color": color = reader.ReadElementContentAsString(); continue;
                        case "position": position = reader.ReadElementContentAsString(); continue;
                    }
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "bulletInfo" && inBullet)
            {
                inBullet = false;
                if (!string.IsNullOrWhiteSpace(content) &&
                    double.TryParse(showTime, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                    double.IsFinite(seconds) && seconds is >= 0 and <= 24 * 60 * 60)
                {
                    var clean = content.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (clean.Length > 0)
                    {
                        if (clean.Length > 100) clean = clean[..100];
                        var rgb = AggregateDanmakuMatching.TryParseColor(color, out var parsedRgb) ? parsedRgb : 0xFFFFFFu;
                        var mode = position switch
                        {
                            "1" => DanmakuMode.Top,
                            "2" => DanmakuMode.Bottom,
                            _ => DanmakuMode.Scroll
                        };
                        result.Add(new DanmakuEntry(seconds, clean, rgb, mode));
                    }
                }
            }
            if (!reader.Read()) break;
        }
        return result;
    }

    private static int ParseDurationSeconds(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            return seconds;
        var parts = raw.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var s))
            return m * 60 + s;
        if (parts.Length == 3 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m2) && int.TryParse(parts[2], out var s2))
            return h * 3600 + m2 * 60 + s2;
        return 0;
    }

    private static string Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.String || value.ValueKind == JsonValueKind.Number)
        ? value.ToString() ?? string.Empty : string.Empty;
}
