using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services;
using TV.Services.Playback;
using TV.Services.Cloud;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Live;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: site-probe <config path or -> <probe profile> [site keys] [--import=<url>] [--live-channel=<name>] [--vod-id=<id>] [--decode-sample]");
    return 2;
}

Console.OutputEncoding = new UTF8Encoding(false);
Environment.SetEnvironmentVariable("TV_DATA_ROOT", Path.GetFullPath(args[1]));
AppPaths.EnsureCreated();
using var services = new AppServices();
var database = services.Database;
await database.SetSettingAsync("source.autoRefresh", "false");
if (args.Contains("--allow-external", StringComparer.Ordinal)) await database.SetSettingAsync("source.allowExternalExecutables", "true");
var dns = services.Dns;
var http = services.Http;
var config = services.Config;
var repoPacks = services.RepoPacks;
var routesOnly = args.Contains("--routes-only", StringComparer.Ordinal);
foreach (var option in args.Where(a => a.StartsWith("--pack=", StringComparison.Ordinal)))
{
    var pack = await repoPacks.ImportPackAsync(option[7..]);
    Console.Error.WriteLine($"Probe pack: {pack.Id} v{pack.Version}");
}
if (args[0] != "-")
    File.Copy(args[0], AppPaths.Config);

const string ImportOption = "--import=";
if (args.Contains("--manifest-only",StringComparer.Ordinal))
{
    foreach (var option in args.Skip(2).Where(value => value.StartsWith(ImportOption,StringComparison.Ordinal)))
    {
        try
        {
            await config.ImportAsync(option[ImportOption.Length..]);
            var imported = await config.GetImportsAsync();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Groups = imported.Count,
                Backups = imported.Count(entry => !string.IsNullOrWhiteSpace(entry.BackupUrl)),
                Sites = imported.Sum(entry => entry.Document.Sites.Count),
                Lives = imported.Sum(entry => entry.Document.Lives.Count),
                PlaylistTypes = imported.SelectMany(entry => entry.Document.Lives)
                    .GroupBy(live => string.IsNullOrEmpty(live.Url)
                            ? (live.Channels.ValueKind == JsonValueKind.Array && live.Channels.GetArrayLength() > 0 ? "inline" : "empty") :
                        !Uri.TryCreate(live.Url, UriKind.Absolute,out var uri) ? "relative" :
                        uri.Scheme is "http" or "https" ? "web" : uri.Scheme == "proxy" ? "proxy" : "other")
                    .ToDictionary(group => group.Key,group => group.Count()),
                Uz = imported.Sum(entry => entry.Document.UzExtensions?.Count ?? 0)
            }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Subscription check failed: " + ex.GetType().Name);
            return 1;
        }
    }
    return 0;
}
const string DecodeOption = "--decode-sample";
const string LiveChannelOption = "--live-channel=";
const string VodIdOption = "--vod-id=";
var searchTerm = args.FirstOrDefault(a => a.StartsWith("--search-term=", StringComparison.Ordinal))?[14..];
var requestSeconds = int.TryParse(args.FirstOrDefault(a => a.StartsWith("--request-timeout=", StringComparison.Ordinal))?[18..], out var requestLimit) ? Math.Clamp(requestLimit, 2, 60) : 15;
var episodeIndex = int.TryParse(args.FirstOrDefault(a => a.StartsWith("--episode-index=", StringComparison.Ordinal))?[16..], out var episodeNumber) ? Math.Clamp(episodeNumber, 0, 10000) : 0;
var searchTerms = string.IsNullOrWhiteSpace(searchTerm) ? new[] { "山海", "庆余年", "三体", "繁花", "流浪地球" } : new[] { searchTerm };
foreach (var local in args.Where(a => a.StartsWith("--local=", StringComparison.Ordinal)))
{
    await config.ImportLocalAsync(local[8..]);
    if (routesOnly) continue;
    var installed = await repoPacks.AutoInstallForRepositoryAsync(config.ActiveUrl, config.Current);
    Console.Error.WriteLine($"Local repository: {config.Current?.Sites.Count} sites; {installed.Message}");
}
foreach (var option in args.Skip(2).Where(value => value.StartsWith(ImportOption, StringComparison.Ordinal)))
{
    var importUrl = option[ImportOption.Length..];
    await config.ImportAsync(importUrl);
    var autoPack = await repoPacks.AutoInstallForRepositoryAsync(importUrl, config.Current);
    if (autoPack.Matched)
        Console.Error.WriteLine($"RepoPack: {autoPack.Message}");
}
var document = await config.LoadAsync();
var repositoryFingerprint = RepoPackService.ComputeRepositoryFingerprint(document);
var localArgument = args.FirstOrDefault(a => a.StartsWith("--local=", StringComparison.Ordinal));
var repositoryName = args.FirstOrDefault(a => a.StartsWith("--repository-name=", StringComparison.Ordinal))?[18..] ??
    (localArgument is not null ? Path.GetFileName(Path.GetDirectoryName(localArgument[8..])) : Uri.TryCreate(config.ActiveUrl, UriKind.Absolute, out var repositoryUri) ? repositoryUri.IdnHost : "未标记仓库");
var repositoryId = args.FirstOrDefault(a => a.StartsWith("--repository-id=", StringComparison.Ordinal))?[16..] ?? repositoryFingerprint;
var decodeAllLines = args.Contains("--decode-all-lines", StringComparer.Ordinal);
var allLines = args.Contains("--all-lines", StringComparer.Ordinal) || decodeAllLines;
var decode = args.Contains(DecodeOption, StringComparer.Ordinal) || decodeAllLines;
var liveChannel = args.Skip(2).FirstOrDefault(value => value.StartsWith(LiveChannelOption, StringComparison.Ordinal))?[LiveChannelOption.Length..];
var vodId = args.Skip(2).FirstOrDefault(value => value.StartsWith(VodIdOption, StringComparison.Ordinal))?[VodIdOption.Length..];
var selected = args.Skip(2).Where(value => !value.StartsWith("--", StringComparison.Ordinal))
    .ToHashSet(StringComparer.Ordinal);
if (decode && selected.Count == 0)
{
    Console.Error.WriteLine("Choose explicit site keys for sample decoding.");
    return 2;
}
if (decode) Core.Initialize(Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64"));
// Dummy outputs have no real rendering surface for a hardware decoder.
// These samples verify source resolution and software A/V decoding, separately from WinUI hardware playback.
using var decoder = decode ? new LibVLC("--quiet", "--vout=dummy", "--aout=dummy", "--avcodec-hw=none", "--network-caching=1000") : null;
if (decode) Console.Error.WriteLine("Decode mode: software; dummy audio/video outputs");
var sites = document.Sites.Where(site => selected.Count == 0 || selected.Contains(site.Key) || selected.Contains(site.Api)).ToArray();
var lives = document.Lives.Select((source, index) => (Source: source, Key: $"live:{index + 1}"))
    .Where(entry => selected.Count == 0 || selected.Contains(entry.Key)).ToArray();
if (liveChannel is not null && (sites.Length != 0 || lives.Length != 1))
{
    Console.Error.WriteLine("Choose one live source key when selecting a channel by name.");
    return 2;
}
if (vodId is not null && (sites.Length != 1 || lives.Length != 0))
{
    Console.Error.WriteLine("Choose one VOD site key when supplying a sample ID.");
    return 2;
}
Console.Error.WriteLine($"Config {config.ActiveUrl}: {document.Sites.Count} sites, {document.Lives.Count} live sources");
if (sites.Length + lives.Length == 0) return 3;

// Match AppServices lifetimes: one runtime and provider graph per repository session.
// Starting a JVM for every site repeatedly exercises cold initialization and discards
// shared adapter state before later requests can use it.
var cloud = services.Cloud;
var router = services.Vod;
var writeLock = new object();
void Write(Row row)
{
    row.RepositoryFingerprint = repositoryFingerprint;
    row.RepositoryId = repositoryId;
    row.Repository = repositoryName ?? string.Empty;
    lock (writeLock) Console.WriteLine(JsonSerializer.Serialize(row));
}

await Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = decode ? 1 : 3 },
    async (site, _) => Write(await ProbeSiteAsync(site)));
if (!routesOnly)
    foreach (var entry in lives) Write(await ProbeLiveAsync(entry.Source, entry.Key));
return 0;

async Task<Row> ProbeSiteAsync(SourceSite site)
{
    string implementation;
    try { implementation = router.DescribeCatalog(site); }
    catch (SiteUnavailableException ex)
    {
        var unavailable = new Row(site.Key, site.Name, site.Type.ToString(), PublicAddress(site.Api), "NoRoute")
        {
            SearchEligible = router.CanSearch(site), PickerSupported = router.CanBrowse(site),
            NoticeReason = router.CatalogNotice(site)?.Reason
        };
        if (unavailable.SearchEligible || unavailable.PickerSupported || string.IsNullOrWhiteSpace(unavailable.NoticeReason))
            throw new InvalidOperationException("An unrouted site lacks a consistent notice");
        unavailable.Home = unavailable.Category = unavailable.Search = unavailable.Detail = unavailable.Play =
            new("BLOCKED", ex.Cause, new { ex.Reason });
        return unavailable;
    }
    var row = new Row(site.Key, site.Name, site.Type.ToString(), PublicAddress(site.Api), implementation)
        { SearchEligible = router.CanSearch(site), PickerSupported = router.CanBrowse(site) };
    var notice = router.CatalogNotice(site);
    row.NoticeReason = notice?.Reason;
    if (notice is not null && (row.SearchEligible || row.PickerSupported || string.IsNullOrWhiteSpace(notice.Reason) ||
            string.IsNullOrWhiteSpace(notice.Cause) || string.IsNullOrWhiteSpace(notice.Message)) ||
        !row.PickerSupported && notice is null ||
        implementation is "Unadaptable" or "InfoOnly" or "AmnsPending" && notice is null)
        throw new InvalidOperationException("Catalog availability, reason and search eligibility disagree");
    if (routesOnly) return row;

    var searchOnly = NativeVodProviderRouter.IsSearchOnly(site);
    var (home, homeError) = searchOnly ? (null, null) : await TryAsync(ct => router.GetHomeAsync(site, ct));
    row.Home = searchOnly ? Unavailable("搜索专用站") : homeError ??
        Sample($"{home!.Categories.Count} 个分类，{home.List.Count} 条推荐",
            new { Fields = Fields(home.List), Categories = home.Categories.Select(c => c.Name), Filters = FilterCount(home),
                Cards = home.List.Take(3).Select(item => new { item.Id, item.Name, item.Remarks, item.Rating, item.Year }) });
    if (homeError?.Status == "UNSUPPORTED")
    {
        row.Category = row.Search = row.Detail = row.Play = homeError;
        return row;
    }
    var candidate = FirstItem(home);
    if (home is { List.Count: 0, Categories.Count: 0 }) row.Home = row.Home with { Status = "EMPTY" };
    if (home?.List.Any(item => item.Id.StartsWith("pack-info:", StringComparison.Ordinal)) == true)
    {
        row.Home = row.Category = row.Search = row.Detail = row.Play = new("INCOMPLETE", "仅有状态说明，尚未实现播放适配");
        return row;
    }
    var isBilibili = implementation == nameof(BilibiliVodProvider);
    var category = home?.Categories.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Id) &&
        (!isBilibili || !BilibiliVodProvider.IsLoginCategory(item.Id)));
    row.Category = searchOnly ? Unavailable("搜索专用站") : new("PENDING", "首页未返回可抽样分类");
    if (category is not null)
    {
        var (first, firstError) = await TryAsync(ct => router.GetCategoryAsync(site, category.Id, 1, ct));
        var (second, secondError) = first is null || first.PageCount == 1
            ? (null, null) : await TryAsync(ct => router.GetCategoryAsync(site, category.Id, 2, ct));
        var (last, lastError) = first is { PageCount: > 2 }
            ? await TryAsync(ct => router.GetCategoryAsync(site, category.Id, first.PageCount, ct)) : (null, null);
        var repeated = first?.List.Count > 0 && second?.List.Count > 0 &&
            first.List.Select(item => item.Id).SequenceEqual(second.List.Select(item => item.Id));
        var evidence = new { category.Name, PageCount = first?.PageCount, Total = first?.Total,
            Page1 = first?.List.Count, Page2 = second?.List.Count, LastPage = last?.List.Count, SecondError = secondError, LastError = lastError };
        row.Category = firstError ?? (repeated ? new("FAIL", "第 2 页 ID 列表与第 1 页相同", evidence) :
            secondError is not null || lastError is not null ? new("BLOCKED", "部分分页请求失败", evidence) :
            Sample($"{category.Name}，第 1 页 {first!.List.Count} 条，第 2 页 {second?.List.Count.ToString() ?? "未请求"}", evidence));
        if (FirstItem(first) is { } categoryHit) candidate = categoryHit;
    }

    if (!row.SearchEligible) row.Search = Unavailable(site.Searchable == 0 ? "配置关闭搜索" : "此路由不参与搜索");
    else
    {
        var queries = new List<Evidence>();
        VodItem? firstSearchHit = null;
        foreach (var keyword in searchTerms)
        {
            var (hits, failure) = await TryAsync(ct => router.SearchAsync(site, keyword, 1, ct));
            queries.Add(failure is not null ? failure with { Summary = $"{keyword}：{failure.Summary}" } :
                new(hits!.List.Count > 0 ? "SAMPLE" : "EMPTY", $"{keyword}：{hits.List.Count} 条", Fields(hits.List)));
            firstSearchHit ??= FirstItem(hits);
        }
        var samples = queries.Count(query => query.Status == "SAMPLE");
        row.Search = new(samples > 0 && queries.All(q => q.Status is "SAMPLE" or "EMPTY") ? "SAMPLE" : queries.All(q => q.Status == "EMPTY") ? "EMPTY" : "BLOCKED",
            string.Join("；", queries.Select(query => query.Summary)), queries);
        candidate = firstSearchHit ?? candidate;
    }

    var sampleId = vodId ?? candidate?.Id;
    if (string.IsNullOrWhiteSpace(sampleId)) return row;
    var (detail, detailError) = await TryAsync(ct => router.GetDetailAsync(site, sampleId, ct));
    if (detail is null)
    {
        row.Detail = detailError!;
        return row;
    }
    var lines = PlaybackParsing.ParseLines(detail);
    var externalPage = NativeVodProviderRouter.CatalogPage(site, detail) != null;
    row.Detail = new(lines.Any(l => l.Episodes.Count > 0) ? "SAMPLE" : externalPage ? "CATALOG" : "INCOMPLETE", $"{detail.Name}，{lines.Count} 条线路，{lines.Sum(line => line.Episodes.Count)} 集",
        new { ItemId = sampleId, SampledEpisodeIndex = episodeIndex, Fields = Fields([detail]),
            Metadata = new { detail.Year, detail.Area, detail.TypeName, detail.Remarks, detail.Rating, detail.Actor, detail.Director },
            Lines = lines.Select(line => new { line.Name, Count = line.Episodes.Count, Names = line.Episodes.Take(3).Select(episode => episode.Name) }) });
    if (externalPage && !lines.Any(l => l.Episodes.Count > 0))
    {
        row.Play = new("EXTERNAL", "仅提供原站入口，未解析或播放媒体");
        return row;
    }
    var resolved = new List<Evidence>();
    var decodedLines = new List<Evidence>();
    Evidence? playbackProof = null;
    var sampledLines = lines.Where(line => line.Episodes.Count > 0).Take(allLines ? int.MaxValue : 3).ToArray();
    foreach (var line in sampledLines)
    {
        if (episodeIndex >= line.Episodes.Count) { resolved.Add(new("PENDING", $"{line.Name} 没有所选第 {episodeIndex + 1} 集")); continue; }
        var address = line.Episodes[episodeIndex].Url;
        if (address.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            resolved.Add(new("BLOCKED", $"{line.Name} 磁力资源，未启动下载或联网取流"));
            continue;
        }
        if (IsCloudAddress(address))
        {
            resolved.Add(new("BLOCKED", $"{line.Name} 需网盘会话"));
            continue;
        }
        if (decoder is not null && (decodeAllLines || playbackProof?.Status != "SAMPLE"))
        {
            var request = new PlaybackRequest
            {
                Kind = NativeVodProviderRouter.IsLiveRoom(site) ? PlaybackKind.Live : PlaybackKind.Vod,
                Title = detail.Name, Url = address,
                SiteKey = site.Key, VodId = sampleId, Item = detail, Lines = lines.ToList(),
                LineIndex = lines.ToList().IndexOf(line), EpisodeIndex = episodeIndex,
                Headers = site.GetHeaders().ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase)
            };
            var (media, mediaError) = await TryAsync(ct => services.Playback.ResolveAsync(request, new QualityOption("自动", 0), ct));
            var proof = mediaError ?? await DecodeAsync(decoder, media!.Url, media.Headers,
                live: request.Kind == PlaybackKind.Live, audioTracks: media.AudioTracks, audioOnly: media.IsMusic);
            if (media is not null && proof.Status != "SAMPLE" && Uri.TryCreate(media.Url, UriKind.Absolute, out var failedMedia) && failedMedia.Scheme is "http" or "https")
            {
                var head = await http.ReadHeadBytesAsync(failedMedia, media.Headers, maxBytes: 4096,
                    requestTimeout: TimeSpan.FromSeconds(5));
                var text = head is null ? string.Empty : Encoding.UTF8.GetString(head).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
                var format = head is null ? "未读到数据" : text.StartsWith("#EXTM3U", StringComparison.Ordinal) ? "HLS" :
                    text.StartsWith("<", StringComparison.Ordinal) ? "XML/HTML" : text.StartsWith("{", StringComparison.Ordinal) || text.StartsWith("[", StringComparison.Ordinal) ? "JSON" : "二进制/其他";
                var (exchange, exchangeError) = await TryAsync(ct => http.GetExchangeAsync(media.Url, media.Headers,
                    maxBytes: 4096, cancellationToken: ct, requestTimeout: TimeSpan.FromSeconds(5), skipBodyForContentType: _ => true));
                var playlistLines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var masterVariants = playlistLines.Count(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal));
                var playlistUris = playlistLines.Count(line => !line.StartsWith('#'));
                string? keyMethod = null, keyType = null, keyFailure = null, segmentFailure = null;
                int? keyLength = null, segmentLength = null, segmentStatus = null;
                bool? segmentTs = null, segmentUriValid = null;
                if (format == "HLS")
                {
                    var keyTag = playlistLines.FirstOrDefault(line => line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase));
                    keyMethod = keyTag?.Split(',').Select(value => value.Trim()).FirstOrDefault(value => value.StartsWith("METHOD=", StringComparison.OrdinalIgnoreCase))?[7..];
                    var keyMatch = keyTag is null ? Match.Empty : Regex.Match(keyTag, "(?:^|,)\\s*URI=\\\"([^\\\"]+)\\\"", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                    if (keyMatch.Success && Uri.TryCreate(failedMedia, keyMatch.Groups[1].Value, out var keyUri) && keyUri.Scheme is "http" or "https")
                    {
                        var (key, error) = await TryAsync(ct => http.GetBytesAsync(keyUri.AbsoluteUri, media.Headers, maxBytes: 64, cancellationToken: ct, requestTimeout: TimeSpan.FromSeconds(5)));
                        keyLength = key?.Content.Length;
                        keyType = key?.ContentType;
                        keyFailure = error?.Data?.GetType().GetProperty("ExceptionType")?.GetValue(error.Data)?.ToString();
                    }
                    if (playlistLines.FirstOrDefault(line => !line.StartsWith('#')) is { } segment)
                    {
                        segmentUriValid = Uri.TryCreate(failedMedia, segment, out var segmentUri) && segmentUri.Scheme is "http" or "https";
                        if (segmentUriValid == true)
                        {
                            try
                            {
                                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                                using var segmentRequest = new HttpRequestMessage(HttpMethod.Get, segmentUri);
                                segmentRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 511);
                                foreach (var (name, value) in media.Headers) segmentRequest.Headers.TryAddWithoutValidation(name, value);
                                using var response = await client.SendAsync(segmentRequest, HttpCompletionOption.ResponseHeadersRead);
                                segmentStatus = (int)response.StatusCode;
                                await using var content = await response.Content.ReadAsStreamAsync();
                                var bytes = new byte[512];
                                var count = 0;
                                while (count < bytes.Length && await content.ReadAsync(bytes.AsMemory(count, bytes.Length - count)) is var read && read > 0) count += read;
                                segmentLength = count;
                                segmentTs = count >= 376 && bytes[0] == 0x47 && bytes[188] == 0x47;
                            }
                            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                            {
                                segmentFailure = ex.GetType().Name;
                            }
                        }
                    }
                }
                proof = proof with { Data = new { Decode = proof.Data, ResolvedHost = failedMedia.Host,
                    ResolvedPort = failedMedia.Port, HttpStatus = exchange is null ? (int?)null : (int)exchange.StatusCode,
                    HttpFailure = exchangeError, Scheme = failedMedia.Scheme, HeaderNames = media.Headers.Keys,
                    HeadBytes = head?.Length, HeadFormat = format, HlsMasterVariants = masterVariants,
                    HlsMediaSegments = Math.Max(0, playlistUris - masterVariants),
                    HlsEndlist = text.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal),
                    HlsEncrypted = text.Contains("#EXT-X-KEY:", StringComparison.Ordinal),
                    HlsKeyMethod = keyMethod, HlsKeyBytes = keyLength, HlsKeyType = keyType, HlsKeyFailure = keyFailure,
                    HlsSegmentBytes = segmentLength, HlsSegmentTs = segmentTs, HlsSegmentUriValid = segmentUriValid,
                    HlsSegmentStatus = segmentStatus, HlsSegmentFailure = segmentFailure,
                    HlsByteRanges = text.Contains("#EXT-X-BYTERANGE:", StringComparison.Ordinal),
                    HlsHeadTruncated = head?.Length == 4096 } };
            }
            playbackProof = proof;
            decodedLines.Add(proof);
            resolved.Add(proof with { Summary = $"{line.Name}：{proof.Summary}" });
            continue;
        }
        if (site.Type is not (3 or 4))
        {
            resolved.Add(Sample($"{line.Name}：{AddressType(address)}"));
            continue;
        }
        var (play, failure) = await TryAsync(ct => router.ResolvePlayAsync(site, line.Name, address, detail.CloudProvider, ct));
        resolved.Add(failure is not null ? failure with { Summary = $"{line.Name}：{failure.Summary}" } :
            Sample($"{line.Name}：{AddressType(play!.Url)}，parse={play.Parse}，jx={play.Jx}",
                new { HeaderNames = play.Headers.Keys, Subtitles = play.Subtitles?.Count, AudioTracks = play.AudioTracks?.Count,
                    Heights = play.ProviderVideoHeights?.OrderDescending() }));
    }
    row.Play = new(decodeAllLines ? decodedLines.Count == sampledLines.Length && decodedLines.Count > 0 && decodedLines.All(p => p.Status == "SAMPLE")
            ? "SAMPLE" : decodedLines.Any(p => p.Status == "SAMPLE") ? "PARTIAL" : "BLOCKED" :
        playbackProof is { Status: "BLOCKED" } ? "BLOCKED" : playbackProof?.Status == "SAMPLE" ? "SAMPLE" :
        resolved.Any(x => x.Status == "SAMPLE") ? "RESOLVED" : resolved.Count == 0 ? "PENDING" : "BLOCKED",
        resolved.Count == 0 ? "详情未返回可抽样剧集" : string.Join("；", resolved.Select(x => x.Summary)), resolved);
    return row;
}

async Task<Row> ProbeLiveAsync(LiveSource source, string key)
{
    var row = new Row(key, source.Name, "live", PublicAddress(source.Url), "LiveService")
    {
        Search = Unavailable("直播列表协议无搜索接口")
    };
    var (channels, error) = await TryAsync(ct => new LiveService(http).LoadAsync([source], ct));
    if (channels is null)
    {
        row.Home = error!;
        return row;
    }
    var groups = channels.GroupBy(c => c.Group).ToArray();
    row.Home = Sample($"{channels.Count} 条频道线路");
    row.Category = Sample($"{groups.Length} 个分组", groups.Select(g => new { Name = g.Key, Count = g.Count() }));
    var channelsWithoutUpdate = channels.Where(channel => channel.Group != "列表更新时间");
    var sample = liveChannel is null
        ? channelsWithoutUpdate.FirstOrDefault(channel => !channel.Name.EndsWith("测试", StringComparison.Ordinal))
            ?? channelsWithoutUpdate.FirstOrDefault() ?? channels[0]
        : channels.FirstOrDefault(channel => string.Equals(channel.Name, liveChannel, StringComparison.OrdinalIgnoreCase));
    if (sample is null)
    {
        row.Detail = new("PENDING", $"未找到指定频道 {liveChannel}");
        return row;
    }
    var (program, epgFailure) = decode && sample.EpgUrl.Length > 0
        ? await TryAsync(ct => new EpgService(http).GetCurrentProgramAsync(sample, ct)) : (null, null);
    row.Detail = Sample($"抽样频道 {sample.Name}", new { sample.Group, HasLogo = sample.Logo.Length > 0,
        HasEpg = sample.EpgUrl.Length > 0, ProgramMatched = program is not null, EpgFailure = epgFailure, HeaderNames = sample.Headers.Keys });
    Evidence? playback = null;
    if (decoder is not null)
    {
        playback = Uri.TryCreate(sample.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && !uri.IsLoopback
            ? await DecodeAsync(decoder, cloud.ProxyMedia(new CloudPlayResult(sample.Url, sample.Headers)),
                new Dictionary<string, string>(), live: true)
            : await DecodeAsync(decoder, sample.Url, sample.Headers, live: true);
    }
    row.Play = playback ?? new("RESOLVED", $"抽样线路 {AddressType(sample.Url)}，待客户端实播");
    return row;
}

static async Task<Evidence> DecodeAsync(LibVLC decoder, string address, IReadOnlyDictionary<string, string> headers,
    bool live = false, IReadOnlyList<Uri>? audioTracks = null, bool audioOnly = false)
{
    if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "rtmp" or "rtmps"))
        return Unavailable("后台解码抽样仅支持 HTTP(S)/RTMP(S) 媒体");
    live |= uri.Scheme is "rtmp" or "rtmps";
    using var player = new MediaPlayer(decoder);
    using var media = new Media(decoder, uri);
    media.AddOption(":avcodec-hw=none");
    media.AddOption(":http-reconnect=true");
    if (audioOnly) media.AddOption(":no-video");
    if (headers.TryGetValue("User-Agent", out var agent)) media.AddOption(":http-user-agent=" + agent);
    if (headers.TryGetValue("Referer", out var referer)) media.AddOption(":http-referrer=" + referer);
    foreach (var track in audioTracks ?? []) media.AddSlave(MediaSlaveType.Audio, 3, track);
    var elapsed = Stopwatch.StartNew();
    if (!player.Play(media)) return new("BLOCKED", "LibVLC 未接受媒体");
    long? firstFrameAt = null;
    long frameSpan = 0;
    var decodedVideo = 0;
    var playedAudio = 0;
    var decodedAudio = 0;
    var verified = false;
    var timeLimit = TimeSpan.FromSeconds(live ? 22 : 14);
    while (elapsed.Elapsed < timeLimit && player.State is not (VLCState.Error or VLCState.Ended))
    {
        var stats = media.Statistics;
        if (stats.DecodedVideo > decodedVideo)
        {
            var now = elapsed.ElapsedMilliseconds;
            firstFrameAt ??= now;
            frameSpan = now - firstFrameAt.Value;
            decodedVideo = stats.DecodedVideo;
        }
        playedAudio = Math.Max(playedAudio, stats.PlayedAudioBuffers);
        decodedAudio = Math.Max(decodedAudio, stats.DecodedAudio);
        var hasAudio = player.AudioTrack >= 0 || decodedAudio > 0 || playedAudio > 0;
        var hasVideo = player.VideoTrack >= 0 || decodedVideo > 0;
        var audioProgress = decodedAudio > 0 || playedAudio > 0;
        // Some live FLV streams leave the reported time at zero while frames continue to decode.
        verified = audioOnly || !hasVideo && hasAudio ? player.Time >= 3500 && audioProgress :
            decodedVideo > 0 && (!hasAudio || audioProgress) && (player.Time >= 3500 || live && frameSpan >= 3500);
        if (verified) break;
        await Task.Delay(150);
    }
    var metrics = new { Decoder = "software", VideoOutput = "dummy", AudioOutput = "dummy",
        TimeMs = player.Time, VideoTrack = player.VideoTrack, AudioTrack = player.AudioTrack,
        DecodedVideo = decodedVideo, DecodedAudio = decodedAudio, PlayedAudioBuffers = playedAudio, FirstFrameMs = firstFrameAt,
        FrameSpanMs = frameSpan, State = player.State.ToString() };
    player.Stop();
    var summary = audioOnly ? $"音频时钟 {metrics.TimeMs}ms，{playedAudio} 音频缓冲" :
        $"后台解码 {metrics.TimeMs}ms，{decodedVideo} 视频帧";
    return verified ? Sample(summary, metrics) : new("BLOCKED", $"{summary}，{metrics.State}", metrics);
}

static VodItem? FirstItem(CmsResponse? response) =>
    response?.List.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Name));

static object Fields(IEnumerable<VodItem> items) => new
{
    Poster = items.Count(i => !string.IsNullOrWhiteSpace(i.Picture)),
    Title = items.Count(i => !string.IsNullOrWhiteSpace(i.Name)),
    Remarks = items.Count(i => !string.IsNullOrWhiteSpace(i.Remarks)),
    Rating = items.Count(i => !string.IsNullOrWhiteSpace(i.Rating)),
    Year = items.Count(i => !string.IsNullOrWhiteSpace(i.Year)),
    Area = items.Count(i => !string.IsNullOrWhiteSpace(i.Area)),
    Type = items.Count(i => !string.IsNullOrWhiteSpace(i.TypeName)),
    Actor = items.Count(i => !string.IsNullOrWhiteSpace(i.Actor)),
    Director = items.Count(i => !string.IsNullOrWhiteSpace(i.Director)),
    Plot = items.Count(i => !string.IsNullOrWhiteSpace(i.Description))
};

static int FilterCount(CmsResponse payload) =>
    payload.Filters.ValueKind == JsonValueKind.Object ? payload.Filters.EnumerateObject().Count() : 0;

static string PublicAddress(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
    ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
    : value;

static string AddressType(string value) => PlayUrlResolver.IsDirectMediaUrl(value) ? "直链" :
    Uri.TryCreate(value, UriKind.Absolute, out var uri) ? $"{uri.Scheme} 地址" : "站点内部 ID";

static bool IsCloudAddress(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
    (uri.Scheme == "cloud" || uri.IdnHost is "pan.baidu.com" or "pan.quark.cn" or "drive.uc.cn" or
        "alipan.com" or "www.alipan.com" or "aliyundrive.com" or "www.aliyundrive.com");

async Task<(T?, Evidence?)> TryAsync<T>(Func<CancellationToken, Task<T>> operation) where T : class?
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(requestSeconds));
    try { return (await operation(deadline.Token), null); }
    catch (Exception ex)
    {
        var status = Regex.Match(ex.Message, @"(?i)(?:\bHTTP\b|status(?:\s+code)?|状态)[\s:：=(]{0,4}(?<code>[45]\d{2})\b");
        var label = ex switch
        {
            SiteUnavailableException unavailable => unavailable.Message,
            OperationCanceledException or TimeoutException => "超时",
            HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
            HttpRequestException { InnerException: SocketException socket } => $"网络 {socket.SocketErrorCode}",
            _ when ex.Message.Contains("验证码", StringComparison.Ordinal) => "需要验证码",
            _ when ex.Message.Contains("登录", StringComparison.Ordinal) => "需要登录",
            HttpRequestException requestError => "网络/传输 " + requestError.HttpRequestError,
            InvalidDataException when ex.Message.StartsWith("百度详情接口未返回 collNum/items", StringComparison.Ordinal) => "百度详情未提供剧集数据（cmd=451）",
            _ when status.Success => $"上游状态 {status.Groups["code"].Value}",
            _ => ex.GetType().Name
        };
        return (null, new(ex is SiteUnavailableException ? "UNSUPPORTED" : "BLOCKED", label, new
        {
            ExceptionType = ex.GetType().Name,
            HttpStatus = ex is HttpRequestException requestFailure ? (int?)requestFailure.StatusCode : null,
            HttpFailureKind = ex is HttpRequestException httpFailure ? httpFailure.HttpRequestError.ToString() : null,
            UnavailableReason = (ex as SiteUnavailableException)?.Reason,
            AdapterErrorType = ex.Data["adapterErrorType"] as string,
            AdapterPhase = ex.Data["adapterPhase"] as string,
            AdapterErrorSymbol = ex.Data["adapterErrorSymbol"] as string,
            AdapterErrorMember = ex.Data["adapterErrorMember"] as string,
            AdapterErrorSite = ex.Data["adapterErrorSite"] as string
        }));
    }
}

static Evidence Sample(string summary, object? data = null) => new("SAMPLE", summary, data);
static Evidence Unavailable(string reason) => new("N/A", reason);

sealed record Evidence(string Status, string Summary, object? Data = null);

sealed record Row(string Key, string Name, string Type, string Api, string Implementation)
{
    public bool SearchEligible { get; set; }
    public bool PickerSupported { get; set; }
    public string? NoticeReason { get; set; }
    public string RepositoryFingerprint { get; set; } = string.Empty;
    public string RepositoryId { get; set; } = string.Empty;
    public string Repository { get; set; } = string.Empty;
    public Evidence Home { get; set; } = new("PENDING", "待抽样");
    public Evidence Category { get; set; } = new("PENDING", "待抽样");
    public Evidence Search { get; set; } = new("PENDING", "待抽样");
    public Evidence Detail { get; set; } = new("PENDING", "缺少可抽样片目");
    public Evidence Play { get; set; } = new("PENDING", "待解析和实播");
}
