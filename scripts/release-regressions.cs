using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using LibVLCSharp.Shared;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections.Peer;
using TV.Models;
using TV.Services;
using TV.Services.AI;
using TV.Services.Casting;
using TV.Services.Cloud;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Library;
using TV.Services.Live;
using TV.Services.Maintenance;
using TV.Services.Metadata;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Spider;
using TV.Services.Updates;
using TV.Services.Vod;
using TV.Services.Vod.Native;

Environment.SetEnvironmentVariable("TV_DATA_ROOT", Path.Combine(args[0], "profile"));
AppPaths.EnsureCreated();
var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
    checks++;
}
async Task CheckThrows<T>(Func<Task> action, string label) where T : Exception
{
    try { await action(); }
    catch (T) { Check(true, label); return; }
    throw new InvalidOperationException(label);
}

if (args.Length == 5 && args[1] == "--widget-probe")
{
    try
    {
        await WidgetRegressions.ProbeAsync(args[2], int.Parse(args[3], CultureInfo.InvariantCulture),
            int.Parse(args[4], CultureInfo.InvariantCulture));
    }
    catch (Exception ex) when (ex is InvalidDataException or OperationCanceledException or
        TimeoutException or ArgumentOutOfRangeException)
    {
        var message = new string(ex.Message.Where(c => !char.IsControl(c)).Take(200).ToArray());
        Console.Error.WriteLine("Widget probe failed: " + message);
        Environment.ExitCode = 1;
    }
    return;
}
var decodeToMemory = args.Contains("--decode-to-memory", StringComparer.Ordinal);
var clockIndex = Array.IndexOf(args, "--split-clock");
if (clockIndex >= 0)
{
    await SplitClockRegressions.RunAsync(args[clockIndex+1], args[clockIndex+2],
        int.Parse(args[clockIndex+3], CultureInfo.InvariantCulture), decodeToMemory, Check);
    Console.WriteLine($"{checks} split-clock checks passed");
    return;
}
var stressIndex = Array.IndexOf(args, "--playback-stress");
if (stressIndex >= 0)
{
    await PlaybackStabilityRegressions.RunAsync(args[stressIndex + 1], args[0], int.Parse(args[stressIndex + 2], CultureInfo.InvariantCulture), Check,
        args.Contains("--playback-stress-auto-quality", StringComparer.Ordinal), decodeToMemory: decodeToMemory);
    Console.WriteLine($"{checks} playback stress checks passed");
    return;
}
if (args.Contains("--preferences-only",StringComparer.Ordinal))
{
    await SiteLinkRegressions.CheckPreferencesAsync(Check);
    await CommentRegressions.RunAsync(Check);
    await SearchRegressions.RunAsync(Check);
    Console.WriteLine($"{checks} preference, comment and search checks passed");
    return;
}
var database = new DatabaseService();
if (args.Contains("--shader-only", StringComparer.Ordinal))
{
    ShaderRegressions.Run(Check);
    Console.WriteLine($"{checks} shader checks passed");
    return;
}
if (args.Contains("--repository-adaptation-only", StringComparer.Ordinal))
{
    await RepositoryAdaptationRegressions.RunAsync(args[0], Check);
    Console.WriteLine($"{checks} repository adaptation checks passed");
    return;
}
if (!args.Contains("--widgets-only", StringComparer.Ordinal))
{
    DesktopRegressions.Run(Check);
    if (args.Contains("--desktop-only", StringComparer.Ordinal))
    {
        Console.WriteLine($"{checks} desktop checks passed");
        return;
    }
}
await WidgetRegressions.RunAsync(Check, args.Contains("--widget-network", StringComparer.Ordinal),
    args.Contains("--published-widgets", StringComparer.Ordinal));
if (args.Contains("--widgets-only", StringComparer.Ordinal))
{
    Console.WriteLine($"{checks} widget checks passed");
    return;
}
{
    using var origin = new SegmentFixture();
    using var proxy = new CloudMediaProxy();
    using var client = new HttpClient();
    var playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\n0.ts\n#EXTINF:4,\n1.ts\n#EXT-X-ENDLIST";
    var url = proxy.Register(new CloudPlayResult(origin.BaseUrl + "movie.m3u8", new Dictionary<string, string>(),
        "application/vnd.apple.mpegurl"), null, 2, 2, playlist);
    var text = await client.GetStringAsync(url);
    var firstSegment = text.Split('\n').First(line => line.StartsWith("http", StringComparison.Ordinal));
    for (var i = 0; i < 50 && origin.Count(0) == 0; i++) await Task.Delay(10);
    using var request = new HttpRequestMessage(HttpMethod.Get, firstSegment);
    request.Headers.Range = new RangeHeaderValue(0, null);
    using var response = await client.SendAsync(request);
    var bytes = await response.Content.ReadAsByteArrayAsync();
    Check(bytes.Length == 32 * 1024 && bytes.All(value => value == 0) && origin.Count(0) == 1,
        "An HLS bytes=0- request reuses its prefetched segment without a duplicate upstream download");
}
foreach (var inlineManifest in new[] { true, false })
{
    var playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\n0.ts\n#EXTINF:4,\n1.ts\n#EXT-X-ENDLIST";
    using var origin = new SegmentFixture(playlist);
    using var proxy = new CloudMediaProxy();
    using var client = new HttpClient();
    var url = proxy.Register(new CloudPlayResult(origin.BaseUrl + "child.m3u8", new Dictionary<string, string>(),
        "application/vnd.apple.mpegurl"), null, 2, 2, inlineManifest ? playlist : null);
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    request.Headers.UserAgent.ParseAdd(SeekThumbnailService.PreviewUserAgent);
    using var response = await client.SendAsync(request);
    await response.Content.ReadAsStringAsync();
    await Task.Delay(100);
    Check(origin.Count(0) == 0 && origin.Count(1) == 0,
        "Preview playlist reads cannot start playback segment prefetch (inline=" + inlineManifest + ")");
    var rewritten = await response.Content.ReadAsStringAsync();
    using var scan = new HttpRequestMessage(HttpMethod.Get, rewritten.Split('\n').First(line => line.StartsWith("http", StringComparison.Ordinal)).Trim());
    scan.Headers.UserAgent.ParseAdd(SeekThumbnailService.SegmentPreviewUserAgent);
    using var scanResponse = await client.SendAsync(scan, HttpCompletionOption.ResponseHeadersRead);
    var sequential = scanResponse.Headers.AcceptRanges.Contains("none") && scanResponse.Content.Headers.ContentLength is null;
    var scanBytes = await scanResponse.Content.ReadAsByteArrayAsync();
    Check(sequential && scanBytes.Length == 32768 && origin.Count(0) == 1 && origin.Count(1) == 0,
        "Short TS preview returns exactly one complete sequential segment without warming the main stream (inline=" + inlineManifest + ")");
}
{
    var timeline = new PlayerSnapshot(VLCState.Playing, true, 1000, 5000, true, 100, [], [], -1, -1, null, 1);
    Check(timeline.CanControlTimeline && (timeline with { State = VLCState.Paused }).CanControlTimeline &&
          !(timeline with { State = VLCState.Ended }).CanControlTimeline &&
          !(timeline with { State = VLCState.Error }).CanControlTimeline &&
          !(timeline with { State = VLCState.Stopped }).CanControlTimeline,
        "Completed, stopped and failed media cannot advertise a controllable native timeline");
}
// Audit cases deliberately exercise cancellation and synchronous completion boundaries.
using (var emptyDns = new DnsResolverService(database))
using (var emptyPacks = new RepoPackService(new SourceHttpClient(new StaticTextFixture("{}")), emptyDns,
    Path.Combine(args[0], "empty-packs")))
{
    Check(emptyPacks.InstalledPacks.Count == 0,
        "A clean release profile contains no repository or installed adaptation pack");
}
Check(SourceHttpClient.IsPublicHttpAddress(new Uri("https://example.invalid/media")) &&
      !SourceHttpClient.IsPublicHttpAddress(new Uri("https://127.0.0.1/media")) &&
      !SourceHttpClient.IsPublicHttpAddress(new Uri("https://10.0.0.2/media")) &&
      !SourceHttpClient.IsPublicHttpAddress(new Uri("https://[::1]/media")) &&
      !SourceHttpClient.IsPublicHttpAddress(new Uri("https://user:pass@example.invalid/media")),
    "Public HTTP validation rejects loopback, private networks and userinfo");
{
    var magnet = (MagnetPlayback)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MagnetPlayback));
    var request = new PlaybackRequest { Url = "magnet:test", Magnet = magnet };
    Check(ReferenceEquals(request.Copy().Magnet, magnet), "PlaybackRequest.Copy preserves the magnet input");
    var item = new VodItem();
    item.SourceShares.Add(new SourceShareEntry("source", new Uri("https://example.invalid/share"), "ok"));
    var copy = item.Copy();
    copy.SourceShares.Clear();
    Check(item.SourceShares.Count == 1 && !ReferenceEquals(item.SourceShares, copy.SourceShares),
        "VodItem.Copy does not share mutable source-share lists");
}
{
    var nested = "{}";
    for (var i = 0; i < 18; i++) nested = JsonSerializer.Serialize(nested);
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(nested));
    Check(HeaderValueParser.Parse(document.RootElement).Count == 0,
        "Nested JSON header strings stop at the recursion safety limit");
}
Check(SecretStore.Unprotect(SecretStore.Protect("  password with spaces  ")) == "  password with spaces  ",
    "DPAPI secrets preserve leading and trailing password spaces");
{
    var ladder = new[] { new QualityOption("1080p", 1080) { ProviderId = 1 }, new QualityOption("720p", 720) { ProviderId = 2 } };
    Check(AdaptiveQualityLadder.FindNextLower(ladder, null, 900).Option?.Height == 720 &&
          AdaptiveQualityLadder.FindNextLower(ladder, null, 500).Option is null,
        "Adaptive quality never upgrades a non-standard height while stepping down");
}
{
    var zipPath = Path.Combine(args[0], "unsafe-pack.zip");
    if (File.Exists(zipPath)) File.Delete(zipPath);
    using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
    using (var entry = archive.CreateEntry("payload.exe.").Open())
    {
        entry.Write([1, 2, 3], 0, 3);
    }
    var destination = Path.Combine(args[0], "unsafe-pack");
    await CheckThrows<InvalidDataException>(() => Task.Run(() => RepoPackService.ExtractZipSafely(zipPath, destination)),
        "RepoPack extraction rejects trailing-dot executable extensions");
}
{
    var backup = Path.Combine(args[0], "unsafe-backup.json");
    await File.WriteAllTextAsync(backup, "{\"schemaVersion\":1,\"settings\":{\"source.allowExternalExecutables\":\"true\",\"downloads.defaultFolder\":\"C:/unsafe\"}}");
    var imported = await database.ImportUserDataBackupAsync(backup);
    Check(imported.SettingsCount == 0 && await database.GetSettingAsync("source.allowExternalExecutables") is null &&
          await database.GetSettingAsync("downloads.defaultFolder") is null,
        "Backup import cannot enable external code or redirect cleanup folders");
    await database.SetSettingAsync("cloud.saved.example", "cached-value");
    Check((await database.GetSettingsByPrefixAsync("cloud.saved.")).Any(pair => pair.Key == "cloud.saved.example" && pair.Value == "cached-value"),
        "Cleanup inspection lists non-sensitive cloud.saved metadata");
}
// Audit cases deliberately exercise cancellation and synchronous completion boundaries.
{
    var longCues = SubtitleFileCodec.ParseVttOrSrt("1\n90:12.500 --> 92:00.000\nminutes\n\n2\n25:00:00,000 --> 25:00:01,000\nhours\n\nNOTE comment\nnot a cue");
    Check(longCues.Count == 2, "Subtitle parser retains long-minute and long-hour cues while skipping NOTE blocks");
    Check(longCues[0].Start == TimeSpan.FromMinutes(90) + TimeSpan.FromSeconds(12.5) &&
          longCues[1].Start == TimeSpan.FromHours(25), "Subtitle timestamps accept long WebVTT minutes and 24h+ SRT");
    var ass = SubtitleFileCodec.ParseAss("Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,{\\p1}m 0 0 l 1 1\nDialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,{\\b1}visible");
    Check(ass.Count == 1 && ass[0].Text == "visible", "ASS vector drawings are excluded from translatable subtitle text");
    var utf32Path = Path.Combine(args[0], "utf32.srt");
    var utf32Bom = new byte[] { 0xFF, 0xFE, 0, 0 }.Concat(Encoding.UTF32.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nutf32")).ToArray();
    await File.WriteAllBytesAsync(utf32Path, utf32Bom);
    Check(SubtitleFileCodec.ReadSubtitleText(utf32Path).Contains("utf32"), "UTF-32 LE subtitle BOM is not misread as UTF-16");
    Check(BailianSubtitleService.IsAliyunHttpsUrl("https://dashscope-result.oss-cn-beijing.aliyuncs.com/result.json") &&
          !BailianSubtitleService.IsAliyunHttpsUrl("http://dashscope-result.oss-cn-beijing.aliyuncs.com/result.json") &&
          !BailianSubtitleService.IsAliyunHttpsUrl("https://aliyuncs.com.evil.invalid/result.json"),
        "Bailian upload and transcription URLs require an Aliyun HTTPS origin");
}
// Audit cases deliberately exercise cancellation and synchronous completion boundaries.
{
    var pending = new ConcurrentDictionary<string, Lazy<Task<int>>>(StringComparer.Ordinal);
    var calls = 0;
    var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<int> Fetch() { Interlocked.Increment(ref calls); return source.Task; }
    using var cancel = new CancellationTokenSource();
    var first = SharedRequests.ReadAsync(pending, "same", Fetch, cancel.Token);
    var second = SharedRequests.ReadAsync(pending, "same", Fetch);
    cancel.Cancel();
    await CheckThrows<OperationCanceledException>(() => first, "Cancelling one shared reader cancels only its wait");
    var third = SharedRequests.ReadAsync(pending, "same", Fetch);
    Check(calls == 1 && pending.Count == 1, "A cancelled reader retains the in-flight request for other readers");
    source.SetResult(7);
    Check(await second == 7 && await third == 7, "Remaining shared readers receive the same completed result");
    await CheckThrows<IOException>(() => SharedRequests.ReadAsync<int>(pending, "sync", () => throw new IOException()),
        "A synchronous shared factory failure is returned as a failed task");
    Check(await SharedRequests.ReadAsync(pending, "sync", () => Task.FromResult(9)) == 9 && !pending.ContainsKey("sync"),
        "Synchronous failure and success both remove their pending entry so retry remains possible");
    var upper = new TaskCompletionSource<int>();
    var lower = new TaskCompletionSource<int>();
    var a = SharedRequests.ReadAsync(pending, "/Guide", () => upper.Task);
    var b = SharedRequests.ReadAsync(pending, "/guide", () => lower.Task);
    upper.SetResult(1); lower.SetResult(2);
    Check(await a == 1 && await b == 2, "Shared URL requests preserve case-sensitive paths");
}
{
    var folder = Path.Combine(args[0], "scan");
    Directory.CreateDirectory(folder);
    await File.WriteAllBytesAsync(Path.Combine(folder, "one.mp4"), [1]);
    await File.WriteAllBytesAsync(Path.Combine(folder, "two.mp4"), [2]);
    var capped = LocalMediaService.ScanFolder(folder, default, maximumFiles: 1);
    var missing = LocalMediaService.ScanFolder(Path.Combine(folder, "missing"), default);
    var full = LocalMediaService.ScanFolder(folder, default);
    Check(!capped.Complete && capped.Files.Count == 1 && !missing.Complete && full.Complete && full.Files.Count == 2,
        "Directory scans distinguish capped and inaccessible results from a complete snapshot");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await CheckThrows<OperationCanceledException>(() => Task.Run(() => LocalMediaService.ScanFolder(folder, cancelled.Token)),
        "Cancellation is checked during directory enumeration");
    using var local = new LocalMediaService(database);
    var otherFolder = Path.Combine(args[0], "scan-other");
    Directory.CreateDirectory(otherFolder);
    await Task.WhenAll(local.AddFolderAsync(folder), local.AddFolderAsync(otherFolder));
    Check((await local.GetFoldersAsync()).Contains(folder) && (await local.GetFoldersAsync()).Contains(otherFolder),
        "Concurrent folder registrations preserve both entries");
    await local.ClearIndexAsync();
    var largeFolder = Path.Combine(args[0], "scan-capped");
    Directory.CreateDirectory(largeFolder);
    for (var i = 0; i < 5001; i++) File.WriteAllBytes(Path.Combine(largeFolder, $"{i:D5}.mp4"), [1]);
    await database.SaveLocalFilesAsync([new LocalMediaEntry(Path.Combine(largeFolder, "previous.mp4"), "previous", largeFolder, 1, DateTimeOffset.UtcNow)], null);
    await local.AddFolderAsync(largeFolder);
    Check(await database.CountRowsAsync("local_files") == 5001,
        "A truncated 5000-file refresh merges its partial snapshot without deleting prior indexed entries");
    await local.ClearIndexAsync();
    local.Dispose(); local.Dispose();
    Check((await local.GetFilesAsync()).Count == 0, "Local index cleanup and repeated disposal finish safely");
}
Check(DatabaseService.StripUrlCredentials("https://name:password@example.invalid/poster?%61pi_key=secret&size=1") ==
      "https://example.invalid/poster?size=1" &&
      DatabaseService.StripUrlCredentials("https://name:password@example.invalid/poster") == "https://example.invalid/poster",
    "Backup URL sanitization removes userinfo and percent-encoded secret parameter names");
Check(DatabaseService.StripUrlCredentials("live:https://user:password@example.invalid/live?token=secret&channel=1") ==
      "live:https://example.invalid/live?channel=1" &&
      DatabaseService.StripUrlCredentials("vod:server:https://user:password@example.invalid/movie?api_key=secret") ==
      "vod:server:https://example.invalid/movie",
    "Media history identifiers cannot bypass backup URL credential sanitization");
Check(Diagnostics.Redact("Request https://name:PRIVATE-PASSWORD@example.invalid/path?token=PRIVATE-TOKEN") is var redactedUrl &&
      !redactedUrl.Contains("PRIVATE-PASSWORD", StringComparison.Ordinal) && !redactedUrl.Contains("PRIVATE-TOKEN", StringComparison.Ordinal),
    "Diagnostic and crash log redaction removes URL passwords as well as query credentials");
{
    using var buffer = new ProgressiveSegmentBuffer();
    buffer.Start(-1, "video/mp2t");
    for (var i = 0; i < 20; i++)
    {
        using var cancellation = new CancellationTokenSource();
        var read = buffer.ReadAsync(0, new byte[1], cancellation.Token).AsTask();
        cancellation.Cancel();
        try { await read; } catch (OperationCanceledException) { }
    }
    var waiting = (System.Collections.ICollection)typeof(ProgressiveSegmentBuffer)
        .GetField("_waiters", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(buffer)!;
    Check(waiting.Count == 0, "Cancelled stalled segment reads release every pending waiter");
    buffer.Append([42]); buffer.Complete();
    var value = new byte[1];
    Check(await buffer.ReadAsync(0, value, default) == 1 && value[0] == 42,
        "Cancelling preview readers does not prevent subsequent segment playback");
}
{
    var block = new CloudBlockCache.ProgressiveBlock(0, 4);
    Check(await block.ReadAsync(0, Memory<byte>.Empty, default) == 0,
        "An empty cloud block read completes immediately before any bytes arrive");
    using var cancellation = new CancellationTokenSource();
    var pending = block.ReadAsync(0, new byte[1], cancellation.Token).AsTask();
    cancellation.Cancel();
    try { await pending; } catch (OperationCanceledException) { }
    var waiting = (System.Collections.ICollection)typeof(CloudBlockCache.ProgressiveBlock)
        .GetField("_waiters", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(block)!;
    Check(waiting.Count == 0, "Cancelled cloud block reads release their stalled waiter");
}
using (var bailian = new BailianSubtitleService(database, new AuditTranslationFixture()))
using (var realtime = new RealtimeSubtitleService(bailian))
{
    var events = new List<LiveCaptionUpdate>();
    realtime.CaptionUpdated += (_, value) => events.Add(value);
    var handle = typeof(RealtimeSubtitleService).GetMethod("HandleServerEventAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    var config = new AiSubtitleConfig("fixture-key");
    await (Task)handle.Invoke(realtime, ["""{"type":"conversation.item.input_audio_transcription.completed","transcript":"older"}""", config, CancellationToken.None])!;
    var version = (long)typeof(RealtimeSubtitleService).GetField("_captionVersion", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(realtime)!;
    await (Task)handle.Invoke(realtime, ["""{"type":"conversation.item.input_audio_transcription.text","text":"hello ","stash":"world"}""", config, CancellationToken.None])!;
    var translate = typeof(RealtimeSubtitleService).GetMethod("TranslateCompletedCueAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    await (Task)translate.Invoke(realtime, [0, 0L, 600L, "older", config, version, CancellationToken.None])!;
    Check(events.Last().OriginalText == "hello world" && realtime.GetRecordedCues()[0].TranslatedText == "translated",
        "Late translation updates its saved cue while preserving the newest visible caption and English word spacing");
}
{
    using var http = new HttpClient(new CloudBlockFixture(1024 * 1024));
    using var gate = new SemaphoreSlim(1, 1);
    var started = new TaskCompletionSource();
    var refreshed = new TaskCompletionSource<CloudPlayResult>();
    var callback = false;
    var origin = new Uri("https://example.invalid/old.mp4");
    using var cache = new CloudBlockCache(http, origin, origin, new Dictionary<string, string>(), 1024 * 1024,
        "video/mp4", null, 512 * 1024, 1, gate,
        _ => { started.SetResult(); return refreshed.Task; }, (_, _, _) => callback = true, default);
    var refresh = (Task)typeof(CloudBlockCache).GetMethod("RefreshUpstreamAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
        .Invoke(cache, [origin, CancellationToken.None])!;
    await started.Task;
    cache.Dispose();
    refreshed.SetResult(new CloudPlayResult("https://example.invalid/new.mp4", new Dictionary<string, string>(), "video/mp4"));
    await CheckThrows<ObjectDisposedException>(() => refresh,
        "A late cloud URL refresh exits safely when its playback cache has already been disposed");
    Check(!callback, "A disposed cloud playback session cannot be revived by a late credential refresh");
}
await CastingRegressions.RunAsync(args[0], Check);
var castPeer = IPAddress.Parse("192.168.50.20");
var castNetwork = new CastInterface(IPAddress.Parse("192.168.50.10"), 2, 24, "fixture");
Check(castNetwork.Contains(castPeer) && !castNetwork.Contains(IPAddress.Parse("192.168.51.20")) &&
      !castNetwork.Contains(IPAddress.Parse("192.168.50.255")) &&
      !(castNetwork with { PrefixLength = 32 }).Contains(castPeer),
    "Cast HTTP and discovery use the IPv4 subnet of the receiving interface");
Check(SsdpDiscovery.ReadSearchTarget("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nST: ssdp:all\r\nMAN: \"ssdp:discover\"\r\n\r\n") == "ssdp:all" &&
      SsdpDiscovery.ReadSearchTarget("NOTIFY * HTTP/1.1\r\nST: ssdp:all\r\n\r\n") is null,
    "SSDP accepts MediaRenderer searches and ignores announcements");
Check(DlnaRenderer.TryReadTime("27:00:01.500", out var castSeconds) && castSeconds == 97201.5 &&
      DlnaRenderer.FormatTime(TimeSpan.FromSeconds(castSeconds)) == "27:00:01" &&
      !DlnaRenderer.TryReadTime("00:61:00", out _),
    "DLNA absolute and relative seek timestamps retain hours beyond one day");
Check(CastNetwork.TryReadMediaUri("https://media.example.invalid/audio.flac", out var castUri) &&
      !CastNetwork.TryReadMediaUri("file:///C:/private.mp4", out _) &&
      !CastNetwork.TryReadMediaUri("http://127.0.0.1/private", out _),
    "Cast offers accept media addresses without opening arbitrary local files");

await using (var casting = new CastNetwork())
{
    var offer = new CastOffer(Guid.NewGuid(), "测试音乐", castPeer, castUri, null, true);
    var otherPeer = IPAddress.Parse("192.168.50.31");
    Check(casting.Offer(offer) == CastOfferResult.Ready &&
          casting.Offer(offer with { Id = Guid.NewGuid() }) == CastOfferResult.Ready &&
          casting.Pending?.Id == offer.Id &&
          casting.Offer(offer with { Sender = otherPeer, Id = Guid.NewGuid() }) == CastOfferResult.Busy,
        "A retry preserves the original confirmation and another sender cannot replace it");
    Check(casting.Control(castPeer, CastOperation.Pause) && casting.Control(castPeer, CastOperation.Seek, 12.5) &&
          casting.Control(castPeer, CastOperation.Volume, 37) && !casting.Control(otherPeer, CastOperation.Play) &&
          casting.ReadStatus(castPeer).Status.State == "TRANSITIONING" && casting.ReadStatus(otherPeer).Media is null,
        "Pending cast holds owner controls and keeps the media URL private");
    var launch = casting.Accept(offer.Id);
    Check(launch is { Paused: true, Volume: 37, Offer.IsMusic: true } && launch.Position == TimeSpan.FromSeconds(12.5),
        "Desktop confirmation carries the music type, seek position and paused state");
    CastControl? controlled = null;
    casting.Controlled += control => controlled = control;
    Check(casting.Control(castPeer, CastOperation.Play) && controlled?.Id == offer.Id,
        "Approved cast commands are routed to the matching session");
    casting.Release(offer);
    Check(casting.ReadStatus(castPeer).Status.State == "NO_MEDIA_PRESENT", "Closing the active cast resets transport state");

    var verifyDiscovery = args.Contains("--verify-cast-discovery", StringComparer.Ordinal);
    var available = CastInterface.ReadAvailable().FirstOrDefault();
    if (verifyDiscovery && available == null) throw new InvalidOperationException("A private LAN adapter is required for the SSDP reachability check.");
    if (available is { } network)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await casting.StartAsync(token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var description = casting.DeviceDescriptionAddress(network);
        var root = XDocument.Parse(await http.GetStringAsync(description, token));
        Check(root.Descendants().Any(node => node.Name.LocalName == "X_DLNADOC" && node.Value == "DMR-1.50") &&
              root.Descendants().Count(node => node.Name.LocalName == "eventSubURL") == 3,
            "LAN device description exposes the three UPnP AV services");
        if (verifyDiscovery)
        {
            var identity = root.Descendants().First(node => node.Name.LocalName == "UDN").Value;
            await CastingRegressions.CheckDiscoveryAsync(casting, network, identity, Check, token);
        }
        var serviceUrl = new Uri(description, "/upnp/AVTransport/control");
        using var message = new HttpRequestMessage(HttpMethod.Post, serviceUrl);
        message.Headers.TryAddWithoutValidation("SOAPAction", "\"urn:schemas-upnp-org:service:AVTransport:1#GetTransportInfo\"");
        const string soap = """
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
            <u:GetTransportInfo xmlns:u="urn:schemas-upnp-org:service:AVTransport:1"><InstanceID>0</InstanceID></u:GetTransportInfo>
            </s:Body></s:Envelope>
            """;
        message.Content = new StringContent(soap, Encoding.UTF8, "text/xml");
        using var response = await http.SendAsync(message, token);
        Check(response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync(token)).Contains("NO_MEDIA_PRESENT", StringComparison.Ordinal),
            "DLNA control returns a valid SOAP transport status over HTTP");

        await CastingRegressions.CheckSenderAsync(casting, network, http, Check, token);

        using var callback = new TcpListener(network.Address, 0);
        callback.Start();
        var eventsUrl = new Uri(description, "/upnp/AVTransport/events");
        using var subscription = new HttpRequestMessage(new HttpMethod("SUBSCRIBE"), eventsUrl);
        subscription.Headers.TryAddWithoutValidation("NT", "upnp:event");
        subscription.Headers.TryAddWithoutValidation("CALLBACK", $"<http://{callback.LocalEndpoint}/notify>");
        using var subscribed = await http.SendAsync(subscription, token);
        Check(subscribed.IsSuccessStatusCode && subscribed.Headers.TryGetValues("SID", out _), "DLNA registers the sender's event callback");
        using var notification = await callback.AcceptTcpClientAsync(token);
        using var stream = notification.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        Check((await reader.ReadLineAsync(token))?.StartsWith("NOTIFY /notify", StringComparison.Ordinal) == true,
            "DLNA sends an initial notification to the subscribed control point");
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
    }
}

var archiveNow = DateTimeOffset.UtcNow;
var archiveStart = archiveNow.AddMinutes(-30);
var liveArchive = LiveArchive.FromAttributes(new(StringComparer.OrdinalIgnoreCase)
{
    ["catchup"] = "append", ["catchup-days"] = "2", ["catchup-source"] = "?start={utc}&end={utcend}&duration={duration}"
}, [], new Uri("https://iptv.example.invalid/channels.m3u"));
var archivedChannel = new LiveChannel { Url = "https://iptv.example.invalid/live.m3u8?channel=1", Name = "测试台", Archive = liveArchive };
var replay = liveArchive?.Resolve(archivedChannel, archiveStart, archiveNow, archiveNow);
Check(replay?.Query.Contains("channel=1&start=" + archiveStart.ToUnixTimeSeconds(), StringComparison.Ordinal) == true &&
      replay.Query.EndsWith("&duration=1800", StringComparison.Ordinal) &&
      liveArchive!.Resolve(archivedChannel, archiveNow.AddDays(-3), archiveNow, archiveNow) is null,
    "IPTV replay fills archive timestamps and preserves channel query parameters within its published window");
var guideFixture = new GuideFixture(archiveNow);
using (var epgHttp = new SourceHttpClient(guideFixture))
{
    archivedChannel.EpgId = "fixture";
    archivedChannel.EpgUrl = "https://iptv.example.invalid/guide.xml";
    using var epg = new EpgService(epgHttp);
    var schedule = await epg.GetScheduleAsync(archivedChannel, default);
    Check(schedule.Select(program => program.Title).SequenceEqual(new[] { "回看", "直播", "稍后" }) &&
          schedule[0].Start < archiveNow && schedule[2].Start > archiveNow &&
          (await epg.GetCurrentProgramAsync(archivedChannel))?.StartsWith("直播", StringComparison.Ordinal) == true,
        "XMLTV guide retains chronological past, current and future entries with numeric time zones");
    Check(schedule.All(program => program.Description.Length > 0),
        "Cached guide retains descriptions for upcoming programs when they become current");
    archivedChannel.EpgUrl = "https://iptv.example.invalid/Guide.xml";
    await epg.GetScheduleAsync(archivedChannel, default);
    Check(guideFixture.Requests == 2, "Guide cache keeps differently cased playlist paths separate");
    guideFixture.FailNext = true;
    archivedChannel.EpgUrl = "https://iptv.example.invalid/retry.xml";
    await CheckThrows<HttpRequestException>(() => epg.GetScheduleAsync(archivedChannel, default), "A synchronous guide request failure is reported");
    Check((await epg.GetScheduleAsync(archivedChannel, default)).Length == 3,
        "Guide retry recovers after a synchronous request failure");
}
using (var saveDns = new DnsResolverService(database))
using (var saveMedia = new VideoDownloadService(saveDns))
{
    var localCast = Path.Combine(args[0], "手机音乐.wav");
    var saveCast = Path.Combine(args[0], "接收下载.wav");
    byte[] sample = [1, 2, 3, 4];
    await File.WriteAllBytesAsync(localCast, sample);
    await saveMedia.SaveLocalAsync(localCast, saveCast, new Progress<double>(), default);
    Check((await File.ReadAllBytesAsync(saveCast)).SequenceEqual(sample) && File.Exists(localCast),
        "Saving an uploaded cast copies its original bytes without consuming the pending media");
}

var fixture = new CloudFixture();
using var cloud = new CloudHttpClient(fixture, allowAutoRedirect: true);
var uc = new QuarkCloudProvider(cloud, CloudProviderKind.UC, _ => Task.FromResult("fixture=first"), database);
var original = new QualityOption("原画", -1) { IsOriginal = true };
var small = new CloudFile(CloudProviderKind.UC, "drive", "one", "", "sample.mp4", 7 * CloudFixture.MiB);
var normal = await uc.PlayAsync(small, original);
Check(normal.Url == "https://cdn.uc.cn/original.mp4" && normal.Notice is null, "UC serves an available original");
Check(fixture.LastDownloadCookie == "fixture=first" && normal.Headers["Cookie"] == "fixture=first", "Media uses its own request cookie");
Check(fixture.LastTranscodeCookie == "fixture=rotated", "Cookie rotation is used by the next API call");

fixture.Mode = "clip";
var smallWithPromo = small with { Size = 20 * CloudFixture.MiB };
var fallback = await uc.PlayAsync(smallWithPromo, original);
Check(fallback.ResolvedQuality?.Height == 1080 && fallback.Notice?.Contains("原画受限", StringComparison.Ordinal) == true,
    "UC detects the promo below the former file-size threshold and selects the best transcode");
Check(!fallback.Headers.ContainsKey("Cookie"), "UC cookie is withheld from a separate CDN");

var transcodeCalls = fixture.TranscodeCalls;
await CheckThrows<UcPlaybackRestrictionException>(() => uc.PlayAsync(smallWithPromo, "原画"), "Original download rejects the promo");
Check(transcodeCalls == fixture.TranscodeCalls, "Original download leaves the transcode endpoint unused");
var sameSize = await uc.PlayAsync(small with { Size = CloudFixture.PromoSize }, original);
Check(sameSize.Url.EndsWith("/clip.mp4", StringComparison.Ordinal) && sameSize.Notice is null, "Equal-size originals stay playable");

fixture.Mode = "explicit-title";
fallback = await uc.PlayAsync(small with { Size = 0 }, original);
Check(fallback.ResolvedQuality?.Height == 1080, "Explicit promo filename is detected when size is missing");
fixture.Mode = "html";
fallback = await uc.PlayAsync(small with { Size = 0 }, original);
Check(fallback.ResolvedQuality?.Height == 1080, "UC restriction in a media response is detected");
fixture.Mode = "denied";
fallback = await uc.PlayAsync(small, original);
Check(fallback.ResolvedQuality?.Height == 1080 && fallback.Notice is not null, "HTTP 403 from the original endpoint falls back");
fixture.Mode = "lower-quality";
fallback = await uc.PlayAsync(small, original);
Check(fallback.ResolvedQuality?.Height == 720 && fallback.Notice is not null, "UC tries a lower authorized transcode when the best one is unavailable");
fixture.Mode = "original-only";
fallback = await uc.PlayAsync(small, new QualityOption("自动", 0));
Check(fallback.ResolvedQuality?.IsOriginal == true, "Automatic UC playback uses the available original when no transcodes exist");
fixture.Mode = "business-denial";
fallback = await uc.PlayAsync(small, original);
Check(fallback.ResolvedQuality?.Height == 1080, "UC business restriction returned with HTTP 200 falls back");
fixture.Mode = "denied-all";
await CheckThrows<UcPlaybackRestrictionException>(() => uc.PlayAsync(small, original), "Total UC restriction yields a dedicated playback message");
fixture.Mode = "expired";
await CheckThrows<CloudAuthenticationException>(() => uc.PlayAsync(small, original), "Expired UC account asks for sign-in");
fixture.Mode = "normal";
await uc.SaveCredentialAsync("newaccount=only", CancellationToken.None);
await uc.PlayAsync(small, "原画");
Check(fixture.LastDownloadCookie == "newaccount=only", "Re-login clears the previous account cookies");

var credentials = new Dictionary<string, string> { ["Cookie"] = "fixture=one", ["Authorization"] = "Bearer fixture", ["User-Agent"] = "regression" };
await cloud.GetAsync("https://cdn.uc.cn/same-origin", credentials);
Check(fixture.SameOriginSawCredentials, "Same-origin redirect retains required credentials");
var across = await cloud.GetAsync("https://cdn.uc.cn/redirect", credentials);
Check(fixture.CrossOriginRedirectReceived && !fixture.CrossOriginSawCredentials && across.Cookies.Count == 0,
    "Cross-origin redirect preserves delivery while isolating credentials and cookies");
await CheckThrows<HttpRequestException>(
    () => cloud.PostJsonAsync("https://cdn.uc.cn/redirect-307", new { hello = "fixture" }, credentials),
    "Cross-origin redirect does not resend a request body");
var redacted = Diagnostics.Redact("Cookie: first=fixture-one; second=fixture-two\nhttps://cdn.uc.cn/file?token=fixture-three\n{\"Cookie\":\"other=fixture-four\"}");
Check(!redacted.Contains("fixture-", StringComparison.Ordinal), "Cookie pairs and signed media queries are redacted");

using var siteHttp = new SourceHttpClient();
var internationalAddress = new Uri("http://测试.example:8090/目录?固定=1");
using (var internationalHttp = new SourceHttpClient(new InternationalHostFixture()))
{
    var normalized = await internationalHttp.GetStringAsync(internationalAddress.AbsoluteUri,
        new Dictionary<string, string> { ["Referer"] = "https://测试.example/来源" });
    Check(normalized == internationalAddress.IdnHost + "|" + internationalAddress.Port + "|" + internationalAddress.PathAndQuery + "|" +
        "https://" + internationalAddress.IdnHost + "/%E6%9D%A5%E6%BA%90",
        "Source requests encode internationalized hosts and referrers for HTTP proxies while retaining port, path and query");
}
var danmaku = new DanDanPlayService(siteHttp, database);
await CommentRegressions.RunAsync(Check);
await SearchRegressions.RunAsync(Check);
var customOrder = DanmakuSourceOrder.Parse(" DANDANPLAY, BILIBILI, dandanplay ");
Check(customOrder.SequenceEqual(new[] { "dandanplay", "bilibili", "aggregate" }) &&
      DanmakuSourceOrder.IndexOfPreset(" DANDANPLAY, BILIBILI, dandanplay ") == 4 &&
      new DanmakuPreferences(Source: "origin").Normalize().Source == "origin",
    "Danmaku settings restore the normalized priority and source-provided mode");
var attemptedSources = new List<string>();
var orderedMatch = await DanmakuSourceOrder.MatchAsync(customOrder, async (source, token) =>
{
    await Task.Yield();
    attemptedSources.Add(source);
    return source switch
    {
        "dandanplay" => throw new TimeoutException("fixture timeout"),
        "bilibili" => (Array.Empty<DanmakuEntry>(), "empty"),
        _ => (new[] { new DanmakuEntry(1, "fixture comment", 0xffffff) }, "matched")
    };
}, default);
Check(attemptedSources.SequenceEqual(customOrder) && orderedMatch.Comments?.Count == 1 &&
      orderedMatch.Message.Contains("其他聚合", StringComparison.Ordinal),
    "Smart danmaku follows the configured order and falls through an outage and an empty episode");
attemptedSources.Clear();
await DanmakuSourceOrder.MatchAsync(DanmakuSourceOrder.Parse(null), (source, _) =>
{
    attemptedSources.Add(source);
    return Task.FromResult<(IReadOnlyList<DanmakuEntry>, string)>((orderedMatch.Comments!, "fixture"));
}, default);
Check(attemptedSources.SequenceEqual(new[] { "bilibili" }), "Smart danmaku stops at the first source with comments");
Check(EpisodeTiming.FormatMinutesSeconds(3_661_900) == "61:01" &&
      EpisodeTiming.TryParseMinutesSeconds("01:30", out var introSeconds) && introSeconds == 90 &&
      EpisodeTiming.TryParseMinutesSeconds("360:00", out var maxSeconds) && maxSeconds == 21600 &&
      !EpisodeTiming.TryParseMinutesSeconds("01:60", out _) && !EpisodeTiming.TryParseMinutesSeconds("360:01", out _) &&
      !EpisodeTiming.TryParseMinutesSeconds("90", out _), "Skip timing uses total minutes and validates seconds and range");
var bonusTiming = EpisodeTiming.Normalize(new EpisodeTiming(90_000, 300_000)
{
    IntroPreserveMs = 10_000, OutroBonusMs = 20_000, PreserveIntroBonus = true, PreserveOutroBonus = true
});
Check(bonusTiming.IntroPreserveMs == 10_000 && bonusTiming.OutroBonusMs == 20_000 &&
      EpisodeTiming.PositionPercent(30_000, 120_000) == 25 &&
      EpisodeTiming.OutroFromPercent(25, 120_000) == 30_000 &&
      EpisodeTiming.OutroFromPercent(200, 120_000) == 120_000,
    "Per-show timing persists bonus intervals and maps the current position to a bounded outro percentage");
var danmakuDefaults = DanmakuService.ParseContent("""
    <i>
      <d p="1,1,25,16777215">加群：12345678</d>
      <d p="2,5,25,16777215">广告合作 微信：sample_id</d>
      <d p="3,4,25,16777215">全网低价代充点券！</d>
      <d p="4,1,25,16777215">这个角色后来加群了吗？</d>
      <d p="5,1,25,16777215">剧情在讲刷单和博彩骗局</d>
      <d p="6,1,25,16777215">他说低价代充别信</d>
      <d p="7,1,25,16777215">哈哈哈哈哈哈</d>
      <d p="8,1,25,16777215">原片链接是 https://example.org/</d>
    </i>
    """);
Check(DanmakuFilter.Default.Apply(danmakuDefaults, default).Comments.Select(c => c.Seconds)
    .SequenceEqual(new[] { 4d, 5d, 6d, 7d, 8d }), "Default filter removes only complete ads and preserves ordinary discussion");

var legacyDanmaku = JsonSerializer.Deserialize<DanmakuPreferences>("""{"BasicFilter":false,"BlockedWords":"a.b，广告组、SPAM"}""")!.Normalize();
Check(legacyDanmaku.BlockedPatterns.Length == 0, "Old settings retain literal blocked words without migration");
var customDanmaku = legacyDanmaku with { BlockedPatterns = "^跳过[0-9]{2,4}$\r\n^弹幕 (?=样例)样例$\r\n\r\n(?i)^mUTE$" };
var danmakuInputs = new[] { "a.b", "aXb", "这是广告组", "Spam", "跳过120", "跳过1", "弹幕 样例", "弹幕示例", "MUTE", "加群：12345678" }
    .Select((line, i) => new DanmakuEntry(i, line, 0xFFFFFF)).ToArray();
Check(DanmakuFilter.TryCreate(customDanmaku, out var customFilter, out _) &&
    customFilter.Apply(danmakuInputs, default).Comments.Select(c => c.Text)
        .SequenceEqual(new[] { "aXb", "跳过1", "弹幕示例", "加群：12345678" }),
    "Regex and literal matching preserve commas, spaces, line endings, and case behavior");
Check(!DanmakuFilter.TryCreate(customDanmaku with { BlockedPatterns = "正常\r\n\r\n[" }, out _, out var regexError) &&
    regexError.Contains("第 3 行", StringComparison.Ordinal), "Invalid regex validation reports the original line number");
var managedRules = DanmakuBlockList.FromPreferences(customDanmaku);
managedRules.Add(new DanmakuBlockRule("屏蔽短语 保留空格", false));
Check(DanmakuBlockList.TryNormalize(managedRules, out var normalizedRules, out _) &&
      DanmakuBlockList.Deserialize(DanmakuBlockList.Serialize(normalizedRules)).Count == managedRules.Count &&
      DanmakuBlockList.Words(normalizedRules).Contains("屏蔽短语 保留空格", StringComparison.Ordinal) &&
      DanmakuBlockList.Patterns(normalizedRules).Contains("(?i)^mUTE$", StringComparison.Ordinal),
    "Block-list editing, validation and JSON roundtrip preserve keywords, phrases and regex rules");
var phrasePreferences = customDanmaku with { BlockedWords = "屏蔽短语 保留空格\n", BlockedPatterns = "" };
var phraseComments = new[] { "屏蔽短语 保留空格", "屏蔽短语", "普通讨论" }.Select((line, index) => new DanmakuEntry(index, line, 0xFFFFFF)).ToArray();
Check(DanmakuFilter.TryCreate(phrasePreferences, out var phraseFilter, out _) &&
      phraseFilter.Apply(phraseComments, default).Comments.Length == 2,
    "List-managed keywords preserve spaces instead of over-filtering each word");
Check(!DanmakuBlockList.TryNormalize([new DanmakuBlockRule("[", true)], out _, out _) &&
      !DanmakuBlockList.TryNormalize([new DanmakuBlockRule(new string('a', 257), false)], out _, out _),
    "Block-list rejects invalid regex and oversized entries before saving");
Check(ReferenceEquals(danmakuInputs, DanmakuFilter.Default.WithBasicFilter(false).Apply(danmakuInputs, default).Comments),
    "Turning off all rules returns the original array");
using (var cancelledFiltering = new CancellationTokenSource())
{
    cancelledFiltering.Cancel();
    await CheckThrows<OperationCanceledException>(() => Task.Run(() => DanmakuFilter.Default.Apply(danmakuInputs, cancelledFiltering.Token)),
        "A superseded danmaku filter can stop before processing comments");
}
var unicodeDanmaku = new string('字', 99) + "😊";
Check(DanmakuService.ParseContent($"\t<i><d p='1,1,25,16777215'>{unicodeDanmaku}</d></i>").Single().Text.Length == 99,
    "Local XML accepts leading whitespace and preserves well-formed UTF-16 when clipping long comments");
var importedDanmaku = Path.Combine(args[0], "utf16-comments.xml");
await File.WriteAllTextAsync(importedDanmaku, "<i><d p='1,5,25,16777215'>本地弹幕</d></i>", Encoding.Unicode);
using (var localDanmakuHttp = new SourceHttpClient())
{
    var localDanmaku = await new DanmakuService(localDanmakuHttp).LoadAsync(new Uri(importedDanmaku), default);
    Check(localDanmaku.Single() is { Text: "本地弹幕", Mode: DanmakuMode.Top }, "Local UTF-16 comments keep their text and mode");
}

long ClockStamp(double seconds) => (long)(seconds * Stopwatch.Frequency);
var commentClock = new DanmakuClock();
Check(commentClock.Sync(8, ClockStamp(1), 1, true, ClockStamp(1)), "Danmaku initializes from the media clock");
for (var frame = 1; frame <= 240; frame++) commentClock.Step(ClockStamp(1 + frame / 60d));
var heldClock = commentClock.Time;
Check(heldClock is > 10.4 and < 10.601, "Danmaku bounds extrapolation when the media silently stops");
Check(!commentClock.Sync(8, ClockStamp(3), 1, true, ClockStamp(3)), "Repeated native PTS does not reset the lane cursor");
commentClock.Hold();
commentClock.Step(ClockStamp(4));
Check(commentClock.Time == heldClock, "Danmaku motion freezes while paused or settling after a seek");
Check(!commentClock.Sync(10.5, ClockStamp(4), 2, true, ClockStamp(4)), "A rate change keeps live comments");
var motion = commentClock.Motion;
Check(motion.At(ClockStamp(4.0083)) > motion.From && motion.At(ClockStamp(4.0166)) > motion.At(ClockStamp(4.0083)) &&
      motion.At(ClockStamp(7)) == motion.To, "Composed danmaku has continuous sub-frame movement and a bounded end timestamp");
commentClock.Step(ClockStamp(4.1));
Check(commentClock.Time > heldClock && commentClock.Time < 10.85 &&
    commentClock.Sync(3, ClockStamp(4.2), 2, true, ClockStamp(4.2)) && commentClock.Time == 3,
    "Danmaku slews forward through rate changes and resets on a confirmed backward jump");
{
    var jitterClock = new DanmakuClock();
    var stops = 0;
    for (var frame = 0; frame < 120 * 240; frame++)
    {
        var elapsed = frame / 240d;
        var stamp = ClockStamp(100 + elapsed);
        if (frame % 36 == 0)
        {
            var phase = (int)(elapsed / 15) % 2 == 0 ? 0 : -0.8;
            jitterClock.Sync(Math.Max(0, Math.Floor(elapsed) + phase), stamp, 1, true, stamp);
        }
        jitterClock.Step(stamp);
        if (jitterClock.Motion.DurationSeconds <= 0 || jitterClock.Motion.Elapsed(stamp) >= jitterClock.Motion.DurationSeconds) stops++;
    }
    Check(stops == 0, "Sparse PTS with periodic phase corrections never produces a zero-length danmaku motion plan");
}
foreach (var refresh in new[] { 60, 120, 240 })
{
    var coarseClock = new DanmakuClock();
    var stops = 0;
    var rebuilds = 0;
    var prior = 0d;
    for (var frame = 0; frame < refresh * 30; frame++)
    {
        var seconds = frame / (double)refresh;
        var stamp = ClockStamp(100 + seconds);
        // UI polls every 150ms, but this adaptive demuxer returns the same PTS for a second.
        if (frame % (refresh * 3 / 20) == 0)
            if (coarseClock.Sync(Math.Floor(seconds), stamp, 1, true, stamp)) rebuilds++;
        coarseClock.Step(stamp);
        if (frame > 0 && (coarseClock.Time <= prior || coarseClock.Motion.Elapsed(stamp) >= coarseClock.Motion.DurationSeconds)) stops++;
        prior = coarseClock.Time;
    }
    Check(stops == 0 && rebuilds == 1, $"{refresh}Hz danmaku never freezes between one-second native PTS reports");
}
var denseComments = Enumerable.Range(0, 30000).Select(index => new DanmakuEntry(index / 100d, "测试", 0xffffff)).ToArray();
Check(DanmakuTimeline.LowerBound(denseComments, 40, 198.5) == 19850 &&
    !DanmakuTimeline.CanEnterLane(1000, 700, 100, 180, 24) &&
    DanmakuTimeline.CanEnterLane(1000, 400, 100, 180, 24),
    "Danmaku jumps over stale bursts and rejects faster comments that would collide");

Check(!typeof(DanDanPlayService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .Any(attribute => attribute.Key.StartsWith("DanDanPlayApp", StringComparison.Ordinal)),
    "The desktop assembly has no built-in DanDanPlay credential metadata");
await danmaku.SaveCustomCredentialsAsync("fixture-app", "fixture-secret");
var protectedSecret = await database.GetSettingAsync(DanDanPlayService.SettingAppSecret);
Check(protectedSecret is not null && !protectedSecret.Contains("fixture-secret", StringComparison.Ordinal) &&
    SecretStore.Unprotect(protectedSecret) == "fixture-secret" && await danmaku.HasCustomCredentialsAsync(),
    "Custom DanDanPlay credentials round-trip through DPAPI");
await danmaku.ClearCustomCredentialsAsync();
Check(!await danmaku.HasCustomCredentialsAsync() && danmaku.HasDefaultService == await danmaku.HasCredentialsAsync(),
    "Clearing a custom credential restores the configured default");

// --- 1.9.7 Regression: DanDanPlay multi-relay failover, custom relay persistence, and direct China CDN delivery ---
var parsedRelays = DanDanPlayService.ParseRelayUrls("https://edgeone.example.com, https://abc.laf.run/dandanplay; https://esa.example.com/");
Check(parsedRelays.Count == 3 && parsedRelays[1].AbsoluteUri == "https://abc.laf.run/dandanplay/",
    "DanDanPlay ParseRelayUrls accepts multi-origin and path-prefixed HTTPS relays");
Check(DanDanPlayService.ParseRelayUrls("http://insecure.example.com", strict: true).Count == 0 &&
      DanDanPlayService.ParseRelayUrls("https://127.0.0.1/", strict: true).Count == 0 &&
      DanDanPlayService.ParseRelayUrls("https://relay.example.com/a?x=1", strict: true).Count == 0,
    "DanDanPlay ParseRelayUrls rejects non-HTTPS, loopback, and query/fragment URLs");
await danmaku.SaveCustomRelayUrlAsync("https://cn-relay.example.com/dandanplay");
Check(await danmaku.GetCustomRelayUrlAsync() == "https://cn-relay.example.com/dandanplay" && await danmaku.HasCustomRelayAsync(),
    "Custom DanDanPlay relay URL persists cleanly in SQLite");
await danmaku.ClearCustomRelayUrlAsync();
Check(!await danmaku.HasCustomRelayAsync(), "Clearing custom DanDanPlay relay URL works");

var relayFixture = new RelayAndUniversalFixture();
using var mockSiteHttp = new SourceHttpClient(relayFixture);
var failoverDanmaku = new DanDanPlayService(
    mockSiteHttp,
    database,
    [new Uri("https://dead-relay.example.invalid/"), new Uri("https://healthy-relay.example.invalid/dandanplay/")],
    commentDeliveryRewriter: uri => new Uri("https://cdn-fixture.example.invalid" + uri.PathAndQuery));
var failoverGroups = await failoverDanmaku.SearchEpisodesAsync("葬送的芙莉莲");
Check(failoverGroups.Count == 1 && failoverGroups[0].AnimeId == 2026,
    "DanDanPlay automatically fails over from a 502 primary relay to the healthy secondary relay");
var deadCallsBeforeSecond = relayFixture.DeadRelayCalls;
var secondGroups = await failoverDanmaku.SearchEpisodesAsync("药屋少女的呢喃");
Check(secondGroups.Count == 1 && relayFixture.DeadRelayCalls == deadCallsBeforeSecond,
    "DanDanPlay remembers the healthy relay and skips the failed primary on subsequent requests");
var directComments = await failoverDanmaku.GetCommentsAsync(98765, withRelated: true, chConvert: 1);
Check(directComments.Length == 1 && relayFixture.DirectDeliveryHeaderSeen && relayFixture.DirectCdnFetched && !relayFixture.DirectCdnSawRelayHeader,
    "DanDanPlay downloads comment payloads directly from validated cas2.dandanplay.net CDN without relay headers");
Check(!DanDanPlayService.TryExtractDirectCommentDeliveryUrl("""{"success":true,"deliveryUrl":"https://evil.example.invalid/api/comment/98765"}""", "/api/v2/comment/98765", out _),
    "DanDanPlay rejects forged non-cas2 deliveryUrl values");
await failoverDanmaku.SaveCustomCredentialsAsync("broken", "fixture-secret");
await failoverDanmaku.SaveCustomRelayUrlAsync("https://broken-relay.example.invalid/");
await failoverDanmaku.RestoreDefaultServiceAsync();
Check(!await failoverDanmaku.HasCustomCredentialsAsync() && !await failoverDanmaku.HasCustomRelayAsync() &&
      (await failoverDanmaku.VerifyCredentialsAsync()).Ok, "Restoring default clears a broken credential and relay together, then verifies the healthy default route");
var deniedRelay = new DanDanPlayService(mockSiteHttp, database,
    [new Uri("https://denied-relay.example.invalid/"), new Uri("https://healthy-relay.example.invalid/dandanplay/")]);
Check((await deniedRelay.VerifyCredentialsAsync()).Ok, "A default relay HTTP 403 does not stop verification from reaching the healthy relay");

var cacheCloudCalls = 0;
Task<IReadOnlyList<DanmakuEntry>?> LoadComments()
{
    cacheCloudCalls++;
    return Task.FromResult<IReadOnlyList<DanmakuEntry>?>(directComments);
}
Task<IReadOnlyList<DanmakuEntry>?> NoComments()
{
    cacheCloudCalls++;
    throw new DanmakuNotMatchedException("未找到剧集");
}
await DanmakuCache.GetOrLoadAsync("release-comments", false, LoadComments, default);
await DanmakuCache.GetOrLoadAsync("release-missing", false, NoComments, default);
var retainedComments = await DanmakuCache.GetOrLoadAsync("release-comments", false, LoadComments, default);
var retainedMiss = await DanmakuCache.GetOrLoadAsync("release-missing", false, LoadComments, default);
Check(cacheCloudCalls == 2 && retainedComments?.Comments?.Length == 1 && retainedMiss?.NotMatched == "未找到剧集",
    "Playback reads saved danmaku and a definitive miss without contacting the service");
await DanmakuCache.GetOrLoadAsync("release-missing", true, LoadComments, default);
await CheckThrows<TimeoutException>(() => DanmakuCache.GetOrLoadAsync("offline-for-now", false,
    () => throw new TimeoutException(), default), "An upstream timeout remains retryable");
Check(cacheCloudCalls == 3 && await DanmakuCache.ReadAsync("offline-for-now", default) is null &&
      (await DanmakuCache.ReadAsync("release-missing", default))?.Comments?.Length == 1,
    "Manual refresh replaces a miss, while timeouts do not create a no-match record");

// --- 1.9.7 Regression: TVBox config decoding (comments, ** Base64, AES-128-CBC) & relative path normalization ---
var lenientJson = """
{
  // single line comment
  "spider": "./spider.jar;md5;deadbeef",
  /* block comment */
  "sites": [
    { "key": "s1", "name": "Site1", "type": 3, "api": "csp_CustomGuard", "ext": "./rules/s1.json", },
  ],
}
""";
var decodedLenient = SourceConfigService.DecodeConfig(Encoding.UTF8.GetBytes(lenientJson));
var parsedLenient = SourceConfigService.Parse(decodedLenient);
Check(parsedLenient.Sites.Count == 1 && parsedLenient.Sites[0].Key == "s1", "SourceConfigService decodes JSON with comments and trailing commas");

var base64Payload = "IMGHEAD8**" + Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"sites":[{"key":"b64","name":"B64"}]}"""));
var decodedB64 = SourceConfigService.DecodeConfig(Encoding.UTF8.GetBytes(base64Payload));
Check(decodedB64.Contains("\"b64\"", StringComparison.Ordinal), "SourceConfigService decodes 8-char** image-prefixed Base64 configs");

var aesPlain = """{"spider":"./box.jar","sites":[{"key":"aes1","name":"AES Site","type":3,"api":"csp_AesGuard"}]}""";
var aesHexPayload = EncryptTvBoxAesHex(aesPlain, "tvboxsecret12345", "1700000000000");
var decodedAes = SourceConfigService.DecodeConfig(Encoding.UTF8.GetBytes(aesHexPayload));
Check(decodedAes.Contains("\"aes1\"", StringComparison.Ordinal), "SourceConfigService decodes AES-128-CBC ($#key#$ / 2423...2324) hex TVBox configs");

// --- 1.9.7 Regression: Repository switching & active-repo site scoping ---
await database.SetSettingAsync("source.autoRefresh", "false");
using (var firstRun = new SourceConfigService(mockSiteHttp, database))
{
    var empty = await firstRun.LoadAsync();
    Check(empty.Sites.Count == 0 && empty.Lives.Count == 0 && firstRun.Repositories.Count == 0 && firstRun.ActiveRepository is null,
        "A clean profile has no default VOD or live repository");
}
await database.SetSettingAsync("source.fantaitangMigration", "");
await database.SetSettingAsync("source.activeRepo", "builtin");
await database.SetSettingAsync("source.homeSite", "legacy-home");
Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.Config)!);
await File.WriteAllTextAsync(AppPaths.Config, """{"sites":[{"key":"legacy-home","name":"旧版站点","type":1,"api":"https://fixture.example.invalid/vod"}]}""");
var installAttempt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
using var configService = new SourceConfigService(mockSiteHttp, database, (url, _) => { installAttempt.TrySetResult(url); return Task.FromResult(true); });
var migrated = await configService.LoadAsync();
var legacy = configService.ActiveRepository!;
Check(migrated.Sites.Single().Key == "legacy-home" && legacy.Name == "饭太硬" && !legacy.IsBuiltIn &&
      (await configService.GetImportsAsync()).Single().Url == legacy.Url &&
      await database.GetSettingAsync("source.homeSite." + legacy.Id) == "legacy-home" &&
      await installAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5)) == legacy.Url,
    "Upgrade migrates the saved repository and home site and requests installation of its optional pack");
await configService.ImportAsync("https://repo-fixture.example.invalid/multi.json");
Check(configService.Repositories.Count == 3, "Multi-repo import retains the migrated repository and adds each independent child");
var repoA = configService.Repositories.First(r => r.Name == "仓库甲");
var repoB = configService.Repositories.First(r => r.Name == "仓库乙");
await configService.SelectRepositoryAsync(repoA.Id);
Check(configService.Current is not null && configService.Current.Sites.Count == 1 && configService.Current.Sites[0].Key == "repo_a_site",
    "Switching to Repo A scopes Current.Sites strictly to Repo A");
await configService.SelectRepositoryAsync(repoB.Id);
Check(configService.Current is not null && configService.Current.Sites.Count == 1 && configService.Current.Sites[0].Key == "repo_b_site" &&
      configService.Current.Sites[0].EffectiveJar.StartsWith("https://repo-fixture.example.invalid/jars/b.jar", StringComparison.Ordinal),
    "Switching to Repo B scopes Current.Sites strictly to Repo B and hydrates its relative spider JAR");
Check(configService.FindSite("repo_a_site") is { Key: "repo_a_site" },
    "FindSite still resolves inactive-repository sites so favorites and history remain playable");
var persistedRepo = await database.GetSettingAsync("source.activeRepo");
Check(persistedRepo == repoB.Id, "Active repository selection persists to SQLite");
await configService.SelectRepositoryAsync(legacy.Id);
await configService.RemoveImportAsync(repoA.Url);
await configService.RemoveImportAsync(repoB.Url);
await configService.RemoveImportAsync(legacy.Url);
using (var reopened = new SourceConfigService(mockSiteHttp, database))
{
    await reopened.LoadAsync();
    Check(reopened.ActiveRepository is null && reopened.Repositories.Count == 0, "Removing the migrated import does not recreate the repository on restart");
}

// --- 1.9.7 Regression: Universal Android TVBox site adaptation (External JAR catalog, AppYsV2, drpy2 JS, CatVod-JS, NativeSiteToolkit) ---
Check(SpiderCatalog.IsAvailable("csp_AnyThirdPartyAndroidGuard", default, "https://repo-fixture.example.invalid/jars/b.jar;md5;1234"),
    "SpiderCatalog enables any third-party Android csp_* spider backed by an external JAR");
Check(!SpiderCatalog.IsAvailable("csp_Notice", default, "https://repo-fixture.example.invalid/jars/b.jar"),
    "SpiderCatalog excludes non-playable placeholder entries like csp_Notice");

var universalProvider = new UniversalProtocolVodProvider(mockSiteHttp);
var appYsSite = new SourceSite
{
    Key = "test_appys",
    Name = "AppYs测试",
    Type = 3,
    Api = "csp_AppYsV2",
    Ext = JsonDocument.Parse("\"https://appys.example.invalid/api.php/app/\"").RootElement
};
Check(UniversalProtocolVodProvider.Supports(appYsSite), "UniversalProtocolVodProvider matches csp_AppYsV2 sites");
var appYsHome = await universalProvider.GetHomeAsync(appYsSite, CancellationToken.None);
Check(appYsHome.Categories.Count >= 1 && appYsHome.List.Count >= 1 && appYsHome.List[0].Name == "星际穿越",
    "UniversalProtocolVodProvider parses AppYsV2 home categories and items");
var appYsDetail = await universalProvider.GetDetailAsync(appYsSite, "101", CancellationToken.None);
Check(appYsDetail.PlayUrl.Contains("https://cdn.example.invalid/interstellar.m3u8", StringComparison.Ordinal),
    "UniversalProtocolVodProvider parses AppYsV2 detail play lists");

var jsClient = new JsSpiderClient(mockSiteHttp);
var drpySite = new SourceSite
{
    Key = "test_drpy",
    Name = "Drpy测试",
    Type = 3,
    Api = "https://drpy.example.invalid/libs/drpy2.min.js",
    Ext = JsonDocument.Parse("\"https://drpy.example.invalid/js/sample.js\"").RootElement
};
Check(JsSpiderClient.Supports(drpySite), "JsSpiderClient detects drpy2 JS sites");
var drpyHome = await jsClient.GetHomeAsync(drpySite, CancellationToken.None);
Check(drpyHome.Categories.Count == 2 && drpyHome.List.Count == 1 && drpyHome.List[0].Name == "流光测试剧",
    "JsSpiderClient executes drpy2 rule scripts via Jint + AngleSharp selectors");
var drpyPlay = await jsClient.ResolvePlayAsync(drpySite, "线路1", "https://drpy.example.invalid/play/1-1-1.html", CancellationToken.None);
Check(drpyPlay.Url == "https://stream.example.invalid/ep1.m3u8" && drpyPlay.Parse == 0,
    "JsSpiderClient extracts MacCMS player_aaaa direct stream URLs");

var t3JsSite = new SourceSite
{
    Key = "test_t3js",
    Name = "T3JS测试",
    Type = 3,
    Api = "https://drpy.example.invalid/js/catvod_module.js",
    Ext = JsonDocument.Parse("\"\"").RootElement
};
var t3Home = await jsClient.GetHomeAsync(t3JsSite, CancellationToken.None);
Check(t3Home.Categories.Count == 1 && t3Home.List.Count == 1 && t3Home.List[0].Id == "js_vod_99",
    "JsSpiderClient executes CatVod-JS / T3 module spiders cleanly inside Jint sandbox");

var playerAaaaHtml = """<script>var player_aaaa={"flag":"play","encrypt":2,"url":"JTJGaGxzJTJGc2FtcGxlLm0zdTg="};</script>""";
Check(NativeSiteToolkit.TryParsePlayerAaaa(playerAaaaHtml, out var parsedAaaa) && parsedAaaa.DecodedUrl == "/hls/sample.m3u8",
    "NativeSiteToolkit decodes encrypt=2 MacCMS player_aaaa payloads");

// --- 1.9.7 Regression: PlaybackSeekCoordinator smooth seek & zero pause/play flicker ---
PlayerSnapshot Snap(VLCState state, bool playing, long timeMs, long lengthMs, long seekGen) =>
    new(state, playing, timeMs, lengthMs, false, 1f, [], [], -1, -1, null, 0f, 0, string.Empty, seekGen);

var seekCoord = new PlaybackSeekCoordinator();
seekCoord.Reset(nowMs: 1000);
var playingTick = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 100_000, 1_000_000, 0), 100_000, 1010, false);
Check(playingTick.EffectivePlaying && playingTick.ShouldUpdatePosition, "Seek coordinator tracks normal playback cleanly");
seekCoord.BeginDrag();
var dragTick = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 101_000, 1_000_000, 0), 250_000, 1050, false);
Check(!dragTick.ShouldUpdatePosition && dragTick.DisplayPositionMs == 250_000, "Seek coordinator suppresses engine ticks while user is dragging slider");
seekCoord.CommitSeek(targetMs: 420_000, durationMs: 1_000_000, seekGeneration: 5, nowMs: 1200);
var staleTick = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 100_000, 1_000_000, 4), 420_000, 1500, false);
Check(!staleTick.ShouldUpdatePosition && staleTick.DisplayPositionMs == 420_000,
    "Seek coordinator blocks stale pre-seek ticks so the slider thumb never snaps back");
var pendingTick = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 420_000, 1_000_000, 5) with { PositionPending = true },
    420_000, 1520, false);
Check(!pendingTick.ShouldUpdatePosition, "The seek display waits for native landing even when the command was dispatched");
var heldTick = seekCoord.EvaluateTick(Snap(VLCState.Paused, false, 100_000, 1_000_000, 5) with { PositionPending = true },
    420_000, 1530, false);
Check(heldTick.EffectivePlaying && !heldTick.ShouldUpdatePosition && heldTick.DisplayPositionMs == 420_000,
    "A decoder hold during a pending seek neither flashes pause nor revives the old position");
seekCoord.SyncPauseIntent(true);
var pausedHold = seekCoord.EvaluateTick(Snap(VLCState.Paused, false, 100_000, 1_000_000, 4) with { PositionPending = true },
    420_000, 1540, false);
Check(!pausedHold.EffectivePlaying && !pausedHold.ShouldUpdatePosition && pausedHold.DisplayPositionMs == 420_000,
    "A paused HLS seek keeps the target and remains paused until explicit resume");
seekCoord.SyncPauseIntent(false);
{
    var input = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "http://127.0.0.1/media/test.mp4?x=y" };
    Check(PlayerService.NeedsResumeClock(8000, 3, 3, 1, 1) && !PlayerService.NeedsResumeClock(7999, 3, 3, 1, 1),
        "Standard resolution keeps the long pause threshold");
    Check(PlayerService.NeedsResumeClock(984, 3, 3, 1, 1, 2160) &&
        !PlayerService.NeedsResumeClock(799, 3, 3, 1, 1, 1440) &&
        !PlayerService.NeedsResumeClock(984, 3, 4, 1, 1, 2160) &&
        !PlayerService.NeedsResumeClock(984, 3, 3, 1, 1, 1080),
        "High resolution short pauses prepare once after settling and respect manual seek");
    Check(SeekThumbnailService.ReopenForRemoteRewind(7593000, 3443000) &&
        SeekThumbnailService.ReopenForRemoteRewind(-1, 3443000) &&
        !SeekThumbnailService.ReopenForRemoteRewind(5940000, 7593000) &&
        !SeekThumbnailService.ReopenForRemoteRewind(3443000, 3440000),
        "Heavy progressive previews reopen on a distant rewind or lost clock and reuse nearby seeks");
    Check(!PlayerService.NeedsResumeClock(20000, 3, 4, 1, 1) &&
        !PlayerService.NeedsResumeClock(20000, 3, 3, -1, 1) && !PlayerService.NeedsResumeClock(20000, 3, 3, 1, 1.5f),
        "A seek during pause, missing audio or non-unit rate prevents an implicit clock seek");
    Check(!PlayerService.PreferMp4ResumeDemuxer(input) && !PlayerService.DeferPausedSeek(input),
        "Fresh MP4 playback and paused MP4 seeks retain the normal path");
    input.StartPositionMs = 14000;
    Check(PlayerService.PreferMp4ResumeDemuxer(input), "Progressive loopback MP4 resume prefers avformat");
    input.Url = "https://example.invalid/test.mp4";
    Check(!PlayerService.PreferMp4ResumeDemuxer(input), "Direct remote MP4 retains its existing demuxer");
    input.Url = "https://example.invalid/test.m3u8?quality=1";
    Check(!PlayerService.PreferMp4ResumeDemuxer(input) && PlayerService.DeferPausedSeek(input),
        "HLS VOD holds the paused target for the next play command");
    Check(!PlayerService.DeferPausedSeek(new PlaybackRequest { Kind = PlaybackKind.Live, Url = input.Url }),
        "Live playback never waits on a deferred VOD seek");
}
var settledTick = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 420_800, 1_000_000, 5), 420_000, 1550, false);
Check(settledTick.ShouldUpdatePosition && settledTick.DisplayPositionMs == 420_800,
    "Seek coordinator releases lock immediately once LibVLC converges near target");
var bufferingStatus = seekCoord.EvaluateTick(Snap(VLCState.Buffering, false, 420_800, 1_000_000, 5), 420_800, 1600, false);
Check(bufferingStatus.EffectivePlaying && !bufferingStatus.ShowBuffering,
    "Transient VLC Buffering preserves logical IsPlaying and debounces the loading spinner");
var backwardBefore = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 600_000, 1_000_000, 5), 600_000, 2000, false);
seekCoord.CommitSeek(targetMs: 120_000, durationMs: 1_000_000, seekGeneration: 6, nowMs: 2100);
var afterBackward = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 120_500, 1_000_000, 6), 120_000, 2500, false);
Check(backwardBefore.EffectivePlaying && afterBackward.EffectivePlaying && !afterBackward.ShowBuffering && afterBackward.StallEventsInWindow == 0,
    "Backward seek resets progress baseline without triggering false stall or pause loops");
var rel1 = seekCoord.ComputeRelativeSeekTarget(5, snapshotTimeMs: 120_500, durationMs: 1_000_000, nowMs: 2600);
seekCoord.CommitSeek(rel1, 1_000_000, 7, 2600);
var rel2 = seekCoord.ComputeRelativeSeekTarget(5, snapshotTimeMs: 120_500, durationMs: 1_000_000, nowMs: 2650);
Check(rel2 - rel1 == 5000, "Rapid relative keyboard seeks accumulate from the active seek target");
var positionSync = new PlaybackPositionSync();
positionSync.Begin(8_000, 28_000, 1_000);
Check(positionSync.AwaitingPosition(28_120, true, 2, 1_200) &&
    positionSync.AwaitingPosition(8_110, false, 2, 1_250) &&
    !positionSync.AwaitingPosition(8_250, true, 2, 1_300),
    "Native seek settling rejects the previous timeline and waits for a playable clock at the target");
positionSync.Begin(31_000, 8_300, 1400);
Check(positionSync.AwaitingPosition(8_500, true, 1, 1800) &&
    !positionSync.AwaitingPosition(8_900, false, 1, 4000), "A failed native seek eventually releases the waiting state");
var jumpAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
positionSync.Begin(12_000, 98_000, 2_000, 7_500, jumpAdmission.Task);
Check(positionSync.AwaitingPosition(12_050, true, 1, 2250),
    "An optimistic native time cannot advance history while the old HLS packets are still being read");
jumpAdmission.SetResult();
Check(!positionSync.AwaitingPosition(12_080, true, 1, 2350),
    "A fresh clock and the matching HTTP destination settle a remote seek without extra polling");
var neverFetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
positionSync.Begin(52_000, 12_000, 3_000, 7_500, neverFetched.Task);
Check(positionSync.AwaitingPosition(52_050, true, 1, 3200) && !positionSync.AwaitingPosition(52_080, true, 1, 5600),
    "A native cache hit without HTTP cannot leave the slider waiting indefinitely");
positionSync.Begin(52_000, 12_000, 3_000, 7_500, neverFetched.Task);
positionSync.Begin(36_000, 12_000, 3_100, 7_500);
Check(!positionSync.AwaitingPosition(36_020, true, 1, 3200),
    "A second seek does not inherit an outstanding network receipt");
var reopenPolicy = new PlaybackRecoveryPolicy();
var networkClock = Snap(VLCState.Playing, true, 12_000, 120_000, 0) with { MediaGeneration = 1 };
reopenPolicy.Reset(1000);
Check(!reopenPolicy.ObserveStall(networkClock, 1000, false) &&
      !reopenPolicy.ObserveStall(networkClock, 12900, false) &&
      reopenPolicy.ObserveStall(networkClock, 13000, false) &&
      !reopenPolicy.ObserveStall(networkClock, 15000, true) &&
      !reopenPolicy.ObserveStall(networkClock, 20000, false),
    "Stream recovery waits for a sustained frozen clock and re-arms after intentional seeks and pauses");
Check(reopenPolicy.TryBeginAttempt(21000) && !reopenPolicy.TryBeginAttempt(22000) &&
      reopenPolicy.TryBeginAttempt(23000), "Recovery attempts use a bounded backoff");
reopenPolicy.RestartClock(24000);
var shortRecovery = networkClock with { MediaGeneration = 2, TimeMs = 12200 };
_ = reopenPolicy.ObserveStall(shortRecovery, 24000, false);
_ = reopenPolicy.ObserveStall(shortRecovery with { TimeMs = 12400 }, 24300, false);
Check(reopenPolicy.Attempts == 2, "A restarted decoder and its first advancing clock sample keep the retry budget");
for (var second = 1; second <= 17; second++)
    _ = reopenPolicy.ObserveStall(shortRecovery with { TimeMs = 12400 + second * 1000 }, 24300 + second * 1000, false);
Check(reopenPolicy.Attempts == 0 && PlaybackRecoveryPolicy.IsPrematureEnd(13000, 80000) &&
      !PlaybackRecoveryPolicy.IsPrematureEnd(78500, 80000),
    "Stable forward playback renews the budget and a natural end stays distinct from stream loss");
Check(reopenPolicy.TryBeginAttempt(50000) && reopenPolicy.TryBeginAttempt(52000) && reopenPolicy.TryBeginAttempt(56000) &&
      reopenPolicy.TryBeginAttempt(64000) && reopenPolicy.TryBeginAttempt(80000) &&
      reopenPolicy.IsExhausted && !reopenPolicy.TryBeginAttempt(120000), "Repeated failures stop reopening the same media after five attempts");
var hlsDiscontinuous = HlsVodTimeline.Read("""
    #EXTM3U
    #EXT-X-TARGETDURATION:17
    #EXTINF:17.0,
    first.ts
    #EXT-X-DISCONTINUITY
    #EXTINF:17.0,
    second.ts
    #EXT-X-DISCONTINUITY
    #EXTINF:17.0,
    third.ts
    #EXT-X-ENDLIST
    """);
var hlsClock = new HlsVodClock();
Check(hlsDiscontinuous is { DurationMs: 51_000 } && hlsDiscontinuous.DiscontinuitiesMs.SequenceEqual(new long[] { 17000, 34000 }) &&
      hlsClock.Observe(hlsDiscontinuous, 15_780) == 15_780 &&
      hlsClock.Observe(hlsDiscontinuous, 160) == 17_160 &&
      hlsClock.Observe(hlsDiscontinuous, 16_650) == 33_650 &&
      hlsClock.Observe(hlsDiscontinuous, 185) == 34_185 &&
      hlsClock.Observe(hlsDiscontinuous, 34_500) == 34_500,
    "VOD HLS clock maps native timestamp resets to the actual discontinuity boundaries and accepts absolute time");
hlsClock.Reset();
Check(hlsClock.Observe(hlsDiscontinuous!, 4200) == 4200 &&
      HlsVodTimeline.Read("#EXTM3U\n#EXTINF:5,\nlive.ts") is null,
    "An intentional seek resets the HLS clock offset and live playlists keep their own time base");
// Silent HTTP stall detection while LibVLC remains in VLCState.Playing with frozen TimeMs
var stallCoord = new PlaybackSeekCoordinator();
stallCoord.Reset(nowMs: 1_000);
_ = stallCoord.EvaluateTick(Snap(VLCState.Playing, true, 5_000, 120_000, 0), 5_000, 6_000, isLocalFile: false);
var stillFrozen = stallCoord.EvaluateTick(Snap(VLCState.Playing, true, 5_000, 120_000, 0), 5_000, 8_000, isLocalFile: false);
var sustainedFreeze = stallCoord.EvaluateTick(Snap(VLCState.Playing, true, 5_000, 120_000, 0), 5_000, 9_700, isLocalFile: false);
var localFrozen = stallCoord.EvaluateTick(Snap(VLCState.Playing, true, 5_000, 120_000, 0), 5_000, 12_000, isLocalFile: true);
Check(stillFrozen.ShowBuffering && sustainedFreeze.StallEventsInWindow == 1 && !localFrozen.ShowBuffering,
    "PlaybackSeekCoordinator detects silent HTTP playback freezes while LibVLC reports Playing, without flagging local files");

Check(!stallCoord.TogglePause(true, 12_100), "Pause issued while input reads are blocked");
var lateNativePause = stallCoord.EvaluateTick(Snap(VLCState.Playing, true, 5_000, 120_000, 0), 5_000, 22_100, false);
Check(!lateNativePause.EffectivePlaying && !lateNativePause.ShowBuffering &&
      stallCoord.TogglePause(lateNativePause.EffectivePlaying, 22_200) && !stallCoord.ManualPaused,
    "Even after ten seconds without a native acknowledgement the next tap resumes, not a second pause");
var stableAudio = new PlaybackTrack(7, "Fixture audio");
Check(PlayerService.SelectAudioTrackForTransfer(-1, null, false, stableAudio) == stableAudio,
    "A transient missing audio track restores the last stable track during automatic quality changes");
Check(PlayerService.SelectAudioTrackForTransfer(-1, null, true, stableAudio)?.Id == -1,
    "An explicit user audio disable is preserved across quality changes");
var currentAudio = new PlaybackTrack(9, "Replacement audio");
Check(PlayerService.SelectAudioTrackForTransfer(9, currentAudio, true, stableAudio) == currentAudio,
    "A valid current audio track takes precedence over the saved selection");
Check(PlayerService.ShouldConfirmAudioOnly(false, true, false, 5000, 2) == false &&
      PlayerService.ShouldConfirmAudioOnly(false, true, false, 5000, 3) &&
      !PlayerService.ShouldConfirmAudioOnly(true, true, false, 5000, 3) &&
      !PlayerService.ShouldConfirmAudioOnly(false, true, true, 5000, 3) &&
      !PlayerService.ShouldConfirmAudioOnly(false, false, false, 5000, 3),
    "Audio-only detection requires sustained evidence and never overrides a declared video track");

// --- 1.9.7 Regression: CloudBlockCache seek-epoch prefetch cancellation ---
var blockFixture = new CloudBlockFixture(totalSize: 25 * 1024 * 1024);
using var blockHttp = new HttpClient(blockFixture);
using var providerGate = new SemaphoreSlim(3, 3);
using (var seeded = new CloudBlockCache(blockHttp, new Uri("https://example.invalid/a.mp4"),
    new Uri("https://example.invalid/a.mp4"), new Dictionary<string, string>(), 25 * 1024 * 1024,
    "video/mp4", null, 1024 * 1024, 3, providerGate, null, null, CancellationToken.None))
{
    // Opening response drops mid-block after a non-aligned prefix has already reached the reader.
    var first = new MemoryStream(Enumerable.Repeat((byte)77, 65539).ToArray());
    seeded.SeedFromStream(0, first, seeded.BlockSize, first);
    await using var reader = seeded.OpenRangeStream(0, seeded.BlockSize - 1);
    var bytes = new byte[seeded.BlockSize];
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await reader.ReadExactlyAsync(bytes, timeout.Token);
    Check(blockFixture.LastFrom == 65539 && bytes.AsSpan(0, 65539).IndexOfAnyExcept((byte)77) == -1 &&
        bytes.AsSpan(65539).IndexOfAnyExcept((byte)1) == -1, "Opening block survives a dropped connection without repeating or losing bytes");
}
using (var segmentReplay = new ProgressiveSegmentBuffer())
{
    var first = new byte[70000];
    first[65536] = 7;
    segmentReplay.Start(90000, "video/mp2t");
    segmentReplay.Append(first);
    Check(segmentReplay.MatchesPrefix(65000, first.AsSpan(65000)) && !segmentReplay.MatchesPrefix(65000, new byte[5000]),
        "HLS replay checks the previous payload across pooled chunk boundaries when Range is ignored");
    using var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[20000]) };
    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(70000, 89999, 90000);
    var originalTag = new EntityTagHeaderValue("\"original\"");
    Check(CloudMediaProxy.MatchesContinuation(response, 70000, 89999, 90000, originalTag) &&
        !CloudMediaProxy.MatchesContinuation(response, 70000, 89999, 90001, originalTag) &&
        !CloudMediaProxy.MatchesContinuation(response, 70000, 89998, 90000, originalTag),
        "Media resume requires an exact suffix and matching entity size");
    response.Headers.ETag = new EntityTagHeaderValue("\"replaced\"");
    Check(!CloudMediaProxy.MatchesContinuation(response, 70000, 89999, 90000, originalTag),
        "Media resume rejects a changed resource even if the byte range matches");
}
using (var cache = new CloudBlockCache(
    blockHttp,
    new Uri("https://cloud-block.example.invalid/video.mp4"),
    new Uri("https://cloud-block.example.invalid/video.mp4"),
    new Dictionary<string, string>(),
    totalLength: 25 * 1024 * 1024,
    contentType: "video/mp4",
    entityTag: null,
    blockSize: 1024 * 1024,
    maxThreads: 3,
    providerGate: providerGate,
    parentToken: CancellationToken.None,
    refresh: null,
    onUpstreamUpdated: null))
{
    var buf = new byte[4096];
    await using (var s1 = cache.OpenRangeStream(0, 4095))
    {
        var r1 = await s1.ReadAsync(buf, CancellationToken.None);
        Check(r1 == buf.Length, "CloudBlockCache serves initial range read");
    }
    await Task.Delay(50);
    var jumpOffset = 20L * 1024 * 1024;
    await using (var s2 = cache.OpenRangeStream(jumpOffset, jumpOffset + 4095))
    {
        var r2 = await s2.ReadAsync(buf, CancellationToken.None);
        Check(r2 == buf.Length && cache.PrefetchCancellations > 0,
            "CloudBlockCache cancels stale speculative lookahead blocks on distant seeks and serves target immediately");
    }
}

var segmentBytes = new byte[132_096];
for (var i = 0; i < segmentBytes.Length; i++) segmentBytes[i] = (byte)(i % 251);
using (var segment = new ProgressiveSegmentBuffer())
{
    segment.Start(segmentBytes.Length, "video/mp2t");
    await segment.Ready;
    segment.Append(segmentBytes.AsSpan(0, 65_536));
    await using var reader = segment.OpenStream();
    var firstPart = new byte[65_536];
    Check(await reader.ReadAtLeastAsync(firstPart, firstPart.Length) == firstPart.Length && firstPart.SequenceEqual(segmentBytes[..65_536]),
        "A progressive HLS segment serves downloaded bytes before the whole segment finishes");
    var pendingRead = reader.ReadAtLeastAsync(new byte[1024], 1024).AsTask();
    await Task.Delay(30);
    Check(!pendingRead.IsCompleted, "A progressive segment reader waits efficiently for the next byte range");
    segment.Append(segmentBytes.AsSpan(65_536, 65_536));
    await pendingRead;
    segment.Append(segmentBytes.AsSpan(131_072));
    segment.Complete();
    using var remainder = new MemoryStream();
    await reader.CopyToAsync(remainder);
    Check(segment.IsCompleted && segment.Error is null && remainder.Length == segmentBytes.Length - 65_536 - 1024,
        "The progressive segment completes with the exact advertised content length");
}
var throughput = new NetworkThroughputMeter();
throughput.Record(1024 * 1024, TimeSpan.FromSeconds(1));
throughput.Record(2 * 1024 * 1024, TimeSpan.FromSeconds(1));
Check(throughput.Snapshot() is { BytesPerSecond: > 0, Stability: > 0 },
    "Network throughput uses real byte counts and elapsed upstream time");
var adaptive = new AdaptivePlaybackController();
AdaptivePlaybackSample AdaptiveSample(long now, bool buffering = false, bool automatic = true, bool higher = false) => new(
    5_000_000, 0.9, buffering ? 0 : 24, buffering, true, true, automatic, true, higher, 0, 0, now);
Check(!adaptive.Evaluate(AdaptiveSample(1000, buffering: true)).SuggestLowerQuality,
    "Continuous adaptation does not react to a single short buffering event");
Check(adaptive.Evaluate(AdaptiveSample(9001, buffering: true)).SuggestLowerQuality,
    "Continuous adaptation lowers a replaceable direct source only after sustained buffering");
Check(!adaptive.Evaluate(AdaptiveSample(10_000, buffering: true, automatic: false)).SuggestLowerQuality,
    "Manual quality remains pinned while the adaptive controller evaluates telemetry");
for (var now = 20_000L; now < 30_000L; now += 1000)
    _ = adaptive.Evaluate(AdaptiveSample(now) with { FrameCostMs = 20, FrameBudgetMs = 10 });
Check(adaptive.Evaluate(AdaptiveSample(30_000)).EnhancementScale < 0.8,
    "The local enhancement budget scales continuously when frame cost exceeds its deadline");
Check(!adaptive.Evaluate(AdaptiveSample(100_000, higher: true)).SuggestRaiseQuality &&
      adaptive.Evaluate(AdaptiveSample(160_001, higher: true)).SuggestRaiseQuality,
    "Quality recovery requires a stable window and observes the post-downgrade cooldown");
Check(PlaybackFeatures.ColorRestorationAvailable &&
      PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ColorRestorationKey) &&
      !PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ClarityEnhancementKey) &&
      PlaybackFeatures.IsEnabled(database, PlaybackFeatures.SmartPrefetchKey),
    "Color restoration is stable and enabled by default while clarity remains opt-in");
await database.SetSettingAsync(PlaybackFeatures.ColorRestorationKey, "false");
await database.SetSettingAsync(PlaybackFeatures.ClarityEnhancementKey, "false");
Check(!PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ColorRestorationKey) &&
      !await PlaybackFeatures.IsEnabledAsync(database, PlaybackFeatures.ColorRestorationKey, default) &&
      !PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ClarityEnhancementKey) &&
      PlaybackFeatures.IsEnabled(database, PlaybackFeatures.SmartPrefetchKey),
    "Playback enhancement settings preserve explicitly saved opt-outs");
await database.SetSettingAsync(PlaybackFeatures.ColorRestorationKey, "true");
Check(await PlaybackFeatures.IsEnabledAsync(database, PlaybackFeatures.ColorRestorationKey, default),
    "Color restoration can be re-enabled cleanly after opt-out");
await database.SetSettingAsync(PlaybackFeatures.ClarityEnhancementKey, "true");
Check(VideoColorMath.PqInverse(0) == 0 && Math.Abs(VideoColorMath.PqInverse(1) - 10_000) < 0.001 &&
      Math.Abs(VideoColorMath.PqInverse(VideoColorMath.PqForward(203)) - 203) < 0.01 &&
      Math.Abs(VideoColorMath.PqInverse(VideoColorMath.PqForward(1000)) - 1000) < 0.05 &&
      VideoColorMath.PqInverse(0.5) is > 80 and < 100 &&
      VideoColorMath.HlgInverse(0) == 0 && VideoColorMath.HlgInverse(1) > 999 &&
      VideoColorMath.ToneMap(50, 1000) < VideoColorMath.ToneMap(203, 1000) &&
      VideoColorMath.ToneMap(203, 1000) < VideoColorMath.ToneMap(1000, 1000) &&
      VideoColorMath.ToneMap(203, 1000) > 0.72 &&
      Math.Abs(VideoColorMath.ToneMap(20, 4000) - VideoColorMath.ToneMap(20, 1000)) < 0.04 &&
      Math.Abs(VideoColorMath.ToSrgb(1) - 1) < 0.000001,
    "Self-developed BT.2390 color math preserves PQ/HLG endpoints, 203-nit white anchor, and dark-scene stability");
{
    var hlgMid = VideoColorMath.HlgSceneToDisplayNits(0.5, 0.5, 0.5, 1000);
    var hlgPeak = VideoColorMath.HlgSceneToDisplayNits(1.0, 1.0, 1.0, 1000);
    Check(hlgMid.R is > 400 and < 460 && Math.Abs(hlgPeak.R - 1000) < 0.1,
        "HLG OOTF applies BT.2100 system gamma 1.2 without flattening mid-tones");

    var dvNeutral2020 = VideoColorMath.DolbyProfile5ToLinear2020(0.55, 0, 0);
    var dvNeutralSrgb = VideoColorMath.RestoreBt2020NitsToSrgb(dvNeutral2020.R, dvNeutral2020.G, dvNeutral2020.B, 1000);
    Check(Math.Abs(dvNeutralSrgb.R - dvNeutralSrgb.G) < 0.01 && Math.Abs(dvNeutralSrgb.G - dvNeutralSrgb.B) < 0.01 &&
          dvNeutralSrgb.R is > 0.5 and < 0.95,
        "Dolby Vision Profile 5 IPTPQc2 neutral decode yields pure gray without magenta/purple cast");

    var dvWarm2020 = VideoColorMath.DolbyProfile5ToLinear2020(0.55, 0.04, 0.10);
    var dvWarmSrgb = VideoColorMath.RestoreBt2020NitsToSrgb(dvWarm2020.R, dvWarm2020.G, dvWarm2020.B, 1000);
    Check(dvWarmSrgb.R > dvWarmSrgb.G && dvWarmSrgb.G > dvWarmSrgb.B,
        "Dolby Vision Profile 5 IPTPQc2 chromatic decode preserves natural warm hue balance");
}
{
    var scene = new ushort[48 * 27];
    for (var i = 0; i < scene.Length; i++) scene[i] = (ushort)((i % 10 == 0 ? 940 : 64) << 6);
    var analyzer = new VideoColorRestorer();
    analyzer.Reset(masteringPeakNits: 1000, knownFullRange: false);
    var pin = System.Runtime.InteropServices.GCHandle.Alloc(scene, System.Runtime.InteropServices.GCHandleType.Pinned);
    try
    {
        var settings = analyzer.ObserveP010(pin.AddrOfPinnedObject(), 48 * 2, 48, 27,
            VideoColorKind.Hdr10, 1.0, nowMs: 1_000, knownFullRange: false, masteringPeakNits: 1000);
        Check(settings.AverageNits < 95 && Math.Abs(settings.TargetNits - 203) < 0.001,
            "Log-luminance scene analysis prevents isolated HDR highlights from dominating exposure or moving diffuse white");
        Array.Clear(scene);
        var black = analyzer.ObserveP010(pin.AddrOfPinnedObject(), 96, 48, 27, VideoColorKind.Hdr10, 1, 1200);
        Check(black == settings, "Black transitions hold HDR levels instead of pumping exposure");
        analyzer.Reset();
        VideoToneMapSettings ReadRange(long at) => analyzer.ObserveP010(pin.AddrOfPinnedObject(), 96, 48, 27,
            VideoColorKind.Hdr10, 1, at);
        Array.Fill(scene, (ushort)(980 << 6));
        Check(!ReadRange(1500).FullRange && !ReadRange(1700).FullRange && ReadRange(1900).FullRange,
            "Range inference needs repeated evidence");
        Array.Fill(scene, (ushort)(480 << 6));
        for (var i = 1; i <= 8; i++) ReadRange(1900 + i * 200);
        Check(analyzer.Current.FullRange && !analyzer.ObserveP010(pin.AddrOfPinnedObject(), 96, 48, 27,
            VideoColorKind.Hdr10, 1, 3800, knownFullRange: false).FullRange,
            "Midtones retain full range and explicit stream metadata takes precedence");
    }
    finally { pin.Free(); }
}
Check(NativeShaderCompiler.VertexShader.Length > 0 && NativeShaderCompiler.PixelShader.Length > 0,
    "The embedded HLSL vertex and pixel shaders compile through the Windows D3D compiler");
const string colorMaster = """
    #EXTM3U
    #EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1280x720,FRAME-RATE=60,VIDEO-RANGE=PQ,CODECS="hvc1.2.4.L120"
    pq-low.m3u8
    #EXT-X-STREAM-INF:BANDWIDTH=8000000,RESOLUTION=1280x720,FRAME-RATE=60,VIDEO-RANGE=PQ,CODECS="hvc1.2.4.L120"
    pq-high.m3u8
    #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1280x720,VIDEO-RANGE=SDR,CODECS="avc1.640028"
    sdr-720.m3u8
    #EXT-X-STREAM-INF:BANDWIDTH=9000000,RESOLUTION=1920x1080,VIDEO-RANGE=SDR,CODECS="avc1.640028"
    sdr-1080.m3u8
    """;
var restoredHls = HlsManifest.SelectQualities(colorMaster, new QualityOption("自动", 0), false, colorRestoration: true);
var compatibleHls = HlsManifest.SelectQualities(colorMaster, new QualityOption("自动", 0), false, colorRestoration: false);
var nativeHls = HlsManifest.SelectQualities(colorMaster, new QualityOption("自动", 0), true, colorRestoration: true);
Check(restoredHls is { Range: HlsVideoRange.Pq, VariantCount: 2, ColorNotice: VideoColorCompatibility.ToneMapNotice } &&
      restoredHls.Playlist?.Contains("pq-low.m3u8", StringComparison.Ordinal) == true &&
      restoredHls.Playlist.Contains("pq-high.m3u8", StringComparison.Ordinal) && !restoredHls.Playlist.Contains("sdr-", StringComparison.Ordinal),
    "Color restoration retains multiple same-range PQ bitrates without forcing an SDR rewrite");
Check(compatibleHls is { Range: HlsVideoRange.Sdr, VariantCount: 2 } && compatibleHls.Playlist?.Contains("pq-", StringComparison.Ordinal) == false &&
      nativeHls?.Playlist?.Contains("pq-high.m3u8", StringComparison.Ordinal) == true &&
      nativeHls.Playlist.Contains("sdr-1080.m3u8", StringComparison.Ordinal),
    "Native HDR and compatibility selection preserve valid rendition choices for their output paths");

// --- v2.1.2 Stage 1 Regressions: Dolby Profile 5 HLS, Container Color Probe, Audio Recovery & ISO Disc Images ---
{
    const string dolbyOnlyMaster = """
        #EXTM3U
        #EXT-X-STREAM-INF:BANDWIDTH=4577671,VIDEO-RANGE=PQ,CODECS="dvh1.05.01,mp4a.40.2",RESOLUTION=1280x720
        dolby/test.m3u8
        """;
    var dvNative = HlsManifest.SelectQualities(dolbyOnlyMaster, new QualityOption("自动", 0), hdrDisplay: true, colorRestoration: true);
    var dvCompat = HlsManifest.SelectQualities(dolbyOnlyMaster, new QualityOption("自动", 0), hdrDisplay: false, colorRestoration: true);
    var dvCompatOff = HlsManifest.SelectQualities(dolbyOnlyMaster, new QualityOption("自动", 0), hdrDisplay: false, colorRestoration: false);
    Check(dvNative is { RequiresDolbyVision: false, IsDolbyProfile5: true, Range: HlsVideoRange.DolbyVision, ColorNotice: VideoColorCompatibility.DolbyNativeNotice } &&
          dvCompat is { RequiresDolbyVision: false, IsDolbyProfile5: true, Range: HlsVideoRange.DolbyVision, ColorNotice: VideoColorCompatibility.DolbyCompatNotice } &&
          dvCompatOff is { RequiresDolbyVision: false, IsDolbyProfile5: true, Range: HlsVideoRange.DolbyVision, ColorNotice: VideoColorCompatibility.DolbyCompatNotice },
        "Dolby Vision Profile 5 HLS routes cleanly to both native HDR and compatible SDR decoding without rejecting playback");

    var fixtureRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "qa-fixture", "apple-color"));
    if (Directory.Exists(fixtureRoot))
    {
        var dvProbe = MediaColorProbe.ProbeFile(Path.Combine(fixtureRoot, "dolby", "quick.mp4"));
        var pqProbe = MediaColorProbe.ProbeFile(Path.Combine(fixtureRoot, "pq", "quick.mp4"));
        var sdrProbe = MediaColorProbe.ProbeFile(Path.Combine(fixtureRoot, "fixed.mp4"));
        Check(dvProbe.ColorKind == VideoColorKind.DolbyVisionProfile5 &&
              pqProbe.ColorKind == VideoColorKind.Hdr10 &&
              sdrProbe.ColorKind == VideoColorKind.Sdr,
            "MediaColorProbe identifies Dolby Profile 5, HDR10 PQ, and SDR from real MP4 containers");
    }

    // Synthetic MP4 container with BT.2020 SDR (帧彩 / WideColorSdr) colr nclx atom
    var wideColorMp4 = new byte[48];
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(wideColorMp4.AsSpan(0, 4), 24);
    Encoding.ASCII.GetBytes("ftyp").CopyTo(wideColorMp4, 4);
    Encoding.ASCII.GetBytes("isom").CopyTo(wideColorMp4, 8);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(wideColorMp4.AsSpan(24, 4), 19);
    Encoding.ASCII.GetBytes("colr").CopyTo(wideColorMp4, 28);
    Encoding.ASCII.GetBytes("nclx").CopyTo(wideColorMp4, 32);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(wideColorMp4.AsSpan(36, 2), 9);  // BT.2020 primaries
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(wideColorMp4.AsSpan(38, 2), 1);  // BT.709 transfer
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(wideColorMp4.AsSpan(40, 2), 9);  // BT.2020 matrix
    wideColorMp4[42] = 0x00;
    var wideProbe = MediaColorProbe.ProbeBytes(wideColorMp4);
    Check(wideProbe.ColorKind == VideoColorKind.WideColorSdr && wideProbe.FullRange == false,
        "MediaColorProbe detects BT.2020 SDR (WideColorSdr / 帧彩) from colr nclx metadata");

    // Hardware decode failure log detection. The mid-playback audio self-healing that used to be checked
    // here (track toggling, fallback track selection, DirectSound fallback) was removed in 2.1.8: it
    // reacted to transient volume/device states that libvlc recovers from on its own, and each reaction
    // cost the listener seconds of silence or a full restart.
    Check(PlayerService.IsHardwareDecodeFailureLog("d3d11va", "Failed to create video decoder"),
        "D3D11 hardware decode failure detection works deterministically");

    // Synthetic ISO 9660 DVD image regression (VIDEO_TS/VTS_01_0.VOB skipped, VTS_01_1 + VTS_01_2 concatenated & seekable)
    var isoImage = new byte[2048 * 32];
    const int pvdOff = 16 * 2048;
    isoImage[pvdOff] = 1;
    Encoding.ASCII.GetBytes("CD001").CopyTo(isoImage, pvdOff + 1);
    isoImage[pvdOff + 6] = 1;
    // Root directory record at PVD + 156 pointing to sector 18 (1 sector)
    isoImage[pvdOff + 156] = 34;
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(isoImage.AsSpan(pvdOff + 156 + 2, 4), 18);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(isoImage.AsSpan(pvdOff + 156 + 10, 4), 2048);
    isoImage[pvdOff + 156 + 25] = 0x02;
    isoImage[pvdOff + 156 + 32] = 1;
    // Sector 18: root directory containing VIDEO_TS subdirectory at sector 19
    static int WriteIsoEntry(byte[] img, int pos, uint sector, uint size, byte flags, string name)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var len = 33 + nameBytes.Length + ((33 + nameBytes.Length) & 1);
        img[pos] = (byte)len;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(pos + 2, 4), sector);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(pos + 10, 4), size);
        img[pos + 25] = flags;
        img[pos + 32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(img, pos + 33);
        return pos + len;
    }
    var rPos = 18 * 2048;
    rPos = WriteIsoEntry(isoImage, rPos, 18, 2048, 0x02, "\0");
    rPos = WriteIsoEntry(isoImage, rPos, 18, 2048, 0x02, "\x01");
    WriteIsoEntry(isoImage, rPos, 19, 2048, 0x02, "VIDEO_TS");
    // Sector 19: VIDEO_TS directory containing menu VTS_01_0.VOB (sector 20, 4096B) + feature VTS_01_1.VOB (sector 22, 3000B) + VTS_01_2.VOB (sector 25, 2500B)
    var vPos = 19 * 2048;
    vPos = WriteIsoEntry(isoImage, vPos, 19, 2048, 0x02, "\0");
    vPos = WriteIsoEntry(isoImage, vPos, 18, 2048, 0x02, "\x01");
    vPos = WriteIsoEntry(isoImage, vPos, 20, 4096, 0x00, "VTS_01_0.VOB;1");
    vPos = WriteIsoEntry(isoImage, vPos, 22, 3000, 0x00, "VTS_01_1.VOB;1");
    WriteIsoEntry(isoImage, vPos, 25, 2500, 0x00, "VTS_01_2.VOB;1");
    for (var i = 0; i < 3000; i++) isoImage[22 * 2048 + i] = (byte)((i + 17) & 0xFF);
    for (var i = 0; i < 2500; i++) isoImage[25 * 2048 + i] = (byte)((i + 91) & 0xFF);
    using (var isoStream = new MemoryStream(isoImage))
    {
        var entry = IsoMediaReader.InspectStream(isoStream);
        Check(entry is { DiscKind: "DVD", TotalLength: 5500, Extents.Count: 2 } &&
              entry.Path.EndsWith("VTS_01_1.VOB", StringComparison.OrdinalIgnoreCase),
            "IsoMediaReader parses ISO 9660 DVD VIDEO_TS, skips menu VOB, and concatenates feature title VOBs");
        using var mediaInput = new IsoExtentMediaInput(isoStream, entry!, ownsStream: false);
        Check(mediaInput.Open(out var totalSize) && totalSize == 5500 && mediaInput.Seek(2990),
            "IsoExtentMediaInput reports exact concatenated extent size and seeks across extent boundaries");
        var spanBuf = new byte[20];
        var nativeBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal(spanBuf.Length);
        int readBytes;
        try
        {
            readBytes = mediaInput.Read(nativeBuf, (uint)spanBuf.Length);
            System.Runtime.InteropServices.Marshal.Copy(nativeBuf, spanBuf, 0, spanBuf.Length);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(nativeBuf); }
        Check(readBytes == 20 && spanBuf[0] == (byte)((2990 + 17) & 0xFF) && spanBuf[10] == (byte)((0 + 91) & 0xFF),
            "IsoExtentMediaInput reads contiguous bytes accurately across multi-extent VOB boundaries");
    }
    Check(LocalMediaService.IsSupportedMedia("Avatar.2009.BluRay.ISO") &&
          IsoMediaReader.IsIsoPath("https://nas.example.invalid/movies/BladeRunner.iso?sign=abc") &&
          HlsManifest.RecognizeResponse("https://nas.example.invalid/movies/Disc.iso", null) == "application/x-iso9660-image",
        "ISO disc images are recognized across local media scanning, URL routing, and HTTP media probing");

    // Bilibili quality 126 (杜比视界) + Dolby Audio visibility and selection regression
    using var biliHandler = new BilibiliDolbyFixtureHandler();
    using var biliHttp = new SourceHttpClient(biliHandler);
    using var biliDns = new DnsResolverService(database);
    using var biliCloud = new CloudDriveService(database, biliDns);
    var biliProvider = new BilibiliVodProvider(biliHttp, biliCloud);
    var biliSite = new SourceSite { Key = "bili-dv", Name = "B站杜比测试", Type = 3, Api = "csp_Bili", Ext = JsonDocument.Parse("""{"cookie":"SESSDATA=ok"}""").RootElement.Clone() };
    var dvAuto = await biliProvider.ResolvePlayAsync(biliSite, "哔哩哔哩", "170001+279786", new QualityOption("自动", 0),
        forDownload: false, hdrOutput: false, colorRestoration: true, CancellationToken.None);
    var dvForced = await biliProvider.ResolvePlayAsync(biliSite, "哔哩哔哩", "170001+279786", new QualityOption("杜比视界", 2160) { ProviderId = 126 },
        forDownload: false, hdrOutput: false, colorRestoration: true, CancellationToken.None);
    Check(dvAuto.ProviderQualities?.Any(q => q.ProviderId == 126 && q.IsAvailable) == true &&
          dvForced.ResolvedQuality?.ProviderId == 126 &&
          dvForced.ColorKind == VideoColorKind.DolbyVisionProfile5 &&
          dvForced.CustomColorSupported &&
          dvForced.AudioTracks?.Count == 2 && dvForced.BiliAudioChoices.SequenceEqual(new[]{"dolby","192"}),
        "Bilibili restores quality 126 (Dolby Vision) visibility/selection and exposes Dolby Audio alongside AAC fallback");
}

// --- v2.1.2 Stage 2 Regressions: Harmonic Throughput, Unified Stepless Bitrate + Auto-Quality Controller, Anti-Oscillation & CloudBlockCache Telemetry ---
{
    // 1. NetworkThroughputMeter: harmonic mean spike resistance, staleness decay, and RTT stability penalty
    var meter = new NetworkThroughputMeter();
    for (var i = 0; i < 4; i++)
        meter.Record(500_000, TimeSpan.FromSeconds(1), 10_000 + i * 1000);
    meter.Record(500_000, TimeSpan.FromMilliseconds(10), 14_000); // 50 MB/s fake cache spike
    var spiked = meter.Snapshot(14_500);
    Check(spiked.BytesPerSecond is > 400_000 and < 1_500_000 && !spiked.IsStale,
        "Harmonic throughput meter dampens single local-cache burst spikes instead of overestimating bandwidth");
    var weightedMeter = new NetworkThroughputMeter();
    weightedMeter.Record(8 * 1024 * 1024, TimeSpan.FromSeconds(1), 1_000);
    for (var i = 0; i < 3; i++) weightedMeter.Record(1024, TimeSpan.FromSeconds(1), 2_000 + i * 1_000);
    Check(weightedMeter.Snapshot(5_000).BytesPerSecond > 1_000_000,
        "Byte-weighted throughput prevents tiny slow probes from collapsing the media bandwidth estimate");
    var stale = meter.Snapshot(45_000); // 31s idle
    Check(stale.IsStale && stale.BytesPerSecond < spiked.BytesPerSecond * 0.65,
        "Throughput meter applies staleness decay when upstream stalls silently for >12 seconds");
    var rttMeter = new NetworkThroughputMeter();
    rttMeter.Record(1_000_000, TimeSpan.FromSeconds(1), 1_000);
    rttMeter.Record(1_000_000, TimeSpan.FromSeconds(1), 2_000);
    var lowRttStability = rttMeter.Snapshot(2_500).Stability;
    for (var i = 0; i < 6; i++) rttMeter.RecordLatency(TimeSpan.FromMilliseconds(950));
    var highRttSnap = rttMeter.Snapshot(2_500);
    Check(highRttSnap.AverageRttMs > 450 && highRttSnap.Stability < lowRttStability,
        "High upstream RTT lowers throughput stability and informs adaptive buffer sizing");

    // 2. Unified AdaptivePlaybackController: buffer-first shield, same-res bitrate preference, micro-stall & predictive deficit
    var ctrl = new AdaptivePlaybackController();
    var shield = ctrl.Evaluate(new AdaptivePlaybackSample(
        BytesPerSecond: 1_400_000, Stability: 0.42, BufferedSeconds: 5.0,
        IsBuffering: false, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
        HasLowerQuality: true, HasHigherQuality: false, FrameCostMs: 0, FrameBudgetMs: 0, NowMs: 1_000,
        StreamBitrateBytesPerSec: 1_500_000, HasSameResolutionLowerBitrate: true, AverageRttMs: 320));
    Check(shield.RecommendedConcurrency == 1 && shield.TargetBufferSeconds >= 16 &&
          shield.Action == AdaptiveAction.ProtectBuffer && !shield.SuggestLowerQuality,
        "Weak/jittery links first shield playback via sequential prefetch and expanded buffer without dropping quality");

    var sameResCtrl = new AdaptivePlaybackController();
    _ = sameResCtrl.Evaluate(new AdaptivePlaybackSample(
        600_000, 0.5, 1.0, IsBuffering: true, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
        HasLowerQuality: true, HasHigherQuality: false, 0, 0, NowMs: 1_000,
        StreamBitrateBytesPerSec: 1_500_000, HasSameResolutionLowerBitrate: true));
    var sameResDrop = sameResCtrl.Evaluate(new AdaptivePlaybackSample(
        600_000, 0.5, 1.0, IsBuffering: true, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
        HasLowerQuality: true, HasHigherQuality: false, 0, 0, NowMs: 9_100,
        StreamBitrateBytesPerSec: 1_500_000, HasSameResolutionLowerBitrate: true));
    Check(sameResDrop.SuggestLowerQuality && sameResDrop.Action == AdaptiveAction.LowerBitrate &&
          sameResDrop.PreferSameResolutionLowerBitrate,
        "Sustained congestion prefers same-resolution stepless bitrate reduction before lowering resolution");

    var microCtrl = new AdaptivePlaybackController();
    var microDrop = microCtrl.Evaluate(new AdaptivePlaybackSample(
        700_000, 0.55, 3.5, IsBuffering: false, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
        HasLowerQuality: true, HasHigherQuality: false, 0, 0, NowMs: 20_000,
        StreamBitrateBytesPerSec: 1_500_000, HasSameResolutionLowerBitrate: false, StallEventsInWindow: 3));
    Check(microDrop.SuggestLowerQuality && microDrop.Action == AdaptiveAction.LowerQuality,
        "Repeated micro-stalls inside the rolling window trigger step-down even without continuous 8s buffering");
    _ = microCtrl.Evaluate(new AdaptivePlaybackSample(
        5_000_000, 0.9, 24, false, true, true, true, true, false, 0, 0, NowMs: 30_000,
        StreamBitrateBytesPerSec: 1_500_000, StallEventsInWindow: 0));
    var nextMicroDrop = microCtrl.Evaluate(new AdaptivePlaybackSample(
        700_000, 0.55, 3.5, false, true, true, true, true, false, 0, 0, NowMs: 66_000,
        StreamBitrateBytesPerSec: 1_500_000, StallEventsInWindow: 3));
    Check(nextMicroDrop.SuggestLowerQuality,
        "A new micro-stall burst can trigger adaptation after the previous rolling-window count resets");

    var interruptedBuffering = new AdaptivePlaybackController();
    AdaptivePlaybackSample BufferingSample(long now, double buffered, double bytes, bool buffering = true) => new(
        bytes, 0.55, buffered, buffering, true, true, true, true, false, 0, 0, now,
        StreamBitrateBytesPerSec: 1_500_000);
    _ = interruptedBuffering.Evaluate(BufferingSample(1_000, 1, 700_000));
    _ = interruptedBuffering.Evaluate(BufferingSample(5_000, 10, 2_000_000));
    _ = interruptedBuffering.Evaluate(BufferingSample(9_000, 1, 700_000));
    var interruptedTooSoon = interruptedBuffering.Evaluate(BufferingSample(10_000, 1, 700_000));
    var interruptedSustained = interruptedBuffering.Evaluate(BufferingSample(17_100, 1, 700_000));
    Check(!interruptedTooSoon.SuggestLowerQuality && interruptedSustained.SuggestLowerQuality,
        "Non-severe buffering clears stale timing so only eight consecutive severe seconds trigger a downgrade");

    var deficitCtrl = new AdaptivePlaybackController();
    long[] variants = [12_000_000, 10_000_000, 6_000_000, 3_000_000];
    Check(AdaptiveQualityLadder.LowerBitrate(variants, variants[0], 800_000) == 6_000_000 &&
          AdaptiveQualityLadder.LowerBitrate(variants, variants[0], 200_000) == 3_000_000 &&
          AdaptiveQualityLadder.LowerBitrate(variants, variants[0]) == 10_000_000,
        "Measured byte budget selects the highest sustainable same-size track in bits, including a deep deficit");
    var speedCtrl = new AdaptivePlaybackController();
    var staleCtrl = new AdaptivePlaybackController();
    var manualCtrl = new AdaptivePlaybackController();
    AdaptivePlaybackDecision speedResult = default;
    var guarded = true;
    for (var i = 0; i < 5; i++)
    {
        var falling = BufferingSample(1000 + i * 1000, 10 - i * 2, 1_600_000, false)
            with { PlaybackRate = 2, HasSameResolutionLowerBitrate = true };
        speedResult = speedCtrl.Evaluate(falling);
        guarded &= !staleCtrl.Evaluate(falling with { ThroughputStale = true }).SuggestLowerQuality &&
            !manualCtrl.Evaluate(falling with { IsAutomatic = false }).SuggestLowerQuality;
    }
    Check(speedResult.Action == AdaptiveAction.LowerBitrate && speedResult.TargetBytesPerSecond <= 800_000 && guarded,
        "2x playback anticipates empty buffers without reacting to idle measurements or overriding a manual choice");
    Check(speedCtrl.UpdateEnhancement(18, 16, false) < 0.65 &&
          speedCtrl.UpdateEnhancement(6, 16, false) < 0.65 &&
          speedCtrl.UpdateEnhancement(6, 16, true) == 0 &&
          speedCtrl.UpdateEnhancement(6, 16, false) is > 0 and < 0.1,
        "Audio pressure suspends sharpening and a healthy render budget restores it gradually");
    AdaptivePlaybackDecision deficitDecision = default;
    for (var step = 0; step <= 13; step++)
    {
        var buf = Math.Max(0.8, 5.6 - step * 0.35);
        deficitDecision = deficitCtrl.Evaluate(new AdaptivePlaybackSample(
            BytesPerSecond: 750_000, Stability: 0.7, BufferedSeconds: buf,
            IsBuffering: false, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
            HasLowerQuality: true, HasHigherQuality: false, 0, 0, NowMs: 10_000 + step * 1_000,
            StreamBitrateBytesPerSec: 1_500_000, HasSameResolutionLowerBitrate: true));
        if (deficitDecision.SuggestLowerQuality) break;
    }
    Check(deficitDecision.SuggestLowerQuality && deficitDecision.Action == AdaptiveAction.LowerBitrate,
        "Sustained bandwidth deficit with draining buffer triggers predictive bitrate step-down before starvation");

    // 3. Bounce-back anti-oscillation & 10-minute fluctuating-bandwidth stability test
    var bounceCtrl = new AdaptivePlaybackController();
    _ = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        3_500_000, 0.92, 22, false, true, true, true, true, true, 0, 0, NowMs: 100_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    var firstUpgrade = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        3_500_000, 0.92, 22, false, true, true, true, true, true, 0, 0, NowMs: 161_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    Check(firstUpgrade.SuggestRaiseQuality && bounceCtrl.OscillationPenaltyLevel == 0,
        "Clean sustained headroom raises quality once stability window completes");
    // Drop back within 150s bounce window -> ratchets OscillationPenaltyLevel to 1
    _ = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        700_000, 0.45, 0.5, true, true, true, true, true, false, 0, 0, NowMs: 200_000,
        StreamBitrateBytesPerSec: 2_000_000));
    var bounceDown = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        700_000, 0.45, 0.5, true, true, true, true, true, false, 0, 0, NowMs: 208_500,
        StreamBitrateBytesPerSec: 2_000_000));
    Check(bounceDown.SuggestLowerQuality && bounceCtrl.OscillationPenaltyLevel == 1,
        "Downgrading shortly after an upgrade ratchets anti-oscillation penalty level");
    // Recovery after penalty requires 120s window (blocked at 65s) and 1.55x headroom (blocked at 1.4x)
    _ = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        3_500_000, 0.92, 24, false, true, true, true, true, true, 0, 0, NowMs: 300_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    var tooSoon = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        3_500_000, 0.92, 24, false, true, true, true, true, true, 0, 0, NowMs: 365_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    var insufficientHeadroom = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        2_800_000, 0.92, 24, false, true, true, true, true, true, 0, 0, NowMs: 425_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    // Re-arm stability with sufficient 1.75x headroom for full 120s
    _ = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        3_600_000, 0.92, 24, false, true, true, true, true, true, 0, 0, NowMs: 426_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    var recoveredAfterPenalty = bounceCtrl.Evaluate(new AdaptivePlaybackSample(
        3_600_000, 0.92, 24, false, true, true, true, true, true, 0, 0, NowMs: 547_000,
        StreamBitrateBytesPerSec: 1_000_000, NextHigherBitrateBytesPerSec: 2_000_000));
    Check(!tooSoon.SuggestRaiseQuality && !insufficientHeadroom.SuggestRaiseQuality && recoveredAfterPenalty.SuggestRaiseQuality,
        "Anti-oscillation penalty enforces extended stability window and higher headroom before upgrading again");

    // 10-minute oscillating weak link stress test: zero ping-pong
    var oscCtrl = new AdaptivePlaybackController();
    var tier = 1; // 1 = high (1.8 MB/s), 0 = medium (0.9 MB/s)
    var bufSim = 12.0;
    var switches = 0;
    for (var sec = 0; sec < 600; sec++)
    {
        var bw = ((sec / 35) % 2 == 0) ? 950_000.0 : 2_500_000.0;
        var streamRate = tier == 1 ? 1_800_000.0 : 900_000.0;
        var nextRate = tier == 0 ? 1_800_000.0 : 0.0;
        bufSim = Math.Clamp(bufSim + (bw / streamRate - 1.0), 0, 24);
        var d = oscCtrl.Evaluate(new AdaptivePlaybackSample(
            bw, 0.68, bufSim, bufSim <= 0.1, true, true, true, tier > 0, tier < 1, 0, 0,
            NowMs: 1_000 + sec * 1_000L, StreamBitrateBytesPerSec: streamRate, NextHigherBitrateBytesPerSec: nextRate));
        if (d.SuggestLowerQuality && tier > 0) { tier--; switches++; }
        else if (d.SuggestRaiseQuality && tier < 1) { tier++; switches++; }
    }
    Check(switches <= 2, $"Oscillating 10-minute weak-link stress test prevents ping-pong switches (switches={switches})");

    // 4. Unified Quality/Bitrate Ladder ordering, same-resolution priority, and light toast formatting
    var biliLadder = AdaptiveQualityLadder.Order([
        new QualityOption("720P 高清", 720) { ProviderId = 64, BandwidthBps = 1_500_000 },
        new QualityOption("4K 超清", 2160) { ProviderId = 120, BandwidthBps = 12_000_000 },
        new QualityOption("1080P 高清", 1080) { ProviderId = 80, BandwidthBps = 2_500_000 },
        new QualityOption("1080P 60帧", 1080) { FrameRate = 60, ProviderId = 116, BandwidthBps = 6_000_000 },
        new QualityOption("1080P 高码率", 1080) { ProviderId = 112, BandwidthBps = 4_500_000 },
        new QualityOption("自动", 0)
    ]);
    Check(biliLadder.Select(q => q.ProviderId).SequenceEqual(new int?[] { 120, 116, 112, 80, 64 }),
        "AdaptiveQualityLadder sorts discrete tiers strictly by height, frame rate, and bitrate descending");
    var step1 = AdaptiveQualityLadder.FindNextLower(biliLadder, biliLadder[1], 1080); // 116 -> 112
    var step2 = AdaptiveQualityLadder.FindNextLower(biliLadder, step1.Option, 1080); // 112 -> 80
    var step3 = AdaptiveQualityLadder.FindNextLower(biliLadder, step2.Option, 1080); // 80 -> 64
    var up1 = AdaptiveQualityLadder.FindNextHigher(biliLadder, step2.Option); // 80 -> 112
    Check(step1.Option?.ProviderId == 112 && step1.SameResolution &&
          step2.Option?.ProviderId == 80 && step2.SameResolution &&
          step3.Option?.ProviderId == 64 && !step3.SameResolution &&
          up1.Option?.ProviderId == 112 && up1.SameResolution,
        "AdaptiveQualityLadder steps through same-resolution bitrate/fps tiers before reducing resolution");
    Check(AdaptiveQualityLadder.FormatNotice(AdaptiveNoticeKind.BitrateLowered, biliLadder[2], 4_000_000, 8_000_000).Contains("4 Mbps", StringComparison.Ordinal) &&
          AdaptiveQualityLadder.FormatNotice(AdaptiveNoticeKind.QualityLowered, biliLadder[4], null, null).Contains("720P", StringComparison.Ordinal) &&
          AdaptiveQualityLadder.FormatNotice(AdaptiveNoticeKind.QualityRestored, biliLadder[1], null, 4_000_000).Contains("恢复", StringComparison.Ordinal),
        "AdaptiveQualityLadder formats concise restrained notices for bitrate drop, quality drop, and recovery");

    // 5. HLS same-resolution bitrate steering preserves resolution & HDR range
    var pqAll = HlsManifest.SelectQualities(colorMaster, new QualityOption("自动", 0), hdrDisplay: false, colorRestoration: true);
    var pqCapped = HlsManifest.SelectQualities(colorMaster, new QualityOption("自动", 0), hdrDisplay: false, colorRestoration: true, maxBandwidthBps: 4_000_000);
    Check(pqAll is { SelectedBandwidthBps: 8_000_000 } &&
          pqAll.SameResolutionBitratesBps.SequenceEqual(new long[] { 8_000_000, 4_000_000 }) &&
          pqCapped is { Range: HlsVideoRange.Pq, VariantCount: 1, SelectedBandwidthBps: 4_000_000 } &&
          pqCapped.Playlist?.Contains("pq-low.m3u8", StringComparison.Ordinal) == true &&
          pqCapped.Playlist.Contains("pq-high.m3u8", StringComparison.Ordinal) == false,
        "HLS same-resolution bitrate capping selects lower-bitrate variant while preserving resolution and color range");

    // 6. CloudBlockCache forward buffer telemetry & MP4 tail moov probe protection
    var moovFixture = new CloudBlockFixture(totalSize: 25 * 1024 * 1024, slowRangeDelayMs: 100);
    using var moovHttp = new HttpClient(moovFixture);
    using var moovGate = new SemaphoreSlim(3, 3);
    using var moovCache = new CloudBlockCache(
        moovHttp,
        new Uri("https://cloud-block.example.invalid/moov.mp4"),
        new Uri("https://cloud-block.example.invalid/moov.mp4"),
        new Dictionary<string, string>(),
        totalLength: 25 * 1024 * 1024,
        contentType: "video/mp4",
        entityTag: null,
        blockSize: 1024 * 1024,
        maxThreads: 3,
        providerGate: moovGate,
        parentToken: CancellationToken.None,
        refresh: null,
        onUpstreamUpdated: null, boundedVideo: true);
    moovCache.SetAdaptiveProfile(16, 2, 1_000_000);
    var probeBuf = new byte[4096];
    await using (var s0 = moovCache.OpenRangeStream(0, (25L << 20) - 1))
        _ = await s0.ReadAsync(probeBuf, CancellationToken.None);
    using (var waitAhead = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        while (moovCache.GetBufferedBytesAhead() < (2L << 20) && !waitAhead.IsCancellationRequested)
            await Task.Delay(25);
    Check(moovCache.GetBufferedBytesAhead() >= (2L << 20) && moovCache.GetBufferedSeconds(1_000_000) >= 2.0,
        "CloudBlockCache reports real forward buffered bytes and seconds for unified ABR telemetry");
    // Simulate MP4 tail moov probe (block 0 -> last block 24): must NOT cancel startup block 1 prefetch
    await using (var tail = moovCache.OpenRangeStream(24L * 1024 * 1024, 24L * 1024 * 1024 + 4095))
        _ = await tail.ReadAsync(probeBuf, CancellationToken.None);
    Check(moovCache.PrefetchCancellations == 0,
        "CloudBlockCache preserves startup lookahead prefetch across initial MP4 tail moov atom probes");
    Check(moovCache.GetBufferedBytesAhead() >= (2L << 20),
        "A cold MP4 trailer read leaves telemetry at the sequential video cursor");
    await using (var headAgain = moovCache.OpenRangeStream(4096,8191))
        Check(await headAgain.ReadAsync(probeBuf,CancellationToken.None) == 4096 &&
              moovCache.GetBufferedBytesAhead() >= (2L << 20) - 4096 && moovCache.PrefetchCancellations == 0,
              "Returning to the head preserves contiguous startup ranges after a trailer probe");
    // Genuine mid-file seek still cancels stale prefetch
    await using (var mid = moovCache.OpenRangeStream(12L * 1024 * 1024, 12L * 1024 * 1024 + 4095))
        _ = await mid.ReadAsync(probeBuf, CancellationToken.None);
    Check(moovCache.PrefetchCancellations > 0,
        "CloudBlockCache still cancels stale lookahead blocks on genuine mid-file seeks");
    var stops = moovCache.PrefetchCancellations;
    await using (var header = moovCache.OpenRangeStream(0, 4095))
        Check(await header.ReadAsync(probeBuf, CancellationToken.None) == 4096 && moovCache.PrefetchCancellations == stops,
            "A bounded video reopen can read the cached header without throwing away the current forward window");
    await using (var end = moovCache.OpenRangeStream(24L << 20, (24L << 20) + 4095))
        Check(await end.ReadAsync(probeBuf, CancellationToken.None) == 4096 && moovCache.PrefetchCancellations == stops,
            "A trailer probe leaves the mid-file playback reservation intact");
    await using (var back = moovCache.OpenRangeStream(3L << 20, (3L << 20) + 4095))
        Check(await back.ReadAsync(probeBuf, CancellationToken.None) == 4096 && moovCache.PrefetchCancellations > stops,
            "Reading the earlier movie body still cancels stale forward reads");
}

// --- v2.1.2 Stage 3 Regressions: MPEG-TS HDR SPS VUI Probe, Emby/Jellyfin/WebDAV/NAS Media Servers, Seek Preview Placement & History Flush ---
{
    // 1. MPEG-TS HEVC SPS VUI auto-probe detects unlabeled HDR10 PQ stream (pattern/index0.ts)
    var patternTs = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "qa-fixture", "apple-color", "pattern", "index0.ts"));
    if (File.Exists(patternTs))
    {
        var tsProbe = MediaColorProbe.ProbeFile(patternTs);
        Check(tsProbe.ColorKind == VideoColorKind.Hdr10 && tsProbe.FullRange == false && tsProbe.Width > 0 && tsProbe.Height > 0,
            "MediaColorProbe parses MPEG-TS HEVC SPS dimensions and VUI for native renderer selection and BT.2390 restoration");
    }

    // 2. Self-hosted MediaServerService: Emby, Jellyfin, WebDAV, NAS + DPAPI secret isolation + retention across reset
    using var msFixture = new MediaServerFixtureHandler();
    using var msService = new MediaServerService(database, dns: null, cloud: null, customHandler: msFixture);

    // 2a. Emby password login, Views, paginated Browse, transparent 401 re-auth, Series VodItem & PlaybackRequest
    var embyDraft = new MediaServerConfig { Kind = MediaServerKind.Emby, Name = "家庭 Emby", Address = "http://emby.example.invalid:8096", Username = "alice" };
    var embyTest = await msService.TestConnectionAsync(embyDraft, "secret-pass");
    Check(embyTest.Ok && embyTest.ServerName == "HomeEmby" && !string.IsNullOrEmpty(embyTest.AccessToken) && embyTest.UserId == "u-emby",
        "Emby connection test authenticates with username/password and reads server info");
    embyDraft.ServerName = embyTest.ServerName!;
    embyDraft.UserId = embyTest.UserId!;
    var embySaved = await msService.SaveServerAsync(embyDraft, "secret-pass", embyTest.AccessToken);
    Check(!embySaved.ProtectedSecret.Contains("secret-pass", StringComparison.Ordinal) &&
          !embySaved.ProtectedToken.Contains(embyTest.AccessToken!, StringComparison.Ordinal),
        "MediaServerService encrypts passwords and access tokens via Windows DPAPI before SQLite storage");

    var embyViews = await msService.GetViewsAsync(embySaved);
    Check(embyViews.Count == 2 && embyViews[0].Name == "电影" && embyViews[1].Name == "剧集",
        "Emby library views load cleanly");
    msFixture.ExpireNextEmbyToken = true;
    var embyPage = await msService.BrowseAsync(embySaved, embyViews[1].Id, searchQuery: null, startIndex: 0, limit: 20);
    Check(embyPage.Items.Count == 2 && embyPage.TotalCount == 2 && msFixture.EmbyAuthCalls >= 2,
        "Emby browse transparently re-authenticates once when an access token expires (HTTP 401)");
    var seriesItem = embyPage.Items.First(i => i.IsSeries);
    var seriesVod = await msService.BuildSeriesVodItemAsync(embySaved, seriesItem);
    Check(seriesVod.SiteKey == $"mediaserver:{embySaved.Id}" && seriesVod.PlayFrom.Contains("第 1 季", StringComparison.Ordinal) &&
          seriesVod.PlayUrl.Contains("mediaserver://", StringComparison.Ordinal),
        "Emby series resolves multi-season episodes into native VodItem with mediaserver:// URIs");
    var epUri = seriesVod.PlayUrl.Split('#')[0].Split('$')[1];
    var epResolved = await msService.ResolveMediaServerUriAsync(new PlaybackRequest { Kind = PlaybackKind.Vod, Title = seriesVod.Name, Url = epUri });
    Check(epResolved.Url.Contains("/Videos/ep-101/stream", StringComparison.Ordinal) && epResolved.Subtitles.Count == 1,
        "Emby mediaserver:// episode URI resolves to direct stream plus external subtitle tracks");

    // 2b. Jellyfin API Key auth + Browse
    var jfDraft = new MediaServerConfig { Kind = MediaServerKind.Jellyfin, Name = "客厅 Jellyfin", Address = "http://jellyfin.example.invalid:8096", UseApiKey = true };
    var jfTest = await msService.TestConnectionAsync(jfDraft, "jf-api-key-99");
    Check(jfTest.Ok && jfTest.ServerName == "LivingJellyfin" && jfTest.UserId == "u-jf",
        "Jellyfin API key authentication validates server and resolves user identity");
    var jfSaved = await msService.SaveServerAsync(jfDraft, "jf-api-key-99", jfTest.AccessToken);
    jfSaved.UserId = jfTest.UserId!;
    var jfPage = await msService.BrowseAsync(jfSaved, null, "星际", 0, 20);
    Check(jfPage.Items.Count == 1 && jfPage.Items[0].Title == "星际穿越",
        "Jellyfin paginated catalog and search return matching metadata");

    // 2c. WebDAV PROPFIND, Chinese/special-char RFC 3986 encoding, auto sidecar subtitle matching & 401 auth handling
    var encodedUri = MediaServerService.BuildWebDavUri("https://dav.example.invalid/dav", "电影/三体 #1 [4K]");
    Check(encodedUri.AbsoluteUri.Contains("%E7%94%B5%E5%BD%B1", StringComparison.Ordinal) &&
          encodedUri.AbsoluteUri.Contains("%231", StringComparison.Ordinal) &&
          encodedUri.AbsoluteUri.EndsWith('/'),
        "WebDAV URI builder percent-encodes Chinese characters, spaces, and '#' without double-encoding");
    var davDraft = new MediaServerConfig { Kind = MediaServerKind.WebDav, Name = "私有 WebDAV", Address = "https://dav.example.invalid/dav", Username = "davuser" };
    var davBad = await msService.TestConnectionAsync(davDraft, "wrong-pass");
    Check(!davBad.Ok && davBad.Message.Contains("401", StringComparison.Ordinal),
        "WebDAV rejects invalid credentials with an actionable authentication message");
    var davOk = await msService.TestConnectionAsync(davDraft, "davpass");
    Check(davOk.Ok, "WebDAV PROPFIND validates connectivity with HTTP Basic Auth");
    var davSaved = await msService.SaveServerAsync(davDraft, "davpass");
    var davRoot = await msService.BrowseAsync(davSaved, null, null, 0, 20);
    Check(davRoot.Items.Count == 2 && davRoot.Items[0].IsFolder && davRoot.Items[0].Title == "国剧 4K" &&
          !davRoot.Items[1].IsFolder && davRoot.Items[1].Title == "三体 第1集 [4K]" && davRoot.Items[1].SubtitleUrls.Count == 1,
        "WebDAV PROPFIND decodes Chinese paths, sorts folders first, filters media, and matches sidecar .srt subtitles");
    var davPlay = await msService.CreatePlaybackRequestAsync(davSaved, davRoot.Items[1]);
    Check(davPlay.Url.Contains("%E4%B8%89%E4%BD%93", StringComparison.Ordinal) && davPlay.Subtitles.Count == 1,
        "WebDAV playback request preserves encoded media URL and attaches matched sidecar subtitles");

    // 2d. NAS SMB/UNC normalization, real folder browsing & pagination, and SQLite settings retention
    Check(NasShareConnector.NormalizePath("smb://192.168.1.10/Movies/4K/") == @"\\192.168.1.10\Movies\4K" &&
          NasShareConnector.ExtractShareRoot(@"\\192.168.1.10\Movies\4K") == @"\\192.168.1.10\Movies" &&
          NasShareConnector.IsPathWithinRoot(@"\\192.168.1.10\Movies\4K\a.mkv", @"\\192.168.1.10\Movies") &&
          !NasShareConnector.IsPathWithinRoot(@"\\192.168.1.10\Private\b.mkv", @"\\192.168.1.10\Movies"),
        "NAS connector normalizes smb:// paths, extracts share roots, and enforces strict root containment");
    var nasRootDir = Directory.CreateDirectory(Path.Combine(args[0], "nas-share")).FullName;
    var nasSubDir = Directory.CreateDirectory(Path.Combine(nasRootDir, "剧集")).FullName;
    await File.WriteAllBytesAsync(Path.Combine(nasRootDir, "沙丘2.mkv"), new byte[64]);
    await File.WriteAllBytesAsync(Path.Combine(nasSubDir, "三体.S01E05.mkv"), new byte[64]);
    var nasDraft = new MediaServerConfig { Kind = MediaServerKind.Nas, Name = "群晖 NAS", Address = nasRootDir };
    var nasTest = await msService.TestConnectionAsync(nasDraft);
    Check(nasTest.Ok, "NAS share validation confirms directory readability");
    var nasSaved = await msService.SaveServerAsync(nasDraft);
    var nasPage = await msService.BrowseAsync(nasSaved, null, null, 0, 20);
    Check(nasPage.Items.Count == 2 && nasPage.Items[0].IsFolder && nasPage.Items[1].Title == "沙丘2" &&
          await msService.IsAllowedNasPathAsync(Path.Combine(nasSubDir, "三体.S01E05.mkv")),
        "NAS browsing lists subfolders and supported media files and authorizes configured NAS playback paths");
    Check(DatabaseService.IsUserDataSetting(MediaServerService.ConfigSettingKey),
        "Resetting custom settings retains configured self-hosted media libraries and encrypted credentials");

    // 3. Seek bar hover preview multi-DPI placement & adaptive bucket quantization
    var leftEdge = SeekPreviewPlacement.Compute(pointerX: 2, trackWidth: 800, durationMs: 3_600_000, hasImage: true, timeText: "00:00", leftSlack: 48, rightSlack: 48);
    var rightEdge = SeekPreviewPlacement.Compute(pointerX: 798, trackWidth: 800, durationMs: 3_600_000, hasImage: true, timeText: "1:00:00", leftSlack: 48, rightSlack: 48);
    var narrowHighDpi = SeekPreviewPlacement.Compute(pointerX: 110, trackWidth: 220, durationMs: 3_600_000, hasImage: true, timeText: "30:00", leftSlack: 48, rightSlack: 48);
    Check(leftEdge.TimeMs == 0 && leftEdge.HorizontalOffset >= -42 &&
          Math.Abs(rightEdge.TimeMs - 3_600_000) < 1 && rightEdge.HorizontalOffset + rightEdge.PreviewWidth <= 800 + 42 &&
          narrowHighDpi.PreviewWidth <= 220 + 96 - 24 && narrowHighDpi.CaretOffsetX >= 10 &&
          SeekThumbnailService.QuantizeBucketMs(125_500, 7_200_000) == 125_000 &&
          SeekPreviewPlacement.ComputeBucketSeconds(180_000) == 1 && SeekPreviewPlacement.ComputeBucketSeconds(7_200_000) == 5,
        "Seek preview layout clamps cleanly at viewport edges/narrow high-DPI widths and quantizes adaptive buckets");

    // 4. PlaybackHistoryWriter synchronous exit flush + HistoryEntry episode badge fallback
    var flushedCount = 0;
    var syncWriter = new PlaybackHistoryWriter(async (save, ct) =>
    {
        await Task.Delay(30, ct);
        Interlocked.Increment(ref flushedCount);
    });
    syncWriter.Queue(new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "s", VodId = "v1", Title = "测试" }, 42_000, 100_000, 1);
    Check(syncWriter.FlushSynchronously(TimeSpan.FromSeconds(2)) && flushedCount == 1,
        "PlaybackHistoryWriter FlushSynchronously guarantees pending progress commits before abrupt exit");

    var singleSeriesReq = JsonSerializer.Serialize(new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "local", VodId = "a", Title = "三体", EpisodeIndex = 0 }, JsonUtil.Options);
    var seEntry = new HistoryEntry { Title = "三体", Subtitle = "三体.S01E05.2160p", RequestJson = singleSeriesReq };
    var cnEntry = new HistoryEntry { Title = "狂飙 第12集", Subtitle = "", RequestJson = singleSeriesReq };
    Check(seEntry.WatchedEpisodeLabel == "看到 S01E05" && cnEntry.WatchedEpisodeLabel == "看到 第12集",
        "HistoryEntry derives clean watched-episode badges even for single-file NAS/Emby/local series episodes");

    // 5. User data management, Reset Default Settings scope, Backup/Restore secret exclusion, Itemized Cleanup & DB compaction
    Check(!DatabaseService.IsUserDataSetting("source.autoRefresh") &&
          !DatabaseService.IsUserDataSetting("source.allowExternalExecutables") &&
          !DatabaseService.IsUserDataSetting("playback.volume") &&
          DatabaseService.IsUserDataSetting("source.imports") &&
          DatabaseService.IsUserDataSetting("mediaserver.configs") &&
          DatabaseService.IsUserDataSetting("cloud.quarkCookie") &&
          DatabaseService.IsUserDataSetting("search.history") &&
          DatabaseService.IsUserDataSetting("local.folders"),
        "Reset default settings resets source preference toggles while strictly retaining repos, media servers, credentials, and user lists");

    var dataDb = new DatabaseService();
    await dataDb.SetSettingAsync("source.autoRefresh", "false");
    await dataDb.SetSettingAsync("source.allowExternalExecutables", "true");
    await dataDb.SetSettingAsync("playback.colorRestoration", "false");
    await dataDb.SetSettingAsync("playback.timing.demo1", "90|120");
    await dataDb.SetSettingAsync("cloud.saved.Quark.demo", "fid-123");
    await dataDb.SetSettingAsync("cloud.quarkCookie", "ENC-QUARK-SECRET");
    await dataDb.SetSettingAsync("ai.bailian.apiKey", "ENC-BAILIAN-KEY");
    await dataDb.SetSettingAsync("mediaserver.configs", "[{\"id\":\"ms1\",\"protectedSecret\":\"ENC-MS\"}]");
    await dataDb.SetSettingAsync("search.history", "[\"三体\"]");
    await dataDb.SaveMetadataAsync("meta-key-1", "{\"ok\":true}", DateTimeOffset.UtcNow.AddHours(1));
    await dataDb.SaveHistoryAsync(new PlaybackRequest
    {
        Kind = PlaybackKind.Vod, SiteKey = "s1", VodId = "v9", Title = "备份测试剧", Subtitle = "第03集",
        Picture = "https://user:TEST-URL-PASSWORD@example.invalid/poster?%61pi_key=TEST-URL-TOKEN",
        Lines = [new PlaybackLine { Episodes = [new Episode { Name = "第03集", Url = "https://example.invalid/video?access_token=TEST-NESTED-TOKEN&quality=1" }] }],
        Subtitles = [new Uri("https://example.invalid/subtitle?token=TEST-SUBTITLE-TOKEN")],
        Headers = new() { ["cOoKiE"] = "TEST-ARTICLE-COOKIE", ["Authorization"] = "TEST-ARTICLE-SIGNER", ["User-Agent"] = "LG-BACKUP-QA" }
    }, 55_000, 120_000);
    await dataDb.SetFavoriteAsync("vod:s1:v9", "备份测试剧", "", "Vod", "第03集", "{}", true);

    var backupPath = Path.Combine(args[0], $"tv-backup-test-{Guid.NewGuid():N}.json");
    try
    {
        var exported = await dataDb.ExportUserDataBackupAsync(backupPath);
        var backupRaw = await File.ReadAllTextAsync(backupPath);
        Check(exported.HistoryCount >= 1 && exported.FavoritesCount >= 1 &&
              !backupRaw.Contains("ENC-QUARK-SECRET", StringComparison.Ordinal) &&
              !backupRaw.Contains("ENC-BAILIAN-KEY", StringComparison.Ordinal) &&
              !backupRaw.Contains("ENC-MS", StringComparison.Ordinal) &&
              !backupRaw.Contains("TEST-ARTICLE-COOKIE", StringComparison.Ordinal) &&
              !backupRaw.Contains("TEST-ARTICLE-SIGNER", StringComparison.Ordinal) && backupRaw.Contains("LG-BACKUP-QA", StringComparison.Ordinal),
            "User data backup exports settings/history/favorites while strictly excluding all encrypted credentials and media server secrets");
        Check(!backupRaw.Contains("TEST-URL-PASSWORD", StringComparison.Ordinal) && !backupRaw.Contains("TEST-URL-TOKEN", StringComparison.Ordinal) &&
              !backupRaw.Contains("TEST-NESTED-TOKEN", StringComparison.Ordinal) && !backupRaw.Contains("TEST-SUBTITLE-TOKEN", StringComparison.Ordinal),
            "Backups sanitize credentials in nested episode, subtitle and poster URLs");

        await dataDb.ResetCustomSettingsAsync();
        Check(await dataDb.GetSettingAsync("source.autoRefresh") is null &&
              await dataDb.GetSettingAsync("source.allowExternalExecutables") is null &&
              await dataDb.GetSettingAsync("playback.colorRestoration") is null &&
              await dataDb.GetSettingAsync("playback.timing.demo1") is null &&
              await dataDb.GetSettingAsync("cloud.quarkCookie") == "ENC-QUARK-SECRET" &&
              await dataDb.GetSettingAsync("mediaserver.configs") is not null &&
              await dataDb.GetSettingAsync("search.history") == "[\"三体\"]",
            "ResetCustomSettingsAsync clears all preference toggles and skip timings without losing user data or secrets");

        await dataDb.ClearTableAsync("history");
        await dataDb.ClearTableAsync("favorites");
        var imported = await dataDb.ImportUserDataBackupAsync(backupPath);
        Check(imported.HistoryCount >= 1 && imported.FavoritesCount >= 1 &&
              await dataDb.CountRowsAsync("history") >= 1 &&
              await dataDb.CountRowsAsync("favorites") >= 1 &&
              await dataDb.GetSettingAsync("cloud.quarkCookie") == "ENC-QUARK-SECRET",
            "ImportUserDataBackupAsync restores history/favorites/preferences without touching local encrypted secrets");
        // Restore secure default so downstream DatabaseService instances (e.g. bundled Java external-JAR guard) start clean
        await dataDb.SetSettingAsync(ExternalSpiderPolicy.SettingKey, "false");
    }
    finally
    {
        if (File.Exists(backupPath)) File.Delete(backupPath);
    }

    // Itemized CleanupService: verify WebView2 cache, update cache, logs, metadata + cloud.saved.* cleaned while WebView2 Cookies survive
    var wvCacheDir = Path.Combine(AppPaths.Root, "webview2", "EBWebView", "Default", "Cache");
    var wvCookiesFile = Path.Combine(AppPaths.Root, "webview2", "EBWebView", "Default", "Cookies");
    var updFile = Path.Combine(AppPaths.UpdateCache, "TV-Setup-old.exe");
    var logFile = Path.Combine(AppPaths.Root, "update-install.log");
    Directory.CreateDirectory(wvCacheDir);
    Directory.CreateDirectory(AppPaths.UpdateCache);
    await File.WriteAllBytesAsync(Path.Combine(wvCacheDir, "f_000001"), new byte[4096]);
    await File.WriteAllBytesAsync(wvCookiesFile, new byte[512]);
    await File.WriteAllBytesAsync(updFile, new byte[8192]);
    await File.WriteAllTextAsync(logFile, "installer log");
    var cleanupSvc = new CleanupService(dataDb);
    var usageSnap = await CleanupService.MeasureStorageAsync();
    var scannedCats = await cleanupSvc.ScanAsync(CancellationToken.None);
    Check(usageSnap.UpdateCacheBytes >= 8192 && usageSnap.WebView2CacheBytes >= 4096 && usageSnap.LogsBytes > 0 &&
          scannedCats.Any(c => c.Id == CleanupService.WebView2Cache && c.IsSafe) &&
          scannedCats.Any(c => c.Id == CleanupService.Updates && c.IsSafe) &&
          scannedCats.Any(c => c.Id == CleanupService.Metadata && c.IsSafe) &&
          scannedCats.Any(c => c.Id == CleanupService.SpiderCache && c.Risk == CleanupRiskLevel.Caution),
        "CleanupService accurately measures and categorizes WebView2 cache, update installers, metadata, logs, and spider caches");

    var cleanRes = await cleanupSvc.CleanSafeCachesAsync(null, CancellationToken.None);
    Check(cleanRes.DeletedFiles > 0 && !File.Exists(updFile) && !File.Exists(Path.Combine(wvCacheDir, "f_000001")) &&
          File.Exists(wvCookiesFile) &&
          await dataDb.CountRowsAsync("metadata") == 0 &&
          await dataDb.CountSettingsByPrefixAsync("cloud.saved.") == 0,
        "CleanSafeCachesAsync reclaims caches/updates/metadata/cloud-save mappings while preserving WebView2 Cookies and user data");

    var (beforeCompact, afterCompact) = await dataDb.CompactDatabaseAsync();
    Check(beforeCompact > 0 && afterCompact > 0, "DatabaseService.CompactDatabaseAsync checkpoints WAL and compacts SQLite cleanly");

    // 6. Installer path-pollution guard & uninstall data options structural check
    var tvIss = await File.ReadAllTextAsync(Path.Combine(Environment.CurrentDirectory, "installer", "TV.iss"));
    var tvUpdateIss = await File.ReadAllTextAsync(Path.Combine(Environment.CurrentDirectory, "installer", "TV-Update.iss"));
    Check(tvIss.Contains("IsPollutedOrTempInstallDir", StringComparison.Ordinal) &&
          tvIss.Contains("TryResolveInstallDirFromShortcut", StringComparison.Ordinal) &&
          tvIss.Contains("ShowUninstallDataDialog", StringComparison.Ordinal) &&
          tvIss.Contains("/REMOVECACHE", StringComparison.Ordinal) &&
          tvIss.Contains("/REMOVEALLDATA", StringComparison.Ordinal) &&
          tvIss.Contains("InternalCompressLevel=none", StringComparison.Ordinal) &&
          tvIss.Contains("SolidCompression=no", StringComparison.Ordinal) &&
          tvUpdateIss.Contains("IsPollutedOrTempInstallDir", StringComparison.Ordinal) &&
          tvUpdateIss.Contains("TryResolveInstallDirFromShortcut", StringComparison.Ordinal),
        "TV.iss and TV-Update.iss guard against polluted/temp QA previous install directories and expose itemized uninstall data options");
}

// --- 1.9.8 Regressions: Custom repo naming/renaming, Native+Universal expansion, js:/CryptoJS AES, GitHubMirror, RepoPack ---
var customDb = new DatabaseService();
using var customHttp = new SourceHttpClient(new RelayAndUniversalFixture());
using var customCfg = new SourceConfigService(customHttp, customDb);
await customCfg.ImportAsync("https://repo-fixture.example.invalid/sub/a.json", "我的专属片库");
Check(customCfg.ActiveRepository?.Name == "我的专属片库", "ImportAsync applies custom repository name");
await customCfg.RenameImportAsync("https://repo-fixture.example.invalid/sub/a.json", "重命名后片库");
Check(customCfg.ActiveRepository?.Name == "重命名后片库", "RenameImportAsync updates active repository display name immediately");
var reloadedImports = await customCfg.GetImportsAsync();
Check(reloadedImports.Any(r => r.Name == "重命名后片库"), "Renamed repository persists in SQLite");

var arrExtSite = new SourceSite { Type = 3, Api = "csp_Libvio", Ext = JsonDocument.Parse("""{"site":["https://libvio.app","https://libvio.pw"]}""").RootElement.Clone() };
var commaExtSite = new SourceSite { Type = 3, Api = "csp_WenCai", Ext = JsonDocument.Parse("\"https://a.example.invalid,https://b.example.invalid\"").RootElement.Clone() };
Check(NativeSiteToolkit.MergeConfiguredOrigins(arrExtSite, []).Count() == 2, "MergeConfiguredOrigins parses JSON array ext.site");
Check(NativeSiteToolkit.MergeConfiguredOrigins(commaExtSite, []).Count() == 2, "MergeConfiguredOrigins parses comma-separated ext URLs");

Check(BilibiliVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Bili", Ext = JsonDocument.Parse("""{"cookie":""}""").RootElement.Clone() }), "BilibiliVodProvider supports csp_Bili without json URL");
Check(WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_FishCloud", Ext = JsonDocument.Parse("""{"site":["https://tv.yydsys.top"]}""").RootElement.Clone() }), "WoggNativeProvider supports csp_FishCloud with ext.site array");
Check(ChangZhangVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_CZ", Ext = JsonDocument.Parse("""{"site":["https://www.4kcz.com"]}""").RootElement.Clone() }), "ChangZhangVodProvider supports csp_CZ with object ext");
Check(JpysVodProvider.Supports(commaExtSite), "JpysVodProvider supports csp_WenCai");
Check(GuaziVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Guazi" }), "GuaziVodProvider supports csp_Guazi");
Check(DoubanVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_PianDan" }), "DoubanVodProvider supports csp_PianDan");
Check(ShortDramaVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_DJHub" }), "ShortDramaVodProvider supports csp_DJHub");
Check(KanqiuVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Sir88" }), "KanqiuVodProvider supports csp_Sir88");
Check(UniversalProtocolVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Kan360" }), "UniversalProtocolVodProvider supports csp_Kan360");
Check(UniversalProtocolVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Market", Ext = JsonDocument.Parse("""{"categories":[{"name":"测试","url":"https://pan.quark.cn/s/969cc97687d3"}]}""").RootElement.Clone() }), "UniversalProtocolVodProvider supports csp_Market CloudShare catalog");

var autoHtmlProvider = new UniversalAutoHtmlVodProvider(customHttp);
var autoHtmlSite = new SourceSite { Key = "wn_test", Name = "蜗牛测试", Type = 3, Api = "csp_WoNiu", Ext = JsonDocument.Parse("""{"site":"https://autohtml.example.invalid/"}""").RootElement.Clone() };
Check(UniversalAutoHtmlVodProvider.Supports(autoHtmlSite), "UniversalAutoHtmlVodProvider supports csp_* with plaintext ext.site");
var autoHome = await autoHtmlProvider.GetHomeAsync(autoHtmlSite);
Check(autoHome.Categories.Count >= 2 && autoHome.List.Count >= 1 && autoHome.List[0].Name == "银河漫游", "UniversalAutoHtmlVodProvider extracts categories and Panlian cards generically");

using var discoveryFixture = new AutomaticDiscoveryFixture();
using var discoveryHttp = new SourceHttpClient(discoveryFixture);
using var discoveryConfig = new SourceConfigService(discoveryHttp, customDb);
await discoveryConfig.ImportAsync("https://archive.example.invalid/repositories/depot.json");
var discoveryRepos = discoveryConfig.Repositories.Where(repo => !repo.IsBuiltIn && repo.Url.Contains("archive.example.invalid", StringComparison.Ordinal)).ToArray();
Check(discoveryRepos.Length == 2, "Nested repositories deduplicate redirects and retain usable leaves after a partial failure");
var htmlSite = discoveryRepos.Single(repo => repo.Name == "HTML").Document.Sites.Single();
var cmsSite = discoveryRepos.Single(repo => repo.Name == "CMS").Document.Sites.Single();
Check(htmlSite.Key == cmsSite.Key && htmlSite.Searchable == 1 && htmlSite.Filterable == 0 &&
    htmlSite.Ext.GetProperty("config").GetProperty("sites")[1].GetString() == "https://archive.example.invalid/repositories/a/catalog/",
    "Repository import resolves nested relative URLs and boolean capability flags");
Check(UniversalAutoHtmlVodProvider.Supports(cmsSite), "An embedded JSON ext string retains its normalized CMS endpoint");
var autodetect = new UniversalAutoHtmlVodProvider(discoveryHttp);
var coldSearch = await autodetect.SearchAsync(htmlSite, "科学 站", 1);
var discoveredHome = await autodetect.GetHomeAsync(htmlSite);
Check(coldSearch.List.Single().Name == "科学搜索结果" && discoveredHome.List.Single().Name == "太空站" && discoveryFixture.HtmlHomeReads == 1,
    "Cold search discovers the site's GET form, tries the backup subpath, and reuses home discovery");
var categoryId = discoveredHome.Categories.Single().Id;
var firstPage = await autodetect.GetCategoryAsync(htmlSite, categoryId, 1);
var lastPage = await autodetect.GetCategoryAsync(htmlSite, categoryId, 2);
Check(firstPage.PageCount == 2 && lastPage.PageCount == 2 && lastPage.List.Single().Name == "第二页",
    "HTML pagination follows the real cursor link and terminates at the last page");
var htmlDetail = await autodetect.GetDetailAsync(htmlSite, discoveredHome.List.Single().Id);
var htmlEpisode = htmlDetail.PlayUrl.Split('$', 2)[1];
var htmlPlay = await autodetect.ResolvePlayAsync(htmlSite, "在线播放", htmlEpisode, default);
Check(htmlPlay.Url == "https://media.example.invalid/files/stream" && htmlPlay.Parse == 0 && htmlPlay.ContentType == "video/mp4" &&
    htmlPlay.ReplaceHeaders && !htmlPlay.Headers.ContainsKey("Cookie"),
    "Semantic video elements resolve without a browser and cross-origin playback excludes site credentials");
var audioStream = await autodetect.ResolvePlayAsync(htmlSite, "音频", "https://media.example.invalid/files/audio", default);
Check(audioStream.Parse == 0 && audioStream.ContentType == "audio/flac" && discoveryFixture.AudioReadAttempts == 1,
    "Extensionless audio is classified from response headers without buffering the media");
var cmsResult = await autodetect.SearchAsync(cmsSite, "纸飞机", 1);
Check(cmsResult.List.Single().Id == "cms-one" && cmsResult.PageCount == 1 && (await autodetect.GetHomeAsync(htmlSite)).List.Single().Id.StartsWith('/'),
    "Two repositories with the same site key keep independent HTML and CMS routes without phantom pagination");
discoveryFixture.PrimaryCmsAvailable = false;
var onBackup = await autodetect.SearchAsync(cmsSite, "纸飞机", 1);
Check(onBackup.List.Single().Id == "cms-backup", "A stale CMS route returning 412 is rediscovered on its configured backup endpoint");
var readyT4 = await new HttpSpiderProvider(discoveryHttp).ResolvePlayAsync(
    new SourceSite { Type = 4, Api = "https://archive.example.invalid/no-t4-player" }, "默认", "https://media.example.invalid/files/video.mp4", default);
Check(readyT4.Parse == 0 && readyT4.Url.EndsWith("/video.mp4", StringComparison.Ordinal), "A type-4 direct stream does not require a player endpoint");

var jsAesClient = new JsSpiderClient(customHttp);
var jsAesRule = """
    var rule = {
        title: 'JS规则与AES测试',
        host: 'https://drpy.example.invalid',
        url: '/list/fyclass-fypage.html',
        class_name: '电影',
        class_url: '1',
        推荐: 'js: var c = CryptoJS.AES.encrypt("流光AES测试", "1234567890abcdef", { iv: "abcdef1234567890", mode: CryptoJS.mode.CBC, padding: CryptoJS.pad.Pkcs7 }).toString(); var p = CryptoJS.AES.decrypt(c, "1234567890abcdef", { iv: "abcdef1234567890", mode: CryptoJS.mode.CBC, padding: CryptoJS.pad.Pkcs7 }).toString(); VODS = [{ vod_id: "aes_1", vod_name: p, vod_pic: "", vod_remarks: "OK" }];'
    };
    """;
var jsAesHome = await jsAesClient.ExecuteInlineHomeAsync(new SourceSite { Key = "js_aes", Name = "JS测试", Type = 3, Api = "drpy" }, jsAesRule);
Check(jsAesHome.List.Count == 1 && jsAesHome.List[0].Name == "流光AES测试", "JsSpiderClient executes drpy2 js: blocks and real CryptoJS.AES round-trip");

var jsSelectorRule = """
    var rule = {
        title: '选择器测试',
        host: 'https://m.ting15.com',
        url: '/list/fyclass-fypage.html',
        class_name: '有声',
        class_url: '1',
        推荐: 'js: var h = "<div class=\\"binfo\\"><p>播音：A</p><p>作者：B</p></div><div class=\\"tlist\\"><a href=\\"/book/1.html\\"><h3>书名</h3></a></div>"; var card = pdfa(h, ".tlist a")[0]; VODS = [{ vod_id: pd(card, "a&&href", "https://m.ting15.com/"), vod_name: pdfh(h, ".binfo p:eq(1)&&Text"), vod_pic: "", vod_remarks: "OK" }];'
    };
    """;
var jsSelHome = await jsAesClient.ExecuteInlineHomeAsync(new SourceSite { Key = "js_sel", Name = "选择器", Type = 3, Api = "drpy" }, jsSelectorRule);
Check(jsSelHome.List.Count == 1 && jsSelHome.List[0].Name == "作者：B" && jsSelHome.List[0].Id == "https://m.ting15.com/book/1.html",
    "JsSpiderClient :eq() selector and self-anchor a&&href resolve accurately");

var verifyBundled = args.Contains("--verify-bundled-runtimes");
if (verifyBundled || args.Contains("--verify-python"))
{
    if (verifyBundled)
    {
        var bundledPython = Path.Combine(AppContext.BaseDirectory, "runtime", "python", "python.exe");
        Check(File.Exists(bundledPython) && File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "MicrosoftEdgeWebView2Setup.exe")),
            "The Windows payload includes Python and the WebView2 bootstrapper");
        Environment.SetEnvironmentVariable("TV_PYTHON_EXECUTABLE", bundledPython);
    }
    var pythonScript = Path.Combine(Directory.CreateDirectory(Path.Combine(AppPaths.LocalRepositories, "测试 爬虫")).FullName, "本地.py");
    await File.WriteAllTextAsync(pythonScript, """
        from base.spider import Spider as BaseSpider
        class Spider(BaseSpider):
            def init(self, extend):
                self.extend = extend
            def homeContent(self, filter=False):
                print("fixture noise")
                return {"list": [{"vod_id": "local", "vod_name": self.extend}]}
        """);
    var python = new PySpiderClient(siteHttp, database);
    var pythonSite = new SourceSite
    {
        Key = "py_fixture", Name = "Python", Type = 3, Api = new Uri(pythonScript).AbsoluteUri,
        Ext = JsonSerializer.SerializeToElement("中文 Python 回归")
    };
    await CheckThrows<NotSupportedException>(() => python.GetHomeAsync(pythonSite),
        "External executable adapters require a user opt-in");
    await database.SetSettingAsync(ExternalSpiderPolicy.SettingKey, "true");
    var pythonResponses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => python.GetHomeAsync(pythonSite)));
    Check(pythonResponses.All(item => item.List.Single().Name == "中文 Python 回归"),
        "Python launcher, concurrent requests, UTF-8 IPC, and non-ASCII paths work together");
    await database.SetSettingAsync(ExternalSpiderPolicy.SettingKey, "false");
    await CheckThrows<NotSupportedException>(() => python.GetHomeAsync(pythonSite),
        "Disabling external adapters also prevents cached Python execution");
    if (verifyBundled)
    {
        Environment.SetEnvironmentVariable("JAVA_HOME", Path.Combine(args[0], "不存在的 JDK"));
        Environment.SetEnvironmentVariable("JAVA_TOOL_OPTIONS", "-XX:InvalidFixtureOption");
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", Environment.GetFolderPath(Environment.SpecialFolder.System));
        using var java = new SpiderRuntime(customDb);
        JsonElement javaResponse;
        try { javaResponse = await java.SendAsync(new SourceSite { Key = "java_fixture", Api = "csp_PanTa", Type = 3 }, "home", []); }
        catch
        {
            var log = Path.Combine(AppPaths.Root, "diagnostic.log");
            if (File.Exists(log))
                foreach (var line in File.ReadLines(log).Where(line => line.Contains("Spider Java startup", StringComparison.Ordinal)))
                    Console.Error.WriteLine(line);
            throw;
        }
        finally { Environment.SetEnvironmentVariable("PATH", previousPath); }
        Check(javaResponse.ValueKind == JsonValueKind.Object && javaResponse.TryGetProperty("list", out _),
            "The bundled Java engine answers IPC without using the machine's JAVA_HOME or JVM options");
        var androidOnly = new SourceSite
        {
            Key = "android-fixture", Api = "csp_AndroidFixture", Type = 3, Jar = "https://android.invalid/native.jar"
        };
        await CheckThrows<NotSupportedException>(() => java.SendAsync(androidOnly, "home", []),
            "An external JAR is blocked before the bundled Java engine can download it");
        var preparationFixturePath = Path.Combine(Directory.GetCurrentDirectory(), "scripts", "fixtures", "bridge-preparation.json");
        using var preparationFixture = JsonDocument.Parse(File.ReadAllText(preparationFixturePath));
        var preparationClass = Convert.FromBase64String(preparationFixture.RootElement.GetProperty("classBase64").GetString()!);
        var preparationSource = File.ReadAllText(Path.Combine(Path.GetDirectoryName(preparationFixturePath)!, "PreparedSource.java")).Replace("\r\n", "\n");
        Check(Convert.ToHexString(SHA256.HashData(preparationClass)).Equals(preparationFixture.RootElement.GetProperty("classSha256").GetString(), StringComparison.OrdinalIgnoreCase) &&
              Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(preparationSource))).Equals(preparationFixture.RootElement.GetProperty("sourceSha256").GetString(), StringComparison.OrdinalIgnoreCase),
            "The offline Java preparation fixture matches its source and bytecode identities");
        Directory.CreateDirectory(AppPaths.LocalRepositories);
        var preparationJar = Path.Combine(AppPaths.LocalRepositories, "preparation-fixture.jar");
        using (var archive = ZipFile.Open(preparationJar, ZipArchiveMode.Create))
        using (var content = archive.CreateEntry(preparationFixture.RootElement.GetProperty("className").GetString()! + ".class").Open()) content.Write(preparationClass);
        var delayedSite = new SourceSite { Key = "prepared-fixture", Api = "csp_PreparedSource", Type = 3,
            Jar = new Uri(preparationJar).AbsoluteUri, Timeout = 5, Ext = JsonSerializer.SerializeToElement("prepare-delay") };
        await customDb.SetSettingAsync(ExternalSpiderPolicy.SettingKey, "true");
        try
        {
            using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var coldStart = Stopwatch.StartNew();
            var delayed = await java.SendAsync(delayedSite, "home", [], overall.Token);
            Check(delayed.GetProperty("calls").GetInt32() == 1 && coldStart.ElapsedMilliseconds >= 5500,
                "Cold Java initialization longer than the site timeout does not consume its response budget");
            var warmStart = Stopwatch.StartNew();
            var warm = await java.SendAsync(delayedSite, "home", [], overall.Token);
            Check(warm.GetProperty("calls").GetInt32() == 2 && warmStart.Elapsed < TimeSpan.FromSeconds(5),
                "Preparation events retain the real source session and never replace its final response");
            var slowSite = new SourceSite { Key = "response-timeout", Api = delayedSite.Api, Type = 3, Jar = delayedSite.Jar,
                Timeout = 5, Ext = JsonSerializer.SerializeToElement("slow-response") };
            var responseTimedOut = false;
            try { await java.SendAsync(slowSite, "home", []); }
            catch (TimeoutException error) { responseTimedOut = Equals(error.Data["adapterPhase"], "request"); }
            Check(responseTimedOut, "The site response timeout still applies after preparation completes");
            var cancelledSite = new SourceSite { Key = "cancel-preparation", Api = delayedSite.Api, Type = 3, Jar = delayedSite.Jar,
                Timeout = 5, Ext = JsonSerializer.SerializeToElement("prepare-delay") };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await CheckThrows<OperationCanceledException>(() => java.SendAsync(cancelledSite, "home", [], cancellation.Token),
                "A caller can cancel initialization without a timeout being fabricated");
            var surviving = await java.SendAsync(delayedSite, "home", []);
            Check(surviving.GetProperty("calls").GetInt32() == 3, "Cancelling one source's preparation leaves another live session usable");
            var failedSite = new SourceSite { Key = "failed-preparation", Api = delayedSite.Api, Type = 3, Jar = delayedSite.Jar,
                Timeout = 5, Ext = JsonSerializer.SerializeToElement("init-fails") };
            await CheckThrows<InvalidOperationException>(() => java.SendAsync(failedSite, "home", []),
                "Initialization errors arrive as their actual failure rather than waiting for a readiness event");
        }
        finally { await customDb.SetSettingAsync(ExternalSpiderPolicy.SettingKey, "false"); }
        var reportsPreparation = typeof(SpiderRuntime).GetMethod("ReportsPreparation", BindingFlags.Static | BindingFlags.NonPublic)!;
        var legacyJar = Path.Combine(args[0], "legacy-protocol-fixture.jar");
        using (var archive = ZipFile.Open(legacyJar, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("META-INF/MANIFEST.MF").Open())) writer.Write("Manifest-Version: 1.0\r\nMain-Class: tv.engine.Bridge\r\n\r\n");
        Check(!(bool)reportsPreparation.Invoke(null, [legacyJar])!, "An old engine without the protocol capability keeps legacy request timing");
    }
}

var mirrorRoutes = GitHubMirrorService.BuildCandidateRoutes("https://github.com/binchen6/Liuguang-RepoPacks/releases/download/v1.0.0/y456y-pack-v1.0.0.zip");
Check(mirrorRoutes.Count == 6 && mirrorRoutes[0].IsMirror && !mirrorRoutes[^1].IsMirror, "GitHubMirrorService prioritizes all 5 China mirrors before direct GitHub");

var packRoot = Path.Combine(args[0], "test-packs");
Directory.CreateDirectory(packRoot);
var packStage = Path.Combine(args[0], "pack-src");
Directory.CreateDirectory(packStage);
File.WriteAllText(Path.Combine(packStage, "pack.json"), """
    {
      "id": "demo",
      "name": "演示资源包",
      "version": "1.0.0",
      "matchHosts": ["www.y456y.com"],
      "sites": [
        { "api": "csp_DemoInfo", "kind": "info", "title": "测试说明", "message": "资源包生效" }
      ]
    }
    """, Encoding.UTF8);
var demoZip = Path.Combine(args[0], "demo-pack.zip");
File.WriteAllText(Path.Combine(packStage, ".installation.json"),
    """{"origin":"online","manifestUrl":"https://raw.githubusercontent.com/binchen6/Liuguang-RepoPacks/main/manifest.json"}""");
if (File.Exists(demoZip)) File.Delete(demoZip);
ZipFile.CreateFromDirectory(packStage, demoZip);
var demoSha = await GitHubMirrorService.ComputeFileSha256Async(demoZip);

// Verify zip-slip defense
var evilZip = Path.Combine(args[0], "evil-pack.zip");
using (var za = ZipFile.Open(evilZip, ZipArchiveMode.Create))
{
    var entry = za.CreateEntry("../escape.txt");
    using var sw = new StreamWriter(entry.Open());
    sw.Write("bad");
}
await CheckThrows<InvalidDataException>(() => { RepoPackService.ExtractZipSafely(evilZip, Path.Combine(args[0], "evil-out")); return Task.CompletedTask; },
    "RepoPackService blocks Zip-Slip path traversal");

// Verify in-memory manifest + SHA-256 install + hot reload + RepoPackVodProvider execution + uninstall
var demoZipBytes = await File.ReadAllBytesAsync(demoZip);
var packManifestJson = $$"""
    {
      "schemaVersion": 1,
      "packs": [{
        "id": "demo",
        "name": "演示资源包",
        "version": "1.0.0",
        "matchHosts": ["www.y456y.com"],
        "downloadUrl": "https://github.com/binchen6/Liuguang-RepoPacks/releases/download/v1.0.0/demo-pack.zip",
        "sha256": "{{demoSha}}",
        "siteCount": 1
      }]
    }
    """;
using var packFixtureHandler = new RepoPackFixtureHandler(packManifestJson, demoZipBytes);
using var packFixtureHttp = new SourceHttpClient(packFixtureHandler);
using var packDns = new DnsResolverService(customDb);
using var packSvc = new RepoPackService(
    packFixtureHttp,
    packDns,
    packRoot,
    "https://raw.githubusercontent.com/binchen6/Liuguang-RepoPacks/main/manifest.json",
    packFixtureHandler);
var autoRes = await packSvc.AutoInstallForRepositoryAsync("http://www.y456y.com", null);
Check(autoRes.Matched && autoRes.Installed && packSvc.TryGetInstalled("demo", out _), "RepoPackService matches host, downloads via China mirror, verifies SHA-256, and auto-installs pack");
packSvc.TryGetInstalled("demo", out var onlinePack);
var newerPackCatalog = new RepoPackManifest { Packs = [new() { Id = "demo", Version = "2.0.0" }] };
Check(onlinePack.Origin == RepoPackInstallOrigin.Online && packSvc.GetAvailableOnlineUpdates(newerPackCatalog).Count == 1 &&
    TV.ViewModels.RepoPackItemViewModel.FromManifest(newerPackCatalog.Packs[0], onlinePack).ActionLabel == "更新",
    "Online installation retains catalog provenance and offers a newer pack version");
packSvc.ReloadInstalledPacks();
Check(packSvc.GetAvailableOnlineUpdates(newerPackCatalog).Count == 1, "Online pack upgrade eligibility survives reload");
var renamedCatalog = new RepoPackManifest
{
    Packs = [new() { Id = "replacement", Version = "2.0.0" }],
    Aliases = new() { ["demo"] = "replacement" }
};
var renamedInstalled = packSvc.FindInstalledForCatalog(renamedCatalog.Packs[0], renamedCatalog);
Check(packSvc.GetAvailableOnlineUpdates(renamedCatalog).Count == 1 && renamedInstalled?.Definition.Id == "demo" &&
    TV.ViewModels.RepoPackItemViewModel.FromManifest(renamedCatalog.Packs[0], renamedInstalled) is { ActionLabel: "更新", Id: "demo", Entry.Id: "replacement" },
    "An online legacy identifier is recognized as an installed update after catalog deduplication");
var olderAlias = new RepoPackManifest { Packs = [new() { Id = "replacement", Version = "0.8.0" }], Aliases = renamedCatalog.Aliases };
Check(packSvc.GetAvailableOnlineUpdates(olderAlias).Count == 0 &&
    TV.ViewModels.RepoPackItemViewModel.FromManifest(olderAlias.Packs[0], onlinePack) is { CanCheckUpdate: true, ActionLabel: not "更新" },
    "A renamed online pack remains individually checkable but cannot downgrade its existing installation");
using (var family = new RepoPackService(packFixtureHttp, packDns, Path.Combine(args[0], "mixed-origin-pack-family"),
    RepoPackService.DefaultManifestUrl, packFixtureHandler))
{
    await family.AutoInstallForRepositoryAsync("http://www.y456y.com", null);
    var legacyDefinition = JsonSerializer.Deserialize<RepoPackDefinition>(File.ReadAllText(Path.Combine(packStage, "pack.json")))!;
    legacyDefinition.Id = "legacy";
    var legacyZip = Path.Combine(args[0], "legacy-local.zip");
    using (var archive = ZipFile.Open(legacyZip, ZipArchiveMode.Create))
    using (var writer = new StreamWriter(archive.CreateEntry("pack.json").Open())) writer.Write(JsonSerializer.Serialize(legacyDefinition));
    await family.ImportPackAsync(legacyZip);
    var familyCatalog = new RepoPackManifest { Packs = newerPackCatalog.Packs, Aliases = new() { ["legacy"] = "demo" } };
    var familyInstalled = family.FindInstalledForCatalog(familyCatalog.Packs[0], familyCatalog);
    Check(family.IsLocalImport(familyCatalog.Packs[0], familyCatalog) && familyInstalled?.Definition.Id == "legacy" &&
        family.GetAvailableOnlineUpdates(familyCatalog).Count == 0 &&
        !TV.ViewModels.RepoPackItemViewModel.FromManifest(familyCatalog.Packs[0], familyInstalled).CanDownload,
        "A local legacy pack remains excluded from updates when an online canonical copy also exists");
}
var localCopyPath = Path.Combine(args[0], "local-copy.zip");
File.WriteAllBytes(localCopyPath, demoZipBytes);
using (var localCopy = new RepoPackService(packFixtureHttp, packDns, Path.Combine(args[0], "local-copy-packs"),
    RepoPackService.DefaultManifestUrl, packFixtureHandler))
{
    await localCopy.ImportPackAsync(localCopyPath);
    localCopy.ReloadInstalledPacks();
    localCopy.TryGetInstalled("demo", out var localPack);
    var localRow = TV.ViewModels.RepoPackItemViewModel.FromManifest(newerPackCatalog.Packs[0], localPack);
    Check(localCopy.GetAvailableOnlineUpdates(newerPackCatalog).Count == 0 && localRow.Entry is null && !localRow.CanDownload &&
        localRow.MetaSummary.Contains("不检查升级"), "Local import never compares catalog versions or offers an online update");
    Check(localPack.Origin == RepoPackInstallOrigin.Local && localPack.ManifestUrl is null,
        "A local ZIP cannot spoof online provenance using bundled installation metadata");
    Check(!localRow.CanCheckUpdate, "Individual update checks stay hidden for a local ZIP");
    var staleEntry = (await packSvc.GetManifestAsync()).Packs.Single(x => x.Id == "demo");
    await CheckThrows<InvalidOperationException>(() => localCopy.InstallPackAsync(staleEntry),
        "Stale online actions cannot replace a later local import");
    var replacementEntry = new RepoPackManifestEntry { Id = "replacement", Version = "3.0.0" };
    Check(localCopy.IsLocalImport(replacementEntry, new RepoPackManifest { Packs = [replacementEntry], Aliases = new() { ["demo"] = "replacement" } }),
        "A renamed catalog entry cannot auto-upgrade the locally imported legacy ID");
    Check(!(await localCopy.AutoInstallForRepositoryAsync("http://www.y456y.com", null)).Installed &&
        localCopy.TryGetInstalled("demo", out var preservedLocal) && preservedLocal.Origin == RepoPackInstallOrigin.Local,
        "Repository auto-install cannot replace a locally imported pack");
    File.WriteAllText(Path.Combine(localPack.DirectoryPath, ".installation.json"), "{");
    localCopy.ReloadInstalledPacks();
    Check(localCopy.TryGetInstalled("demo", out var recoveredLocal) && recoveredLocal.Origin == RepoPackInstallOrigin.Local,
        "Damaged provenance metadata preserves the valid pack as a local import");
}
Check(packFixtureHandler.SawMirrorDownload && packFixtureHandler.SawOriginManifest,
    "RepoPackService reads the digest from the origin and uses mirrors for the verified ZIP");
using (var alternatePack = new RepoPackService(packFixtureHttp, packDns, Path.Combine(args[0], "alternate-packs")))
{
    packFixtureHandler.RawUnavailable = true;
    packFixtureHandler.UseApiEnvelope = true;
    Check((await alternatePack.GetManifestAsync()).Packs.Single().Id == "demo" && packFixtureHandler.SawApiManifest,
        "Resource-pack refresh reads the GitHub contents envelope if the raw endpoint is unreachable");
    packFixtureHandler.ApiUnavailable = true;
    packFixtureHandler.CancelManifest = true;
    var cachedCatalog = await alternatePack.GetCatalogAsync(forceRefresh: true);
    Check(cachedCatalog.Manifest.Packs.Single().Id == "demo" && cachedCatalog.Source == RepoPackCatalogSource.Cached,
        "An endpoint cancellation retains the last origin-verified catalog and reports its offline state");
    var restartRoot = Path.Combine(args[0], "clean-offline-pack-profile");
    using var offline = new RepoPackService(packFixtureHttp, packDns, restartRoot,
        RepoPackService.DefaultManifestUrl, packFixtureHandler);
    Check((await offline.GetLocalCatalogAsync())?.Source == RepoPackCatalogSource.Bundled,
        "A fresh profile can show the bundled catalog before connecting");
    var bundled = await offline.GetCatalogAsync(forceRefresh: true);
    Check(bundled.Source == RepoPackCatalogSource.Bundled &&
          bundled.Manifest.Packs.Any(pack => pack.Id == "moyu-desktop") &&
          bundled.Manifest.Packs.Any(pack => pack.Id == "fantaitang"),
        "Both official endpoints cancel without preventing a clean Windows profile from listing the default packs");
    Check(bundled.Manifest.Packs.Count(p => p.Id is "y456y" or "moyu-desktop") == 1 &&
        bundled.Manifest.Aliases.GetValueOrDefault("y456y") == "moyu-desktop", "Catalog contains one Moyu entry and a legacy identifier mapping");
    var offlineInstall = await offline.AutoInstallForRepositoryAsync("http://www.y456y.com", null);
    Check(offlineInstall.Installed && offline.TryGetInstalled("moyu-desktop", out _) && offlineInstall.RouteLabel == "客户端自带资源包",
        "A verified bundled ZIP can activate the matching repository without downloading");
    const string verifiedKey = "packs.lastVerifiedUpgradeVersion";
    var oldPackPath = Path.Combine(restartRoot, "moyu-desktop", "pack.json");
    var stalePack = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(oldPackPath))!;
    stalePack["version"] = "0.1.0";
    await File.WriteAllTextAsync(oldPackPath, stalePack.ToJsonString());
    offline.ReloadInstalledPacks();
    var offlineSummary = await offline.AutoUpgradeOnAppUpdateAsync(customDb, "2.2.2-test");
    var bundledMoyu = bundled.Manifest.Packs.Single(pack => pack.Id == "moyu-desktop");
    Check(offlineSummary.UpgradedCount == 1 && offline.InstalledPacks.Count == 1 &&
        offline.TryGetInstalled("moyu-desktop", out var refreshedMoyu) && refreshedMoyu.Definition.Version == bundledMoyu.Version &&
        await customDb.GetSettingAsync(verifiedKey) != "2.2.2-test",
        "Offline upgrade installs only the previously installed bundled pack and leaves network verification pending");
    packFixtureHandler.RawUnavailable = packFixtureHandler.ApiUnavailable = packFixtureHandler.CancelManifest = false;
    packFixtureHandler.UseApiEnvelope = false;
    var retried = await offline.AutoUpgradeOnAppUpdateAsync(customDb, "2.2.2-test");
    Check(retried.UpgradedCount == 0 && await customDb.GetSettingAsync(verifiedKey) == "2.2.2-test",
        "Reconnect verifies the catalog once without reinstalling an up-to-date bundle");
    using var explicitCancellation = new CancellationTokenSource();
    explicitCancellation.Cancel();
    await CheckThrows<OperationCanceledException>(() => offline.GetCatalogAsync(true, explicitCancellation.Token),
        "Explicit caller cancellation still cancels the refresh");
}
packFixtureHandler.RawUnavailable = packFixtureHandler.ApiUnavailable = false;
packFixtureHandler.CancelManifest = packFixtureHandler.UseApiEnvelope = false;
var mismatchedEntry = new RepoPackManifestEntry
{
    Id = "demo", Version = "2.0.0", DownloadUrl = "https://github.com/binchen6/Liuguang-RepoPacks/releases/download/v1.0.0/demo-pack.zip", Sha256 = demoSha
};
await CheckThrows<InvalidDataException>(() => packSvc.InstallPackAsync(mismatchedEntry),
    "A ZIP with a conflicting version cannot replace the installed pack");
using var packCloud = new CloudDriveService(customDb, packDns);
var packBili = new BilibiliVodProvider(customHttp, packCloud);
var packNative = NativeVodProviderRouter.CreateDefault(customHttp, packCloud, packBili);
var packVod = new RepoPackVodProvider(packSvc, packNative, packBili, jsAesClient, new CmsClient(customHttp));
await CheckThrows<SiteUnavailableException>(() => packVod.GetHomeAsync(new SourceSite { Key = "d1", Name = "演示", Type = 3, Api = "csp_DemoInfo" }),
    "An installed info rule opens the unified site notice instead of manufacturing a movie card");
using var fallbackRuntime = new SpiderRuntime(customDb);
var routed = new VodClientRouter(new CmsClient(discoveryHttp), new SpiderVodClient(fallbackRuntime), packNative,
    autoHtml: autodetect, repoPack: packVod);
var infoOnlySite = new SourceSite { Key = "d1", Name = "演示", Type = 3, Api = "csp_DemoInfo" };
Check(!routed.CanSearch(infoOnlySite) && routed.DescribeCatalog(infoOnlySite) == "InfoOnly",
    "A pure info rule has no search endpoint, while remaining visible in the repository");
Check(routed.CatalogNotice(infoOnlySite) is { Reason: "pack-info-only", Cause.Length: > 0 } &&
      routed.CatalogNotice(new SourceSite { Type = 1, Api = "file:///private" })?.Reason == "invalid-cms-api" &&
      !routed.CanSearch(new SourceSite { Type = 4, Api = "https://name:pass@example.invalid" }),
    "Missing and malformed catalog routes have a non-network reason before probing");
infoOnlySite.Jar = "https://example.invalid/reference.jar";
var adapterSetting = false;
using var settingsRouter = new VodClientRouter(new CmsClient(discoveryHttp), new SpiderVodClient(fallbackRuntime), packNative,
    autoHtml: autodetect, repoPack: packVod) { ExternalCatalogsEnabled = () => adapterSetting };
Check(!settingsRouter.CanSearch(infoOnlySite) && settingsRouter.CatalogNotice(infoOnlySite)?.Reason == "external-code-disabled" &&
      !settingsRouter.CanBrowse(infoOnlySite), "A disabled external-only directory has a notice before consulting caches");
adapterSetting = true;
Check(settingsRouter.CanSearch(infoOnlySite) && settingsRouter.CatalogNotice(infoOnlySite) == null,
    "Explicitly enabled directory rules become eligible without replacing the repository");
adapterSetting = false;
Check(routed.CanSearch(infoOnlySite) && routed.DescribeCatalog(infoOnlySite) == "Java CatVod",
    "A real directory declared alongside an info rule remains searchable without executing its JAR");
infoOnlySite.Jar = "";
infoOnlySite.DesktopApi = "https://example.invalid/catalog";
Check(routed.CanSearch(infoOnlySite) && routed.DescribeCatalog(infoOnlySite) == nameof(HttpSpiderProvider),
    "A new desktop endpoint takes effect without waiting for an unsupported cache to expire");
Check(!routed.CanSearch(new SourceSite { Type = 3, Api = "csp_Notice" }) &&
      !routed.CanSearch(new SourceSite { Type = 1, Api = "" }) &&
      !routed.CanSearch(new SourceSite { Type = 1, Api = "https://example.invalid/", Searchable = 0 }),
    "Notices, missing APIs and disabled sources never enter search or suggestions");
foreach (var key in new[] { "Hxq", "Hema", "TSty" })
{
    var mapped = new SourceSite { Key = key, Type = 3, Api = "csp_" + key + "Amns",
        Ext = JsonSerializer.SerializeToElement("https://archive.example.invalid/provide/vod/") };
    Check(routed.DescribeCatalog(mapped) == nameof(UniversalAutoHtmlVodProvider) && routed.CanSearch(mapped),
        key + " can use a repository-provided CMS address without assuming a native signature");
}
if (args.Contains("--verify-bundled-runtimes", StringComparer.Ordinal))
{
    await CheckThrows<NotSupportedException>(() => routed.GetHomeAsync(new SourceSite
        { Key = "jar-info", Api = "csp_DemoInfo", Type = 3, Jar = "https://example.invalid/reference.jar" }),
        "An info-only pack does not shadow the external JAR path or bypass external-code policy");
}
var unsupportedWeb = new SourceSite
{
    Key = "pack-fallback", Api = "csp_DemoInfo", Type = 3, Name = "通用不匹配",
    Ext = JsonSerializer.SerializeToElement("https://archive.example.invalid/blank/")
};
await CheckThrows<SiteUnavailableException>(() => routed.GetHomeAsync(unsupportedWeb),
    "A confirmed generic mismatch reaches the package's explicit unavailable notice");
await CheckThrows<SiteUnavailableException>(() => routed.GetDetailAsync(unsupportedWeb, "pack-info:pack-fallback"),
    "Historical info-card identities cannot become playable movie details");
var verifiedOnly = new SourceSite
{
    Key = "pack-verification", Api = "csp_DemoInfo", Type = 3, Name = "验证站点",
    Ext = JsonSerializer.SerializeToElement("https://archive.example.invalid/verification/")
};
await CheckThrows<SiteVerificationRequiredException>(() => routed.GetHomeAsync(verifiedOnly),
    "The package fallback does not replace a site's verification requirement");
await packSvc.RemovePackAsync("demo");
Check(!SpiderCatalog.IsAvailable("csp_DemoInfo"), "Removing a pack removes its dynamically registered API");
Check(!packSvc.TryGetInstalled("demo", out _), "RepoPackService uninstalls pack cleanly");
var manualPack = await packSvc.ImportPackAsync(demoZip);
Check(manualPack.Id == "demo" && packVod.CanHandle(new SourceSite { Api = "csp_DemoInfo" }),
    "Manual ZIP import installs an adaptation offline and hot-enables its rule");
await CheckThrows<InvalidDataException>(() => packSvc.ImportPackAsync(evilZip),
    "Manual ZIP import rejects an invalid archive before replacing installed rules");
Check(packSvc.TryGetInstalled("demo", out _), "A rejected manual ZIP leaves the installed package active");

var lyricLines = MusicMetadataService.ParseLyrics("[offset:-150]\n[00:02.05][00:05.120]第一句\n[00:02.05]译文\n[00:04]中间");
Check(lyricLines.Count == 3 && lyricLines[0].TimeMs == 1900 && lyricLines[0].Text == "第一句\n译文" &&
    MusicMetadataService.ActiveLine(lyricLines, 1899) == -1 && MusicMetadataService.ActiveLine(lyricLines, 4500) == 1,
    "Timed lyrics apply offsets, merge translations and locate the current line after a seek");
Check(AudioMedia.IsAudio("https://music.example.invalid/recording.FLAC?quality=original") &&
    !AudioMedia.IsAudio("https://music.example.invalid/recording.mp4?title=track.mp3") &&
    new LocalMediaEntry(@"C:\Music\条目.opus", "条目", "", 4, DateTimeOffset.Now).IsMusic,
    "Music and video classification handles local filenames and signed stream URLs");

// GitHub's web fallback places the size after the checksum and its copy button.
{
    const string tag = "v3.1.0";
    static string WebAsset(string file, string content) =>
        $"<li><a href=\"/binchen6/Liuguang-Cinema/releases/download/{tag}/{file}\">{file}</a>{content}</li>";
    var digest = new string('a', 64);
    var icon = new string('x', 2760);
    var webAssets = AppUpdateService.ParseExpandedAssetsHtml(
        WebAsset("TV-Setup-3.1.0-x64.exe", $"<span>sha256:{digest}</span><svg>{icon}</svg><span>183 MB</span>") +
        WebAsset("notes.txt", "<span>Size unknown</span>") +
        WebAsset("next.sha256", $"<span>sha256:{new string('b', 64)}</span><span>90 Bytes</span>"), tag);
    Check(webAssets.Count == 3 && webAssets[0].Size == 183L * 1024 * 1024 &&
          webAssets[0].SizeApproximate && webAssets[0].Digest == digest,
        "Web update metadata reads the size after a long checksum control");
    Check(webAssets[1].Size == 0 && webAssets[1].Digest is null && webAssets[2].Size == 90,
        "Missing web asset size stays unknown without borrowing the next asset's size or digest");
    var boundaries = AppUpdateService.ParseExpandedAssetsHtml(
        WebAsset("iec", "<span>0.5\u00a0GiB</span>") + WebAsset("over", "<span>512.01 MB</span>") +
        WebAsset("empty", "<span>0 Bytes</span>") + WebAsset("overflow", "<span>999999999999999999999999999999999 GB</span>") +
        WebAsset("other", "<span>126 MB</span>").Replace(tag, "v3.0.9", StringComparison.Ordinal), tag);
    Check(boundaries.Count == 1 && boundaries[0].Name == "iec" && boundaries[0].Size == 512L * 1024 * 1024,
        "Web update metadata applies the package limit to decimal IEC sizes, rejecting overflow and foreign tags");
    var missingEnd = AppUpdateService.ParseExpandedAssetsHtml(
        WebAsset("first", "<span>pending</span>").Replace("</li>", "") +
        "<li class=\"source\"><span>40 KB</span></li>" +
        WebAsset("next", $"<span>sha256:{digest}a</span><svg>{new string('z', 18_000)}</svg><span>1.25 MiB</span>"), tag);
    Check(missingEnd.Count == 2 && missingEnd[0].Size == 0 && missingEnd[1].Size == 1_310_720 && missingEnd[1].Digest is null,
        "Web update metadata respects sibling boundaries, long markup and malformed digests");
}

// Cross-version & incremental update hardening regressions
{
    var updateTestRoot = Path.Combine(args[0], "update-hardening");
    var installDir = Path.Combine(updateTestRoot, "app");
    var cacheDir = Path.Combine(updateTestRoot, "cache");
    Directory.CreateDirectory(Path.Combine(installDir, "runtime", "java", "bin"));
    Directory.CreateDirectory(Path.Combine(installDir, "runtime", "python"));
    Directory.CreateDirectory(Path.Combine(installDir, "libvlc", "win-x64"));
    Directory.CreateDirectory(cacheDir);

    var sampleFiles = new Dictionary<string, byte[]>
    {
        ["TV.exe"] = Encoding.UTF8.GetBytes("tv-exe-v201"),
        ["TV.dll"] = Encoding.UTF8.GetBytes("tv-dll-v201"),
        ["TV.pri"] = Encoding.UTF8.GetBytes("tv-pri-v201"),
        [@"runtime\catvod-engine.jar"] = Encoding.UTF8.GetBytes("jar-v201"),
        [@"runtime\java\bin\java.exe"] = Encoding.UTF8.GetBytes("java-v201"),
        [@"runtime\python\python.exe"] = Encoding.UTF8.GetBytes("py-v201"),
        [@"libvlc\win-x64\libvlc.dll"] = Encoding.UTF8.GetBytes("vlc-v201"),
        ["extra.txt"] = Encoding.UTF8.GetBytes("extra-v201")
    };
    var manifestBuilder = new List<string> { "# version=2.0.1" };
    foreach (var (rel, bytes) in sampleFiles)
    {
        var path = Path.Combine(installDir, rel);
        File.WriteAllBytes(path, bytes);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        manifestBuilder.Add($"{sha}|{bytes.Length}|{rel}");
    }

    var fakeDigest = new string('a', 64);
    var release202 = new AppUpdateRelease(
        new Version(2, 0, 2), "v2.0.2", "流光影院 2.0.2", "常规更新",
        "https://github.com/binchen6/Liuguang-Cinema/releases/tag/v2.0.2",
        DateTimeOffset.UtcNow,
        [
            new AppUpdateAsset("TV-Setup-2.0.2-x64.exe", 160_000_000, "https://github.com/binchen6/Liuguang-Cinema/releases/download/v2.0.2/TV-Setup-2.0.2-x64.exe", fakeDigest),
            new AppUpdateAsset("TV-Update-2.0.2-from-2.0.1-x64.exe", 8_000_000, "https://github.com/binchen6/Liuguang-Cinema/releases/download/v2.0.2/TV-Update-2.0.2-from-2.0.1-x64.exe", fakeDigest)
        ]);

    // 1. Missing install-manifest.txt -> forces full installer
    var noManifestPkg = AppUpdateService.SelectPackageCore(release202, true, new Version(2, 0, 1), installDir, cacheDir);
    Check(!noManifestPkg.Incremental && noManifestPkg.Asset.Name == "TV-Setup-2.0.2-x64.exe",
        "Missing install-manifest.txt forces full installer instead of unsafe incremental patch");

    // 2. Valid manifest -> selects incremental patch
    File.WriteAllLines(Path.Combine(installDir, "install-manifest.txt"), manifestBuilder, new UTF8Encoding(false));
    var intactPkg = AppUpdateService.SelectPackageCore(release202, true, new Version(2, 0, 1), installDir, cacheDir);
    Check(intactPkg.Incremental && intactPkg.Asset.Name == "TV-Update-2.0.2-from-2.0.1-x64.exe",
        "Intact manifest selects incremental update package for matching base version");

    // 3. Cross-version jump (1.9.7 -> 2.0.2) -> automatically selects full installer
    var crossVersionPkg = AppUpdateService.SelectPackageCore(release202, true, new Version(1, 9, 7), installDir, cacheDir);
    Check(!crossVersionPkg.Incremental && crossVersionPkg.Asset.Name == "TV-Setup-2.0.2-x64.exe",
        "Cross-version upgrade automatically selects full installer");

    // 4. Release-level [FORCE-FULL-UPDATE] flag -> forces full installer even when delta exists
    var forceFullRelease = release202 with { Notes = "[FORCE-FULL-UPDATE]\n重大运行时升级" };
    var forceFullPkg = AppUpdateService.SelectPackageCore(forceFullRelease, true, new Version(2, 0, 1), installDir, cacheDir);
    Check(!forceFullPkg.Incremental && forceFullPkg.Asset.Name == "TV-Setup-2.0.2-x64.exe",
        "Release [FORCE-FULL-UPDATE] signal forces full installer");
    var fullOnlyRelease = release202 with { Assets = [release202.Assets[0]] };
    var fullOnlyPkg = AppUpdateService.SelectPackageCore(fullOnlyRelease, true, new Version(2, 0, 1), installDir, cacheDir);
    Check(!fullOnlyPkg.Incremental && fullOnlyPkg.Asset.Name == "TV-Setup-2.0.2-x64.exe",
        "A release with no incremental asset always selects the full installer");
    var portableForceFull = AppUpdateService.SelectPackageCore(forceFullRelease, true, new Version(2, 0, 1), null, null);
    Check(!portableForceFull.Incremental && portableForceFull.Asset.Name == "TV-Setup-2.0.2-x64.exe" &&
          portableForceFull.SelectionReason == "此版本要求全量覆盖升级",
        "Portable updates honor the full-only release marker without requiring an install manifest");

    // 5. Failed previous incremental install -> auto-recovers with full installer
    AppUpdateService.RecordInstallAttemptCore(true, "2.0.1", "2.0.2", cacheDir);
    var retryAfterFailPkg = AppUpdateService.SelectPackageCore(release202, true, new Version(2, 0, 1), installDir, cacheDir);
    Check(!retryAfterFailPkg.Incremental && retryAfterFailPkg.Asset.Name == "TV-Setup-2.0.2-x64.exe",
        "Previous failed incremental attempt automatically falls back to full installer");
    Check(!AppUpdateService.WasPreviousIncrementalFailed("2.0.2", "2.0.3", cacheDir) &&
          !File.Exists(Path.Combine(cacheDir, "incremental-attempt.txt")),
        "Successful upgrade clears previous incremental attempt marker");

    // 6. Tampered core binary -> detected by SHA-256 check and falls back to full installer
    File.WriteAllBytes(Path.Combine(installDir, "TV.dll"), Encoding.UTF8.GetBytes("tv-dll-XXXX"));
    var tamperedPkg = AppUpdateService.SelectPackageCore(release202, true, new Version(2, 0, 1), installDir, cacheDir);
    Check(!tamperedPkg.Incremental && tamperedPkg.Asset.Name == "TV-Setup-2.0.2-x64.exe",
        "Tampered core file hash fails incremental pre-flight and switches to full installer");
}

if (args.Contains("--verify-default-service", StringComparer.Ordinal))
{
    Check(danmaku.HasDefaultService, "The build contains a valid default relay URL");
    var (ok, message) = await danmaku.VerifyCredentialsAsync();
    Check(ok, $"Default DanDanPlay service responds to the release build ({message})");
    var episodes = (await danmaku.SearchEpisodesAsync("你的名字")).SelectMany(group => group.Episodes).ToArray();
    Check(episodes.Length > 0, "The default service supports the desktop application's v2 search");
    var episode = episodes.FirstOrDefault(entry => entry.EpisodeId == 60410001) ?? episodes[0];
    var comments = await danmaku.GetCommentsAsync(episode.EpisodeId);
    Check(comments.Length > 0, "The fresh profile loads real episode comments from the default service");
}
var kugou = new SourceSite { Key = "MTV1", Name = "易听", Type = 3, Api = "csp_MusicGuard" };
var kugouPage = new SpiderPlayResult("https://www.kugou.com/mixsong/geggwdec.html", new Dictionary<string, string>(), 1, 0);
var preparedKugou = KugouPlayback.Prepare(kugou, kugouPage);
Check(preparedKugou.BrowserAudioPlayback && preparedKugou.UseHttpProxy &&
      preparedKugou.BrowserMediaFilter!(new Uri("https://webfs.yun.kugou.com/test.mp3")) &&
      !preparedKugou.BrowserMediaFilter(new Uri("https://kugou.com.example.invalid/test.mp3")) &&
      !KugouPlayback.Prepare(kugou, kugouPage with { Url = "https://www.kugou.com/not-a-song.html" }).BrowserAudioPlayback,
    "Yiting uses the official song page's audio-only route and limits media to official HTTPS hosts");

var desktopSite = new SourceSite
{
    Key = "native-android", Name = "Android ARM", Type = 3, Api = "csp_DesktopFallbackFixture",
    Jar = "https://android.invalid/native.jar", DesktopApi = "../desktop/v1?client=desktop",
    Ext = JsonSerializer.SerializeToElement("private-app-data"),
    Header = JsonSerializer.SerializeToElement(new { Cookie = "fixture-account", Authorization = "fixture-secret" })
};
var desktopConfig = new ConfigDocument { Sites = [desktopSite] };
SourceConfigService.NormalizeLinks(desktopConfig, new Uri("https://desktop.example.invalid/repository/config.json"));
using (var desktopHttp = new SourceHttpClient(new AndroidDesktopFixture()))
{
    var provider = new HttpSpiderProvider(desktopHttp);
    Check(provider.CanHandle(desktopSite) && (await provider.GetHomeAsync(desktopSite)).List.Single().Name == "演示资源" &&
          (await provider.GetCategoryAsync(desktopSite, "1", 2)).List.Count == 1 &&
          (await provider.SearchAsync(desktopSite, "演示", 1)).List.Count == 1 &&
          (await provider.GetDetailAsync(desktopSite, "item")).Id == "item" &&
          (await provider.ResolvePlayAsync(desktopSite, "HD", "episode", CancellationToken.None)).Url.EndsWith("/song.mp3", StringComparison.Ordinal),
        "Android-specific sites can use a relative desktop T4 endpoint across catalog, category, search, detail and play without the JAR or private headers");
    desktopSite.DesktopApi = "file:///C:/endpoint.json";
    Check(!provider.CanHandle(desktopSite), "Desktop fallback is unavailable for unsafe endpoint schemes");
}

Check(!ExternalSpiderPolicy.TryExecutableUri("http://source.example.invalid/a.jar", out _) &&
    !ExternalSpiderPolicy.TryExecutableUri("file://other-computer/share/a.jar", out _) &&
    ExternalSpiderPolicy.TryExecutableUri("https://source.example.invalid/a.jar", out _),
    "Executable adaptation sources reject public cleartext HTTP and remote Windows file shares");
await database.SetSettingAsync("cloud.quarkCookie", SecretStore.Protect("fixture-local-cleanup"));
var legacyFolder = Directory.CreateDirectory(Path.Combine(AppPaths.Root, "spider", "TV")).FullName;
var legacyCookie = Path.Combine(legacyFolder, ".quarkcookie");
await File.WriteAllTextAsync(legacyCookie, "fixture-local-cleanup");
await ExternalSpiderPolicy.RemoveLegacyCredentialFilesAsync(database);
Check(!File.Exists(legacyCookie), "Upgrade cleans an old plaintext credential file copied by the bridge");
await database.SetSettingAsync("cloud.quarkCookie", "");
Check(!PlaybackResolver.IsRemoteMediaAddress("file:///C:/temp/example.mp4") &&
      !PlaybackResolver.IsRemoteMediaAddress("https://credentials@media.example.invalid/video.mp4") &&
      PlaybackResolver.IsRemoteMediaAddress("rtsp://media.example.invalid/live"),
    "Remote playback protects the local file and credential-in-URL boundaries while retaining live RTP-family protocols");

var sampleMagnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=fixture" +
    "&tr=https%3A%2F%2Ftracker.example.invalid%2Fannounce&tr=http%3A%2F%2F127.0.0.1%2F&ws=https%3A%2F%2Fseed.example.invalid%2F";
Check(MagnetPlayback.TryParse(sampleMagnet, out var parsedMagnet) && parsedMagnet.AnnounceUrls.Count == 1 &&
      parsedMagnet.Webseeds.Count == 0 && parsedMagnet.Name == "fixture" &&
      !MagnetPlayback.TryParse("magnet:?dn=nohash", out _) &&
      !MagnetPlayback.TryParse("magnet:?" + new string('a', MagnetPlayback.MaxLinkLength), out _) &&
      !MagnetPlayback.IsPublicAddress(IPAddress.Parse("::ffff:192.168.1.1")) &&
      !MagnetPlayback.IsPublicAddress(IPAddress.Parse("169.254.169.254")) &&
      MagnetPlayback.IsPublicAddress(IPAddress.Parse("8.8.8.8")),
    "Magnet validation bounds input, drops untrusted web seeds and excludes private peer addresses");

var lyricsService = new MusicMetadataService(new SourceHttpClient(new OnlineMusicFixture()));
var inlineSong = new PlaybackRequest
{
    SiteKey = "local", Url = new Uri(Path.Combine(AppPaths.Root, "unavailable-fixture.music")).AbsoluteUri,
    Title = "夏夜", MusicArtist = "歌手", MusicAlbum = "海", MusicLyrics = "[00:01.40]潮汐"
};
var localSong = await lyricsService.LoadAsync(inlineSong, CancellationToken.None);
Check(localSong is { Title: "夏夜", Album: "海", Lyrics: "[00:01.40]潮汐" },
    "Local playback accepts raw timed lyrics as well as sidecars");
inlineSong.MusicLyrics = Path.Combine(AppPaths.Root, "unavailable-fixture.lrc");
Check((await lyricsService.LoadAsync(inlineSong, CancellationToken.None)).Lyrics is null,
    "A missing sidecar never appears as a lyric or a local path");
var albumFolder = Directory.CreateDirectory(Path.Combine(AppPaths.Root, "隔壁唱片行")).FullName;
var localPhoto = Path.Combine(AppPaths.Root, "封面 #1.png");
var localLyric = Path.Combine(AppPaths.Root, "歌词 1.lrc");
var otherPhoto = Path.Combine(albumFolder, "other.jpg");
await File.WriteAllBytesAsync(localPhoto, [137, 80, 78, 71, 13, 10, 26, 10]);
await File.WriteAllTextAsync(localLyric, "[00:09.45]海上来信");
await File.WriteAllBytesAsync(otherPhoto, [255, 216, 255]);
inlineSong.MusicCover = new Uri(localPhoto).AbsoluteUri;
inlineSong.MusicLyrics = new Uri(localLyric).AbsoluteUri;
var sidecars = await lyricsService.LoadAsync(inlineSong, CancellationToken.None);
Check(sidecars is { Cover.Length: 8, Lyrics: "[00:09.45]海上来信" },
    "The local player decodes percent escapes in sibling artwork and lyric file URIs");
inlineSong.MusicCover = new Uri(otherPhoto).AbsoluteUri;
Check((await lyricsService.LoadAsync(inlineSong, CancellationToken.None)).Cover is null,
    "A sidecar URI cannot choose a different local directory");
inlineSong.MusicCover = new Uri(localPhoto).AbsoluteUri;
inlineSong.IsIncomingCast = true;
Check((await lyricsService.LoadAsync(inlineSong, CancellationToken.None)) is { Cover: null, Lyrics: null },
    "Incoming casts cannot fetch desktop files by file URI");
var track = new MusicPresentation("星。海", "测试歌手", "样本专辑", null, null);
var matched = await lyricsService.MatchAsync(track, track.Artist, 184000, CancellationToken.None);
Check(matched.Cover is { Length: 8 } && matched.Lyrics == "[00:01.00]星光",
    "Music matching falls back from a missing LRCLIB signature, ranks by title, artist, duration and album, and loads the cover independently");
var linesInTwoLanguages = MusicMetadataService.JoinLyrics("[00:01.000]Hallo\n[00:03.000]Nacht",
    "[00:01.100]こんにちは\n[00:03.000]夜");
Check(linesInTwoLanguages.Count == 2 && linesInTwoLanguages[0].Translation == "こんにちは" &&
    MusicMetadataService.PresentLyric(linesInTwoLanguages[0], true, true) == new DisplayLyric(1000, "こんにちは", "Hallo") &&
    MusicMetadataService.PresentLyric(linesInTwoLanguages[0], false, true).Secondary is null &&
    MusicMetadataService.ActiveLine(linesInTwoLanguages, 3200) == 1,
    "Bilingual lyrics retain one timeline when the primary language changes or the secondary line is hidden");
var musicRequest = new PlaybackRequest { SiteKey = "lyrics", VodId = "sample", Url = "https://source.example.invalid/track.flac", Title = "Night" };
await MusicMetadataService.SaveLyricsAsync(musicRequest, matched with
{
    Lyrics = MusicMetadataService.FormatLyrics(linesInTwoLanguages),
    TranslatedLyrics = MusicMetadataService.FormatLyrics(linesInTwoLanguages.Select(line => new LyricLine(line.TimeMs, line.Translation!)))
}, CancellationToken.None);
var restoredLyrics = await lyricsService.LoadAsync(musicRequest, CancellationToken.None);
Check(MusicMetadataService.JoinLyrics(restoredLyrics.Lyrics, restoredLyrics.TranslatedLyrics)[1].Translation == "夜",
    "Music lyrics and translations survive reopening independently of the playback address");
using (var musicVariants = JsonDocument.Parse("""
    {"url":"https://music.example.invalid/normal.mp3","title":"夜","artist":"歌手","tlyric":"night",
     "audioQualities":[{"name":"高清","url":"/hq.mp3","contentType":"audio/mpeg"},
        {"name":"无损","url":"https://cdn.example.invalid/lossless","contentType":"audio/flac"},
        {"name":"坏链接","url":"file:///C:/sample.flac"}]}
    """))
{
    var variants = SpiderVodClient.ReadPlayResult(musicVariants.RootElement);
    Check(variants.AudioVariants.Select(variant => variant.Option.Name).SequenceEqual(new[] { "高清", "无损" }) &&
          variants.AudioVariants[0].Url.AbsolutePath == "/hq.mp3" && variants.MusicTranslatedLyrics == "night" &&
          variants.MusicTitle == "夜",
        "Audio quality endpoints and bilingual song metadata are read from declared site variants");
    Check(AudioVariant.Select(variants.AudioVariants, new QualityOption("自动", 0), variants.Url)?.Option.Name == "无损" &&
          AudioVariant.Select([.. variants.AudioVariants.Reverse()], variants.AudioVariants[0].Option, variants.Url)?.Url.AbsolutePath == "/hq.mp3",
        "Automatic music quality prefers lossless and a manual choice survives provider ordering changes");
}
using (var variantOnly = JsonDocument.Parse("""
    {"audio_qualities":[{"name":"高码率","url":"https://cdn.example.invalid/stream","content_type":"application/x-flac","bitrate":900}]}
    """))
{
    var play = SpiderVodClient.ReadPlayResult(variantOnly.RootElement);
    Check(play.Url.EndsWith("/stream", StringComparison.Ordinal) &&
          play.AudioVariants.Single() is { Lossless: true, Option.BandwidthBps: 900000 },
        "Variant-only audio responses and compatible MIME aliases resolve without a base URL");
}
const string audioMaster = """
    #EXTM3U
    #EXT-X-STREAM-INF:BANDWIDTH=320000,CODECS="mp4a.40.2"
    aac.m3u8
    #EXT-X-STREAM-INF:BANDWIDTH=1110000,CODECS="fLaC"
    lossless.m3u8
    """;
var audioSelection = HlsManifest.SelectQualities(audioMaster, new QualityOption("自动", 0), null);
Check(audioSelection is { AudioOnly: true, SelectedQuality.BandwidthBps: 1110000, QualityOptions.Count: 2 } &&
    audioSelection.Playlist?.Contains("lossless.m3u8", StringComparison.Ordinal) == true &&
    HlsManifest.SelectQualities(audioMaster, audioSelection.QualityOptions[1], null)?.Playlist?.Contains("aac.m3u8", StringComparison.Ordinal) == true,
    "Audio-only HLS retains the native lossless tier and switches to an explicitly selected AAC tier");
var mp3Prefix = new byte[425];
new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(mp3Prefix, 0);
new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(mp3Prefix, 417);
Check(AudioMedia.ProbeSignature(mp3Prefix) == "audio/mpeg" &&
      AudioMedia.ProbeSignature(mp3Prefix.AsSpan(0, 64)) is null &&
      AudioMedia.ProbeSignature("RIFF\x00\x00\x00\x00AVI LIST"u8) is null &&
      !AudioMedia.IsAudioType("audio/x-mpegurl") && AudioMedia.IsAudio("D:/media/test.WV"),
    "Audio signature detection requires consistent frames and distinguishes video containers and HLS MIME aliases");
using (var typeProbe = new SourceHttpClient(new AudioTypeProbeFixture()))
{
    var type = await typeProbe.ProbeMediaTypeAsync(new Uri("https://player.example.invalid/stream"),
        new Dictionary<string, string> { ["Cookie"] = "fixture=1" }, default);
    Check(type == "audio/flac", "Extensionless FLAC uses a bounded GET after a rejected HEAD, including across a CDN redirect");
}
if (decodeToMemory) await PlaybackStabilityRegressions.CheckResamplingAsync(args[0], Check);
var syncWave = Path.Combine(args[0], "seek-clock-24bit.wav");
using (var wave = new BinaryWriter(File.Create(syncWave)))
{
    const int frameSize = 6;
    const int rate = 48000;
    var payload = new byte[frameSize * rate * 12];
    if (decodeToMemory)
    {
        for (int frame = 0; frame < rate * 12; frame++)
        {
            short value = (short)(1000 * Math.Sin(frame * 2 * Math.PI * 440 / rate));
            payload[frame * frameSize + 1] = payload[frame * frameSize + 4] = (byte)value;
            payload[frame * frameSize + 2] = payload[frame * frameSize + 5] = (byte)(value >> 8);
        }
    }
    wave.Write("RIFF"u8);
    wave.Write(payload.Length + 36);
    wave.Write("WAVEfmt "u8);
    wave.Write(16);
    wave.Write((ushort)1);
    wave.Write((ushort)2);
    wave.Write(rate);
    wave.Write(rate * frameSize);
    wave.Write((ushort)frameSize);
    wave.Write((ushort)24);
    wave.Write("data"u8);
    wave.Write(payload.Length);
    wave.Write(payload);
}
var wavePcm = new PlaybackStabilityRegressions.PcmMeter();
using (var nativePlayer = wavePcm.CreatePlayer(decodeToMemory))
using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
{
    async Task<PlayerSnapshot> WaitForPlaybackAsync(Func<PlayerSnapshot, bool> ready)
    {
        while (true)
        {
            var sample = await nativePlayer.ReadSnapshotAsync(deadline.Token);
            if (ready(sample)) return sample;
            await Task.Delay(55, deadline.Token);
        }
    }

    var media = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "同步验证", Url = new Uri(syncWave).AbsoluteUri, IsMusic = true };
    await nativePlayer.PlayAsync(media, deadline.Token);
    var before = await WaitForPlaybackAsync(sample => sample.State == VLCState.Playing &&
        sample.CanSeek && sample.AudioTrack >= 0 && sample.AudioInfo.Length > 0);
    Check(before.AudioInfo.Contains("48 kHz", StringComparison.Ordinal) && before.AudioInfo.Contains("2 声道", StringComparison.Ordinal),
        "The bundled decoder opens native 24-bit stereo PCM and reports actual source metadata");
    if (decodeToMemory)
    {
        await WaitForPlaybackAsync(_ => wavePcm.Frames >= 4800);
        Check(wavePcm.HasSignal, "24-bit stereo PCM is converted to non-silent 16-bit output samples in memory");
    }
    nativePlayer.SetAudioDelayMs(80);
    _ = nativePlayer.Seek(9_000);
    var lastSeek = nativePlayer.Seek(6_000);
    var landed = await WaitForPlaybackAsync(sample => !sample.PositionPending && sample.SeekGeneration == lastSeek && sample.TimeMs >= 5_500);
    Check(landed.TimeMs < 8_000 && nativePlayer.MediaPlayer.AudioDelay == 80_000,
        "Native seeks settle on the final target and audio correction is applied in microseconds");
    var backward = nativePlayer.Seek(2_000);
    var replayed = await WaitForPlaybackAsync(sample => !sample.PositionPending && sample.SeekGeneration == backward &&
        sample.TimeMs is >= 1_500 and <= 2_600);
    Check(replayed.IsPlaying && replayed.AudioTrack == landed.AudioTrack, "A backward native seek preserves playback and the selected audio track");
    long burstFinal = 0;
    for (var step = 0; step < 16; step++)
    {
        burstFinal = nativePlayer.Seek(step % 2 == 0 ? 9500 : 4000);
        await Task.Delay(12, deadline.Token);
    }
    var finalPosition = await WaitForPlaybackAsync(sample => sample.SeekGeneration == burstFinal && !sample.PositionPending);
    Check(finalPosition.TimeMs is >= 3500 and < 5700 && finalPosition.MediaGeneration == before.MediaGeneration &&
          finalPosition.AudioTrack == before.AudioTrack, "A rapid native seek burst lands at its latest target without reopening or losing its audio track");
    nativePlayer.SetPause(true);
    await WaitForPlaybackAsync(sample => sample.State == VLCState.Paused);
    var selection = await nativePlayer.CaptureTrackSelectionAsync(deadline.Token);
    media.StartPositionMs = 3_000;
    await nativePlayer.PlayAsync(media, selection, deadline.Token);
    var resumed = await WaitForPlaybackAsync(sample => sample.State == VLCState.Paused && !sample.PositionPending && sample.TimeMs >= 2_700);
    Check(resumed.TimeMs <= 3_500 && nativePlayer.MediaPlayer.AudioDelay == 80_000,
        "A paused media transfer keeps the requested position and the user's audio offset");
    await nativePlayer.StopAsync();
    media.StartPositionMs = 0;
    await nativePlayer.PlayAsync(media, deadline.Token);
    await WaitForPlaybackAsync(sample => sample.State == VLCState.Playing && sample.AudioTrack >= 0);
    Check(nativePlayer.MediaPlayer.AudioDelay == 0,
        "Opening unrelated media clears the previous media's audio correction, including an explicit zero offset");
    await nativePlayer.StopAsync();
}

var thumbnailVideo = Path.Combine(args[0], "seek-frames.avi");
using (var avi = new BinaryWriter(File.Create(thumbnailVideo)))
{
    const int side = 16, fps = 10, totalFrames = 120;
    var pixels = new byte[side * side * 3];
    var offsets = new List<int>();
    void Tag(string value) => avi.Write(Encoding.ASCII.GetBytes(value));
    void Ints(params int[] values) { foreach (var value in values) avi.Write(value); }
    void Chunk(string tag, Action body)
    {
        Tag(tag);
        var length = avi.BaseStream.Position;
        avi.Write(0);
        body();
        var end = avi.BaseStream.Position;
        avi.BaseStream.Position = length;
        avi.Write((int)(end - length - 4));
        avi.BaseStream.Position = end;
    }
    Chunk("RIFF", () =>
    {
        Tag("AVI ");
        Chunk("LIST", () =>
        {
            Tag("hdrl");
            Chunk("avih", () => Ints(100_000, pixels.Length * fps, 0, 0x10, totalFrames, 0, 1, pixels.Length, side, side, 0, 0, 0, 0));
            Chunk("LIST", () =>
            {
                Tag("strl");
                Chunk("strh", () =>
                {
                    Tag("vids");
                    Tag("DIB ");
                    Ints(0, 0, 0, 1, fps, 0, totalFrames, pixels.Length, -1, 0);
                    foreach (var coord in new short[] { 0, 0, side, side }) avi.Write(coord);
                });
                Chunk("strf", () =>
                {
                    Ints(40, side, side);
                    avi.Write((short)1);
                    avi.Write((short)24);
                    Ints(0, pixels.Length, 0, 0, 0, 0);
                });
            });
        });
        Chunk("LIST", () =>
        {
            var origin = avi.BaseStream.Position;
            Tag("movi");
            for (var frame = 0; frame < totalFrames; frame++)
            {
                for (var pixel = 0; pixel < pixels.Length; pixel += 3)
                {
                    pixels[pixel] = frame < 60 ? (byte)15 : (byte)220;
                    pixels[pixel + 2] = frame < 60 ? (byte)220 : (byte)15;
                }
                offsets.Add((int)(avi.BaseStream.Position - origin));
                Chunk("00db", () => avi.Write(pixels));
            }
        });
        Chunk("idx1", () =>
        {
            foreach (var offset in offsets)
            {
                Tag("00db");
                Ints(0x10, offset, pixels.Length);
            }
        });
    });
}
using (var thumbnails = new SeekThumbnailService())
using (var thumbnailDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
{
    var media = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = new Uri(thumbnailVideo).AbsoluteUri };
    var cold = await thumbnails.CaptureAsync(media, 8000, 12000, thumbnailDeadline.Token);
    var warm = await thumbnails.CaptureAsync(media, 2000, 12000, thumbnailDeadline.Token);
    static bool VerifiesColor(SeekThumbnail? thumbnail, bool blue, int target)
    {
        if (thumbnail is not { } frame || frame.TimestampMs < target - 500 || frame.TimestampMs > target + 2000) return false;
        var center = (frame.Height / 2 * frame.Width + frame.Width / 2) * 4;
        return frame.Bgra[center + (blue ? 0 : 2)] > 150 &&
            frame.Bgra[center + (blue ? 2 : 0)] < 70 && frame.Bgra.Where((_, i) => i % 4 == 3).All(a => a == byte.MaxValue);
    }
    Check(VerifiesColor(cold, true, 8000) && VerifiesColor(warm, false, 2000) &&
          thumbnails.TryPeekCached(media, 2400, 12000, out var cached) && ReferenceEquals(cached, warm) &&
          SeekThumbnailService.IsFrameTimestampUsable(12_000, 10_000, 1_500) &&
          !SeekThumbnailService.IsFrameTimestampUsable(12_001, 10_000, 1_500) &&
          !SeekThumbnailService.IsFrameTimestampUsable(8_000, 10_000, 1_500),
        "Cold and warm native thumbnail seeks return opaque pixels within the precise target-0.5s/target+2s window");
    SeekThumbnail? adjacent = null;
    for (var attempt = 0; attempt < 50 && adjacent is null; attempt++)
    {
        thumbnails.TryPeekCached(media, 3000, 12000, out adjacent);
        if (adjacent is null) await Task.Delay(100, thumbnailDeadline.Token);
    }
    Check(VerifiesColor(adjacent, false, 3000), "Adjacent thumbnail prefetch populates the exact next timeline bucket without a hover request");
    thumbnails.CancelPrefetch();
    using var prepared = new SeekThumbnailService();
    await prepared.PrepareAsync(media, 2000, 12000, thumbnailDeadline.Token);
    Check(prepared.TryPeekCached(media, 2000, 12000, out var preparedFrame) && VerifiesColor(preparedFrame, false, 2000),
        "Background preview preparation decodes and caches a real nearby frame before hover");
    Check(VerifiesColor(await prepared.CaptureAsync(media, 8000, 12000, thumbnailDeadline.Token), true, 8000),
        "First hover reuses the prepared decoder and returns a different requested scene");
}
{
    var requests = new List<long>();
    var shown = new List<long>();
    var pending = new TaskCompletionSource<SeekThumbnail?>();
    var first = new SeekThumbnail(1, 1, [0, 0, 0, 255], 1000);
    var queue = new SeekThumbnailQueue(frame => shown.Add(frame.TimestampMs))
    {
        Provider = (target, _, _) => { requests.Add(target); return pending.Task; },
        CachePeek = (target, _) => target == 1000 ? first : null
    };
    queue.Request(1000, 12000);
    queue.Request(2000, 12000);
    queue.Request(3000, 12000);
    queue.Request(1000, 12000);
    pending.SetResult(first with { TimestampMs = 2000 });
    Check(requests.SequenceEqual(new long[] { 2000 }) && shown.SequenceEqual(new long[] { 1000 }),
        "Returning to the visible thumbnail never paints an obsolete capture");

    var slow = pending = new();
    queue.Request(4000, 12000);
    queue.Request(5000, 12000);
    queue.Request(6000, 12000);
    pending = new();
    slow.SetResult(first with { TimestampMs = 4000 });
    pending.SetResult(first with { TimestampMs = 6000 });
    Check(requests.SequenceEqual(new long[] { 2000, 4000, 6000 }) && shown.Last() == 6000,
        "Cold thumbnail capture starts immediately and continuous movement coalesces to the latest target");
    pending = new();
    queue.Request(7000, 12000);
    queue.Reset();
    pending.SetResult(first with { TimestampMs = 7000 });
    Check(shown.Last() == 6000, "Closing the preview discards even a provider that finishes after cancellation");

    var retryRequests = 0;
    var retryQueue = new SeekThumbnailQueue(frame => shown.Add(frame.TimestampMs))
    {
        Provider = (target, _, _) => Task.FromResult(++retryRequests == 1 ? null : first with { TimestampMs = target })
    };
    retryQueue.Request(8000, 12000);
    Check(retryRequests == 2 && shown.Last() == 8000,
        "A transient fast thumbnail failure retries immediately once without a fixed backoff delay");
    Check(HlsManifest.SelectQualities("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000000\nvideo/index.m3u8\n",
        new QualityOption("自动", 0), null) is { SingleVideoVariantUri: "video/index.m3u8", PreviewVariantUri: null },
        "A single HLS rendition can supply the preview timeline without being advertised as a cheaper stream");
    var stoppedSlow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var latestShown = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    var superseding = new SeekThumbnailQueue(frame => latestShown.TrySetResult(frame.TimestampMs))
    {
        Provider = async (target, _, cancellation) =>
        {
            if (target == 12000)
            {
                using var registration = cancellation.Register(() => stoppedSlow.TrySetResult(true));
                await Task.Delay(5000, cancellation);
            }
            return first with { TimestampMs = target };
        }
    };
    superseding.Request(12000, 7200000);
    superseding.Request(82000, 7200000);
    superseding.Request(53999, 7200000);
    Check(await latestShown.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 53000 && stoppedSlow.Task.IsCompleted,
        "A long movie hover cancels the obsolete decode and serves the final visible second after reversal");
    var stationaryShown = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    var stationaryAttempts = 0;
    var stationary = new SeekThumbnailQueue(frame => stationaryShown.TrySetResult(frame.TimestampMs))
    {
        Provider = async (target, _, cancellation) =>
        {
            if (++stationaryAttempts > 1) return first with { TimestampMs = target };
            await Task.Delay(380, cancellation);
            return null;
        }
    };
    stationary.Request(59999, 60000);
    Check(await stationaryShown.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 59000 && stationaryAttempts == 2,
        "Hovering over the end of the timeline retries a slow provider failure without requiring another pointer event");
    var afterSweep = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    var sweepTargets = new List<long>();
    var sweep = new SeekThumbnailQueue(image => afterSweep.TrySetResult(image.TimestampMs))
    {
        DwellDelayMs = () => 85,
        Provider = (target, _, _) =>
        {
            sweepTargets.Add(target);
            return Task.FromResult<SeekThumbnail?>(first with { TimestampMs = target });
        }
    };
    sweep.Request(14000, 148467);
    sweep.Request(132000, 148467);
    sweep.Request(49142, 148467);
    Check(await afterSweep.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 49000 && sweepTargets.SequenceEqual(new long[] { 49000 }),
        "A reversing pointer within the dwell window opens only the final preview input");
    var durations = new List<long>();
    var durationQueue = new SeekThumbnailQueue(_ => { })
    {
        Provider = (target, duration, _) => { durations.Add(duration); return Task.FromResult<SeekThumbnail?>(first with { TimestampMs = target }); }
    };
    durationQueue.Request(1000, 12000);
    durationQueue.Request(1000, 14000);
    Check(durations.SequenceEqual(new long[] { 12000, 14000 }),
        "A duration change refreshes a visible thumbnail even when the time bucket stays identical");
}
using (var bailian = new BailianSubtitleService(database, new BailianMusicFixture()))
{
    var cues = new[] { new SubtitleCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Hallo"),
        new SubtitleCue(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), "Nacht") };
    var translated = await bailian.TranslateCuesAsync(cues, new AiSubtitleConfig("fixture-key", TargetLanguage: "Japanese"),
        null, CancellationToken.None);
    Check(translated[1].Start == cues[1].Start && translated[0].Text == "Hallo" && translated[0].TranslatedText == "こんにちは",
        "Bailian translation accepts a German source and Japanese target while preserving cue timestamps");
}
Check(HlsManifest.RecognizeResponse("https://audio.example.invalid/stream", "audio/mpeg") == "audio/mpeg",
    "The browser media classifier recognizes actual audio responses, including extensionless URLs");
Check(PlayUrlResolver.TryBuildParserRequest("https://parser.example.invalid/route?type=hls&url=#unused",
    "https://video.example.invalid/watch?v=1&b=2", out var parserRequest) &&
    parserRequest.Query == "?type=hls&url=https%3A%2F%2Fvideo.example.invalid%2Fwatch%3Fv%3D1%26b%3D2" &&
    parserRequest.Fragment.Length == 0, "Link resolution fills a configured URL parameter once and retains parser options");
var parserLatencyFixture = new ParserLatencyFixture();
using (var parserHttp = new SourceHttpClient(parserLatencyFixture))
{
    var resolver = new PlayUrlResolver(parserHttp);
    var started = Environment.TickCount64;
    var resolved = await resolver.ResolveAsync("https://original.example.invalid/watch", [
        new ParseSource { Type = 0, Url = "https://slow.example.invalid/parse" },
        new ParseSource { Type = 0, Url = "https://fast.example.invalid/parse" }
    ], new Dictionary<string, string> { ["Cookie"] = "fixture=secret", ["Authorization"] = "fixture-token" }, default);
    Check(resolved == "https://fast.example.invalid/video.mp4" && parserLatencyFixture.FastCalls == 1 &&
          parserLatencyFixture.SlowCalls == 1 && parserLatencyFixture.SlowCancelled &&
          !parserLatencyFixture.SawCrossOriginCredential && Environment.TickCount64 - started < 1800,
        "Hedged parser requests take the first valid result, cancel the slow source and isolate credentials");
}

var coalescingFixture = new CoalescingCmsFixture();
using (var coalescingHttp = new SourceHttpClient(coalescingFixture))
using (var coalescingRuntime = new SpiderRuntime(database))
{
    var coalescingRouter = new VodClientRouter(new CmsClient(coalescingHttp), new SpiderVodClient(coalescingRuntime), new NativeVodProviderRouter([]));
    var coalescingSite = new SourceSite { Key = "coalescing", Name = "合并请求", Type = 4, Api = "https://catalog.example.invalid/api" };
    using var firstCaller = new CancellationTokenSource();
    var first = coalescingRouter.SearchAsync(coalescingSite, "同一片名", 1, firstCaller.Token);
    await coalescingFixture.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var second = coalescingRouter.SearchAsync(coalescingSite, "同一片名", 1);
    await firstCaller.CancelAsync();
    await CheckThrows<OperationCanceledException>(async () => await first,
        "Cancelling one search waiter does not abandon another waiter's result");
    var shared = await second.WaitAsync(TimeSpan.FromSeconds(3));
    var cached = await coalescingRouter.SearchAsync(coalescingSite, "同一片名", 1);
    Check(shared.List.Single().Name == "合并结果" && !ReferenceEquals(shared, cached) &&
          coalescingFixture.Reads == 1 && !coalescingFixture.Cancelled,
        "Concurrent searches share one bounded read and return isolated fresh results");
    coalescingSite.Searchable = 0;
    Check((await coalescingRouter.SearchAsync(coalescingSite, "同一片名")).List.Count == 0 &&
        (await coalescingRouter.SearchAsync(coalescingSite, "新片名")).List.Count == 0 && coalescingFixture.Reads == 1,
        "A newly disabled search cannot read a cached match or dispatch another request");
    coalescingSite.Searchable = 1;
    cached.List[0].Name = "调用方修改";
    Check(shared.List[0].Name == "合并结果", "Cached search results cannot be mutated by downstream callers");
}

var baiduDriveFixture = new BaiduDriveApiFixture();
using (var baiduApi = new CloudHttpClient(baiduDriveFixture, allowAutoRedirect: true))
using (var baiduProvider = new BaiduCloudProvider(baiduApi, _ => Task.FromResult("BDUSS=owned-fixture"), database))
{
    var root = await baiduProvider.ListFolderAsync("0", "", 0);
    Check(root.Items.Count == 2 && root.Items[0].IsFolder && root.Items[1].Path == "/sample.mp4" && baiduDriveFixture.LastDirectory == "/" &&
          baiduDriveFixture.LastPage == "1",
        "Baidu normalizes a blank root to slash before requesting and parsing its authenticated directory");
    await baiduProvider.ListFolderAsync("0", " ", 1);
    Check(baiduDriveFixture.LastDirectory == "/", "A whitespace-only Baidu root never reaches the API as an invalid directory");
    await baiduProvider.ListFolderAsync("folder", "/剧集/斗破苍穹 年番", 2);
    Check(baiduDriveFixture.LastDirectory == "/剧集/斗破苍穹 年番" && baiduDriveFixture.LastPage == "2",
        "Baidu preserves the exact nested directory and requested page while escaping its API query");
    var savedFile = new CloudFile(CloudProviderKind.Baidu, "drive", "123", "", "sample.mp4", 100, DrivePath: "/sample.mp4");
    var playback = await baiduProvider.PlayAsync(savedFile, "原画");
    Check(playback.Url == "https://download.example.invalid/media.mp4" && playback.ContentType == "video/mp4" && !playback.Headers.ContainsKey("Cookie") &&
          baiduDriveFixture.SawBaiduCookie && baiduDriveFixture.TransferRequests == 0,
        "Personal Baidu playback resolves the selected file without transferring it or exposing account cookies to a foreign media host");
    await CheckThrows<NotSupportedException>(() => baiduProvider.PlayAsync(savedFile, "720P"),
        "Baidu rejects unsupported advertised qualities instead of claiming a successful transcode");
}

var baiduShareFixture = new BaiduShareOwnerFixture();
using (var baiduShareHttp = new CloudHttpClient(baiduShareFixture, allowAutoRedirect: true))
using (var baiduShares = new BaiduCloudProvider(baiduShareHttp, _ => Task.FromResult("BDUSS=owned-share-fixture"), database))
{
    var share = await baiduShares.GetShareAsync("https://pan.baidu.com/s/1owned-share?pwd=1234");
    Check(share.Files.Count == 1 && share.Files[0].FileId == "456" && share.Files[0].Passcode == "1234" &&
          baiduShareFixture.OwnerMatched && baiduShareFixture.ShareCookieRetained,
        "Baidu share directories use the explicit owner rather than the logged-in viewer and retain the verified share cookie");
    baiduShareFixture.ExplicitOwner = false;
    var legacyShare = await baiduShares.GetShareAsync("https://pan.baidu.com/s/1legacy-share?pwd=1234");
    Check(legacyShare.Files.Count == 1 && baiduShareFixture.OwnerMatched,
        "Older Baidu share pages without a dedicated owner field still use their sole uk");
}

using (var variations = new CmsVariationsFixture())
using (var cmsHttp = new SourceHttpClient(variations))
{
    var feedClient = new CmsClient(cmsHttp);
    var feed = new SourceSite { Key = "variant", Name = "测试", Type = 1, Api = "https://catalog.example.invalid/feed?keep=original%26next&a%63=old&PG=0&wd=first#section" };
    var page = await feedClient.SearchAsync(feed, "A & B", 2);
    Check(page.Page == 2 && page.PageCount == 3 && page.Categories.Single().Id == "6" && page.List.Single() is
            { Id: "41", Name: "示例", Year: "2026", Remarks: "8", Actor: "", Picture: "https://catalog.example.invalid/41.jpg" } &&
          page.Filters.GetProperty("6").GetArrayLength() == 0,
        "Wrapped CMS lists retain outer class, filters and page data, numeric metadata and null credits");
    Check(variations.Query == "?keep=original%26next&ac=videolist&wd=A%20%26%20B&pg=2",
        "CMS query parameters replace differently cased or escaped duplicates while preserving unrelated fields");
    var selected = await feedClient.GetDetailAsync(feed, "41");
    Check(selected.Id == "41" && selected.Name == "匹配" && variations.Detail == 1, "CMS matches the requested ID in multi-item detail lists");
    var alternate = await feedClient.GetDetailAsync(feed, "42");
    Check(alternate.Id == "42" && alternate.Name == "新版" && variations.Detail == 3,
        "CMS retries a mismatched list exactly once using the detail verb");
    await CheckThrows<InvalidDataException>(() => feedClient.GetDetailAsync(feed, "43"),
        "CMS does not open the first unrelated result when both detail verbs disagree");
    Check(CmsPayload.ReadJson("""{"code":500,"data":{"list":[{"vod_id":77}]}}""") == null &&
        CmsPayload.ReadJson("""{"success":false,"list":[]}""") == null && CmsPayload.ReadJson("""[{"id":12}]""") == null &&
        CmsPayload.ReadJson("""{"data":[{"vod_id":9,"vod_name":"样本"}]}""")?.List.Single().Id == "9",
        "Public and local CMS ingestion rejects error envelopes and unrelated arrays");
    var rss = CmsClient.ParseXml("""
        <rss xmlns="urn:fixture"><class><ty id="9">旅行</ty></class>
        <list page="3" pagesize="10" total="44">
        <video><id>24</id><name>海岛</name><tid>9</tid><type>旅行</type><dl>
        <dd flag="一">一集$one</dd><dd flag="失效"></dd><dd flag="二"><![CDATA[二集$two]]></dd></dl></video>
        </list></rss>
        """);
    Check(rss.Page == 3 && rss.PageCount == 5 && rss.Categories.Single().Name == "旅行" &&
          rss.List.Single() is { Id: "24", TypeId: "9", TypeName: "旅行", PlayFrom: "一$$$二", PlayUrl: "一集$one$$$二集$two" },
        "RSS feeds with namespaces, list attributes and empty lines preserve paging and named streams");
    var classic = CmsClient.ParseXml("<rss><page>2</page><list pagecount='7'><video><id>8</id><type name='旧分类'>3</type></video></list></rss>");
    Check(classic.Page == 2 && classic.PageCount == 7 && classic.List.Single() is { TypeId: "3", TypeName: "旧分类" },
        "Original XML pagination and type attributes remain supported");
}
var partialDetailFixture = new PartialDetailCmsFixture();
using (var detailHttp = new SourceHttpClient(partialDetailFixture))
using (var detailRuntime = new SpiderRuntime(database))
{
    var detailRouter = new VodClientRouter(new CmsClient(detailHttp), new SpiderVodClient(detailRuntime), new NativeVodProviderRouter([]));
    var detailSite = new SourceSite { Key = "partial-detail", Name = "详情源", Type = 4, Api = "https://partial-detail.example.invalid/api" };
    var cards = await detailRouter.SearchAsync(detailSite, "同一条目");
    var card = cards.List.Single(item => item.Id == "known");
    var detail = await detailRouter.GetDetailAsync(detailSite, card.Id);
    Check(detail.Id == "known" && detail.Name == "列表标题" && detail.Picture == "https://images.example.invalid/known.jpg" &&
          detail.Remarks == "列表备注" && detail.SiteKey == detailSite.Key && detail.SiteName == detailSite.Name,
        "An incomplete real detail response retains its requested identity and exact-source catalog metadata");
    Check(detail.Year == "2024" && detail.Actor == "详情演员" && detail.PlayFrom == "详情线路" && detail.PlayUrl == "第1集$https://media.example.invalid/fresh.mp4" &&
          partialDetailFixture.SearchReads == 1 && partialDetailFixture.DetailReads == 1,
        "Catalog completion preserves authoritative detail fields and episode rows without extra requests");
    Check(card.Id == "known" && card.Name == "列表标题" && card.Year == "2023" && card.PlayFrom == "旧线路" &&
          card.PlayUrl.Contains("old.mp4", StringComparison.Ordinal) && !ReferenceEquals(card, detail),
        "Detail completion does not mutate cached catalog cards or replace their source response");
    var isolatedSite = new SourceSite { Key = detailSite.Key, Name = "另一仓库同键源", Type = 4, Api = detailSite.Api };
    var isolated = await detailRouter.GetDetailAsync(isolatedSite, "known");
    Check(isolated.Id == "known" && isolated.Name.Length == 0 && isolated.Picture.Length == 0,
        "Matching keys and IDs on another source instance cannot borrow catalog metadata");
    var noLines = await detailRouter.GetDetailAsync(detailSite, "no-lines");
    Check(noLines.Name == "无线路条目" && noLines.PlayUrl.Length == 0 && noLines.PlayFrom.Length == 0 && noLines.CloudProvider is null,
        "A fresh detail with no playable lines cannot inherit stale playback or cloud routing from a card");
    var otherId = VodClientRouter.CompleteDetail(detailSite, "known", new VodItem { Id = "different" }, card);
    var otherSource = VodClientRouter.CompleteDetail(detailSite, "known", new VodItem { SiteKey = "another" }, card);
    var foreignCard = card.Copy(); foreignCard.SiteKey = "another";
    var foreign = VodClientRouter.CompleteDetail(detailSite, "known", new VodItem(), foreignCard);
    Check(otherId.Id == "different" && otherId.Name.Length == 0 && otherSource.Name.Length == 0 && foreign.Name.Length == 0,
        "Mismatched detail IDs and foreign source cards cannot acquire another title or cover");
    var authoritative = VodClientRouter.CompleteDetail(detailSite, "known", new VodItem { Id = "known", Name = "新详情标题", Picture = "https://images.example.invalid/new.jpg", Remarks = "新备注" }, card);
    Check(authoritative.Name == "新详情标题" && authoritative.Picture.EndsWith("/new.jpg", StringComparison.Ordinal) && authoritative.Remarks == "新备注",
        "Nonempty current detail metadata wins over older catalog values");
    var enrichedCard = card.Copy(); enrichedCard.Content = "External metadata description"; enrichedCard.DoubanPicture = "https://external.example.invalid/cover.jpg";
    enrichedCard.CloudProvider = "cloud-fixture";
    var metadataOnly = VodClientRouter.CompleteDetail(detailSite, "known", new VodItem(), enrichedCard);
    Check(metadataOnly.Name == card.Name && metadataOnly.Content.Length == 0 && metadataOnly.DoubanPicture is null && metadataOnly.CloudProvider is null &&
          metadataOnly.PlayUrl.Length == 0 && metadataOnly.PlayFrom.Length == 0,
        "Completing source metadata cannot copy external enrichment, old episodes or cloud credentials");
    var emptyCard = card.Copy(); emptyCard.Id = "";
    Check(VodClientRouter.CompleteDetail(detailSite, "", new VodItem(), emptyCard).Name.Length == 0,
        "Empty IDs never establish identity for metadata reuse");
}

var panFixture = new PanProtocolFixture(sampleMagnet);
using (var panHttp = new SourceHttpClient(panFixture))
using (var panDns = new DnsResolverService(database))
using (var drives = new CloudDriveService(database, panDns))
{
    var adapter = new PanSouVodProvider(panHttp, drives);
    var pan = new SourceSite { Key = "pan", Name = "测试盘搜", Type = 3, Api = "csp_S_zpsGuard", Ext = JsonSerializer.SerializeToElement(new
    {
        siteUrl = "https://unavailable-search.example.invalid/", siteUrls = new[] { "https://mirror-search.example.invalid/" }, includeMagnet = true
    }) };
    var found = await adapter.SearchAsync(pan, "示例影片", 1, CancellationToken.None);
    var magnetDetail = await adapter.GetDetailAsync(pan, found.List.Single().Id);
    var magnetPlay = await adapter.ResolvePlayAsync(pan, "磁力资源", PlaybackParsing.ParseLines(magnetDetail).Single().Episodes.Single().Url, default);
    Check(found.List.Single().Name == "示例影片" && magnetPlay.Url == sampleMagnet && panFixture.DeniedRequests == 1 && panFixture.MirrorRequests == 1,
        "PanSou uses a configured mirror after an ordinary 403 and passes its magnet result to the standard player");
}

var magnetPayload = JsonSerializer.SerializeToElement(new { magnet = sampleMagnet, parse = 1, jx = 1, header = new { Authorization = "discard" } });
var directMagnet = SpiderVodClient.ReadPlayResult(magnetPayload);
Check(directMagnet.Url == sampleMagnet && directMagnet.Parse == 0 && directMagnet.Headers.Count == 0 &&
      PlayUrlResolver.IsDirectMediaUrl(sampleMagnet) && !PlayUrlResolver.IsDirectMediaUrl("magnet:?dn=invalid"),
    "The generic playback contract accepts valid magnets and skips web parsing and private headers");
var requested = new Uri("https://search-fixture.example.invalid/search?q=episode");
var blocked = new HttpExchangeResult(new HttpPayload("permission denied"u8.ToArray(), "text/plain", requested), HttpStatusCode.Forbidden, [], false);
var challenged = blocked with { StatusCode = HttpStatusCode.OK, HasCloudflareChallenge = true };
var verified = blocked with { StatusCode = HttpStatusCode.OK, Payload = new HttpPayload("[]"u8.ToArray(), "application/json", requested) };
Check(!NativeSiteToolkit.IsBrowserChallenge(blocked, "permission denied") && !NativeSiteToolkit.IsVerifiedResponse(requested, blocked) &&
      !NativeSiteToolkit.IsVerifiedResponse(requested, challenged) && NativeSiteToolkit.IsVerifiedResponse(requested, verified) &&
      !NativeSiteToolkit.IsVerifiedResponse(new Uri("https://not-the-search-origin.example.invalid/"), verified),
    "Search treats ordinary 403 as a failure, and dialog accepts only a successful same-origin probe without a challenge");
Check(TV.Controls.SiteVerificationDialog.CookieCollectionUri(requested).AbsoluteUri == "https://search-fixture.example.invalid/" &&
      TV.Controls.SiteVerificationDialog.ParseUserAgentScriptResult("\"Mozilla/5.0 VerifiedBrowser\"", string.Empty) == "Mozilla/5.0 VerifiedBrowser" &&
      TV.Controls.SiteVerificationDialog.ParseUserAgentScriptResult("not-json", "Fallback/1.0") == "Fallback/1.0" &&
      TV.Controls.SiteVerificationDialog.IsImageCaptchaResponse("<img src='include/vdimgck.php'>"),
    "Verification dialog reads the real browser UA, collects same-origin root cookies, and recognizes persistent CAPTCHA pages");
Check(SiteSessionStore.MergeCookies("clearance=old; theme=dark", ["clearance=deleted; Max-Age=0"]) == "theme=dark" &&
      SiteSessionStore.MergeCookies("clearance=old", ["clearance=; Path=/"]) == string.Empty,
    "Verification cookie merging removes deleted and expired credentials instead of resurrecting stale sessions");
using (var empty360Handler = new StaticTextFixture("{\"data\":[]}"))
using (var empty360Http = new SourceHttpClient(empty360Handler))
{
    var empty360Provider = new UniversalProtocolVodProvider(empty360Http);
    var empty360 = await empty360Provider.SearchAsync(new SourceSite { Type = 3, Api = "csp_SP360", Key = "360", Name = "三六零" },
        "无结果影片", 1, CancellationToken.None);
    Check(empty360.List.Count == 0 && empty360.PageCount == 1,
        "360Kan empty array search responses return an empty result instead of an Object/Array JSON exception");
}
var loadingHome = new CmsResponse { List = [new VodItem { Name = "提示", Remarks = "爬虫正在加载，请稍后刷新" }] };
var normalHome = new CmsResponse { List = [new VodItem { Name = "三体", Id = "1" }] };
var mixedHome = new CmsResponse { List = [..loadingHome.List, ..normalHome.List] };
Check(TV.ViewModels.VodViewModel.NormalizeHomeResponse(loadingHome) is null &&
      ReferenceEquals(TV.ViewModels.VodViewModel.NormalizeHomeResponse(normalHome), normalHome) &&
      TV.ViewModels.VodViewModel.NormalizeHomeResponse(mixedHome)?.List.Single().Name == "三体",
    "Transient spider-loading placeholders are never displayed or cached while real and mixed home results remain intact");
{
    var sessionUri = new Uri("https://verified-session-fixture.example.invalid/search?q=episode");
    var failedSessionUri = new Uri("https://failed-session-fixture.example.invalid/search");
    var failedSessions = new SiteSessionStore(database);
    using var cancelledSave = new CancellationTokenSource();
    cancelledSave.Cancel();
    await CheckThrows<OperationCanceledException>(
        () => failedSessions.SaveAsync(failedSessionUri, "clearance=must-not-commit", "VerifiedBrowser/1.0", token: cancelledSave.Token),
        "Verification session persistence failures propagate instead of reporting false success");
    Check(failedSessions.TryGetCached(failedSessionUri) is null && await new SiteSessionStore(database).GetAsync(failedSessionUri) is null,
        "Failed verification persistence does not populate either the live cache or the database");
    var savedSessions = new SiteSessionStore(database);
    await savedSessions.SaveAsync(sessionUri, "clearance=verified", "VerifiedBrowser/1.0", TimeSpan.FromMinutes(10));
    var reloadedSessions = new SiteSessionStore(database);
    using var sessionHandler = new SiteSessionCaptureFixture();
    using var sessionHttp = new SourceHttpClient(sessionHandler, reloadedSessions);
    await sessionHttp.GetStringAsync(sessionUri.AbsoluteUri);
    await sessionHttp.GetStringAsync("https://unrelated-session-fixture.example.invalid/search");
    Check(sessionHandler.Requests.Count == 2 &&
          sessionHandler.Requests[0].Cookie == "clearance=verified" &&
          sessionHandler.Requests[0].UserAgent == "VerifiedBrowser/1.0" &&
          sessionHandler.Requests[1].Cookie is null,
        "Persisted verification sessions survive store reload, attach to the exact origin, and never leak cross-origin");
    await reloadedSessions.ClearAsync(sessionUri);
}

var localArtFolder = Directory.CreateDirectory(Path.Combine(args[0], "本地片库")).FullName;
var localMovie = Path.Combine(localArtFolder, "航行 2020.mp4");
await File.WriteAllBytesAsync(localMovie, [1, 2, 3]);
await File.WriteAllTextAsync(Path.ChangeExtension(localMovie, ".nfo"), "<movie><title>航行</title><year>2020</year><plot>本地资料</plot></movie>");
var onePixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/2ZsAAAAASUVORK5CYII=");
await File.WriteAllBytesAsync(Path.ChangeExtension(localMovie, ".png"), onePixel);
var localDescription = LocalMediaArtwork.ReadLocal(localMovie, null, default);
Check(localDescription.Title == "航行" && localDescription.Year == "2020" && localDescription.Summary == "本地资料" &&
      new Uri(localDescription.Picture) is { Scheme: "tv-artwork", AbsolutePath.Length: 65 } &&
      File.Exists(LocalMediaArtwork.ImagePath(new Uri(localDescription.Picture).AbsolutePath[1..])) &&
      DoubanService.IsExactLocalTitle("星际·旅行", "2020", "星际旅行", 2020) &&
      !DoubanService.IsExactLocalTitle("星际旅行", "2021", "星际旅行", 2020) &&
      !DoubanService.IsExactLocalTitle("星际旅行2", "2020", "星际旅行", 2020),
    "Local artwork and detail use the exact sidecars, and online matching rejects a wrong year or sequel");
var historyA = new PlaybackRequest { SiteKey = "library", VodId = "alpha", Title = "Alpha" };
var historyB = new PlaybackRequest { SiteKey = "library", VodId = "bravo", Title = "Bravo" };
var historyC = new PlaybackRequest { SiteKey = "library", VodId = "charlie", Title = "Charlie" };
await database.SaveHistoryAsync(historyA, 100, 400);
await database.SaveHistoryAsync(historyB, 100, 400);
await database.SaveHistoryAsync(historyC, 100, 400);
await database.DeleteHistoryAsync([DatabaseService.GetRequestId(historyA), DatabaseService.GetRequestId(historyB)]);
Check(await database.GetHistoryEntryAsync(DatabaseService.GetRequestId(historyA)) is null &&
      await database.GetHistoryEntryAsync(DatabaseService.GetRequestId(historyB)) is null &&
      (await database.GetHistoryEntryAsync(DatabaseService.GetRequestId(historyC)))?.ReadRequest()?.VodId == "charlie",
    "Bulk history deletion preserves every unselected record and its playback identity");
var historyWrites = new List<PlaybackHistorySave>();
var firstHistoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseFirstHistory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var historyWriter = new PlaybackHistoryWriter(async (save, _) =>
{
    historyWrites.Add(save);
    if (historyWrites.Count == 1)
    {
        firstHistoryStarted.SetResult();
        await releaseFirstHistory.Task;
    }
});
var historyEpisode = new PlaybackRequest
{
    Kind = PlaybackKind.Vod, SiteKey = "library", VodId = "ordered", Title = "连续剧集",
    Lines = [new PlaybackLine { Name = "一线", Episodes = [new Episode { Name = "第一集" }, new Episode { Name = "第二集" }] }]
};
historyWriter.Queue(historyEpisode, 1000, 60_000, 1);
await firstHistoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
var nextHistoryEpisode = historyEpisode.Copy();
nextHistoryEpisode.EpisodeIndex = 1;
historyWriter.Queue(nextHistoryEpisode, 8000, 60_000, 2);
historyWriter.Queue(historyEpisode, 2000, 60_000, 1);
releaseFirstHistory.SetResult();
await historyWriter.FlushAsync(default);
Check(historyWrites.Count == 2 && historyWrites[^1].Request.EpisodeIndex == 1 && historyWrites[^1].PositionMs == 8000,
    "History writes drain in order and a stale generation cannot replace the latest episode");
var historyBadge = new HistoryEntry { RequestJson = JsonSerializer.Serialize(nextHistoryEpisode, JsonUtil.Options) };
{
    var batch = new EpisodeCollection();
    var notices = 0;
    batch.CollectionChanged += (_, _) => notices++;
    var longSeries = Enumerable.Range(1, 2000).Select(i => new Episode { Name = i.ToString() }).ToArray();
    batch.Replace(longSeries);
    batch.Replace(longSeries);
    Check(notices == 1 && batch.Count == 2000 && ReferenceEquals(batch[^1], longSeries[^1]),
        "Episode selection publishes 2000 episodes in one reset and skips an unchanged refresh");
    batch.Replace([longSeries[4]]);
    Check(notices == 2 && batch.Count == 1 && ReferenceEquals(batch[0], longSeries[4]),
        "Filtered episodes preserve original identity and order");
    _ = historyBadge.WatchedEpisodeLabel;
    var firstResume = historyBadge.CreateResumeRequest()!;
    firstResume.Lines.Clear();
    Check(historyBadge.CreateResumeRequest()!.Lines.Count == 1,
        "History badge request reuse never shares mutable playback lines between opens");
}
Check(historyBadge.WatchedEpisodeLabel == "看到 第二集" &&
      new HistoryEntry { RequestJson = "not-json" }.WatchedEpisodeLabel.Length == 0,
    "History posters derive the watched episode and tolerate malformed legacy JSON");
var series = new PlaybackRequest
{
    SiteKey = "library", VodId = "episode-progress", Title = "分集进度样例",
    Lines = [
        new PlaybackLine { Name = "一线", Episodes = Enumerable.Range(1, 34)
            .Select(n => new Episode { Name = $"第{n}集", Url = $"https://example.invalid/a/{n}.mp4" }).ToList() },
        new PlaybackLine { Name = "二线", Episodes = [
            new Episode { Name = "EP02", Url = "https://example.invalid/b/2.mp4" },
            new Episode { Name = "第一集", Url = "https://example.invalid/b/1.mp4" },
            new Episode { Name = "S02E01", Url = "https://example.invalid/b/s2e1.mp4" }] }
    ]
};
await database.SaveHistoryAsync(series, 59_000, 60_000);
var seriesId = DatabaseService.GetRequestId(series);
var originalEpisode = (await database.GetHistoryEntryAsync(seriesId))!.CreateResumeRequest();
Check(originalEpisode is { StartPositionMs: 59000, PreserveRequestedPosition: true } &&
      HistoryEntry.ResumePosition(60_000, 60_000) == 59_000,
    "Opening a near-complete or completed recording explicitly preserves its position on the playable timeline");
series.EpisodeIndex = 1;
await database.SaveHistoryAsync(series, 12_500, 60_000);
var alternateLine = series.Copy();
alternateLine.LineIndex = 1;
alternateLine.EpisodeIndex = 1;
Check(await database.GetEpisodeProgressAsync(alternateLine, default) is { PositionMs: 59000 } &&
      await database.GetEpisodeProgressAsync(series, default) is { PositionMs: 12500 },
    "Previous episodes retain separate checkpoints across alternate line labels and reordered episode lists");
alternateLine.EpisodeIndex = 2;
await database.SaveHistoryAsync(alternateLine, 15_250, 60_000);
Check(await database.GetEpisodeProgressAsync(alternateLine, default) is { PositionMs: 15250 } &&
      WatchedEpisode.GetKey(alternateLine) == "episode:2:1", "Seasons with the same episode number retain separate checkpoints");
for (var episode = 2; episode < 31; episode++)
{
    series.EpisodeIndex = episode;
    await database.SaveHistoryAsync(series, (episode + 1) * 1000, 60_000);
}
var recentSeries = (await database.GetHistoryEntryAsync(seriesId))!;
var recentEpisodes = await database.GetWatchedEpisodesAsync(recentSeries);
Check(recentEpisodes.Count == 30 && recentEpisodes[0].Name == "第31集" &&
      !recentEpisodes.Any(episode => episode.Key is "episode:1:1" or "episode:1:2") &&
      recentEpisodes.Any(episode => episode.Key == "episode:2:1"),
    "A series retains exactly the 30 most recently watched episodes");
var episodeBackup = Path.Combine(args[0], "episode-history-backup.json");
await database.ExportUserDataBackupAsync(episodeBackup);
await database.DeleteHistoryAsync(seriesId);
Check(await database.GetEpisodeProgressAsync(alternateLine, default) is null, "Deleting the series also deletes its per-episode checkpoints");
await database.ImportUserDataBackupAsync(episodeBackup);
Check((await database.GetWatchedEpisodesAsync((await database.GetHistoryEntryAsync(seriesId))!)).Count == 30 &&
      await database.GetEpisodeProgressAsync(alternateLine, default) is { PositionMs: 15250 },
    "Portable backup and restore preserve the separately recorded episodes and their retained positions");

const string markedHls = """
    #EXTM3U
    #EXT-X-TARGETDURATION:6
    #EXTINF:5,
    content-a.ts
    #EXT-X-DISCONTINUITY
    #EXT-X-CUE-OUT:6
    #EXTINF:6,
    insert.ts
    #EXT-X-CUE-IN
    #EXT-X-DISCONTINUITY
    #EXTINF:5,
    content-b.ts
    #EXT-X-ENDLIST
    """;
var cleanPlaylist = HlsPlaylistCleaner.Clean(markedHls);
Check(cleanPlaylist.Contains("content-a.ts", StringComparison.Ordinal) && cleanPlaylist.Contains("content-b.ts", StringComparison.Ordinal) &&
      !cleanPlaylist.Contains("insert.ts", StringComparison.Ordinal) &&
      cleanPlaylist.Split('\n').Count(line => line == "#EXT-X-DISCONTINUITY") == 1,
    "M3U8 cleaning removes only a balanced explicit interlude and keeps one discontinuity");
const string fragmentedHls = """
    #EXTM3U
    #EXT-X-VERSION:7
    #EXT-X-MEDIA-SEQUENCE:20
    #EXT-X-TARGETDURATION:6
    #EXT-X-CUE-OUT:6
    #EXT-X-MAP:URI="ad-init.mp4"
    #EXT-X-CUE-OUT-CONT:ElapsedTime=0,Duration=6
    #EXT-X-GAP
    #EXTINF:6,
    ad.m4s
    #EXT-X-CUE-IN
    #EXT-X-MAP:URI="program-init.mp4"
    #EXTINF:5,
    program.m4s
    #EXT-X-ENDLIST
    """;
var fragmented = HlsPlaylistCleaner.Analyze(fragmentedHls);
Check(fragmented.Report is { Breaks: 1, RemovedSegments: 1, RemovedSeconds: 6 } &&
      fragmented.Playlist.Contains("#EXT-X-MEDIA-SEQUENCE:21", StringComparison.Ordinal) &&
      fragmented.Playlist.Contains("program-init.mp4", StringComparison.Ordinal) &&
      !fragmented.Playlist.Contains("ad-init.mp4", StringComparison.Ordinal) &&
      !fragmented.Playlist.Contains("CUE-OUT-CONT", StringComparison.Ordinal) &&
      !fragmented.Playlist.Contains("#EXT-X-GAP", StringComparison.Ordinal),
    "M3U8 removes a complete pre-roll and carries the correct fMP4 map and media sequence");
const string timedHls = """
    #EXTM3U
    #EXT-X-TARGETDURATION:6
    #EXT-X-PROGRAM-DATE-TIME:2026-12-02T00:00:00Z
    #EXT-X-DATERANGE:ID="chapter",CLASS="chapter",START-DATE="2026-12-02T00:00:00Z"
    #EXT-X-DATERANGE:ID="splice",START-DATE="2026-12-02T00:00:05Z",SCTE35-OUT=0xFC01
    #EXT-X-DATERANGE:ID="schedule",CLASS="com.apple.hls.interstitial",START-DATE="2026-12-02T00:00:02Z",X-ASSET-URI="insert.m3u8"
    #EXTINF:5,
    before.ts
    #EXTINF:6,
    splice.ts
    #EXT-X-DATERANGE:ID="splice",START-DATE="2026-12-02T00:00:05Z",END-DATE="2026-12-02T00:00:11Z",SCTE35-IN=0xFC02
    #EXTINF:5,
    after.ts
    #EXT-X-ENDLIST
    """;
var timed = HlsPlaylistCleaner.Analyze(timedHls);
Check(timed.Report is { Breaks: 2, RemovedSegments: 1, RemovedSeconds: 6 } &&
      timed.Playlist.Contains("ID=\"chapter\"", StringComparison.Ordinal) &&
      timed.Playlist.Contains("#EXT-X-PROGRAM-DATE-TIME:2026-12-02T00:00:11", StringComparison.Ordinal) &&
      !timed.Playlist.Contains("splice.ts", StringComparison.Ordinal) && !timed.Playlist.Contains("insert.m3u8", StringComparison.Ordinal),
    "M3U8 handles aligned SCTE ranges and external interstitials while retaining chapter metadata and wall time");
var ambiguous = HlsPlaylistCleaner.Analyze(timedHls.Replace("00:00:05Z", "00:00:05.400Z"));
Check(ambiguous.Report is { Breaks: 1, RemovedSegments: 0 } && ambiguous.Playlist.Contains("splice.ts", StringComparison.Ordinal),
    "A SCTE range overlapping a partial segment leaves the original media segments intact");
foreach (var protectedPlaylist in new[]
{
    markedHls.Replace("#EXT-X-ENDLIST", ""), markedHls.Replace("#EXT-X-CUE-IN", ""),
    markedHls.Replace("content-a.ts", "#EXT-X-BYTERANGE:1024@0\ncontent-a.ts"),
    markedHls.Replace("#EXT-X-TARGETDURATION:6", "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"")
}) Check(HlsPlaylistCleaner.Clean(protectedPlaylist) == protectedPlaylist,
    "M3U8 cleaning preserves live, unbalanced, byte-range and encrypted manifests");
Check(HlsPlaylistCleaner.Clean(markedHls.Replace("#EXT-X-TARGETDURATION:6",
    "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"full\",URI=\"track.m3u8\""))?.Contains("insert.ts", StringComparison.Ordinal) == true &&
    HlsPlaylistCleaner.Analyze(markedHls.Replace("insert.ts", "#EXT-X-PART:DURATION=0.5,URI=\"part.ts\"\ninsert.ts")).Report is null,
    "Low latency and independently timed rendition playlists retain their media segments");
var cleanProxy = true;
using (var hlsProxy = new CloudMediaProxy(cleanHls: () => cleanProxy))
using (var hlsHttp = new HttpClient())
{
    var hlsUrl = hlsProxy.Register(new CloudPlayResult("https://media.example.invalid/index.m3u8", new Dictionary<string, string>()),
        null, 1, 1, markedHls);
    using (var head = new HttpRequestMessage(HttpMethod.Head, hlsUrl))
    using (var reply = await hlsHttp.SendAsync(head))
        Check(reply.IsSuccessStatusCode && hlsProxy.GetCleanupReport(hlsUrl) is null,
            "A HEAD request does not claim that cleaned media was played");
    var cleanedResponse = await hlsHttp.GetStringAsync(hlsUrl);
    Check(hlsProxy.GetCleanupReport(hlsUrl) is { Breaks: 1, RemovedSegments: 1, RemovedSeconds: 6 },
        "A served cleaned media playlist exposes actual filtering statistics to the player");
    cleanProxy = false;
    var originalResponse = await hlsHttp.GetStringAsync(hlsUrl);
    Check(cleanedResponse.Split('\n').Count(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal)) == 2 &&
        originalResponse.Split('\n').Count(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal)) == 3,
        "The live proxy honours the cleanup setting across the same registered M3U8 URL");
    var unfilteredUrl = hlsProxy.Register(new CloudPlayResult("https://media.example.invalid/index.m3u8", new Dictionary<string, string>()),
        null, 1, 1, markedHls);
    _ = await hlsHttp.GetStringAsync(unfilteredUrl);
    Check(hlsProxy.GetCleanupReport(unfilteredUrl) is null, "Disabled filtering leaves the playback notice empty");
}
using (var childSource = new SegmentFixture(markedHls))
using (var masterProxy = new CloudMediaProxy())
using (var hlsHttp = new HttpClient())
{
    const string masterOnly = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1500000\nchild.m3u8\n";
    var masterAddress = masterProxy.Register(new CloudPlayResult(childSource.BaseUrl + "master.m3u8", new Dictionary<string, string>()),
        null, 1, 1, masterOnly);
    var masterBody = await hlsHttp.GetStringAsync(masterAddress);
    Check(masterProxy.GetCleanupReport(masterAddress) is null, "Loading a master alone does not produce a filtering notice");
    var childAddress = masterBody.Split('\n').Single(line => line.StartsWith("http", StringComparison.Ordinal));
    var childBody = await hlsHttp.GetStringAsync(childAddress);
    Check(masterProxy.GetCleanupReport(masterAddress) is { Breaks: 1 } &&
        childBody.Split('\n').Count(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal)) == 2,
        "A cleaned media child reports filtering to the root playback session");

    var splitAddress = masterProxy.Register(new CloudPlayResult(childSource.BaseUrl + "split.m3u8", new Dictionary<string, string>()),
        null, 1, 1, masterOnly.Replace("#EXTM3U", "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"main\",URI=\"audio.m3u8\""));
    var split = await hlsHttp.GetStringAsync(splitAddress);
    var splitChild = split.Split('\n').Single(line => line.StartsWith("http", StringComparison.Ordinal));
    var originalChild = await hlsHttp.GetStringAsync(splitChild);
    Check(masterProxy.GetCleanupReport(splitAddress) is null &&
        originalChild.Split('\n').Count(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal)) == 3,
        "A master with independent renditions protects the timeline of its media children");
}

using (var segmentServer = new SegmentFixture())
using (var liveProxy = new CloudMediaProxy())
using (var liveHttp = new HttpClient())
{
    var goneSource = new CloudPlayResult(segmentServer.BaseUrl + "gone.m3u8", new Dictionary<string, string>());
    var gone = liveProxy.Register(goneSource, null, 1, 1);
    var unrelated = liveProxy.Register(goneSource, null, 1, 1);
    using (var request = new HttpRequestMessage(HttpMethod.Head, gone))
    using (var response = await liveHttp.SendAsync(request))
        Check((int)response.StatusCode == 410 && liveProxy.GetOpeningFailure(gone) == 0,
            "A failed HEAD is not an opening decision");
    using (var request = new HttpRequestMessage(HttpMethod.Get, gone))
    {
        request.Headers.TryAddWithoutValidation("User-Agent", SeekThumbnailService.PreviewUserAgent);
        using var response = await liveHttp.SendAsync(request);
        Check((int)response.StatusCode == 410 && liveProxy.GetOpeningFailure(gone) == 0,
            "Preview failure never switches playback lines");
    }
    using (var response = await liveHttp.GetAsync(gone))
        Check((int)response.StatusCode == 410 && liveProxy.GetOpeningFailure(gone) == 410 &&
            liveProxy.GetOpeningFailure(unrelated) == 0 && liveProxy.GetOpeningFailure(goneSource.Url) == 0,
            "A definitive opening error belongs to just the matching proxy session");
    var expiredLive = liveProxy.Register(goneSource, null, 1, 1, isLive: true);
    using (var response = await liveHttp.GetAsync(expiredLive))
        Check((int)response.StatusCode == 410 && liveProxy.GetOpeningFailure(expiredLive) == 0,
            "Do not shortcut live reconnection on a transient empty window");
    liveProxy.ReleaseAddress(gone);
    Check(liveProxy.GetOpeningFailure(gone) == 0, "Releasing a media address erases its opening error");
    var radio = liveProxy.Register(new CloudPlayResult(segmentServer.BaseUrl + "radio.mp3",
        new Dictionary<string, string>(), "audio/mpeg"), null, 1, 1, isLive: true);
    using (var request = new HttpRequestMessage(HttpMethod.Get, radio))
    {
        request.Headers.Range = new RangeHeaderValue(0, null);
        using var response = await liveHttp.SendAsync(request);
        Check(response.StatusCode == HttpStatusCode.OK && response.Headers.AcceptRanges.Contains("none") &&
            (await response.Content.ReadAsByteArrayAsync()).Length == 1024,
            "Continuous live radio is sequential on both sides of the proxy even when the player sends bytes=0-");
    }
    var liveManifest = "#EXTM3U\n#EXT-X-TARGETDURATION:2\n" + string.Concat(Enumerable.Range(0, 5)
        .Select(index => $"#EXTINF:2,\n{segmentServer.BaseUrl}segment/{index}.ts\n"));
    var liveAddress = liveProxy.Register(new CloudPlayResult(segmentServer.BaseUrl + "live.m3u8", new Dictionary<string, string>()),
        null, 1, 1, liveManifest, isLive: true);
    var rewritten = await liveHttp.GetStringAsync(liveAddress);
    var segments = rewritten.Split('\n').Where(line => line.StartsWith("http", StringComparison.Ordinal)).ToArray();
    Check(segments.Length == 5 && (await liveHttp.GetByteArrayAsync(segments[0])).Length > 0,
        "Live HLS exposes the current sliding playlist and starts the requested edge segment");
    using (var prefetchDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while ((segmentServer.Count(1) == 0 || segmentServer.Count(2) == 0) && !prefetchDeadline.IsCancellationRequested)
            await Task.Delay(25);
    await Task.Delay(250);
    Check(segmentServer.Count(1) == 1 && segmentServer.Count(2) == 1 && segmentServer.Count(3) == 0 && segmentServer.Count(4) == 0,
        "Live prefetch stays within two forward segments instead of accumulating a VOD-length buffer");
    var beforeCachedRead = segmentServer.Count(1);
    Check((await liveHttp.GetByteArrayAsync(segments[1])).Length > 0 && segmentServer.Count(1) == beforeCachedRead,
        "A prefetched live segment is served without a duplicate upstream request");
    liveProxy.ReleaseAddress(liveAddress);
    await Task.Delay(250);
    Check(segmentServer.Count(4) == 0, "Releasing live playback cancels lookahead before stale segments accumulate");

    var vodAddress = liveProxy.Register(new CloudPlayResult(segmentServer.BaseUrl + "vod.m3u8", new Dictionary<string, string>()),
        null, 1, 1, liveManifest + "#EXT-X-ENDLIST\n");
    var vodSegments = (await liveHttp.GetStringAsync(vodAddress)).Split('\n')
        .Where(line => line.StartsWith("http", StringComparison.Ordinal)).ToArray();
    _ = await liveHttp.GetByteArrayAsync(vodSegments[0]);
    using (var prefetchDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while (segmentServer.Count(4) == 0 && !prefetchDeadline.IsCancellationRequested) await Task.Delay(25);
    Check(segmentServer.Count(4) == 1, "VOD and outgoing-cast proxy playback retain the longer forward prefetch window");
    liveProxy.ReleaseAddress(vodAddress);
}

// --- v2.1.2 Stage 2 Proxy Weak-Network Resilience: Mid-Segment Range Resume, Cold-Start Seg 0 Prewarm, Mid-Video Prewarm & BlockCache Telemetry ---
// Prime two video blocks (three for known high rates with enough lanes) and
// one audio block. No lookahead while disabled or released.
using (var origin = new WeakNetworkFixture())
{
    var enabled = false;
    using var proxy = new CloudMediaProxy(smartPrefetch: () => enabled);
    using var decoder = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
    string Register(string path, string type = "video/mp4", bool live = false, bool bounded = true) =>
        proxy.Register(new CloudPlayResult(origin.BaseUrl + path, new Dictionary<string, string>(), type,
            Path.GetExtension(path)) { UseBoundedRanges = bounded }, null, 2, 1, isLive: live);
    var video = Register("split-video.mp4");
    var audio = new Uri(Register("split-audio.m4a", "audio/mp4"));
    PlaybackRequest ResumeRequest(string url, Uri track, PlaybackKind kind = PlaybackKind.Vod, long duration = 60_000) =>
        new() { Kind = kind, Url = url, AudioTracks = [track], KnownDurationMs = duration, StartPositionMs = 12_000 };
    Check(PlayerService.NetworkCacheFor(ResumeRequest(video, audio), true, 3600, true) == 3600 &&
          PlayerService.NetworkCacheFor(ResumeRequest(video, audio), true, 8000, true) == 8000 &&
          PlayerService.NetworkCacheFor(ResumeRequest(video, audio, duration: 0), true, 3600, true) == 6000,
          "A local split recovery reuses the normal packet budget without overriding a larger user reserve");
    var coldVideo = ResumeRequest(video,audio);
    Check(PlayerService.SplitPrefetchKiB(coldVideo) == 768, "Same-session split resume stays inside the header");
    coldVideo.StartPositionMs = 0;
    coldVideo.CurrentStreamBandwidthBps = 19_999_999;
    Check(PlayerService.SplitPrefetchKiB(coldVideo) is null, "Regular split videos keep the default input cache");
    coldVideo.CurrentStreamBandwidthBps++;
    Check(PlayerService.SplitPrefetchKiB(coldVideo) == 2048, "Cold high-rate split MP4 reads one local video block ahead");
    Check(!PlayerService.PreferSplitClock(coldVideo), "Independent soundtracks retain their original clock");
    coldVideo.BiliAudioChoices = ["192","128"];
    Check(PlayerService.NetworkCacheFor(coldVideo,true,3600,false) == 1350 &&
          PlayerService.NetworkCacheFor(coldVideo,true,12000,true) == 1350 &&
          PlayerService.NetworkCacheFor(coldVideo,false,8000,true) == 8000,
          "Keep the bounded split audio packet queue below the two-second endpoint without capping remote requests");
    Check(PlayerService.PreferSplitClock(coldVideo) &&
          PlayerService.DecoderThreads(coldVideo,true,12,1) == 1 &&
          PlayerService.DecoderThreads(coldVideo,false,12,1) > 1,
          "High-rate proxy rendition uses a single hardware video worker, not a software cap");
    coldVideo.ColorKind = VideoColorKind.Hdr10;
    Check(!PlayerService.PreferSplitClock(coldVideo), "HDR retains its native color and timing path");
    coldVideo.ColorKind = VideoColorKind.Sdr;
    coldVideo.CurrentStreamBandwidthBps = 500_000;
    Check(!PlayerService.PreferSplitClock(coldVideo), "Low-rate SD retains its existing demuxer");
    coldVideo.ResolvedQuality = new QualityOption("1440p",1440);
    Check(PlayerService.PreferSplitClock(coldVideo), "Resolved height can identify a high-rate rendition before metadata loads");
    Check(PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1) &&
          !PlayerService.PreferCompleteSplitFrames(coldVideo, false, 1) &&
          !PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1.25),
          "Preserve already decoded frames on the tested hardware path at normal speed only");
    coldVideo.UseCustomColorRendering = true;
    Check(!PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1), "Callback rendering retains late frame removal");
    coldVideo.UseCustomColorRendering = false;
    coldVideo.ResolvedQuality = new QualityOption("1440p120",1440) { FrameRate = 120 };
    Check(!PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1), "High frame rates keep normal scheduling");
    coldVideo.ResolvedQuality = new QualityOption("1440p60",1440) { FrameRate = 60 };
    coldVideo.MainVideoHeight = 2160;
    Check(!PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1), "UHD output takes priority over an old quality label");
    coldVideo.MainVideoHeight = 1440;
    Check(PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1), "1440p60 is eligible before a resume");
    coldVideo.ForceSoftwareDecoding = true;
    Check(!PlayerService.PreferCompleteSplitFrames(coldVideo, true, 1), "Forced software fallback restores ordinary scheduling");
    coldVideo.ForceSoftwareDecoding = false;
    coldVideo.AudioTracks = [new Uri("https://audio.invalid/a.m4a")];
    Check(PlayerService.SplitPrefetchKiB(coldVideo) is null && !PlayerService.PreferSplitClock(coldVideo),
        "An independent remote audio route needs its regular cache and clock");
    Check(PlayerService.IsSplitProxyResume(ResumeRequest(video, audio)) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest(video, audio, PlaybackKind.Live)) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest(video, audio, duration: 0)) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest(video, audio, duration: 12_001)) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest(video, new Uri("https://audio.invalid/audio.m4a"))) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest(video, new Uri("http://127.0.0.1:1/media/audio.m4a"))) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest("https://video.invalid/media/file.mp4", audio)) &&
          !PlayerService.IsSplitProxyResume(ResumeRequest(Register("index.m3u8", "application/vnd.apple.mpegurl"), audio)),
          "Only same-listener MP4 split resumes with a known timeline get the compact prefetch window");
    await proxy.PrimeSplitStartAsync(video, audio, default);
    Check(origin.SplitCount() == 0, "Split prefetch honours the smart prefetch switch");
    enabled = true;
    foreach (var excluded in new[] { Register("split-video.mp4", live: true),
        Register("split-video.mp4", bounded: false), Register("index.m3u8", "application/vnd.apple.mpegurl"),
        Register("index.mpd", "application/dash+xml"), video + "?args", video + "/segment", origin.BaseUrl + "split-video.mp4",
        audio.AbsoluteUri })
        await proxy.PrimeSplitStartAsync(excluded, audio, default);
    await proxy.PrimeSplitStartAsync(video, new Uri(origin.BaseUrl + "split-audio.m4a"), default);
    Check(origin.SplitCount() == 0, "Both split tracks must be distinct local bounded VOD sessions");
    var cancelled = false;
    try { await proxy.PrimeSplitStartAsync(video, audio, new CancellationToken(true)); }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled && origin.SplitCount() == 0, "Cancelled split opens issue no requests");

    await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => proxy.PrimeSplitStartAsync(video, audio, default)));
    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while (origin.SplitCount() < 3) await Task.Delay(20, deadline.Token);
    await proxy.PrimeSplitStartAsync(video, audio, default);
    Check(origin.SplitCount() == 3 && origin.SplitCount("/split-video.mp4", 0) == 1 &&
        origin.SplitCount("/split-video.mp4", 1 << 20) == 1 && origin.SplitCount("/split-audio.m4a", 0) == 1,
        "Concurrent split opens deduplicate both headers, prime one video neighbour and stop");
    foreach (var address in new[] { video, audio.AbsoluteUri })
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Range = new RangeHeaderValue(0, 127);
        using var reply = await decoder.SendAsync(request);
        var bytes = await reply.Content.ReadAsByteArrayAsync();
        Check(reply.StatusCode == HttpStatusCode.PartialContent && bytes.Length == 128 && bytes.All(v => v == 0x5A),
            "The decoder consumes the primed bytes on the same proxy session");
    }
    Check(origin.SplitCount("/split-video.mp4", 0) == 1 && origin.SplitCount("/split-audio.m4a", 0) == 1,
        "The first decoder GET reuses both in-flight blocks");
    var slow = Register("split-slow.mp4");
    var pending = proxy.PrimeSplitStartAsync(slow, audio, default);
    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while (origin.SplitCount("/split-slow.mp4", 0) == 0) await Task.Delay(20, deadline.Token);
    proxy.ReleaseAddress(slow);
    await pending.WaitAsync(TimeSpan.FromSeconds(2));
    await proxy.PrimeSplitStartAsync(slow, audio, default);
    Check(origin.SplitCount("/split-slow.mp4", 0) == 1, "A released split prefetch stops waiting for the network and cannot reopen");

    var high = proxy.Register(new CloudPlayResult(origin.BaseUrl + "split-fast.mp4",
        new Dictionary<string, string>(), "video/mp4", ".mp4") { UseBoundedRanges = true }, null, 4, 1);
    // A duration probe can cache block 0 before the two tracks reach the player.
    await proxy.PrewarmAddressAsync(high, 0, 0, default);
    Check(origin.SplitCount("/split-fast.mp4", 0) == 1 && origin.SplitCount("/split-fast.mp4", 1 << 20) == 0,
        "A metadata probe alone does not start split-track speculation");
    await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => proxy.PrimeSplitStartAsync(high, audio, default, 26_000_000)));
    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while (origin.SplitCount("/split-fast.mp4", 1 << 20) == 0 || origin.SplitCount("/split-fast.mp4", 2 << 20) == 0)
            await Task.Delay(20, deadline.Token);
    await proxy.PrimeSplitStartAsync(high, audio, default, 26_000_000);
    Check(Enumerable.Range(0, 6).All(i => origin.SplitCount("/split-fast.mp4", i << 20) == (i < 3 ? 1 : 0)) &&
          origin.SplitCount("/split-audio.m4a", 0) == 1, "High bitrate split opens reuse probes and bound adjacent reads before demand");
    proxy.ReleaseAddress(high);
}

using (var weakServer = new WeakNetworkFixture())
using (var weakProxy = new CloudMediaProxy())
using (var weakHttp = new HttpClient())
{
    var vodManifest = "#EXTM3U\n#EXT-X-TARGETDURATION:2\n" + string.Concat(Enumerable.Range(0, 6)
        .Select(index => $"#EXTINF:2.0,\n{weakServer.BaseUrl}segment/{index}.ts\n")) + "#EXT-X-ENDLIST\n";

    // 1. Cold-start VOD Segment 0 prewarm on playlist fetch + mid-segment TCP drop Range 206 resume on segment 1
    var addr1 = weakProxy.Register(new CloudPlayResult(weakServer.BaseUrl + "vod1.m3u8", new Dictionary<string, string>()),
        null, 2, 1, vodManifest);
    var segUrls = (await weakHttp.GetStringAsync(addr1)).Split('\n')
        .Where(line => line.StartsWith("http", StringComparison.Ordinal)).ToArray();
    using (var coldDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while (weakServer.SegmentRequests(0) == 0 && !coldDeadline.IsCancellationRequested) await Task.Delay(20);
    var seg0 = await weakHttp.GetByteArrayAsync(segUrls[0]);
    Check(seg0.SequenceEqual(WeakNetworkFixture.BuildSegmentBytes(0)) && weakServer.SegmentRequests(0) == 1,
        "VOD playlist load cold-start prewarms Segment 0 and serves it without duplicate upstream fetch");

    var seg1 = await weakHttp.GetByteArrayAsync(segUrls[1]);
    Check(seg1.SequenceEqual(WeakNetworkFixture.BuildSegmentBytes(1)) && weakServer.RangeResumeCount >= 1,
        "CloudMediaProxy recovers from a mid-segment TCP drop via HTTP Range 206 resume with byte-exact output");

    var hlsTelemetry = weakProxy.GetPlaybackTelemetry();
    Check(hlsTelemetry.BytesPerSecond > 0 && hlsTelemetry.BufferedSeconds > 0,
        "CloudMediaProxy reports real throughput and forward buffered seconds for HLS streams");
    weakProxy.ReleaseAddress(addr1);

    // 2. Seamless switch PrewarmAddressAsync pre-fetches exact mid-video segment before playback switches
    var addr2 = weakProxy.Register(new CloudPlayResult(weakServer.BaseUrl + "vod2.m3u8", new Dictionary<string, string>()),
        null, 2, 1, vodManifest);
    using (var prewarmCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        await weakProxy.PrewarmAddressAsync(addr2, startPositionMs: 6500, durationMs: 12000, prewarmCts.Token);
    Check(weakServer.SegmentRequests(3) >= 1,
        "PrewarmAddressAsync pre-fetches the exact HLS segment matching the live switch timestamp");
    weakProxy.ReleaseAddress(addr2);

    // 3. Rangeable CloudBlockCache proxy session reports real forward BufferedSeconds (previously always 0)
    var rangeAddr = weakProxy.Register(new CloudPlayResult(weakServer.BaseUrl + "range-video.mp4", new Dictionary<string, string>())
        {
            UseBoundedRanges = true
        }, null, 2, 1);
    weakProxy.SetAdaptiveProfile(14, 2, 1_000_000);
    using (var req = new HttpRequestMessage(HttpMethod.Get, rangeAddr))
    {
        req.Headers.Range = new RangeHeaderValue(0, 4095);
        using var resp = await weakHttp.SendAsync(req);
        var head = await resp.Content.ReadAsByteArrayAsync();
        Check(head.Length == 4096, "CloudMediaProxy serves rangeable video through CloudBlockCache");
    }
    using (var telDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        while (weakProxy.GetPlaybackTelemetry().BufferedSeconds < 0.5 && !telDeadline.IsCancellationRequested)
            await Task.Delay(30);
    var blockTelemetry = weakProxy.GetPlaybackTelemetry();
    Check(blockTelemetry.BufferedSeconds >= 0.5 && blockTelemetry.BytesPerSecond > 0,
        "CloudMediaProxy exposes real CloudBlockCache forward buffer telemetry for DASH and cloud streams");
    weakProxy.SetAdaptiveProfile(14, 2, 900_000, rangeAddr + ".invalid/segment");
    Check(weakProxy.GetPlaybackTelemetry(rangeAddr, 60000).StreamBitrateBytesPerSec == 1_000_000,
        "An unrelated path cannot override the selected video's declared rate");
    weakProxy.ReleaseAddress(rangeAddr);

    // A preview GET reads the manifest without starting a cold lookahead. Each probe then
    // consumes its final segment directly, so no subsequent request can mask a lost GET.
    async Task<(string Parent, string Last)> InterruptedPlaylist(int final)
    {
        var manifest = $"#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\n{weakServer.BaseUrl}segment/70.ts\n" +
            $"#EXTINF:2,\n{weakServer.BaseUrl}segment/{final}.ts\n#EXT-X-ENDLIST\n";
        var parent = weakProxy.Register(new CloudPlayResult(weakServer.BaseUrl + $"test{final}.m3u8",
            new Dictionary<string, string>()), null, 1, 1, manifest);
        using var request = new HttpRequestMessage(HttpMethod.Get, parent);
        request.Headers.TryAddWithoutValidation("User-Agent", SeekThumbnailService.PreviewUserAgent);
        using var response = await weakHttp.SendAsync(request);
        var last = (await response.Content.ReadAsStringAsync()).Split('\n')
            .Last(line => line.StartsWith("http", StringComparison.Ordinal));
        return (parent, last);
    }

    var transient = await InterruptedPlaylist(71);
    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
    {
        var actual = await weakHttp.GetByteArrayAsync(transient.Last, deadline.Token);
        Check(actual.SequenceEqual(WeakNetworkFixture.BuildSegmentBytes(71)) && weakServer.SegmentRequests(71) > 2,
            "Cold VOD demand survives a three-second connection outage before headers with byte-exact output");
    }
    weakProxy.ReleaseAddress(transient.Parent);

    var denied = await InterruptedPlaylist(72);
    using (var response = await weakHttp.GetAsync(denied.Last))
        Check(response.StatusCode == HttpStatusCode.Forbidden && weakServer.SegmentRequests(72) == 1,
            "An explicit HTTP 403 is forwarded immediately, without repeated segment requests");
    weakProxy.ReleaseAddress(denied.Parent);

    var abandoned = await InterruptedPlaylist(73);
    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
    {
        var reading = weakHttp.GetAsync(abandoned.Last, deadline.Token);
        while (weakServer.SegmentRequests(73) == 0) await Task.Delay(20, deadline.Token);
        await Task.Delay(2200, deadline.Token);
        weakProxy.ReleaseAddress(abandoned.Parent);
        try { using var response = await reading.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (HttpRequestException) { }
        var settled = weakServer.SegmentRequests(73);
        await Task.Delay(1350, deadline.Token);
        Check(settled > 1 && weakServer.SegmentRequests(73) == settled,
            "Releasing a VOD session cancels an outstanding recovery without fetching the old segment again");
    }
}

if (verifyBundled)
{
    var magnetRoot = Directory.CreateDirectory(Path.Combine(args[0], "磁力播放")).FullName;
    using var magnetDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    await CheckThrows<IOException>(() => MagnetMetadataWorker.ReadAsync("magnet:?dn=invalid", magnetRoot, magnetDeadline.Token),
        "The packaged metadata subprocess starts with redirected IPC and exits cleanly on an invalid link");
    var seedPath = Directory.CreateDirectory(Path.Combine(magnetRoot, "seed")).FullName;
    var pcm = Path.Combine(seedPath, "测试音轨.wav");
    using (var writer = new BinaryWriter(File.Create(pcm)))
    {
        const int bytes = 16000 * 2 * 15;
        writer.Write("RIFF"u8);
        writer.Write(bytes + 36);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(16000);
        writer.Write(32000);
        writer.Write((ushort)2);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(new byte[bytes]);
    }
    using (var transcriptionDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
    using (var bailian = new BailianSubtitleService(database, new BailianMusicFixture()))
    {
        var lines = await bailian.TranscribeAudioAsync(new Uri(pcm).AbsoluteUri, null,
            new AiSubtitleConfig("fixture-key"), TimeSpan.FromSeconds(15), null, transcriptionDeadline.Token);
        Check(lines.Count == 2 && lines[0].Start == TimeSpan.FromSeconds(1) && lines[1].Text == "Nacht" &&
              !Directory.EnumerateFiles(AudioExtractionService.CacheDirectory, "audio-*").Any(),
            "Music ASR uses packaged audio extraction, uploads a disposable file and returns timed lyric lines");
    }
    magnetDeadline.CancelAfter(TimeSpan.FromSeconds(45));
    var torrent = Torrent.Load(await new TorrentCreator(TorrentType.V1Only).CreateAsync(
        new TorrentFileSource(pcm), magnetDeadline.Token));
    var listenAddress = new IPEndPoint(IPAddress.Loopback, 0);
    var seedListener = new PeerConnectionListener(listenAddress);
    var seedSettings = new EngineSettingsBuilder(MagnetPlayback.Settings(seedPath))
    {
        DhtEndPoint = null,
        ListenEndPoints = new Dictionary<string, IPEndPoint> { ["ipv4"] = listenAddress }
    }.ToSettings();
    using var seeder = new ClientEngine(seedSettings,
        Factories.Default.WithPeerConnectionListenerCreator(_ => seedListener));
    var manager = await seeder.AddAsync(torrent, seedPath);
    await manager.StartAsync();
    var port = seedListener.LocalEndPoint?.Port ?? throw new IOException("Loopback torrent seeder did not bind.");
    var cache = Directory.CreateDirectory(Path.Combine(magnetRoot, "cache")).FullName;
    var cacheSettings = new EngineSettingsBuilder(MagnetPlayback.Settings(cache)) { DhtEndPoint = null }.ToSettings();
    await using var magnet = await MagnetPlayback.OpenFileAsync(torrent, cache, cacheSettings,
        Factories.Default, magnetDeadline.Token, new Uri($"ipv4://127.0.0.1:{port}"));
    var streamPcm = new PlaybackStabilityRegressions.PcmMeter();
    using (var player = streamPcm.CreatePlayer(decodeToMemory))
    {
        await player.PlayAsync(new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Title = "测试音轨", Url = sampleMagnet, IsMusic = true, Magnet = magnet
        }, magnetDeadline.Token);
        var readyBy = DateTime.UtcNow.AddSeconds(12);
        var playing = await player.ReadSnapshotAsync(magnetDeadline.Token);
        while (playing.TimeMs < 450 && DateTime.UtcNow < readyBy)
        {
            await Task.Delay(150, magnetDeadline.Token);
            playing = await player.ReadSnapshotAsync(magnetDeadline.Token);
        }
        Check(playing.TimeMs >= 450 && playing.LengthMs >= 14000 && playing.CanSeek && playing.AudioOnly,
            "LibVLC decodes a peer-streamed audio file in the packaged player");
        if (decodeToMemory) Check(streamPcm.Frames > 0, "Peer-streamed audio produced actual PCM frames");
        player.Seek(8000);
        var seekBy = DateTime.UtcNow.AddSeconds(6);
        while (playing.TimeMs < 7900 && DateTime.UtcNow < seekBy)
        {
            await Task.Delay(150, magnetDeadline.Token);
            playing = await player.ReadSnapshotAsync(magnetDeadline.Token);
        }
        Check(playing.TimeMs >= 7900, "Magnet playback can seek and resume from a later piece");
        await player.StopAsync();
    }
    await using (var transfer = await MagnetPlayback.OpenFileAsync(torrent, cache, cacheSettings, Factories.Default,
        magnetDeadline.Token, new Uri($"ipv4://127.0.0.1:{port}")))
    using (var dns = new DnsResolverService(database))
    using (var download = new VideoDownloadService(dns))
    {
        var destination = Path.Combine(magnetRoot, "下载音轨.wav");
        var request = new PlaybackRequest { Url = sampleMagnet, Magnet = transfer };
        Check(await download.GetExtensionAsync(request, magnetDeadline.Token) == ".wav", "A magnet download keeps the selected media extension");
        await download.SaveAsync(request, destination, new Progress<double>(), magnetDeadline.Token);
        var downloaded = await File.ReadAllBytesAsync(destination);
        var seedBytes = await File.ReadAllBytesAsync(pcm);
        Check(downloaded.AsSpan().SequenceEqual(seedBytes),
            "The download service saves verified BitTorrent pieces as the exact selected media file");
    }
    await manager.StopAsync();
    Check(!Directory.Exists(cache), "Stopping playback releases the peer session and removes its temporary data");
}

await database.SaveHistoryAsync(new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "reset-fixture", VodId = "program", Title = "重置保护样片" }, 32000, 90000);
await database.SetFavoriteAsync("reset-fixture", "重置保护样片", "", "Vod", "第 1 集", "{}", true);
await database.SaveDownloadAsync(new DownloadEntry(Path.Combine(args[0], "fixture-download.mp4"), "重置保护样片", "第 1 集"));
await database.SetSettingsAsync([
    ("playback.volume", "17"), ("ui.theme", "1"), ("playback.timing.fixture", "{}"),
    ("ai.bailian.apiKey", "fixture-protected"), ("danmaku.dandanplay.appSecret", "fixture-protected"),
    ("vod.bilibili.session", "fixture-protected"), ("site.session.https%3A%2F%2Fexample.invalid", "fixture-protected"),
    ("cloud.quarkCookie", "fixture-protected"), ("cloud.saved.quark.fixture", "fixture-account"),
    ("source.imports", "fixture-imports"), ("local.folders", "[]"), ("search.history", "[\"历史\"]")
], default);
await database.ResetCustomSettingsAsync();
Check(await database.GetSettingAsync("playback.volume") is null &&
      await database.GetSettingAsync("ui.theme") is null && await database.GetSettingAsync("playback.timing.fixture") is null &&
      await database.GetSettingAsync("ai.bailian.apiKey") == "fixture-protected" &&
      await database.GetSettingAsync("danmaku.dandanplay.appSecret") == "fixture-protected" &&
      await database.GetSettingAsync("vod.bilibili.session") == "fixture-protected" &&
      await database.GetSettingAsync("site.session.https%3A%2F%2Fexample.invalid") == "fixture-protected" &&
      await database.GetSettingAsync("cloud.quarkCookie") == "fixture-protected" &&
      await database.GetSettingAsync("cloud.saved.quark.fixture") == "fixture-account" &&
      await database.GetSettingAsync("source.imports") == "fixture-imports" &&
      await database.GetSettingAsync("search.history") == "[\"历史\"]",
    "Reset custom settings preserves encrypted credentials, sources, library folders and search history");
Check(await database.GetHistoryEntryAsync("vod:reset-fixture:program") is { PositionMs: 32000 } &&
      await database.IsFavoriteAsync("reset-fixture") && await database.CountRowsAsync("downloads") == 1,
    "Reset custom settings preserves playback history, favorites and download records");

// --- Stage 4/4 (v2.1.2) Regression: DialogKit, Optics Gestures, Force-Full Update, Maintenance & Seam Guard ---
Check(TV.Controls.DialogKit.ComputeWidthForViewport(500, preferred: 480, min: 300, max: 520) == 428 &&
      TV.Controls.DialogKit.ComputeWidthForViewport(1440, preferred: 480, min: 300, max: 520) == 480 &&
      TV.Controls.DialogKit.ComputeWidthForViewport(0, preferred: 440, min: 300, max: 520) == 440 &&
      TV.Controls.DialogKit.ComputeHeightForViewport(640, preferred: 420, min: 220, max: 520) == 400,
    "DialogKit computes multi-DPI and narrow-viewport clamped dimensions safely");

Check(TV.Controls.GlassOpticsEngine.ResolveGestureState(false, false, false) == TV.Controls.OpticsGestureState.Idle &&
      TV.Controls.GlassOpticsEngine.ResolveGestureState(true, false, false) == TV.Controls.OpticsGestureState.HoverGlide &&
      TV.Controls.GlassOpticsEngine.ResolveGestureState(true, true, false) == TV.Controls.OpticsGestureState.PressHold &&
      TV.Controls.GlassOpticsEngine.ResolveGestureState(true, true, true) == TV.Controls.OpticsGestureState.DragFollow &&
      TV.Controls.GlassOpticsEngine.SupportsPressEffect(typeof(object), TV.Controls.GlassOpticsProfile.Card) &&
      !TV.Controls.GlassOpticsEngine.SupportsPressEffect(typeof(object), TV.Controls.GlassOpticsProfile.Rail),
    "GlassOpticsEngine gesture state machine and card press host rules match specification");

var forceFullRelease212 = new AppUpdateRelease(
    new Version(2, 1, 2), "v2.1.2", "流光影院 2.1.2", "<!-- [FORCE-FULL-UPDATE] -->\n全量更新",
    "https://github.com/binchen6/Liuguang-Cinema/releases/tag/v2.1.2", DateTimeOffset.UtcNow,
    [
        new AppUpdateAsset("TV-Setup-2.1.2-x64.exe", 180_000_000, "https://github.com/binchen6/Liuguang-Cinema/releases/download/v2.1.2/TV-Setup-2.1.2-x64.exe", new string('a', 64)),
        new AppUpdateAsset("TV-Update-2.1.2-from-2.1.0-x64.exe", 12_000_000, "https://github.com/binchen6/Liuguang-Cinema/releases/download/v2.1.2/TV-Update-2.1.2-from-2.1.0-x64.exe", new string('b', 64))
    ]);
var selected212 = AppUpdateService.SelectPackageCore(forceFullRelease212, allowIncremental: true, new Version(2, 1, 0), null, null);
Check(!selected212.Incremental && selected212.Asset.Name == "TV-Setup-2.1.2-x64.exe",
    "v2.1.2 [FORCE-FULL-UPDATE] release forces full installer selection");

await database.SaveMetadataAsync("prune.expired.item", "{}", DateTimeOffset.UtcNow.AddHours(-2));
await database.SaveMetadataAsync("prune.fresh.item", "{}", DateTimeOffset.UtcNow.AddHours(2));
await database.SaveMetadataAsync("vod.home:fixture:site1", "{}", DateTimeOffset.UtcNow.AddDays(-2));
await database.SaveMetadataAsync("vod.home:fixture:veryold", "{}", DateTimeOffset.UtcNow.AddDays(-10));
var prunedRows = await database.PruneExpiredMetadataAsync();
Check(prunedRows >= 2 &&
      await database.GetMetadataAsync("prune.expired.item") is null &&
      await database.GetMetadataAsync("vod.home:fixture:veryold") is null &&
      await database.GetMetadataAsync("prune.fresh.item") is not null &&
      await database.GetMetadataAsync("vod.home:fixture:site1") is not null,
    "Background metadata pruning removes expired entries while preserving fresh and recent offline home fallbacks");

var staleImgDir = AppPaths.Images;
Directory.CreateDirectory(staleImgDir);
var staleImg = Path.Combine(staleImgDir, "expired-stage4-fixture.img");
File.WriteAllBytes(staleImg, new byte[64]);
File.SetLastWriteTimeUtc(staleImg, DateTime.UtcNow.AddDays(-20));
TV.Services.Imaging.ImageCacheService.CleanupDisk();
Check(!File.Exists(staleImg),
    "ImageCacheService.CleanupDisk automatically prunes stale image cache files older than 14 days");

var backdropXaml = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Controls", "LiquidBackdrop.xaml"));
var tokensXaml = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Styles", "Tokens.xaml"));
var opticsCs = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Controls", "GlassOpticsEngine.cs"));
var mainWindowCs = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "MainWindow.xaml.cs"));
var updateDialogCs = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Controls", "UpdateDialog.xaml.cs"));
Check(!backdropXaml.Contains("<Ellipse", StringComparison.Ordinal) &&
      tokensXaml.Contains("MappingMode=\"RelativeToBoundingBox\"", StringComparison.Ordinal),
    "LiquidBackdrop uses viewport-relative full-bleed radial layers without fixed-size clipped ellipses");
Check(!opticsCs.Contains("玻璃光效初始化", StringComparison.Ordinal) &&
      !opticsCs.Contains("光效交互耗时", StringComparison.Ordinal) &&
      !opticsCs.Contains("按钮光效反馈", StringComparison.Ordinal) &&
      !mainWindowCs.Contains("LogFrameGeometry", StringComparison.Ordinal) &&
      updateDialogCs.Contains("[FORCE-FULL-UPDATE]", StringComparison.Ordinal),
    "Production UI/optics code removes leftover probes and UpdateDialog strips internal force-full markers");

// --- Mid-playback audio loss fixes: pass-through Range 206 resume, clock-jitter removal, aout fault recovery, Diagnostics.ResetWriter ---
{
    var audioPayload = new byte[180_000];
    Random.Shared.NextBytes(audioPayload);
    var upstreamCalls = 0;
    using var dropListener = new TcpListener(IPAddress.Loopback, 0);
    dropListener.Start();
    var dropPort = ((IPEndPoint)dropListener.LocalEndpoint).Port;
    using var dropCts = new CancellationTokenSource();
    var dropServer = Task.Run(async () =>
    {
        while (!dropCts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await dropListener.AcceptTcpClientAsync(dropCts.Token); }
            catch { break; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var st = client.GetStream();
                    var reqBuf = new byte[2048];
                    var n = await st.ReadAsync(reqBuf);
                    var reqText = Encoding.ASCII.GetString(reqBuf, 0, n);
                    var call = Interlocked.Increment(ref upstreamCalls);
                    long from = 0, to = audioPayload.Length - 1;
                    var isRange = false;
                    foreach (var line in reqText.Split("\r\n"))
                    {
                        if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = line[13..].Split('-');
                            from = long.Parse(parts[0], CultureInfo.InvariantCulture);
                            if (parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTo))
                                to = Math.Min(parsedTo, audioPayload.Length - 1);
                            isRange = true;
                        }
                    }
                    var totalSlice = (int)(to - from + 1);
                    var head = isRange
                        ? $"HTTP/1.1 206 Partial Content\r\nContent-Type: audio/mp4\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {from}-{to}/{audioPayload.Length}\r\nContent-Length: {totalSlice}\r\nConnection: close\r\n\r\n"
                        : $"HTTP/1.1 200 OK\r\nContent-Type: audio/mp4\r\nAccept-Ranges: bytes\r\nContent-Length: {audioPayload.Length}\r\nConnection: close\r\n\r\n";
                    await st.WriteAsync(Encoding.ASCII.GetBytes(head));
                    if (call == 1)
                    {
                        // Simulate CDN mid-stream drop after 60 KB!
                        await st.WriteAsync(audioPayload.AsMemory(0, 60_000));
                        await st.FlushAsync();
                        return;
                    }
                    await st.WriteAsync(audioPayload.AsMemory((int)from, totalSlice));
                    await st.FlushAsync();
                }
            });
        }
    });
    try
    {
        using var resumeProxy = new CloudMediaProxy();
        var proxiedUrl = resumeProxy.Register(
            new CloudPlayResult($"http://127.0.0.1:{dropPort}/track.m4a", new Dictionary<string, string>(), "audio/mp4", ".m4a") { UseBoundedRanges = false },
            null, 1, 1);
        using var verifyHttp = new HttpClient();
        var downloaded = await verifyHttp.GetByteArrayAsync(proxiedUrl);
        Check(downloaded.SequenceEqual(audioPayload) && Volatile.Read(ref upstreamCalls) == 2,
            "CloudMediaProxy pass-through audio stream transparently recovers mid-stream CDN drop via HTTP Range 206 resume");
    }
    finally
    {
        dropCts.Cancel();
        dropListener.Stop();
        try { await dropServer.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }

    var playerSvcCs = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Services", "Playback", "PlayerService.cs"));
    var biliCs = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Services", "Vod", "Native", "BilibiliVodProvider.cs"));
    Check(!playerSvcCs.Contains(":clock-jitter=0", StringComparison.Ordinal) &&
          biliCs.Contains("AudioMimeType(t.Track)", StringComparison.Ordinal) &&
          biliCs.Contains("UseBoundedRanges=true", StringComparison.Ordinal) &&
          playerSvcCs.Contains("request.BiliAudioChoices.Count>0",StringComparison.Ordinal),
        "PlayerService removes :clock-jitter=0 and BilibiliVodProvider enables bounded range caching on audio streams");

    Check(PlayerService.IsAudioStarvationLog("main", "audio output is starving") &&
          PlayerService.IsAudioStarvationLog("main", "playback way too late (120000)") &&
          PlayerService.IsAudioStarvationLog("main", "buffer too late (-69500 us): dropped"),
        "PlayerService classifies starvation bursts for its periodic audio pipeline summary");

    var transfers = new VideoRangeThroughput();
    transfers.Start(1000);
    transfers.Start(1050);
    transfers.Start(1100);
    transfers.Record(600000, 1450);
    transfers.Record(600000, 1460);
    transfers.Record(600000, 1500);
    transfers.Finish(1501);
    transfers.Finish(1502);
    transfers.Finish(1503);
    Check(Math.Abs(transfers.Snapshot(1550).BytesPerSecond - 3_600_000) < 1,
        "Range bandwidth sums concurrent payload over one wall clock interval");
    transfers.Start(12000);
    transfers.Record(1_800_000, 12500);
    transfers.Finish(12501);
    Check(Math.Abs(transfers.Snapshot(12502).BytesPerSecond - 3_600_000) < 1,
        "Idle time between video requests is not a network transfer");

    var boundedMedia = new CloudPlayResult("https://example.invalid/a", new Dictionary<string, string>(), "video/mp4", ".mp4");
    Check(CloudDriveService.ProxyRangeLimit(boundedMedia) == 1 &&
        CloudDriveService.ProxyRangeLimit(boundedMedia with { UseBoundedRanges = true }) == 4 &&
        CloudDriveService.ProxyRangeLimit(boundedMedia with { UseBoundedRanges = true, ContentType = "audio/mp4" }) == 3,
        "A fourth measurement slot is for bounded video, not audio or single streams");
    Check(CloudBlockCache.ForwardBlocks(24,3_250_000,2_097_152,48,true) == 32 &&
          CloudBlockCache.ForwardBlocks(24,3_250_000,2_097_152,24,true) == 18 &&
          CloudBlockCache.ForwardBlocks(24,3_250_000,2_097_152,48,false) == 16 &&
          CloudBlockCache.ForwardBlocks(24,3_250_000,2_097_152,12,true) == 6 &&
          CloudBlockCache.ForwardBlocks(12,3_250_000,2_097_152,48,true) == 16,
          "Measured high-bitrate ranges retain a bounded forward reserve without expanding audio or the compact profile");
    var reserveTest = new VideoRangeBudget(4, reserveProbe: true);
    Check(reserveTest.Limit(10, 4, 3_250_000, 0) == 3, "No extra slot before measuring useful transfers");
    reserveTest.Completed(1450, 2_097_152, 1.45);
    reserveTest.Completed(1540, 2_097_152, 1.45);
    Check(reserveTest.Limit(1550, 3, 1_500_000, .5) == 3 &&
        reserveTest.Limit(1560, 3, 3_250_000, .5, knownRate: false) == 3 &&
        reserveTest.Limit(1570, 3, 3_250_000, 5) == 3,
        "Ordinary bitrates, a consumption burst or a sufficient reserve cannot borrow the slot");
    Check(reserveTest.Limit(1580, 3, 3_250_000, .5) == 4, "Measure a fourth lane on a high bitrate video below three seconds");
    for (int i = 0; i < 8; ++i) reserveTest.Completed(3060 + i*360, 2_097_152, 1.48);
    Check(reserveTest.Limit(5650, 2, 3_250_000, 5) == 4 &&
          reserveTest.Limit(5660, 2, 3_250_000, 9, refillSeconds: 16) == 4 &&
          reserveTest.Limit(5670, 2, 3_250_000, 8) == 2,
        "Keep proven aggregate capacity only until the continuous reserve is replenished");
    reserveTest.Backoff(5700, true);
    Check(reserveTest.Limit(5800, 4, 3_250_000, .5) == 2, "Explicit limits retire borrowed capacity first");
    var ranges = new VideoRangeBudget(3);
    ranges.Completed(1000, 2_097_152, 1.46);
    ranges.Completed(1050, 2_097_152, 1.46);
    Check(ranges.Limit(1050, 2, 3_250_000, 1) == 3, "A high-rate split stream can probe a third bounded video range");
    var slower = new VideoRangeBudget(3);
    slower.Completed(1000, 2_000_000, 1);
    slower.Completed(1050, 2_000_000, 1);
    Check(slower.Limit(1050, 1, 3_250_000, 1) == 2, "Start by testing a second range at the observed speed");
    for (var i = 0; i < 4; i++) slower.Completed(2550 + i / 2 * 1500 + i % 2 * 10, 2_000_000, 1.5);
    Check(slower.Limit(4200, 1, 3_250_000, .5) == 3,
        "Useful second lane still below media rate can step up to three");
    for (var i = 0; i < 9; i++) slower.Completed(6600 + i / 3 * 2400 + i % 3 * 10, 2_000_000, 2.4);
    Check(slower.Limit(11500, 1, 3_250_000, 1) == 2 && slower.Limit(11600, 1, 3_250_000, 9) == 1,
        "If the next probe adds no capacity, keep the proven lanes only until the reserve is replenished");
    ranges.Completed(9000, 2_097_152, 8);
    ranges.Completed(9070, 2_097_152, 8);
    Check(ranges.Limit(9100, 3, 3_250_000, 0) == 2, "Concurrent responses delayed by one outage cause one backoff");
    ranges.Completed(10600, 2_097_152, 1.46);
    ranges.Completed(10630, 2_097_152, 1.46);
    Check(ranges.Limit(10630, 3, 3_250_000, 1) == 3, "Healthy ranges recover from temporary throttling even above 1400 ms");
    ranges.Backoff(20000, true);
    for (var i = 0; i < 10; ++i) ranges.Completed(22000 + i * 1000, 2_097_152, 1.1);
    Check(ranges.Limit(32000, 3, 3_250_000, 0) == 2, "Explicit server throttling overrides clean samples during cooldown");
    ranges = new VideoRangeBudget(3);
    ranges.Completed(1000, 2_097_152, 1.4);
    ranges.Completed(1100, 2_097_152, 1.4);
    Check(ranges.Limit(1100, 2, 3_250_000, 10) == 2 && ranges.Limit(1200, 2, 3_250_000, 1) == 3,
        "Probe only when the contiguous buffer needs it");
    for (var i = 0; i < 7; ++i) ranges.Completed(3000 + i * 800, 2_097_152, 2.3);
    Check(ranges.Limit(9600, 2, 3_250_000, 1) == 2, "A probe that fails to raise aggregate bandwidth is retired");

    ranges = new VideoRangeBudget(3);
    ranges.Completed(1000, 2_097_152, 1.4);
    ranges.Completed(1100, 2_097_152, 1.4);
    Check(ranges.Limit(1200, 2, 3_250_000, 0) == 3, "Low reserve starts a bounded measurement");
    for (var i = 0; i < 3; ++i) ranges.Completed(2600 + i * 12, 2_097_152, 1.4);
    for (var i = 0; i < 3; ++i) ranges.Completed(5800 + i * 12, 2_097_152, 3.2);
    Check(ranges.Limit(5840, 2, 3_250_000, .1) == 3, "Three delayed completions in one burst cannot retire a lane");
    for (var i = 0; i < 3; ++i) ranges.Completed(7200 + i * 12, 2_097_152, 1.4);
    Check(ranges.Limit(7800, 2, 3_250_000, 1) == 3 && ranges.Limit(8200, 2, 3_250_000, 9) == 2,
        "Additional bandwidth helps only until the contiguous reserve recovers");
    ranges = new VideoRangeBudget(3);
    ranges.Completed(1350, 2_097_152, 1.40);
    ranges.Completed(1440, 2_097_152, 1.40);
    Check(ranges.Limit(2100, 2, 6_000_000, 0) == 3,
        "A high startup read burst does not disqualify video from testing the next lane");
    foreach (var completed in new long[] { 2490, 2492, 4262, 4264, 4264 })
        ranges.Completed(completed, 2_097_152, completed < 3000 ? 1.02 : 1.77);
    for (var i = 0; i < 3; ++i) ranges.Completed(7499 + i, 2_097_152, 3.23);
    Check(ranges.Limit(7505, 2, 3_250_000, 0) == 3,
        "A slow batch following two fast ranges is only the first indication of congestion");

    var storm = new AudioClockRecovery();
    AudioRepair SplitStorm(long tick, int drops, int resets, int drift, bool split = true,
        long controls = 0, bool ready = true) =>
        storm.Observe(tick, new(1, controls, drops, resets, 0, drift), ready, split);
    AudioRepair ReplayStorm(bool split)
    {
        storm.Reset();
        Check(SplitStorm(100, 0, 0, 0, split) == AudioRepair.None &&
            SplitStorm(200, 5, 3, 3, split) == AudioRepair.None &&
            SplitStorm(500, 14, 7, 7, split) == AudioRepair.None &&
            SplitStorm(850, 22, 11, 12, split) == AudioRepair.None,
            "An isolated or subsecond flush sequence cannot reload the media");
        return SplitStorm(1250, 33, 18, 20, split);
    }
    Check(ReplayStorm(false) == AudioRepair.Realign && ReplayStorm(true) == AudioRepair.Reopen,
        "Only a split stream showing persistent paired drops, flushes and drift skips the ineffective seek");
    storm.Complete(1250, AudioRepair.Reopen, applied: true);
    Check(Enumerable.Range(1, 120).All(i => SplitStorm(1250+i*200,33+i*7,18+i*4,20+i*4) == AudioRepair.None),
        "A direct reopen consumes the same per-load budget as an escalated reopen");
    storm.Reset();
    Check(SplitStorm(100,0,0,0) == AudioRepair.None && SplitStorm(200,50,20,20) == AudioRepair.None &&
        SplitStorm(550,51,20,20) == AudioRepair.None && SplitStorm(850,52,20,20) == AudioRepair.None &&
        SplitStorm(1300,53,21,21) == AudioRepair.Realign, "One large initial burst never skips the lighter repair");
    storm.Reset();
    Check(Enumerable.Range(1, 24).All(i => SplitStorm(i*240, i*12, i*6, i*6,
        controls: i/5, ready: i%7 != 0) == AudioRepair.None),
        "Control changes, unready input and seeks split a burst into unrelated samples");

    var audioClock = new AudioClockRecovery();
    AudioRepair SampleLoss(long ms, long late, bool ready = true, long flush = 0, long media = 3, long controls = 1) =>
        audioClock.Observe(ms, new(media, controls, late, flush, 0, flush), ready);
    Check(SampleLoss(1000, 50) == AudioRepair.None && SampleLoss(2200, 50) == AudioRepair.None &&
          SampleLoss(2300, 150, false) == AudioRepair.None && SampleLoss(2400, 150) == AudioRepair.None,
        "Startup bursts and losses while seeking or buffering cannot force an audio clock reset");
    Check(SampleLoss(3000, 155) == AudioRepair.None && SampleLoss(3400, 161) == AudioRepair.None &&
          SampleLoss(3800, 168) == AudioRepair.None && SampleLoss(4200, 173) == AudioRepair.Realign,
        "Continued audio loss calls for a same-position repair first");
    audioClock.Complete(4200, AudioRepair.Realign, false);
    Check(Enumerable.Range(1, 9).Select(i => SampleLoss(4200 + i * 300, 173 + i * 5)).ToArray()[^1] == AudioRepair.Realign,
        "A user command that wins the native queue does not spend the repair attempt");
    audioClock.Complete(6900, AudioRepair.Realign, true);
    Check(Enumerable.Range(1, 25).All(i => SampleLoss(6900 + i * 300, 218 + i * 5) == AudioRepair.None),
        "A settling realignment cannot immediately trigger a reload");
    Check(SampleLoss(14700, 360, controls: 2) == AudioRepair.None &&
          SampleLoss(15000, 380, ready: false, controls: 2) == AudioRepair.None &&
          SampleLoss(15300, 390, controls: 3) == AudioRepair.None &&
          Enumerable.Range(1, 11).Select(i => SampleLoss(15300 + i * 200, 390 + i * 6, flush: i * 3, controls: 3)).ToArray()[^1] == AudioRepair.Reopen,
        "Repeated loss and flush after a fresh window permits one resolved-input restart");
    audioClock.Complete(17500, AudioRepair.Reopen, true);
    Check(Enumerable.Range(1, 200).All(i => SampleLoss(17500 + i * 300, i * 9, flush: i * 3, media: 4) == AudioRepair.None),
        "Media generation changes caused by recovery cannot create a repair loop");
    audioClock.Reset();
    Check(Enumerable.Range(1, 100).All(i => SampleLoss(i * 300, i % 4 == 0 ? 90 : 0, flush: i, controls: i / 3) == AudioRepair.None),
        "Counter resets and frequent user changes discard stale loss windows");
    audioClock.Reset();
    audioClock.Complete(3000, AudioRepair.Realign, applied: true);
    audioClock.Complete(12700, AudioRepair.Reopen, applied: false, failed: true);
    Check(Enumerable.Range(1, 100).All(i => SampleLoss(12700 + i * 300, i * 12, flush: i * 9) == AudioRepair.None),
        "A throwing reopen also spends the restart budget and cannot form a repair loop");
    Check(PlayerService.EligibleForAudioRepair(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "http://127.0.0.1/session/movie.mp4" }) &&
          !PlayerService.EligibleForAudioRepair(new PlaybackRequest { Kind = PlaybackKind.Live, Url = "https://example.org/movie.mp4" }) &&
          !PlayerService.EligibleForAudioRepair(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://example.org/list.m3u8?key=1" }) &&
          !PlayerService.EligibleForAudioRepair(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://example.org/list.mpd" }) &&
          !PlayerService.EligibleForAudioRepair(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://example.org/file", UsesNativeAdaptiveBitrate = true }),
        "Clock repair does not compete with live, HLS or adaptive clocks");
    var splitInput = new PlaybackRequest { Kind = PlaybackKind.Vod, MainVideoHeight = 1440, AudioTracks = [new Uri("https://example.org/audio.m4a")] };
    Check(PlayerService.NetworkCacheFor(splitInput, true, 2500, false) == 4800 &&
          PlayerService.NetworkCacheFor(splitInput, true, 8000, true) == 8000 &&
          PlayerService.NetworkCacheFor(splitInput, false, 2500, false) == 2500 &&
          PlayerService.NetworkCacheFor(new() { Kind = PlaybackKind.Live }, true, 900, false) == 900,
        "Split high-rate inputs get a packet reserve without shrinking explicit buffers or changing live latency");

    var diagLogPath = Path.Combine(AppPaths.Root, "diagnostic.log");
    Diagnostics.Log("reset-writer-before");
    Diagnostics.ResetWriter();
    if (File.Exists(diagLogPath)) File.Delete(diagLogPath);
    Diagnostics.Log("reset-writer-after");
    Diagnostics.ResetWriter();
    Check(File.Exists(diagLogPath) && File.ReadAllText(diagLogPath).Contains("reset-writer-after", StringComparison.Ordinal),
        "Diagnostics.ResetWriter cleanly reopens diagnostic.log on disk after log cleanup");
}

// --- 2.1.3 Regressions: Storage VideoCache+Details, Clarity 96B Shader, Local Playlist, LUTs & Synergy ---
{
    // Item 1: ParseNetwork HLS/proxy bypass. The audio fault classification and dead-aout recovery threshold that
    // were checked here drove the removed self-healing strategies (see the 2.1.8 block at the end of the script).
    Check(!PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/live.m3u8" }, false) &&
          !PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "http://127.0.0.1:12345/proxy/1" }, true) &&
          PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/movie.mp4" }, false),
        "PlayerService skips Media.Parse(ParseNetwork) on HLS manifests and local loopback proxy URLs");

    // Item 2: VideoCache (disk + cast-* + outgoing-cast + memory) & detailed inspection visualization
    var vidCacheDir = AppPaths.VideoCache;
    var magDir = Path.Combine(AppPaths.Root, "cache", "magnet");
    var castSubDir = Path.Combine(AppPaths.Root, "cache", "cast-session42");
    var outCastDir = Path.Combine(AppPaths.Root, "cache", "outgoing-cast");
    Directory.CreateDirectory(vidCacheDir);
    Directory.CreateDirectory(magDir);
    Directory.CreateDirectory(castSubDir);
    Directory.CreateDirectory(outCastDir);
    await File.WriteAllBytesAsync(Path.Combine(vidCacheDir, "seg.ts"), new byte[2048]);
    await File.WriteAllBytesAsync(Path.Combine(magDir, "tor.dat"), new byte[1024]);
    await File.WriteAllBytesAsync(Path.Combine(castSubDir, "chunk.bin"), new byte[4096]);
    await File.WriteAllBytesAsync(Path.Combine(outCastDir, "relay.mp4"), new byte[512]);
    var memCleared = false;
    var cleanupDb = new DatabaseService();
    var vCleanup = new CleanupService(cleanupDb)
    {
        ReadVideoMemoryCache = () => (3072L, 1, [("内存流缓存 #1", "HLS 预取", 3072L)]),
        ClearVideoMemoryCache = () => { memCleared = true; return (3072L, 1); }
    };
    var vUsage = await vCleanup.MeasureStorageSnapshotAsync();
    var vScan = await vCleanup.ScanAsync(CancellationToken.None);
    var vCat = vScan.FirstOrDefault(c => c.Id == CleanupService.VideoCache);
    var vTempCat = vScan.FirstOrDefault(c => c.Id == CleanupService.AppTemporary);
    var (_, _, vDetails) = await vCleanup.InspectDetailsAsync(CleanupService.VideoCache);
    Check(vUsage.VideoCacheDiskBytes >= 7680 && vUsage.VideoCacheMemoryBytes == 3072 &&
          vCat is { IsSafe: true, Files: >= 5, Items.Count: >= 5 } &&
          vTempCat is { Files: 0 } &&
          vDetails.Any(d => d.Name == "内存流缓存 #1") &&
          vDetails.Any(d => d.Name == "chunk.bin"),
        "CleanupService measures disk+cast+magnet+outgoing+RAM video cache without AppTemporary double-counting and exposes detailed items");

    var vCleanRes = await vCleanup.CleanAsync([CleanupService.VideoCache], null, CancellationToken.None);
    Check(memCleared && vCleanRes.FreedBytes >= 10752 && !File.Exists(Path.Combine(castSubDir, "chunk.bin")),
        "CleanupService cleans both disk video caches (including cast-* subdirs) and live RAM caches");

    // Item 3: 96-byte HLSL ConstantBuffer alignment + shader bytecode compilation
    Check(NativeShaderCompiler.RenderSettingsByteSize == 96 &&
          NativeShaderCompiler.RenderSettingsByteSize % 16 == 0 &&
          NativeShaderCompiler.VertexShader.Length > 0 &&
          NativeShaderCompiler.PixelShader.Length > 0,
        "EnhancedVideo.hlsl compiles cleanly under D3DCompile ps_4_0 and matches 96-byte 16B-aligned VideoRenderSettings");

    // Item 4: Multi-file / file URI launch args & sibling folder natural playlist sorting
    var localFixtureDir = Directory.CreateDirectory(Path.Combine(args[0], "local-playlist-fixture")).FullName;
    var ep10 = Path.Combine(localFixtureDir, "Show EP10.mp4");
    var ep2 = Path.Combine(localFixtureDir, "Show EP2.mp4");
    var ep1 = Path.Combine(localFixtureDir, "Show EP1.mp4");
    var nonMedia = Path.Combine(localFixtureDir, "notes.txt");
    await File.WriteAllBytesAsync(ep10, new byte[64]);
    await File.WriteAllBytesAsync(ep2, new byte[64]);
    await File.WriteAllBytesAsync(ep1, new byte[64]);
    await File.WriteAllTextAsync(nonMedia, "ignore");
    var parsedArgs = LocalMediaService.NormalizeLaunchArguments([new Uri(ep2).AbsoluteUri, ep10, ep2, nonMedia]);
    Check(parsedArgs.Count == 2 && parsedArgs[0] == ep2 && parsedArgs[1] == ep10,
        "LocalMediaService.NormalizeLaunchArguments handles file:// URIs, deduplicates, and filters non-media");
    var siblingReq = LocalMediaService.CreateRequest(ep2);
    Check(siblingReq.Lines.Count == 1 &&
          siblingReq.Lines[0].Episodes.Count == 3 &&
          siblingReq.Lines[0].Episodes[0].Name == "Show EP1" &&
          siblingReq.Lines[0].Episodes[1].Name == "Show EP2" &&
          siblingReq.Lines[0].Episodes[2].Name == "Show EP10" &&
          siblingReq.EpisodeIndex == 1,
        "LocalMediaService.CreateRequest auto-builds naturally sorted sibling playlist with accurate active index");

    // Items 5 & 6: VideoColorRestorer LUT accuracy, SmartPlaybackOrchestrator cross-feature synergy, & pooled buffers
    var maxPqErr = 0.0;
    var maxHlgErr = 0.0;
    foreach (var code in new[] { 64, 128, 256, 512, 768, 940, 1023 })
    {
        var exactPq = VideoColorMath.PqInverse(code / 1023.0);
        var lutPq = VideoColorRestorer.LookupPqInverseNits(code);
        if (exactPq > 0.01) maxPqErr = Math.Max(maxPqErr, Math.Abs(lutPq - exactPq) / exactPq);

        var hlgScene = VideoColorMath.HlgInverse(code / 1023.0) / 1000.0;
        var exactHlg = Math.Pow(Math.Max(1e-6, hlgScene), 1.2) * 1000.0;
        var lutHlg = VideoColorRestorer.LookupHlgNits(code);
        if (exactHlg > 0.01) maxHlgErr = Math.Max(maxHlgErr, Math.Abs(lutHlg - exactHlg) / exactHlg);
    }
    Check(maxPqErr < 1e-9 && maxHlgErr < 1e-9,
        "VideoColorRestorer PQ/HLG 10-bit LUT matches exact analytical curve with zero drift");

    var queuedSdr = new SmartPlaybackContext(default, true, VideoColorKind.Sdr, false, 0, false, 0, 0, true, PreferFrameQueue: true);
    var plainVideo = SmartPlaybackOrchestrator.Evaluate(queuedSdr);
    Check(SmartPlaybackOrchestrator.NeedsFrameQueue(0x8086, 0x7d67, 0x0020_0000_0065_208c) &&
          SmartPlaybackOrchestrator.NeedsFrameQueue(0x8086, 0x7d67, 0x0020_0000_0065_229c) &&
          !SmartPlaybackOrchestrator.NeedsFrameQueue(0x8086, 0x7d67, 0x0020_0000_0065_208d) &&
          !SmartPlaybackOrchestrator.NeedsFrameQueue(0x8086, 0x7d67, 0x0020_0000_0065_229d) &&
          !SmartPlaybackOrchestrator.NeedsFrameQueue(0x8086, 0x7d68, 0x0020_0000_0065_229c) &&
          !SmartPlaybackOrchestrator.NeedsFrameQueue(0x8086, 0x7d68, 0x0020_0000_0065_208c) &&
          plainVideo is { UseCustomRenderer: true, UseFrameQueue: true, SkipNativeVideoViewPreInit: true, ClarityBoost: 1 } &&
          !SmartPlaybackOrchestrator.Evaluate(queuedSdr with { PreferFrameQueue = false }).UseCustomRenderer &&
          !SmartPlaybackOrchestrator.Evaluate(queuedSdr with { SourceColorKind = VideoColorKind.Hdr10 }).UseFrameQueue &&
          !SmartPlaybackOrchestrator.Evaluate(queuedSdr with { IsHighResolution = true }).UseCustomRenderer,
        "D3D11 fence compatibility is scoped to a tested adapter, driver and SDR without changing clarity or HDR");

    Check(SmartPlaybackOrchestrator.FitsClarity(1920, 1080) && SmartPlaybackOrchestrator.FitsClarity(1080, 1920) &&
          SmartPlaybackOrchestrator.FitsClarity(1920, 800) && !SmartPlaybackOrchestrator.FitsClarity(1920, 1081) &&
          !SmartPlaybackOrchestrator.FitsClarity(2048, 858) && !SmartPlaybackOrchestrator.FitsClarity(1440, 2560) &&
          !SmartPlaybackOrchestrator.FitsClarity(0, 720) && !SmartPlaybackOrchestrator.FitsClarity(1440, 1440),
        "Clarity considers actual visible source dimensions up to landscape or portrait 1080p");
    var restored4kPlan = SmartPlaybackOrchestrator.Evaluate(new(
        new PlaybackFeatureFlags(true, true, true, true, true),
        DisplayIsHdr: false, VideoColorKind.Hdr10, IsHighResolution: true,
        AdaptiveDowngradeSteps: 2, WeakNetworkActive: true, GpuFrameCostMs: 8.0, GpuFrameBudgetMs: 15.0, IsNetworkStream: true));
    var clarityDowngradePlan = SmartPlaybackOrchestrator.Evaluate(new(
        new PlaybackFeatureFlags(true, true, true, true, true),
        DisplayIsHdr: true, VideoColorKind.Hdr10, IsHighResolution: true,
        AdaptiveDowngradeSteps: 2, WeakNetworkActive: true, GpuFrameCostMs: 8.0, GpuFrameBudgetMs: 15.0, IsNetworkStream: true));
    var locked4kPlan = SmartPlaybackOrchestrator.Evaluate(new(
        new PlaybackFeatureFlags(true, true, false, true, false),
        DisplayIsHdr: true, VideoColorKind.Hdr10, IsHighResolution: true,
        AdaptiveDowngradeSteps: 0, WeakNetworkActive: true, GpuFrameCostMs: 0, GpuFrameBudgetMs: 0, IsNetworkStream: true));
    var gpuGuardPlan = SmartPlaybackOrchestrator.Evaluate(new(
        new PlaybackFeatureFlags(false, false, true, false, true),
        DisplayIsHdr: false, VideoColorKind.Sdr, IsHighResolution: false,
        AdaptiveDowngradeSteps: 2, WeakNetworkActive: false, GpuFrameCostMs: 18.0, GpuFrameBudgetMs: 15.0, IsNetworkStream: false));
    var native4kPlan = SmartPlaybackOrchestrator.Evaluate(new(
        new PlaybackFeatureFlags(false, true, true, true, true),
        DisplayIsHdr: false, VideoColorKind.Sdr, IsHighResolution: true,
        AdaptiveDowngradeSteps: 0, WeakNetworkActive: false, GpuFrameCostMs: 0, GpuFrameBudgetMs: 15.0, IsNetworkStream: true));
    Check(!native4kPlan.UseCustomRenderer && !native4kPlan.SkipNativeVideoViewPreInit && gpuGuardPlan.UseCustomRenderer &&
          !clarityDowngradePlan.UseCustomRenderer && clarityDowngradePlan.OutputHdr10 &&
          !clarityDowngradePlan.SkipNativeVideoViewPreInit && clarityDowngradePlan.ClarityBoost == 1 &&
          restored4kPlan.UseCustomRenderer && !restored4kPlan.OutputHdr10 && restored4kPlan.ClarityBoost == 1 &&
          restored4kPlan.ProxyGlobalCacheCapBytes == 128L * 1024 * 1024 &&
          restored4kPlan.ProxyOwnerCacheCapBytes == 72L * 1024 * 1024 &&
          clarityDowngradePlan.PauseRemoteSeekThumbnails &&
          locked4kPlan.TargetBufferSeconds >= 36.0 &&
          gpuGuardPlan.EnhancementScaleCap <= 0.65 && gpuGuardPlan.ClarityBoost <= 1.15,
        "SmartPlaybackOrchestrator keeps 4K native or color-only, limits detail enhancement to FHD and coordinates memory and GPU budgets");

    using (var segBuf = new ProgressiveSegmentBuffer())
    {
        var payload = new byte[150_000];
        Random.Shared.NextBytes(payload);
        segBuf.Start(payload.Length, "video/mp2t");
        segBuf.Append(payload.AsSpan(0, 70_000));
        segBuf.Append(payload.AsSpan(70_000));
        segBuf.Complete();
        await using var reader = segBuf.OpenStream();
        using var ms = new MemoryStream();
        await reader.CopyToAsync(ms);
        Check(ms.ToArray().SequenceEqual(payload), "ProgressiveSegmentBuffer pooled chunks round-trip multi-chunk payload accurately");
    }

    using var cacheHttp = new HttpClient();
    using var blockCacheGate = new SemaphoreSlim(2);
    using var blkCache = new CloudBlockCache(cacheHttp, new Uri("https://example.invalid/v.mp4"), new Uri("https://example.invalid/v.mp4"),
        new Dictionary<string, string>(), 32L * 1024 * 1024, "video/mp4", null, 1024 * 1024, 2, blockCacheGate, null, null, CancellationToken.None,
        maxCacheBytes: CloudBlockCache.DefaultAudioMaxCacheBytes);
    blkCache.SetMaxBytes(8 * 1024 * 1024);
    var (freedBlocks, _) = blkCache.ClearCachedBlocks();
    Check(freedBlocks == 0 && blkCache.BlockSize == 1024 * 1024, "CloudBlockCache audio cap, dynamic max-byte update, and cleanup work safely");
}

// --- Static XAML/C# Resource Integrity & 3-Theme Parity Gate ---
{
    var tvSrcRoot = Path.Combine(Directory.GetCurrentDirectory(), "src", "TV");
    Check(Directory.Exists(tvSrcRoot), "Source tree src/TV exists for static XAML resource verification");

    var xamlFiles = Directory.EnumerateFiles(tvSrcRoot, "*.xaml", SearchOption.AllDirectories)
        .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                    !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    var csFiles = Directory.EnumerateFiles(tvSrcRoot, "*.cs", SearchOption.AllDirectories)
        .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                    !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    // 1. Tokens.xaml Default / Light / HighContrast 3-theme parity check
    var tokensDoc = XDocument.Load(Path.Combine(tvSrcRoot, "Styles", "Tokens.xaml"));
    XNamespace winuiNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    var themeKeySets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    foreach (var td in tokensDoc.Descendants(winuiNs + "ResourceDictionary"))
    {
        var themeName = td.Attribute(xNs + "Key")?.Value;
        if (themeName is not ("Default" or "Light" or "HighContrast")) continue;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in td.Elements())
        {
            if (entry.Attribute(xNs + "Key")?.Value is { Length: > 0 } k) keys.Add(k);
        }
        themeKeySets[themeName] = keys;
    }
    var defaultThemeKeys = themeKeySets.GetValueOrDefault("Default") ?? new HashSet<string>(StringComparer.Ordinal);
    var lightThemeKeys = themeKeySets.GetValueOrDefault("Light") ?? new HashSet<string>(StringComparer.Ordinal);
    var hcThemeKeys = themeKeySets.GetValueOrDefault("HighContrast") ?? new HashSet<string>(StringComparer.Ordinal);
    var parityIssues = new List<string>();
    foreach (var k in defaultThemeKeys.Except(lightThemeKeys)) parityIssues.Add($"Light missing {k}");
    foreach (var k in lightThemeKeys.Except(defaultThemeKeys)) parityIssues.Add($"Light extra {k}");
    foreach (var k in defaultThemeKeys.Except(hcThemeKeys)) parityIssues.Add($"HighContrast missing {k}");
    foreach (var k in hcThemeKeys.Except(defaultThemeKeys)) parityIssues.Add($"HighContrast extra {k}");
    Check(defaultThemeKeys.Count > 0 && parityIssues.Count == 0,
        parityIssues.Count == 0
            ? "Tokens.xaml Default, Light, and HighContrast ThemeDictionaries have 1:1 key parity"
            : "Tokens.xaml ThemeDictionary parity mismatch: " + string.Join("; ", parityIssues));

    // 2. All XAML & C# resource key references must resolve in global dictionaries, file-local resources, or WinUI system allowlist
    var globalResourceFiles = xamlFiles.Where(p =>
        Path.GetFileName(p).Equals("App.xaml", StringComparison.OrdinalIgnoreCase) ||
        p.Contains($"{Path.DirectorySeparatorChar}Styles{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)).ToArray();

    var globalKeys = new HashSet<string>(StringComparer.Ordinal);
    var xmlCommentRegex = new Regex(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    var xKeyRegex = new Regex(@"x:Key=""([^""]+)""", RegexOptions.Compiled);
    var markupResRegex = new Regex(@"\{(StaticResource|ThemeResource)\s+([^}\s,]+)\}", RegexOptions.Compiled);
    var appResRegex = new Regex(@"Application\.Current\.Resources\[""([^""]+)""\]", RegexOptions.Compiled);

    foreach (var gf in globalResourceFiles)
    {
        var stripped = xmlCommentRegex.Replace(File.ReadAllText(gf), "");
        foreach (Match m in xKeyRegex.Matches(stripped)) globalKeys.Add(m.Groups[1].Value);
    }

    var winUiSystemKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "DefaultButtonStyle", "DefaultComboBoxStyle", "DefaultContentDialogStyle",
        "DefaultPasswordBoxStyle", "DefaultTextBoxStyle", "DefaultToggleButtonStyle",
        "TextControlCommandBarSelectionFlyout",
        "SystemColorHighlightColor", "SystemColorHighlightTextColor", "SystemColorHotlightColor",
        "SystemColorWindowColor", "SystemColorWindowTextColor",
        "TextControlBorderThemeThickness", "TextControlSelectionHighlightColor",
        "AccentButtonBackground", "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed",
        "AccentButtonBorderBrush", "AccentButtonBorderBrushPointerOver", "AccentButtonBorderBrushPressed",
        "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed",
        "ContentDialogMaxWidth"
    };

    var missingRefs = new List<string>();
    foreach (var xf in xamlFiles)
    {
        var stripped = xmlCommentRegex.Replace(File.ReadAllText(xf), "");
        var localKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in xKeyRegex.Matches(stripped)) localKeys.Add(m.Groups[1].Value);
        var rel = Path.GetRelativePath(tvSrcRoot, xf);
        foreach (Match m in markupResRegex.Matches(stripped))
        {
            var key = m.Groups[2].Value;
            if (!globalKeys.Contains(key) && !localKeys.Contains(key) && !winUiSystemKeys.Contains(key))
                missingRefs.Add($"{rel}: {m.Groups[1].Value} {key}");
        }
    }
    foreach (var cf in csFiles)
    {
        var text = File.ReadAllText(cf);
        var rel = Path.GetRelativePath(tvSrcRoot, cf);
        foreach (Match m in markupResRegex.Matches(text))
        {
            var key = m.Groups[2].Value;
            if (!globalKeys.Contains(key) && !winUiSystemKeys.Contains(key))
                missingRefs.Add($"{rel}: {m.Groups[1].Value} {key}");
        }
        foreach (Match m in appResRegex.Matches(text))
        {
            var key = m.Groups[1].Value;
            if (!globalKeys.Contains(key) && !winUiSystemKeys.Contains(key))
                missingRefs.Add($"{rel}: AppRes {key}");
        }
    }
    Check(missingRefs.Count == 0,
        missingRefs.Count == 0
            ? "All XAML and C# StaticResource/ThemeResource/Resources references resolve cleanly"
            : "Unresolved XAML/C# resource keys: " + string.Join("; ", missingRefs.Distinct()));

    // 3. Inline DataTemplate passed to XamlReader.Load parses as well-formed XML
    var inlineTemplateRegex = new Regex(@"<DataTemplate\s+xmlns=""http://schemas\.microsoft\.com/winfx/2006/xaml/presentation""[\s\S]*?</DataTemplate>", RegexOptions.Compiled);
    var parsedTemplates = 0;
    foreach (var cf in csFiles)
    {
        foreach (Match m in inlineTemplateRegex.Matches(File.ReadAllText(cf)))
        {
            _ = XDocument.Parse(m.Value);
            parsedTemplates++;
        }
    }
    Check(parsedTemplates >= 1, "Inline XamlReader DataTemplates parse as valid XML");
}

// 2.1.5 comprehensive audit regressions
{
    // 1. HlsVodClock never freezes on unmarked/shifted PTS resets (prevents false StalledClock restarts)
    var auditTimeline = new HlsVodTimeline(120_000, [0, 30_000, 90_000]);
    var auditClock = new HlsVodClock();
    var p1 = auditClock.Observe(auditTimeline, 24_000);
    var p2 = auditClock.Observe(auditTimeline, 35_000); // crosses unmarked/shifted boundary
    var p3 = auditClock.Observe(auditTimeline, 2_000);  // raw PTS resets to 2s after 35s
    var p4 = auditClock.Observe(auditTimeline, 4_500);  // advances 2.5s
    Check(p1 == 24_000 && p2 == 35_000 && p3 >= p2 && p4 > p3,
        "HlsVodClock continues advancing monotonically on unmarked/shifted PTS resets without freezing");

    // 2. PlaybackPositionSync settles immediately when seek lands on preceding keyframe
    var sync = new PlaybackPositionSync();
    sync.Begin(targetMs: 120_000, beforeMs: 10_000, nowMs: 1_000);
    var stillWaiting = sync.AwaitingPosition(reportedMs: 118_500, ready: true, rate: 1.0f, nowMs: 1_150);
    Check(!stillWaiting,
        "PlaybackPositionSync settles immediately when seek lands within preceding keyframe neighborhood");

    // 3. MediaColorProbe: DV Profile 8.4 HLG (blCompat == 4) & oversized moov box prefix descent
    static byte[] Box(string fourCc, byte[] payload, uint? overrideSize = null)
    {
        var size = overrideSize ?? (uint)(8 + payload.Length);
        var buf = new byte[8 + payload.Length];
        buf[0] = (byte)(size >> 24); buf[1] = (byte)(size >> 16); buf[2] = (byte)(size >> 8); buf[3] = (byte)size;
        Encoding.ASCII.GetBytes(fourCc, 0, 4, buf, 4);
        Buffer.BlockCopy(payload, 0, buf, 8, payload.Length);
        return buf;
    }
    var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom\0\0\x02\0isom"));
    // dvcC payload: major=1, minor=0, profile=8 (bits 15..9 of bytes 2..3 => 8<<1 = 16), blCompat=4 (top 4 bits of byte 4 => 0x40)
    var dvccPayload = new byte[] { 1, 0, 0x10, 0x00, 0x40, 0x00, 0x00, 0x00 };
    var dvcc = Box("dvcC", dvccPayload);
    var oversizedMoov = Box("moov", dvcc, overrideSize: 900_000); // larger than buffer
    var mp4Sample = new byte[ftyp.Length + oversizedMoov.Length];
    Buffer.BlockCopy(ftyp, 0, mp4Sample, 0, ftyp.Length);
    Buffer.BlockCopy(oversizedMoov, 0, mp4Sample, ftyp.Length, oversizedMoov.Length);
    var probedDv84 = MediaColorProbe.ProbeBytes(mp4Sample);
    Check(probedDv84.ColorKind == VideoColorKind.Hlg && probedDv84.DolbyProfile == 8 && probedDv84.DolbyBlCompat == 4,
        "MediaColorProbe descends into oversized moov prefix and classifies DV Profile 8.4 (blCompat=4) as HLG");

    var visualSample = new byte[86];
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(visualSample.AsSpan(24, 2), 3840);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(visualSample.AsSpan(26, 2), 1608);
    var stsdPayload = new byte[8 + 8 + visualSample.Length];
    Buffer.BlockCopy(Box("avc1", visualSample), 0, stsdPayload, 8, 8 + visualSample.Length);
    var dimensionStbl = Box("stbl", Box("stsd", stsdPayload));
    var dimensionMoov = Box("moov", Box("trak", Box("mdia", Box("minf", dimensionStbl))));
    var dimensionFtyp = Box("ftyp", Encoding.ASCII.GetBytes("isom"));
    var dimensionMp4 = new byte[dimensionFtyp.Length + dimensionMoov.Length];
    Buffer.BlockCopy(dimensionFtyp, 0, dimensionMp4, 0, dimensionFtyp.Length);
    Buffer.BlockCopy(dimensionMoov, 0, dimensionMp4, dimensionFtyp.Length, dimensionMoov.Length);
    var dimensionProbe = MediaColorProbe.ProbeBytes(dimensionMp4);
    Check(dimensionProbe.Width == 3840 && dimensionProbe.Height == 1608,
        "MediaColorProbe reads MP4 visual sample dimensions before playback for native 4K renderer selection");
    var mkvDimensions = MediaColorProbe.ProbeBytes([0x1A, 0x45, 0xDF, 0xA3, 0xE1, 0x8A, 0xB0, 0x82, 0x0F, 0x00, 0xBA, 0x82, 0x06, 0x48]);
    Check(mkvDimensions.Width == 3840 && mkvDimensions.Height == 1608,
        "MediaColorProbe reads bounded EBML video dimensions for native 4K MKV renderer selection");
    {
        var unsupported = new byte[2 * 188];
        unsupported[0] = unsupported[188] = 0x47;
        unsupported[1] = 0x80; // TEI
        using var segment = new MemoryStream(unsupported);
        using var preview = new HlsAvcPreview(6_000, 850, 1);
        var rejected = await preview.ReadAsync(segment, CancellationToken.None);
        Check(rejected.Frame == null && rejected.Data != null && rejected.Data.SequenceEqual(unsupported),
            "An invalid TS returns unmodified bytes to the fallback without guessing a frame time");
        segment.Position = 0;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var stopped = false;
        try { await preview.ReadAsync(segment, cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped && segment.Position == 0, "An abandoned hover never consumes another segment");

        using var localProbe = new LocalPreviewFixture();
        using var localHttp = new SourceHttpClient(localProbe);
        var agent = SeekThumbnailService.SegmentPreviewUserAgent;
        var local = new Uri("http://127.0.0.1:29455/test");
        static Task<int> ReadMarker(Stream stream, CancellationToken token) => Task.FromResult(stream.ReadByte());
        var marker = await localHttp.ReadLocalMediaAsync(local, agent, ReadMarker, CancellationToken.None);
        var denied = false;
        try { await localHttp.ReadLocalMediaAsync(new Uri(local, "redirect"), agent, ReadMarker, CancellationToken.None); }
        catch (HttpRequestException) { denied = true; }
        Check(marker == 0x47 && denied && localProbe.Calls == 2 && localProbe.AllPreview,
            "Incremental preview reads use the segment user agent and cannot follow a redirect to another port");
    }
    var previewPlaylist = "#EXTM3U\n#EXT-X-VERSION:3\n" +
        string.Concat(Enumerable.Range(0, 12).Select(i => $"#EXTINF:10,\nsegment{i}.ts\n")) + "#EXT-X-ENDLIST\n";
    var preview95 = HlsManifest.FindPreviewSegment(previewPlaylist, new Uri("https://media.example.invalid/low.m3u8"), 95_000);
    var preview99 = HlsManifest.FindPreviewSegment(previewPlaylist, new Uri("https://media.example.invalid/low.m3u8"), 99_000);
    Check(preview95 == new HlsPreviewSegment("https://media.example.invalid/segment9.ts", 90_000) &&
          preview99 == new HlsPreviewSegment("https://media.example.invalid/segment10.ts", 100_000) &&
          HlsManifest.FindPreviewSegment(previewPlaylist.Replace("#EXT-X-ENDLIST", "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXT-X-ENDLIST"),
              new Uri("https://media.example.invalid/low.m3u8"), 99_000) is null,
        "HLS preview selects a real containing or near-future MPEG-TS segment and preserves encrypted-stream fallback");
    {
        var origin = new Uri("http://127.0.0.1:12345/media/test.m3u8");
        var keyed = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:255\n#EXT-X-KEY:METHOD=AES-128,URI=\"k1\"\n" +
            "#EXTINF:4,\na.ts\n#EXTINF:4,\nb.ts\n#EXT-X-KEY:METHOD=AES-128,URI=\"k2\",IV=0x00112233445566778899aabbccddeeff\n" +
            "#EXTINF:4,\nc.ts\n#EXT-X-KEY:METHOD=NONE\n#EXTINF:4,\nd.ts\n#EXT-X-ENDLIST\n";
        var second = HlsManifest.FindPreviewSegment(keyed, origin, 4000);
        var third = HlsManifest.FindPreviewSegment(keyed, origin, 7100);
        Check(second?.Key == new Uri(origin, "k1") && second.IV is { Length: 16 } &&
              Convert.ToHexString(second.IV) == "00000000000000000000000000000100" &&
              third?.Key == new Uri(origin, "k2") && third.IV is not null &&
              Convert.ToHexString(third.IV) == "00112233445566778899AABBCCDDEEFF" &&
              HlsManifest.FindPreviewSegment(keyed, origin, 13000) is { Key: null, IV: null, StartMs: 12000 },
            "HLS preview honors media sequence carry, key rotation, explicit IV and METHOD=NONE");
        Check(HlsManifest.FindPreviewSegment(keyed.Replace("k1", "http://127.0.0.1:12346/k"), origin, 0) is null &&
              HlsManifest.FindPreviewSegment(keyed.Replace("AES-128", "SAMPLE-AES"), origin, 0) is null &&
              HlsManifest.FindPreviewSegment(keyed.Replace("0x0011", "0x00ZZ"), origin, 8000) is null &&
              HlsManifest.FindPreviewSegment(keyed.Replace("a.ts", "https://other.invalid/a.ts"), origin, 0) is null,
            "HLS preview rejects foreign key and segment origins, unsupported methods and malformed IVs");
    }
    var mdatBox = Box("mdat", new byte[600 * 1024]);
    var remoteMp4 = new byte[dimensionFtyp.Length + mdatBox.Length + dimensionMoov.Length];
    Buffer.BlockCopy(dimensionFtyp, 0, remoteMp4, 0, dimensionFtyp.Length);
    Buffer.BlockCopy(mdatBox, 0, remoteMp4, dimensionFtyp.Length, mdatBox.Length);
    Buffer.BlockCopy(dimensionMoov, 0, remoteMp4, dimensionFtyp.Length + mdatBox.Length, dimensionMoov.Length);
    var remoteRangeFixture = new RemoteMediaRangeFixture(remoteMp4);
    using (var rangeHttp = new SourceHttpClient(remoteRangeFixture))
    {
        var rangeUri = new Uri("https://media.example.invalid/4k.mp4");
        var head = await rangeHttp.ReadMediaRangeAsync(rangeUri, 0, 512 * 1024 - 1, maxBytes: 512 * 1024,
            cancellationToken: CancellationToken.None);
        Check(head is not null && head.TotalLength == remoteMp4.Length && head.Content.Length == 512 * 1024 &&
              MediaColorProbe.TryFindMp4MoovRange(head.Content, head.TotalLength.Value, 512 * 1024, out var moovOffset, out var moovLength),
            "Remote media probe reads a bounded head and locates a tail MP4 moov box");
        if (head is not null && MediaColorProbe.TryFindMp4MoovRange(head.Content, remoteMp4.Length, 512 * 1024, out var offset, out var length))
        {
            var moov = await rangeHttp.ReadMediaRangeAsync(rangeUri, offset, offset + length - 1,
                cancellationToken: CancellationToken.None);
            Check(moov is not null && MediaColorProbe.ProbeMp4Metadata(moov.Content).Height == 1608,
                "Remote media probe obtains 4K dimensions from a bounded tail Range without downloading mdat");
        }
        var metadataBytesBefore = remoteRangeFixture.BytesSent;
        var remoteInfo = await PlaybackResolver.ProbeRemoteMediaInfoAsync(rangeHttp, rangeUri,
            new Dictionary<string, string>(), CancellationToken.None);
        Check(remoteInfo.Height == 1608 && remoteRangeFixture.BytesSent - metadataBytesBefore <= 512 * 1024 + dimensionMoov.Length,
            "PlaybackResolver completes bounded remote 4K metadata probing without downloading the media body");
    }
    using (var ignoredRangeHttp = new SourceHttpClient(new RemoteMediaRangeFixture(remoteMp4, ignoreTailRange: true)))
    {
        var ignored = await ignoredRangeHttp.ReadMediaRangeAsync(new Uri("https://media.example.invalid/4k.mp4"),
            dimensionFtyp.Length + mdatBox.Length, remoteMp4.Length - 1, cancellationToken: CancellationToken.None);
        Check(ignored is null, "Remote media probe rejects a full-body response when a tail Range is required");
    }

    // 4. SubtitleFileCodec: whitespace-only blank lines & GB18030 decoding
    var srtWithSpaces = "1\r\n00:00:01,000 --> 00:00:03,000\r\n第一句\r\n   \r\n2\r\n00:00:04,000 --> 00:00:06,000\r\n第二句\r\n";
    var parsedCues = SubtitleFileCodec.ParseVttOrSrt(srtWithSpaces);
    Check(parsedCues.Count == 2 && parsedCues[0].Text == "第一句" && parsedCues[1].Text == "第二句",
        "SubtitleFileCodec splits SRT cues across whitespace-only blank lines");
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    var gbPath = Path.Combine(args[0], "gb18030-test.srt");
    File.WriteAllBytes(gbPath, Encoding.GetEncoding(54936).GetBytes(srtWithSpaces));
    var gbCues = SubtitleFileCodec.ParseFile(gbPath);
    Check(gbCues.Count == 2 && gbCues[0].Text == "第一句" && !gbCues[0].Text.Contains('\uFFFD'),
        "SubtitleFileCodec decodes GB18030 Chinese subtitles cleanly without replacement characters");

    // 5. DanmakuBlockList aligned 32-regex limit & newline-inclusive max length check
    var tooManyRegex = Enumerable.Range(0, 33).Select(i => new DanmakuBlockRule($"r{i}", IsRegex: true)).ToList();
    Check(!DanmakuBlockList.TryNormalize(tooManyRegex, out _, out _),
        "DanmakuBlockList rejects more than 32 regex rules to match DanmakuFilter");
    var maxRegex = Enumerable.Range(0, 32).Select(i => new DanmakuBlockRule($"r{i}", IsRegex: true)).ToList();
    Check(DanmakuBlockList.TryNormalize(maxRegex, out var normalizedRegex, out _) && normalizedRegex.Count == 32,
        "DanmakuBlockList accepts up to 32 regex rules");

    // 6. NasShareConnector.IsPathWithinRoot blocks parent '..' traversal
    var rootDir = Path.Combine(args[0], "nas-root");
    var insidePath = Path.Combine(rootDir, "movies", "a.mkv");
    var escapedPath = Path.Combine(rootDir, "..", "secret.txt");
    Check(NasShareConnector.IsPathWithinRoot(insidePath, rootDir) &&
          !NasShareConnector.IsPathWithinRoot(escapedPath, rootDir),
        "NasShareConnector.IsPathWithinRoot canonicalizes paths and rejects '..' traversal");

    // 7. DatabaseService.StripUrlCredentials removes Emby/Jellyfin API keys from backup URLs
    var rawPic = "https://emby.example.invalid:8920/Items/123/Images/Primary?maxWidth=480&api_key=secret123&quality=88&x-emby-token=tok9";
    var cleanedPic = DatabaseService.StripUrlCredentials(rawPic);
    Check(!cleanedPic.Contains("secret123", StringComparison.OrdinalIgnoreCase) &&
          !cleanedPic.Contains("api_key", StringComparison.OrdinalIgnoreCase) &&
          !cleanedPic.Contains("tok9", StringComparison.OrdinalIgnoreCase) &&
          cleanedPic.Contains("maxWidth=480", StringComparison.Ordinal) &&
          cleanedPic.Contains("quality=88", StringComparison.Ordinal),
        "DatabaseService.StripUrlCredentials redacts Emby/Jellyfin tokens while preserving image sizing params");

    // 8. DatabaseService.SaveHistoryAsync preserves known episode duration when initial save passes duration=0
    var durReq = new PlaybackRequest
    {
        Kind = PlaybackKind.Vod, Title = "时长保护测试", SiteKey = "dur-site", VodId = "dur-1",
        Lines = [new PlaybackLine
        {
            Name = "线路1",
            Episodes =
            [
                new Episode { Name = "第1集", Url = "https://example.invalid/ep1.mp4" },
                new Episode { Name = "第2集", Url = "https://example.invalid/ep2.mp4" }
            ]
        }],
        LineIndex = 0, EpisodeIndex = 0, Url = "https://example.invalid/ep1.mp4", Subtitle = "线路1 · 第1集"
    };
    await database.SaveHistoryAsync(durReq, positionMs: 600_000, durationMs: 2_700_000);
    await database.SaveHistoryAsync(durReq, positionMs: 600_000, durationMs: 0);
    var savedDur = await database.GetHistoryEntryAsync(DatabaseService.GetRequestId(durReq));
    var savedEpDur = savedDur is null ? [] : await database.GetWatchedEpisodesAsync(savedDur);
    Check(savedDur is { DurationMs: 2_700_000 } && savedEpDur.Count == 1 && savedEpDur[0].DurationMs == 2_700_000,
        "DatabaseService preserves existing episode duration when a transient save passes duration=0");
}

// 2.1.6 hotfix regressions: post-seek audio clock drift, remote resume settle, weak-network threshold & preview isolation
{
    // 1. Audio resample drift log detection
    Check(PlayerService.IsAudioResampleDriftLog("main", "playback too late (200000): up-sampling") &&
          PlayerService.IsAudioResampleDriftLog("main", "playback too early (-150000): down-sampling") &&
          PlayerService.IsAudioResampleDriftLog("main", "timing screwed (drift: 149999 us): stopping resampling") &&
          !PlayerService.IsAudioResampleDriftLog("main", "picture is too late to be displayed (missing 45 ms)") &&
          !PlayerService.IsAudioResampleDriftLog("d3d11va", "playback too late"),
        "PlayerService.IsAudioResampleDriftLog identifies stuck resampler drift warnings accurately");

    // 2. Real LibVLC in-place audio track teardown + restore preserves playback and timeline without reload
    var resyncPcm = new PlaybackStabilityRegressions.PcmMeter();
    using (var resyncPlayer = resyncPcm.CreatePlayer(decodeToMemory))
    using (var resyncCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    {
        var nativeSeeks = 0;
        resyncPlayer.LibVLC.Log += (_, e) =>
        {
            if (e.Module == "avcodec" && e.Message.StartsWith("DEMUX_SET_TIME:", StringComparison.Ordinal))
                Interlocked.Increment(ref nativeSeeks);
        };
        await resyncPlayer.PlayAsync(new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Title = "音频时钟重同步验证", Url = new Uri(syncWave).AbsoluteUri,
            IsMusic = true, UseAvformatDemuxer = true, StartPositionMs = 4000, KnownDurationMs = 12000
        }, resyncCts.Token);
        PlayerSnapshot snap;
        while (true)
        {
            snap = await resyncPlayer.ReadSnapshotAsync(resyncCts.Token);
            if (snap.State == VLCState.Playing && snap.AudioTrack >= 0 && !snap.PositionPending && snap.TimeMs >= 4000) break;
            await Task.Delay(50, resyncCts.Token);
        }
        var originalTrack = snap.AudioTrack;
        Check(nativeSeeks == 1 && snap.TimeMs < 6000, "History resume opens at the requested audio clock with a single native seek");
        var originalGen = snap.MediaGeneration;
        var timeBefore = snap.TimeMs;
        var disabled = await resyncPlayer.SelectTrackAsync(subtitle: false, id: -1);
        await Task.Delay(120, resyncCts.Token);
        var restored = await resyncPlayer.SelectTrackAsync(subtitle: false, id: originalTrack);
        await Task.Delay(250, resyncCts.Token);
        var afterSnap = await resyncPlayer.ReadSnapshotAsync(resyncCts.Token);
        Check(disabled && restored && afterSnap.State == VLCState.Playing &&
              afterSnap.AudioTrack == originalTrack && afterSnap.MediaGeneration == originalGen &&
              afterSnap.TimeMs > timeBefore,
            "In-place audio track toggle resets LibVLC audio output while continuing avformat playback without reload");
        if (decodeToMemory)
            Check(resyncPcm.Frames > 0 && resyncPcm.HasSignal, "Native avformat resume renders non-silent PCM");
        await resyncPlayer.StopAsync();
    }

    // 3. PlaybackPositionSync remote resume settle window holds past 2.6s while slow 4K seek is still in flight
    var remoteSync = new PlaybackPositionSync();
    remoteSync.Begin(targetMs: 500_000, beforeMs: 200, nowMs: 1_000, settleTimeoutMs: PlaybackPositionSync.RemoteResumeSettleTimeoutMs);
    Check(remoteSync.AwaitingPosition(reportedMs: 450, ready: true, rate: 1.0f, nowMs: 4_500),
        "PlaybackPositionSync holds position pending past 3.5s on slow remote resume seeks");
    Check(!remoteSync.AwaitingPosition(reportedMs: 499_200, ready: true, rate: 1.0f, nowMs: 4_800),
        "PlaybackPositionSync settles immediately as soon as slow remote resume reaches target neighborhood");

    // 4. AdaptivePlaybackController keeps IsWeakNetworkActive=false with healthy buffer despite bursty variance
    var healthyCtrl = new AdaptivePlaybackController();
    var healthyDecision = healthyCtrl.Evaluate(new AdaptivePlaybackSample(
        BytesPerSecond: 1_500_000, Stability: 0.35, BufferedSeconds: 18.0,
        IsBuffering: false, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
        HasLowerQuality: true, HasHigherQuality: false, FrameCostMs: 4, FrameBudgetMs: 16,
        NowMs: 5_000, StreamBitrateBytesPerSec: 2_000_000, AverageRttMs: 220));
    Check(!healthyCtrl.IsWeakNetworkActive && healthyDecision.Action == AdaptiveAction.Maintain,
        "AdaptivePlaybackController does not disable remote seek thumbnails when >=6s of healthy buffer exists");

    var emptyBufferCtrl = new AdaptivePlaybackController();
    _ = emptyBufferCtrl.Evaluate(new AdaptivePlaybackSample(
        BytesPerSecond: 400_000, Stability: 0.35, BufferedSeconds: 1.5,
        IsBuffering: true, IsPlaying: true, HasPlayed: true, IsAutomatic: true,
        HasLowerQuality: true, HasHigherQuality: false, FrameCostMs: 4, FrameBudgetMs: 16,
        NowMs: 5_000, StreamBitrateBytesPerSec: 2_000_000, AverageRttMs: 220));
    Check(emptyBufferCtrl.IsWeakNetworkActive,
        "AdaptivePlaybackController activates weak-network protection when actively buffering with low buffer");

    // 5. CloudMediaProxy preview requests use RAM block cache only for cached blocks and bypass allocation for uncached future ranges
    using var previewServer = new WeakNetworkFixture();
    using var previewProxy = new CloudMediaProxy();
    using var previewHttp = new HttpClient();
    var previewAddr = previewProxy.Register(new CloudPlayResult(previewServer.BaseUrl + "range-video.mp4", new Dictionary<string, string>())
    {
        UseBoundedRanges = true
    }, null, 2, 1);
    using (var mainReq = new HttpRequestMessage(HttpMethod.Get, previewAddr))
    {
        mainReq.Headers.Range = new RangeHeaderValue(0, 4095);
        using var mainResp = await previewHttp.SendAsync(mainReq);
        _ = await mainResp.Content.ReadAsByteArrayAsync();
    }
    CloudBlockCache? blockCache = null;
    using (var waitCache = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
    {
        while (!waitCache.IsCancellationRequested)
        {
            var field = typeof(CloudMediaProxy).GetField("_activeBlockCache", BindingFlags.Instance | BindingFlags.NonPublic);
            blockCache = field?.GetValue(previewProxy) as CloudBlockCache;
            if (blockCache is not null && blockCache.HasCachedBlockAt(0)) break;
            await Task.Delay(25);
        }
    }
    var uncachedOffset = WeakNetworkFixture.RangeVideoSize - 4096L;
    var cachedHitBefore = blockCache is not null && blockCache.HasCachedBlockAt(0);
    Check(blockCache?.TryGetCachedRange(0, 4095)?.Sum(chunk => chunk.Length) == 4096 &&
          blockCache.TryGetCachedRange(0, uncachedOffset) is null,
        "A preview range that starts in RAM cannot fetch its missing tail through the playback cache");
    using (var previewReq = new HttpRequestMessage(HttpMethod.Get, previewAddr))
    {
        previewReq.Headers.Range = new RangeHeaderValue(uncachedOffset, uncachedOffset + 4095);
        previewReq.Headers.TryAddWithoutValidation("User-Agent", SeekThumbnailService.PreviewUserAgent);
        using var previewResp = await previewHttp.SendAsync(previewReq);
        var bytes = await previewResp.Content.ReadAsByteArrayAsync();
        Check(bytes.Length == 4096, "CloudMediaProxy serves preview Range request for uncached future bytes directly from upstream");
    }
    Check(cachedHitBefore && blockCache is not null && !blockCache.HasCachedBlockAt(uncachedOffset),
        "CloudMediaProxy preview request does not allocate full CloudBlockCache blocks for uncached future seeks");
    previewProxy.ReleaseAddress(previewAddr);
}

await RepositoryAdaptationRegressions.RunAsync(args[0], Check);

// --- 2.1.8 Regressions: audio starvation sources, software-decode fallback, playback-only previews & bounded shutdown ---
{
    var playerSource218 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Services", "Playback", "PlayerService.cs"));
    var thumbnailSource218 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Services", "Playback", "SeekThumbnailService.cs"));
    var windowSource218 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "MainWindow.xaml.cs"));
    var viewModelSource218 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "ViewModels", "PlayerViewModel.cs"));

    // Every self-healing reset of the audio output was itself a flush plus a second of silence.
    Check(!playerSource218.Contains("EnableDirectSoundFallbackAsync", StringComparison.Ordinal) &&
          !playerSource218.Contains("AudioOutputFallbackRequired", StringComparison.Ordinal) &&
          !playerSource218.Contains("_softAudioResets", StringComparison.Ordinal) &&
          !playerSource218.Contains("ShouldTriggerDeadAudioRecovery", StringComparison.Ordinal),
        "PlayerService no longer resets or swaps the audio output on its own");

    Check(!PlayerService.IsHardwareDecoderUnavailableLog("d3d11va", "Unsupported bitdepth 10 for HEVC Main profile") &&
          PlayerService.IsHardwareDecoderUnavailableLog("dxva2", "Failed to create video decoder") &&
          PlayerService.IsHardwareDecoderUnavailableLog("d3d11va", "CreateDevice failed") &&
          !PlayerService.IsHardwareDecoderUnavailableLog("direct3d11", "Display creation failed") &&
          !PlayerService.IsHardwareDecoderUnavailableLog("main", "playback way too late (325854): flushing buffers"),
        "Only a failed hardware decoder module asks for a software restart, never a harmless HEVC Main->Main10 profile probe or display/audio fault");

    Check(PlayerService.IsVideoConverterFailureLog("chain", "Too high level of recursion (3)") &&
          PlayerService.IsVideoConverterFailureLog("main", "Failed to create video converter") &&
          !PlayerService.IsVideoConverterFailureLog("main", "normal playback"),
        "PlayerService detects HDR video converter recursion failures for clean SDR fallback");

    Check(new PlaybackRequest { Kind = PlaybackKind.Vod, ForceSoftwareDecoding = true }.Copy().ForceSoftwareDecoding &&
          !new PlaybackRequest { Kind = PlaybackKind.Vod }.Copy().ForceSoftwareDecoding,
        "A software-decoding restart survives PlaybackRequest.Copy");

    Check(viewModelSource218.Contains("snapshot.HardwareDecoderUnavailable", StringComparison.Ordinal) &&
          viewModelSource218.Contains("software.ForceSoftwareDecoding = true", StringComparison.Ordinal) &&
          viewModelSource218.Contains("snapshot.State is VLCState.Paused or VLCState.Playing && snapshot.TimeMs > 2400", StringComparison.Ordinal) &&
          viewModelSource218.Contains("_services.Thumbnails.MainPlaybackActive = snapshot.State == VLCState.Playing", StringComparison.Ordinal),
        "PlayerViewModel restarts in software decoding and prewarms preview playlists during playback");

    using (var playlistHttp = new SourceHttpClient(new StaticTextFixture("#EXTM3U\n#EXTINF:10,\nsegment0.ts\n#EXT-X-ENDLIST\n")))
    using (var prewarm = new SeekThumbnailService(playlistHttp) { MainPlaybackActive = true })
    {
        var request = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://media.example.invalid/low.m3u8" };
        await prewarm.PrepareAsync(request, 0, 10_000, CancellationToken.None);
        Check(prewarm.GetType().GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(prewarm) is null &&
              prewarm.GetType().GetField("_previewPlaylist", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(prewarm) is { } preview &&
              preview.GetType().GetProperty("Text")?.GetValue(preview) is string text && text.Contains("#EXTINF:"),
            "Playing-state preparation caches the preview playlist without creating a native decoder");
    }

    using (var gated = new SeekThumbnailService())
    using (var gateDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(18)))
    {
        var heavy4k = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = new Uri(thumbnailVideo).AbsoluteUri, MainVideoHeight = 2160 };
        gated.MainPlaybackActive = true;
        await gated.PrepareAsync(heavy4k, 2000, 12000, gateDeadline.Token);
        var preparedWhilePlaying = gated.TryPeekCached(heavy4k, 2000, 12000, out _);
        var noDecoderWhilePreparing = typeof(SeekThumbnailService).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(gated) is null;
        var during4kPlayback = await gated.CaptureAsync(heavy4k, 2000, 12000, gateDeadline.Token);
        var distant4kPlayback = await gated.CaptureAsync(heavy4k, 9000, 12000, gateDeadline.Token);
        var lightweightRequest = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = new Uri(thumbnailVideo).AbsoluteUri };
        var pressured = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = new Uri(thumbnailVideo).AbsoluteUri, MainVideoHeight = 2160 };
        gated.AudioPipelineUnderPressure = true;
        var duringAudioPressure = await gated.CaptureAsync(pressured, 6000, 12000, gateDeadline.Token);
        var lightweightDuringPressure = await gated.CaptureAsync(lightweightRequest, 6000, 12000, gateDeadline.Token);
        gated.AudioPipelineUnderPressure = false;
        var duringHealthyPlayback = await gated.CaptureAsync(pressured, 8000, 12000, gateDeadline.Token);
        gated.MainPlaybackActive = false;
        var afterPause = await gated.CaptureAsync(heavy4k, 4000, 12000, gateDeadline.Token);
        Check(!preparedWhilePlaying && noDecoderWhilePreparing && gated.IsHeavySingleRendition(heavy4k) &&
              during4kPlayback is not null && distant4kPlayback is not null &&
              duringAudioPressure is null && lightweightDuringPressure is not null && duringHealthyPlayback is not null && afterPause is not null,
            "Preview preparation avoids playback-time decoding; lightweight hover frames continue while heavy streams defer during audio pressure");
    }

    Check(windowSource218.Contains("Shutdown watchdog", StringComparison.Ordinal) &&
          windowSource218.Contains("AppServices.DisposalStep", StringComparison.Ordinal) &&
          playerSource218.Contains("StopNativeWithin", StringComparison.Ordinal) &&
          thumbnailSource218.Contains("NativeStopTimeout", StringComparison.Ordinal),
        "Shutdown has a watchdog that names the stalled service, and every native stop is bounded");
}

// --- 2.2.2 Regressions: cross-site search concurrency ceiling ---
{
    var searchSource222 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "ViewModels", "SearchViewModel.cs"));
    var settingsSource222 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "ViewModels", "SettingsViewModel.cs"));
    var settingsView222 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Views", "SettingsPage.xaml"));

    Check(searchSource222.Contains("Math.Clamp(limit, 1, 36)", StringComparison.Ordinal) &&
          settingsSource222.Contains("Math.Clamp(value, 1, 36)", StringComparison.Ordinal) &&
          settingsView222.Contains("Maximum=\"36\"", StringComparison.Ordinal),
        "Cross-site search concurrency accepts 1-36 in the setting, the reader and the settings page");
}

// --- 2.2.2-beta.3 W2 Regressions: playback stability, A/V sync, proxy & streaming ---
{
    // 1. HLS VOD discontinuity seek restores period offset without jumping back to 00:00
    const string discM3u8 = "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXTINF:10.0,\na.ts\n#EXTINF:10.0,\nb.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:10.0,\nc.ts\n#EXTINF:10.0,\nd.ts\n#EXT-X-ENDLIST\n";
    var discTimeline = HlsVodTimeline.Read(discM3u8);
    Check(discTimeline is { DurationMs: 40_000, DiscontinuitiesMs: [20_000] },
        "HlsVodTimeline parses discontinuity offsets for closed VOD playlists");
    var discClock = new HlsVodClock();
    discClock.NotifySeek(discTimeline, 25_000);
    var mappedAfterSeek = discClock.Observe(discTimeline!, 5_000);
    Check(mappedAfterSeek == 25_000,
        "HlsVodClock.NotifySeek anchors discontinuity period offset immediately after seek");

    // 2. PlaybackPositionSync prevents short-seek (<=500ms) stale clock snap-back & PlaybackSeekCoordinator scales 2.0x settle tolerance
    var posSync = new PlaybackPositionSync();
    posSync.Begin(targetMs: 10_250, beforeMs: 10_000, nowMs: 1_000);
    Check(posSync.AwaitingPosition(10_000, ready: true, rate: 1.0f, nowMs: 1_100),
        "PlaybackPositionSync holds short seek (<=500ms) until native clock advances past old position");
    Check(!posSync.AwaitingPosition(10_220, ready: true, rate: 1.0f, nowMs: 1_150),
        "PlaybackPositionSync settles short seek once native clock lands near target");
    var coord2x = new PlaybackSeekCoordinator();
    coord2x.Reset(1_000, 10_000, currentSeekGeneration: 4);
    coord2x.CommitSeek(50_000, 200_000, seekGeneration: 5, nowMs: 1_100, lockWindowMs: 1200);
    var snap2x = new PlayerSnapshot(VLCState.Playing, true, 53_800, 200_000, true, 100f, [], [], 1, -1, null, 2.0f, 0, string.Empty, 5);
    var frame2x = coord2x.EvaluateTick(snap2x, 50_000, nowMs: 2_600, isLocalFile: false);
    Check(frame2x.DisplayPositionMs == 53_800 && coord2x.ActiveSeekTargetMs < 0,
        "PlaybackSeekCoordinator scales forward settle tolerance with 2.0x playback rate");
    coord2x.SyncPauseIntent(true);
    var snapBuf = new PlayerSnapshot(VLCState.Buffering, false, 54_000, 200_000, true, 20f, [], [], 1, -1, null, 1.0f, 0, string.Empty, 5);
    var pausedFrame = coord2x.EvaluateTick(snapBuf, 54_000, nowMs: 4_000, isLocalFile: false);
    Check(!pausedFrame.EffectivePlaying,
        "PlaybackSeekCoordinator preserves explicit pause intent across buffering transitions");

    // 3. DashManifest accepts CMAF application/mp4 video and preserves query string on BaseURL
    const string cmafMpd = """
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT60S">
          <Period>
            <AdaptationSet contentType="video" mimeType="application/mp4">
              <Representation id="v1080" height="1080" bandwidth="4500000" codecs="avc1.640028"/>
              <Representation id="v720" height="720" bandwidth="2000000" codecs="avc1.64001f"/>
            </AdaptationSet>
          </Period>
        </MPD>
        """;
    var cmafSel = DashManifest.SelectQualities(cmafMpd, new Uri("https://cdn.example.invalid/dash/stream.mpd?token=abc"),
        new QualityOption("720P", 720));
    Check(cmafSel is { Options.Count: 2, SelectedQuality.Height: 720 } &&
          cmafSel.Manifest?.Contains("https://cdn.example.invalid/dash/?token=abc", StringComparison.Ordinal) == true,
        "DashManifest accepts CMAF application/mp4 video and preserves query string on fallback BaseURL");

    // 4. CloudMediaProxy: open-ended preview Range borrows cached prefix without allocating uncached tail;
    //    proxied DASH rewrites relative BaseURL with scoped headers.
    using (var w2Server = new WeakNetworkFixture())
    using (var w2Proxy = new CloudMediaProxy())
    using (var w2Http = new HttpClient())
    {
        var rangeUrl = w2Proxy.Register(new CloudPlayResult(w2Server.BaseUrl + "range-video.mp4", new Dictionary<string, string>())
        {
            UseBoundedRanges = true
        }, null, 2, 1);
        using (var seedReq = new HttpRequestMessage(HttpMethod.Get, rangeUrl))
        {
            seedReq.Headers.Range = new RangeHeaderValue(0, 4095);
            using var seedResp = await w2Http.SendAsync(seedReq);
            _ = await seedResp.Content.ReadAsByteArrayAsync();
        }
        CloudBlockCache? w2Cache = null;
        using (var waitDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!waitDeadline.IsCancellationRequested)
            {
                w2Cache = typeof(CloudMediaProxy).GetField("_activeBlockCache", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(w2Proxy) as CloudBlockCache;
                if (w2Cache is not null && w2Cache.HasCachedBlockAt(0)) break;
                await Task.Delay(25);
            }
        }
        long prefixEnd = -1;
        var prefixChunks = w2Cache?.TryGetCachedPrefix(0, WeakNetworkFixture.RangeVideoSize - 1, 2L * 1024 * 1024, out prefixEnd);
        Check(prefixChunks is { Count: > 0 } && prefixEnd >= 4095 && prefixEnd < WeakNetworkFixture.RangeVideoSize - 1,
            "CloudBlockCache.TryGetCachedPrefix returns resident prefix for open-ended preview Range without fetching missing tail");
        using (var openPreviewReq = new HttpRequestMessage(HttpMethod.Get, rangeUrl))
        {
            openPreviewReq.Headers.Range = new RangeHeaderValue(0, null);
            openPreviewReq.Headers.TryAddWithoutValidation("User-Agent", SeekThumbnailService.PreviewUserAgent);
            using var openPreviewResp = await w2Http.SendAsync(openPreviewReq);
            var previewPayload = await openPreviewResp.Content.ReadAsByteArrayAsync();
            Check(openPreviewResp.StatusCode == HttpStatusCode.PartialContent && previewPayload.Length > 0 &&
                  w2Cache is not null && !w2Cache.HasCachedBlockAt(WeakNetworkFixture.RangeVideoSize - 4096),
                "CloudMediaProxy serves open-ended preview Range from resident CloudBlockCache prefix without allocating EOF blocks");
        }
        w2Proxy.ReleaseAddress(rangeUrl);

        var headeredMpd = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
              <Period><AdaptationSet mimeType="video/mp4"><Representation id="1" bandwidth="1000"/></AdaptationSet></Period>
            </MPD>
            """;
        var dashUrl = w2Proxy.Register(new CloudPlayResult(w2Server.BaseUrl + "dash/manifest.mpd",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Referer"] = "https://player.example.invalid/" },
            DashManifest.ContentType), null, 1, 1, headeredMpd);
        var rewrittenMpd = await w2Http.GetStringAsync(dashUrl);
        Check(rewrittenMpd.Contains(w2Proxy.BaseUrl + "media/", StringComparison.Ordinal),
            "CloudMediaProxy rewrites proxied headered DASH manifest BaseURL through local proxy");
        w2Proxy.ReleaseAddress(dashUrl);
    }

    // 5. VideoColorRestorer ceilingPeak respects HDR mastering luminance ceiling
    var hdrAnalyzer = new VideoColorRestorer();
    hdrAnalyzer.Reset(masteringPeakNits: 1000, knownFullRange: true);
    var brightP010 = new ushort[64 * 36];
    Array.Fill(brightP010, (ushort)0xFFC0); // max 10-bit PQ code shifted left 6 bits
    var pin = System.Runtime.InteropServices.GCHandle.Alloc(brightP010, System.Runtime.InteropServices.GCHandleType.Pinned);
    try
    {
        var tone = hdrAnalyzer.ObserveP010(pin.AddrOfPinnedObject(), 64 * 2, 64, 36, VideoColorKind.Hdr10, 1.0, nowMs: 1_000, knownFullRange: true, masteringPeakNits: 1000);
        Check(tone.PeakNits <= 1050,
            "DynamicHdrAnalyzer clamps measured peak luminance to HDR10 mastering ceiling");
    }
    finally { pin.Free(); }

    // 6. HlsPlaylistCleaner recognizes #EXT-X-CUE-IN: with attributes
    const string cueAttrHls = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\na.ts\n#EXT-X-CUE-OUT:6\n#EXTINF:6,\nad.ts\n#EXT-X-CUE-IN:DURATION=0\n#EXTINF:6,\nb.ts\n#EXT-X-ENDLIST\n";
    var cueResult = HlsPlaylistCleaner.Analyze(cueAttrHls);
    Check(cueResult.Report is { Breaks: 1, RemovedSegments: 1 } && !cueResult.Playlist.Contains("ad.ts", StringComparison.Ordinal),
        "HlsPlaylistCleaner matches #EXT-X-CUE-IN with trailing attributes");
}

// --- 2.2.2-beta.3 W3 Regressions: tiered hover thumbnails, zero jump, no stale frame ---
{
    // 1. Tier 0: HLS extracts lightest SDR preview variant + I-Frame URI; DASH builds video-only preview manifest
    const string multiHls = """
        #EXTM3U
        #EXT-X-I-FRAME-STREAM-INF:BANDWIDTH=120000,URI="iframes.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=18000000,RESOLUTION=3840x2160,VIDEO-RANGE=PQ,CODECS="hev1.2.4.L153.B0"
        4k_hdr.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=4500000,RESOLUTION=1920x1080,VIDEO-RANGE=SDR,CODECS="avc1.640028"
        1080p.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=650000,RESOLUTION=640x360,VIDEO-RANGE=SDR,CODECS="avc1.4d401e"
        360p.m3u8
        """;
    var hlsSel = HlsManifest.SelectQualities(multiHls, new QualityOption("4K", 2160), hdrDisplay: true);
    Check(hlsSel is { PreviewVariantUri: "360p.m3u8", IFramePlaylistUri: "iframes.m3u8" },
        "HlsManifest extracts lightest SDR preview variant and I-Frame playlist alongside 4K HDR selection");

    const string multiDash = """
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT60S">
          <Period>
            <AdaptationSet contentType="video" mimeType="video/mp4">
              <Representation id="v2160" height="2160" bandwidth="16000000" codecs="hev1.2.4.L150"/>
              <Representation id="v360" height="360" bandwidth="450000" codecs="avc1.4d401e"/>
            </AdaptationSet>
            <AdaptationSet contentType="audio" mimeType="audio/mp4">
              <Representation id="a128" bandwidth="128000" codecs="mp4a.40.2"/>
            </AdaptationSet>
          </Period>
        </MPD>
        """;
    var dashSel = DashManifest.SelectQualities(multiDash, new Uri("https://cdn.example.invalid/dash/master.mpd"),
        new QualityOption("自动", 0));
    Check(dashSel?.PreviewManifest is { } previewMpd &&
          previewMpd.Contains("v360", StringComparison.Ordinal) &&
          !previewMpd.Contains("v2160", StringComparison.Ordinal) &&
          !previewMpd.Contains("a128", StringComparison.Ordinal),
        "DashManifest generates single-track lowest-bitrate video-only PreviewManifest stripping audio and 4K");

    // 2. Tier 1: Passive watched-frame harvesting caches frame with zero decoder spin-up
    using (var passiveSvc = new SeekThumbnailService())
    {
        var passiveReq = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example.invalid/video.mp4", MainVideoHeight = 2160 };
        var ingested = passiveSvc.TryIngestPassiveFrame(passiveReq, 12_500, 120_000, (dest, w, h) =>
        {
            dest[0] = 42; dest[1] = 84; dest[2] = 126; dest[3] = 255;
            return true;
        });
        var coreField = typeof(SeekThumbnailService).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic);
        Check(ingested && coreField?.GetValue(passiveSvc) is null &&
              passiveSvc.TryPeekCached(passiveReq, 12_500, 120_000, out var hit) && hit is { Bgra: [42, 84, 126, 255, ..] },
            "Tier 1 passive frame harvesting populates SeekThumbnailService cache without spawning any native decoder");
        Check(!passiveSvc.TryPeekCached(passiveReq, 13_100, 120_000, out var outside) && outside is null &&
              passiveSvc.TryPeekCached(passiveReq, 12_900, 120_000, out var valid) && valid is not null,
            "Thumbnail cache checks the actual frame timestamp rather than treating a shared bucket as visual accuracy");
        Check(passiveSvc.TryIngestPassiveFrame(passiveReq, 2620500, 2622160, (_, _, _) => true) &&
              passiveSvc.TryPeekCached(passiveReq, 2619900, 2622160, out var tail) && tail?.TimestampMs == 2620500 &&
              !passiveSvc.TryPeekCached(passiveReq, 2617000, 2622160, out _) &&
              !passiveSvc.TryPeekCached(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example.invalid/other.mp4" },
                  2619900, 2622160, out _),
            "Adjacent thumbnail reuse respects the time window and playback identity");
    }

    // 3. SeekThumbnailQueue: clears stale image on uncached bucket, invalidates across media change, avoids deferred retry
    {
        var clearedCount = 0;
        var shownStamps = new List<long>();
        var providerCalls = 0;
        var tcs = new TaskCompletionSource<SeekThumbnail?>();
        var f1 = new SeekThumbnail(1, 1, [0, 0, 0, 255], 1000);
        var deferred = false;
        var q = new SeekThumbnailQueue(f => shownStamps.Add(f.TimestampMs), () => clearedCount++)
        {
            CachePeek = (pos, _) => pos == 1000 ? f1 : null,
            IsDecodeDeferred = () => deferred,
            Provider = (pos, _, _) => { providerCalls++; return tcs.Task; }
        };
        q.Request(1000, 12000);
        q.Request(5000, 12000); // uncached -> must clear stale frame immediately
        Check(clearedCount == 1 && shownStamps.SequenceEqual(new long[] { 1000 }),
            "SeekThumbnailQueue clears stale preview pixels immediately when hovering onto an uncached bucket");
        q.InvalidateMedia(); // switch episode before tcs completes
        tcs.SetResult(f1 with { TimestampMs = 5000 });
        Check(shownStamps.SequenceEqual(new long[] { 1000 }),
            "SeekThumbnailQueue.InvalidateMedia discards late completions from previous episode");
        deferred = true;
        q.Request(6000, 12000);
        Check(providerCalls == 1,
            "SeekThumbnailQueue defers native decoding without issuing a request while IsDecodeDeferred is true");
        deferred = false;
        q.Request(6000, 12000);
        for (var attempt = 0; attempt < 50 && providerCalls < 2; attempt++) await Task.Delay(20);
        Check(providerCalls == 2, "SeekThumbnailQueue resumes a stationary hover as soon as decode deferral clears");
        q.InvalidateMedia();
    }

    // 4. Fixed thumbnail card layout has identical width/height across timestamps (zero 58/76 -> 208 jump)
    var cardA = SeekPreviewPlacement.Compute(100, 800, 3_600_000, hasImage: true, timeText: "05:00");
    var cardB = SeekPreviewPlacement.Compute(500, 800, 3_600_000, hasImage: true, timeText: "1:05:00");
    Check(Math.Abs(cardA.PreviewWidth - cardB.PreviewWidth) < 0.01 &&
          Math.Abs(cardA.PreviewHeight - cardB.PreviewHeight) < 0.01 &&
          cardA.PreviewWidth == SeekPreviewPlacement.FullImageWidth,
        "SeekPreviewPlacement holds fixed 16:9 card dimensions across timestamps without width jump");
}

// --- 2.2.2-beta.3 W6 Regressions: skip intro/outro manual-switch paths, parser & lossless migration ---
{
    // 1. Deterministic time & unified outro parser (auto-correction, full-width, %, empty, invalid inline errors)
    Check(EpisodeTiming.TryNormalizeTimeInput("1:5", out var s1, out var f1, out _) && s1 == 65 && f1 == "01:05" &&
          EpisodeTiming.TryNormalizeTimeInput("90", out var s2, out var f2, out _) && s2 == 90 && f2 == "01:30" &&
          EpisodeTiming.TryNormalizeTimeInput("01:60", out var s3, out var f3, out _) && s3 == 120 && f3 == "02:00" &&
          EpisodeTiming.TryNormalizeTimeInput("1：02：30", out var s4, out var f4, out _) && s4 == 3750 && f4 == "62:30" &&
          !EpisodeTiming.TryNormalizeTimeInput("   ", out _, out _, out var emptyErr) && emptyErr is null &&
          !EpisodeTiming.TryNormalizeTimeInput("-01:00", out _, out _, out var negErr) && !string.IsNullOrEmpty(negErr) &&
          !EpisodeTiming.TryNormalizeTimeInput("abc", out _, out _, out var badErr) && !string.IsNullOrEmpty(badErr),
        "EpisodeTiming.TryNormalizeTimeInput auto-corrects mm:ss/seconds/hh:mm:ss/full-width and reports inline errors");

    Check(EpisodeTiming.TryNormalizeOutroInput("90％", out var op1, out var of1, out _) && op1.IsPercent && op1.Percent == 90 && of1 == "90%" &&
          EpisodeTiming.TryNormalizeOutroInput("88.5%", out var op2, out var of2, out _) && op2.IsPercent && op2.Percent == 88.5 && of2 == "88.5%" &&
          EpisodeTiming.TryNormalizeOutroInput("42:05", out var op3, out var of3, out _) && !op3.IsPercent && op3.Seconds == 2525 && of3 == "42:05" &&
          !EpisodeTiming.TryNormalizeOutroInput("120%", out _, out _, out var pctErr) && !string.IsNullOrEmpty(pctErr) &&
          !EpisodeTiming.TryNormalizeOutroInput("", out _, out _, out var outroEmptyErr) && outroEmptyErr is null,
        "EpisodeTiming.TryNormalizeOutroInput unifies time and percentage in one input with clear validation");

    // 2. Lossless legacy JSON migration & dynamic per-episode percentage outro resolution
    var legacyJson = """{"IntroEndMs":95000,"OutroStartMs":2400000,"IntroPreserveMs":10000,"PreserveIntroBonus":true}""";
    var migratedTiming = EpisodeTiming.Normalize(JsonSerializer.Deserialize<EpisodeTiming>(legacyJson));
    Check(migratedTiming.SkipIntroEnabled && migratedTiming.SkipOutroEnabled &&
          migratedTiming.IntroEndMs == 95_000 && migratedTiming.OutroStartMs == 2_400_000 &&
          migratedTiming.OutroStartPercent == 0 && migratedTiming.FormatOutroInput() == "40:00",
        "Legacy persisted EpisodeTiming JSON migrates losslessly with intro/outro toggles enabled");
    var pctTiming = EpisodeTiming.Normalize(new EpisodeTiming(90_000, 0) { OutroStartPercent = 90 });
    Check(pctTiming.ResolveOutroStartMs(2_400_000) == 2_160_000 &&
          pctTiming.ResolveOutroStartMs(3_000_000) == 2_700_000 &&
          pctTiming.FormatOutroInput() == "90%",
        "Percentage outro adapts accurately across episodes of different durations");

    // 3. Manual switch root causes: completed episode restart, local folder shared timing key, canSeek/duration gate
    Check(EpisodeTiming.ShouldResetCompletedEpisodeStart(2_390_000, 2_400_000, migratedTiming, skipEnabled: true) &&
          EpisodeTiming.ShouldResetCompletedEpisodeStart(2_160_000, 2_400_000, pctTiming, skipEnabled: true) &&
          !EpisodeTiming.ShouldResetCompletedEpisodeStart(600_000, 2_400_000, migratedTiming, skipEnabled: true),
        "Manual switch into a completed or outro-skipped episode resets start position to 0 so intro skip triggers");

    var localFolderEpisodes = new List<PlaybackLine>
    {
        new()
        {
            Name = "本地目录",
            Episodes =
            [
                new Episode { Name = "S01E01.mkv", Url = "file:///C:/Videos/ThreeBody/S01E01.mkv" },
                new Episode { Name = "S01E02.mkv", Url = "file:///C:/Videos/ThreeBody/S01E02.mkv" }
            ]
        }
    };
    var localEp1 = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "local", Title = "S01E01.mkv", Subtitle = "ThreeBody", Url = "file:///C:/Videos/ThreeBody/S01E01.mkv", Lines = localFolderEpisodes, EpisodeIndex = 0 };
    var localEp2 = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "local", Title = "S01E02.mkv", Subtitle = "ThreeBody", Url = "file:///C:/Videos/ThreeBody/S01E02.mkv", Lines = localFolderEpisodes, EpisodeIndex = 1 };
    Check(EpisodeTiming.BuildTimingKey(localEp1) == EpisodeTiming.BuildTimingKey(localEp2),
        "Local folder multi-episode switches share one show-level timing key across episodes");

    Check(!EpisodeTiming.ShouldTriggerIntroSkip(migratedTiming, skipEnabled: true, alreadySkipped: false, canSeek: false, positionMs: 12_000, durationMs: 0) &&
          EpisodeTiming.ShouldTriggerIntroSkip(migratedTiming, skipEnabled: true, alreadySkipped: false, canSeek: true, positionMs: 12_000, durationMs: 2_400_000) &&
          !EpisodeTiming.ShouldTriggerIntroSkip(migratedTiming with { SkipIntroEnabled = false }, skipEnabled: true, alreadySkipped: false, canSeek: true, positionMs: 12_000, durationMs: 2_400_000) &&
          EpisodeTiming.ShouldTriggerOutroSkip(pctTiming, skipEnabled: true, alreadySkipped: false, canSeek: true, positionMs: 2_170_000, durationMs: 2_400_000) &&
          !EpisodeTiming.ShouldTriggerOutroSkip(pctTiming with { SkipOutroEnabled = false }, skipEnabled: true, alreadySkipped: false, canSeek: true, positionMs: 2_170_000, durationMs: 2_400_000),
        "Skip intro/outro waits for seekable duration > 0 and obeys per-group toggles cleanly");

    // 4. UI toggle-hiding & single unified outro input structural verification
    var playerPageW6 = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Views", "PlayerPage.xaml.cs"));
    Check(playerPageW6.Contains("SyncGroupVisibility", StringComparison.Ordinal) &&
          playerPageW6.Contains("groupsPanel.Visibility = enabled.IsOn ? Visibility.Visible : Visibility.Collapsed", StringComparison.Ordinal) &&
          playerPageW6.Contains("introGroupPanel.Visibility = skipIntroToggle.IsOn ? Visibility.Visible : Visibility.Collapsed", StringComparison.Ordinal) &&
          playerPageW6.Contains("outroGroupPanel.Visibility = skipOutroToggle.IsOn ? Visibility.Visible : Visibility.Collapsed", StringComparison.Ordinal) &&
          !playerPageW6.Contains("片尾开始百分比（当前位置）", StringComparison.Ordinal),
        "Timing Flyout hides all child controls when toggles are off and removes the separate current-position percent box");
}

// --- 2.2.2-beta.3 W7 + D5 Regressions: Danmaku Int64/Sources/Matching/Special Modes/Clock/AI Subtitles ---
{
    // 1. Default DanDanPlay relay fallback injected with zero client secrets
    Check(danmaku.HasDefaultService &&
          !typeof(DanDanPlayService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
              .Any(a => a.Key.StartsWith("DanDanPlayApp", StringComparison.Ordinal)),
        "Desktop build embeds default DanDanPlay relay URL with zero client secrets");

    // 2. Bilibili Int64 aid/cid parsing above Int32.MaxValue (D5-01 P0)
    using var biliInt64Doc = JsonDocument.Parse("""{"aid":117728945965738,"cid":"44174216400"}""");
    Check(BilibiliVodProvider.Long(biliInt64Doc.RootElement, "aid") == 117728945965738L &&
          BilibiliVodProvider.Long(biliInt64Doc.RootElement, "cid") == 44174216400L,
        "BilibiliVodProvider.Long parses 64-bit aid and cid values exceeding Int32.MaxValue");

    // 3. Traditional->Simplified Chinese folding + cross-season rejection floor
    var tradIdentity = MediaMatching.Parse("慶餘年 第二季", "第1集", 0, "2024");
    Check(MediaMatching.FoldTraditionalChinese("慶餘年 葬送的芙莉蓮 進擊的巨人") == "庆余年 葬送的芙莉莲 进击的巨人" &&
          DanDanPlayService.ComputeTitleRelevance(tradIdentity, "庆余年", out _) >= 1000,
        "Traditional Chinese titles fold cleanly to Simplified for cross-source matching");

    var wrongSeasonGroup = new DanDanPlayAnimeGroup(100, "庆余年", "电视剧",
        [new DanDanPlayEpisode(10001, "庆余年", "第1集", "电视剧")]);
    var wrongSeasonPick = DanDanPlayService.PickBestEpisode([wrongSeasonGroup],
        MediaMatching.Parse("庆余年 第二季", "第50集", 49, "2024"), "第50集", 49);
    Check(wrongSeasonPick is null &&
          AggregateDanmakuMatching.ScoreSeries(MediaMatching.Parse("某小众作品 第三季", "第1集", 0, "2024"), "某小众作品 特别篇", out _, "2018") == 0,
        "Post-penalty confidence floor rejects wrong-season and large year-gap false matches");

    // 4. Special danmaku modes: Reverse (6), safe Mode 7 positioning, Mode 8/9 script filtering, even downsampling
    var specialXml = """
        <i>
          <d p="1.5,6,25,16711680">逆向弹幕测试</d>
          <d p="2.0,7,25,65280">[0.5,0.5,"1-0",3.5,"高级字幕文本",0,0]</d>
          <d p="2.5,7,25,65280">[0.5,0.5,"1-0",3.5,"def t = 1"]</d>
          <d p="3.0,8,25,16777215">function(){ alert(1); }</d>
          <d p="4.0,9,25,16777215">def text a { content = "bas" }</d>
          <d p="5.0,1,25,16777215">正常滚动弹幕</d>
        </i>
        """;
    var parsedSpecial = DanmakuService.ParseContent(specialXml);
    Check(parsedSpecial.Length == 3 &&
          parsedSpecial[0].Mode == DanmakuMode.Reverse && parsedSpecial[0].Text == "逆向弹幕测试" &&
          parsedSpecial[1].Mode == DanmakuMode.Special && parsedSpecial[1].Text == "高级字幕文本" &&
          parsedSpecial[1].Position is { DurationMs:3500,Alpha:1,EndAlpha:0 } &&
          parsedSpecial[2].Mode == DanmakuMode.Scroll && parsedSpecial[2].Text == "正常滚动弹幕",
        "DanmakuService supports mode 6 reverse, safely extracts readable mode 7 text, and drops mode 8/9 scripts");

    var denseList = Enumerable.Range(0, 40_000).Select(i => new DanmakuEntry(i * 0.1, $"dm-{i}", 0xFFFFFF)).ToList();
    var sampled = DanmakuService.NormalizeAndDownsample(denseList, 30_000);
    Check(sampled.Length == 30_000 && sampled[0].Seconds == 0 && Math.Abs(sampled[^1].Seconds - 3999.9) < 0.01,
        "NormalizeAndDownsample evenly samples dense danmaku across the entire timeline instead of truncating the tail");

    // 5. DanmakuClock symmetric ahead-of-media rebase
    var aheadClock = new DanmakuClock();
    var t0 = Stopwatch.GetTimestamp();
    aheadClock.Sync(100.0, t0, 1.0, running: true, t0);
    var t1 = t0 + (long)(2.0 * Stopwatch.Frequency);
    var rebased = aheadClock.Sync(95.0, t1, 1.0, running: true, t1);
    Check(rebased && Math.Abs(aheadClock.Time - 95.0) < 0.05 &&
          DanmakuTimeline.CanEnterReverseLane(1280, 300, 120, 120, 40),
        "DanmakuClock rebases symmetrically when clock drifts ahead of media and validates reverse lanes");

    // 6. Tencent & iQIYI parsers
    var covers = TencentDanmakuSource.ParseSearch(Encoding.UTF8.GetBytes("""
        {"data":{"areaBoxList":[{"itemList":[{"doc":{"id":"coverA"},"videoInfo":{"title":"<em>夜航</em>","year":"2023","episodeSites":[
         {"episodeInfoList":[{"id":"v1","title":"1"},{"id":"v2","title":"第2集"},{"id":"promo","title":"3","isTrailer":1},{"id":"../bad","title":"4"}]}]}}]}],
         "normalList":{"itemList":[{"doc":{"id":"MainNeed"}},{"doc":{"id":"clip"},"videoInfo":{"title":"夜航","videoDoc":{},"typeName":"电视剧"}},
          {"doc":{"id":"coverA"},"videoInfo":{"title":"夜航","typeName":"电视剧"}},
          {"doc":{"id":"coverB"},"videoInfo":{"title":"夜航 纪念版","typeName":"电视剧"}}]}}}
        """));
    Check(covers.Count == 2 && covers[0].Title == "夜航" && covers[0].EmbeddedEpisodes.Count == 2 &&
          covers[0].EmbeddedEpisodes[1].Title == "第2集" && covers[1].Cid == "coverB",
        "Tencent prefers areaBoxList over same-title short clips, preserves older series cards and filters trailers");
    var qqJson = """{"barrage_list":[{"time_offset":"12500","content":"高能预警","content_style":"{\"color\":\"#ffaa00\",\"position\":1}"}]}""";
    Check(TencentDanmakuSource.ValidSegmentPath("t/v1/0/30000") && TencentDanmakuSource.ValidSegmentPath("part_23.json") &&
          new[] { "..", "//host", "t/v1/../secret", "t//v1", "x%2Fy", "a?b", "f#x", "https://example.org/1" }.All(s => !TencentDanmakuSource.ValidSegmentPath(s)),
        "Tencent segment identifiers can use a bounded series of safe path components");
    var qqParsed = TencentDanmakuSource.ParseSegment(Encoding.UTF8.GetBytes(qqJson));
    Check(qqParsed.Count == 1 && Math.Abs(qqParsed[0].Seconds - 12.5) < 0.01 && qqParsed[0].Rgb == 0xFFAA00 && qqParsed[0].Mode == DanmakuMode.Top,
        "TencentDanmakuSource parses barrage JSON time_offset, color, and position cleanly");

    var iqiyiXml = "<?xml version=\"1.0\"?><danmu><data><entry><list><bulletInfo><content>京海不大</content><showTime>42</showTime><color>00ff88</color><position>2</position></bulletInfo></list></entry></data></danmu>";
    using var iqiyiStream = new MemoryStream();
    using (var z = new System.IO.Compression.ZLibStream(iqiyiStream, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        z.Write(Encoding.UTF8.GetBytes(iqiyiXml));
    var iqiyiParsed = IqiyiDanmakuSource.ParseBulletXml(IqiyiDanmakuSource.DecompressZlibBounded(iqiyiStream.ToArray()));
    Check(iqiyiParsed.Count == 1 && iqiyiParsed[0].Text == "京海不大" && iqiyiParsed[0].Seconds == 42 && iqiyiParsed[0].Rgb == 0x00FF88 && iqiyiParsed[0].Mode == DanmakuMode.Bottom,
        "IqiyiDanmakuSource decompresses zlib XML chunks safely and parses bulletInfo entries");

    // 7. AggregateDanmakuService toggle, 3-strike isolation cooldown, and transient failure non-poisoning
    var flakySource = new FakeAggregateDanmakuSource("flaky", "故障测试源", () => throw new TimeoutException("upstream timeout"));
    var okSource = new FakeAggregateDanmakuSource("ok", "备用健康源", () => new AggregateDanmakuResult("备用健康源", "三体", "第1集", [new DanmakuEntry(1, "好耶", 0xFFFFFF)]));
    using var aggIsolation = new AggregateDanmakuService([flakySource], database);
    var transientThrown = 0;
    for (var attempt = 0; attempt < 3; attempt++)
    {
        try { await aggIsolation.MatchAsync("三体", "第1集", 0); }
        catch (DanmakuSourceUnavailableException) { transientThrown++; }
    }
    var isolatedBefore = aggIsolation.GetHealthSnapshot().Single().IsIsolated;
    var callsBeforeCooldown = flakySource.Calls;
    try { await aggIsolation.MatchAsync("三体", "第1集", 0); } catch (DanmakuSourceUnavailableException) { }
    Check(transientThrown == 3 && isolatedBefore && flakySource.Calls == callsBeforeCooldown,
        "AggregateDanmakuService isolates sources after 3 consecutive transient failures and avoids negative-cache poisoning");

    using var aggToggle = new AggregateDanmakuService([flakySource, okSource], database);
    await aggToggle.SetSourceEnabledAsync("flaky", false);
    var toggledHit = await aggToggle.MatchAsync("三体", "第1集", 0);
    await aggToggle.SetSourceEnabledAsync("flaky", true);
    Check(toggledHit.SourceName == "备用健康源" && toggledHit.Comments.Length == 1,
        "AggregateDanmakuService respects persisted per-source enable/disable toggles");

    // 8. Hedged DanmakuSourceOrder prefers higher-priority source and reports transient failure flag
    var hedgeDetailed = await DanmakuSourceOrder.MatchDetailedAsync(["bilibili", "dandanplay"], async (cat, ct) =>
    {
        if (cat == "bilibili") { await Task.Delay(50, ct); throw new HttpRequestException("502"); }
        return ([new DanmakuEntry(2, "dandan-hit", 0xFFFFFF)], "hit");
    }, default);
    var allTransient = await DanmakuSourceOrder.MatchDetailedAsync(["bilibili"], (_, _) => Task.FromException<(IReadOnlyList<DanmakuEntry>, string)>(new TimeoutException("slow")), default);
    Check(hedgeDetailed.Comments?.Count == 1 && !hedgeDetailed.HadTransientFailure && allTransient.Comments is null && allTransient.HadTransientFailure,
        "DanmakuSourceOrder.MatchDetailedAsync preserves priority, hedges failover, and signals transient failure accurately");

    // 9. SubtitleFileCodec.RetimeCues preserves intentional multi-speaker overlapping cues (D5-07)
    var overlappingCues = new List<SubtitleCue>
    {
        new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), "Speaker A"),
        new(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(16), "Speaker B")
    };
    var retimedOverlap = SubtitleFileCodec.RetimeCues(overlappingCues, 1.0, 0);
    Check(retimedOverlap.Count == 2 && retimedOverlap[0].End == TimeSpan.FromSeconds(15) && retimedOverlap[1].Start == TimeSpan.FromSeconds(12),
        "SubtitleFileCodec.RetimeCues preserves intentional overlapping multi-speaker cues");
}

// --- 2.2.2-beta.3 W8 Regressions: Detail Page Auto Aggregation, Detail/Page Caching & Cross-Site Work Matching ---
{
    // 1. VodClientRouter detail caching, SeedDetailCache, and multi-page category caching (pages 1..3)
    var w8DetailFixture = new PartialDetailCmsFixture();
    using var w8Http = new SourceHttpClient(w8DetailFixture);
    using var w8Runtime = new SpiderRuntime(database);
    var w8Router = new VodClientRouter(new CmsClient(w8Http), new SpiderVodClient(w8Runtime), new NativeVodProviderRouter([]));
    var w8Site = new SourceSite { Key = "w8-cache", Name = "缓存源", Type = 4, Api = "https://w8.example.invalid/api" };
    var firstDetail = await w8Router.GetDetailAsync(w8Site, "known");
    var secondDetail = await w8Router.GetDetailAsync(w8Site, "known");
    Check(w8DetailFixture.DetailReads == 1 && firstDetail.PlayUrl == secondDetail.PlayUrl && !ReferenceEquals(firstDetail, secondDetail),
        "VodClientRouter caches playable detail responses for reuse and returns defensive copies");

    var seeded = new VodItem { Id = "preloaded-99", Name = "预载剧集", PlayFrom = "极速线", PlayUrl = "第1集$https://media.example.invalid/p99.mp4", SiteKey = w8Site.Key, SiteName = w8Site.Name };
    w8Router.SeedDetailCache(w8Site, seeded);
    var fromSeed = await w8Router.GetDetailAsync(w8Site, "preloaded-99");
    Check(w8DetailFixture.DetailReads == 1 && fromSeed.Name == "预载剧集" && fromSeed.PlayUrl == seeded.PlayUrl,
        "VodClientRouter.SeedDetailCache enables zero-network instant detail switches");

    // 2. SourceRecoveryService candidate site filtering and cross-site work matching
    var filteredSites = SourceRecoveryService.SelectCandidateSites(
    [
        new SourceSite { Key = "cur", Name = "当前", Type = 1, Api = "https://a.invalid", Searchable = 1 },
        new SourceSite { Key = "push", Name = "推送", Type = 3, Api = "csp_Push", Searchable = 1 },
        new SourceSite { Key = "douban", Name = "豆瓣", Type = 3, Api = "csp_Douban", Searchable = 1 },
        new SourceSite { Key = "chart", Name = "音乐", Type = 3, Api = "csp_KuwoAmns", Searchable = 1 },
        new SourceSite { Key = "dance", Name = "教学", Type = 3, Api = "csp_MusicAiTangDouGuard", Searchable = 1 },
        new SourceSite { Key = "ok1", Name = "主站1", Type = 1, Api = "https://ok1.invalid", Searchable = 1 },
        new SourceSite { Key = "nosearch", Name = "禁搜", Type = 1, Api = "https://no.invalid", Searchable = 0 }
    ], "cur", 12);
    Check(filteredSites.Count == 1 && filteredSites[0].Key == "ok1",
        "SourceRecoveryService excludes the current site, tools, metadata, non-film catalogs, and disabled search sites");

    var srcShow = new VodItem { Id = "1", Name = "慶餘年 第二季", Year = "2024", TypeName = "国产剧", Area = "中国大陆", Director = "孙皓" };
    var candSame = new VodItem { Id = "2", Name = "庆余年 第2季", Year = "", TypeName = "电视剧", Area = "内地", Director = "孙皓 / 李明" };
    var candWrongSeason = new VodItem { Id = "3", Name = "庆余年", Year = "2019", TypeName = "电视剧" };
    var candWrongType = new VodItem { Id = "4", Name = "庆余年 第二季", Year = "2024", TypeName = "电影" };
    Check(SourceRecoveryService.Matches(srcShow, candSame, PlaybackParsing.CleanTitle(srcShow.Name)) &&
          !SourceRecoveryService.Matches(srcShow, candWrongSeason, PlaybackParsing.CleanTitle(srcShow.Name)) &&
          !SourceRecoveryService.Matches(srcShow, candWrongType, PlaybackParsing.CleanTitle(srcShow.Name)),
        "SourceRecoveryService matches cross-site Traditional/Simplified and coarse-type equivalents while rejecting wrong season/type");

    Check(SearchScoring.CanonicalType(srcShow) == "电视剧" && SearchScoring.CanonicalType(candSame) == "电视剧" &&
          SearchScoring.NormalizeArea("中国大陆") == SearchScoring.NormalizeArea("内地") &&
          SearchScoring.ShareCompatibleDirector("孙皓", "孙皓 / 李明"),
        "SearchScoring normalizes coarse types, regions, and multi-director strings for cross-site aggregation");

    // 3. Progressive cloud expansion detection & DetailPage automatic aggregation wiring
    Check(CloudDriveService.ContainsUnexpandedShareUrl("夸克$https://pan.quark.cn/s/abc123") &&
          !CloudDriveService.ContainsUnexpandedShareUrl("极速线$https://cdn.example.invalid/1.m3u8"),
        "CloudDriveService.ContainsUnexpandedShareUrl distinguishes unexpanded cloud links from direct playable lines");

    var vodVmSource = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "ViewModels", "VodViewModel.cs"));
    var detailXamlSource = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Views", "DetailPage.xaml"));
    Check(vodVmSource.Contains("TriggerAutoAggregateSources(card, detail)", StringComparison.Ordinal) &&
          vodVmSource.Contains("ExpandCloudSharesProgressivelyAsync", StringComparison.Ordinal) &&
          vodVmSource.Contains("card.HasPreloadedDetail", StringComparison.Ordinal) &&
          detailXamlSource.Contains("AutomationProperties.Name=\"查找换源\"", StringComparison.Ordinal) &&
          detailXamlSource.Contains("AutoSourceStatus", StringComparison.Ordinal),
        "DetailPage automatically triggers cancellable background source aggregation, preserves manual refresh button, and reuses preloaded candidates");
}

// --- 2.2.2-beta.3 Step 9 Regressions: Security, MediaServer, EPG, Theme Parity, Diagnostics & Installer ---
{
    // 1. Styles/Tokens.xaml & Styles/Controls.xaml maintain strict 1:1 ThemeDictionaries key parity across Default, Light, HighContrast
    static (bool Balanced, int Count) VerifyThemeDictionaryParity(string xamlPath)
    {
        var doc = XDocument.Load(xamlPath);
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var td = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ResourceDictionary.ThemeDictionaries");
        if (td is null) return (false, 0);
        var sets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var dict in td.Elements())
        {
            var themeKey = dict.Attribute(xNs + "Key")?.Value;
            if (string.IsNullOrEmpty(themeKey)) continue;
            sets[themeKey] = dict.Elements()
                .Select(el => el.Attribute(xNs + "Key")?.Value)
                .Where(k => !string.IsNullOrEmpty(k))
                .Select(k => k!)
                .ToHashSet(StringComparer.Ordinal);
        }
        if (!sets.ContainsKey("Default") || !sets.ContainsKey("Light") || !sets.ContainsKey("HighContrast"))
            return (false, 0);
        var balanced = sets["Default"].SetEquals(sets["Light"]) && sets["Default"].SetEquals(sets["HighContrast"]) && sets["Default"].Count > 0;
        return (balanced, sets["Default"].Count);
    }

    var tokensParity = VerifyThemeDictionaryParity(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Styles", "Tokens.xaml"));
    var controlsParity = VerifyThemeDictionaryParity(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Styles", "Controls.xaml"));
    Check(tokensParity.Balanced && controlsParity.Balanced,
        $"Tokens.xaml ({tokensParity.Count}) and Controls.xaml ({controlsParity.Count}) maintain exact 3-theme Default/Light/HighContrast key parity");

    // 2. MediaServerService XXE rejection, NAS path containment, and api_key stripping
    var xxeBlocked = false;
    try
    {
        const string xxeXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini">]>
            <D:multistatus xmlns:D="DAV:"><D:response><D:href>/dav/&xxe;</D:href></D:response></D:multistatus>
            """;
        _ = MediaServerService.ParseWebDavMultistatus(
            new MediaServerConfig { Id = "xxe", Kind = MediaServerKind.WebDav, Address = "https://dav.example.invalid/dav/" },
            new Uri("https://dav.example.invalid/dav/"),
            xxeXml);
    }
    catch (System.Xml.XmlException) { xxeBlocked = true; }
    Check(xxeBlocked, "MediaServerService.ParseWebDavMultistatus prohibits DTD/XXE declarations");

    var nasTraversalBlocked = false;
    try { _ = MediaServerService.CombineNasPath(@"\\nas.local\media", @"..\..\Windows\System32"); }
    catch (InvalidDataException) { nasTraversalBlocked = true; }
    Check(nasTraversalBlocked, "MediaServerService.CombineNasPath rejects root-escaping relative traversal");

    var strippedPoster = MediaServerService.StripApiKeyFromUrl("https://emby.example.invalid/Items/1/Images/Primary?tag=abc&api_key=secret-99&X-Emby-Token=tok-88&maxHeight=480");
    Check(!strippedPoster.Contains("secret-99", StringComparison.Ordinal) &&
          !strippedPoster.Contains("tok-88", StringComparison.Ordinal) &&
          strippedPoster.Contains("tag=abc", StringComparison.Ordinal) &&
          strippedPoster.Contains("maxHeight=480", StringComparison.Ordinal),
        "MediaServerService.StripApiKeyFromUrl removes secret tokens while preserving safe image query parameters");

    // 3. EpgService XMLTV <channel><display-name> resolution
    var epgNow = DateTimeOffset.UtcNow;
    string EpgStamp(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0800";
    var epgXml = Encoding.UTF8.GetBytes(
        $"""<tv><channel id="ch-001"><display-name>CCTV-1</display-name><display-name>CCTV1综合</display-name></channel><programme channel="ch-001" start="{EpgStamp(epgNow.AddMinutes(-10))}" stop="{EpgStamp(epgNow.AddMinutes(30))}"><title>新闻联播</title></programme></tv>""");
    var (epgPrograms, epgNameMap) = EpgService.Parse(epgXml, epgNow);
    Check(epgPrograms.Count == 1 && epgPrograms[0].ChannelId == "ch-001" &&
          epgNameMap.TryGetValue("CCTV-1", out var mappedIds) && mappedIds.Contains("ch-001") &&
          epgNameMap.TryGetValue("CCTV1综合", out var mappedIds2) && mappedIds2.Contains("ch-001"),
        "EpgService.Parse indexes XMLTV <channel><display-name> aliases to channel ids");

    // 4. Diagnostics.Redact scrubs media/SMB userinfo and auth cookies/headers
    var step9Redacted = Diagnostics.Redact("rtsp://admin:pass123@192.168.1.9/live smb://nasuser:naspass@nas.local/share X-Emby-Token=embysecret99 SESSDATA=bili_sess_secret bili_jct=csrf_secret");
    Check(!step9Redacted.Contains("pass123", StringComparison.Ordinal) &&
          !step9Redacted.Contains("naspass", StringComparison.Ordinal) &&
          !step9Redacted.Contains("embysecret99", StringComparison.Ordinal) &&
          !step9Redacted.Contains("bili_sess_secret", StringComparison.Ordinal) &&
          !step9Redacted.Contains("csrf_secret", StringComparison.Ordinal),
        "Diagnostics.Redact scrubs rtsp/smb credentials, Emby tokens, and Bilibili cookies");

    // 5. DatabaseService.GetSettingsByPrefixAsync excludes sensitive keys by default
    await database.SetSettingAsync("step9.safe.option", "enabled");
    await database.SetSettingAsync("step9.safe.api_token", "top-secret-token");
    await database.SetSettingAsync("step9.safe.cookie", "SESSDATA=xyz");
    var safePrefixSettings = await database.GetSettingsByPrefixAsync("step9.safe.");
    Check(safePrefixSettings.Any(p => p.Key == "step9.safe.option") &&
          !safePrefixSettings.Any(p => p.Key == "step9.safe.api_token") &&
          !safePrefixSettings.Any(p => p.Key == "step9.safe.cookie"),
        "DatabaseService.GetSettingsByPrefixAsync filters out sensitive credential keys");

    // 6. TV-Update.iss includes full audio/ISO media file associations matching TV.iss
    var updateIss = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "installer", "TV-Update.iss"));
    Check(updateIss.Contains(".iso", StringComparison.OrdinalIgnoreCase) &&
          updateIss.Contains(".flac", StringComparison.OrdinalIgnoreCase) &&
          updateIss.Contains(".opus", StringComparison.OrdinalIgnoreCase) &&
          updateIss.Contains(".mp3", StringComparison.OrdinalIgnoreCase),
        "installer/TV-Update.iss registers ISO and lossless/compressed audio associations matching TV.iss");

    // 7. 7-repo live sweep fixes: GuaziVodProvider csp_Gz360, JsSpiderClient base64-zlib drpy rule inflation, Bilibili WBI/buvid3 detail/search
    Check(GuaziVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Gz360" }),
        "GuaziVodProvider natively supports csp_Gz360 sites from Feimao and Xiaosa");

    using (var zlibBuf = new MemoryStream())
    {
        using (var zs = new System.IO.Compression.ZLibStream(zlibBuf, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(Encoding.UTF8.GetBytes("var rule = { title: '静月', host: 'https://example.invalid' };"));
        var b64Zlib = Convert.ToBase64String(zlibBuf.ToArray());
        var inflatedRule = JsSpiderClient.TryDecompressDrpyScript(b64Zlib);
        Check(inflatedRule.Contains("title: '静月'", StringComparison.Ordinal),
            "JsSpiderClient.TryDecompressDrpyScript transparently inflates base64-zlib drpy2 rule payloads");
    }

    var biliProviderSrc = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "src", "TV", "Services", "Vod", "Native", "BilibiliVodProvider.cs"));
    Check(biliProviderSrc.Contains("ReadWbiApiAsync(site, \"/x/web-interface/view\"", StringComparison.Ordinal) &&
          biliProviderSrc.Contains("ReadWbiApiAsync(site, \"/x/web-interface/wbi/search/type\"", StringComparison.Ordinal),
        "BilibiliVodProvider signs public search and detail requests with buvid3 and WBI to prevent HTTP 412");

    // 8. Req 0 / 0b / 1 / 3 / 4 regressions: audio stability, diagnostic bundle export, legacy pack upgrade, special-site jump, and adapter polish
    {
        var rebindMethod = typeof(PlayerService).GetMethod("ShouldRebindDroppedAudioTrack", BindingFlags.NonPublic | BindingFlags.Static)!;
        var audioTrackFixture = new PlaybackTrack(1, "Chinese");
        object?[] args1 = [VLCState.Playing, false, -1, audioTrackFixture, 1, false, 0, 1000L, 0L, 0L, false];
        var r1 = (bool)rebindMethod.Invoke(null, args1)!;
        var lostSince = (long)args1[8]!;
        object?[] args2 = [VLCState.Playing, false, -1, audioTrackFixture, 1, false, 0, 1900L, lostSince, 0L, false];
        var r2 = (bool)rebindMethod.Invoke(null, args2)!;
        object?[] args2Fast = [VLCState.Playing, false, -1, audioTrackFixture, 1, false, 0, 1900L, lostSince, 0L, true];
        var r2Fast = (bool)rebindMethod.Invoke(null, args2Fast)!;
        object?[] args3 = [VLCState.Playing, false, -1, audioTrackFixture, 1, false, 0, 3100L, lostSince, 0L, false];
        var r3 = (bool)rebindMethod.Invoke(null, args3)!;
        object?[] argsDisabled = [VLCState.Playing, true, -1, audioTrackFixture, 1, false, 0, 5000L, lostSince, 0L, true];
        var rDisabled = (bool)rebindMethod.Invoke(null, argsDisabled)!;
        Check(!r1 && lostSince == 1000L && !r2 && r2Fast && r3 && !rDisabled,
            "PlayerService.ShouldRebindDroppedAudioTrack uses 800ms fast recovery after pause/device disconnect, 2000ms normally, and respects user mute/disable");

        var deviceErrMethod = typeof(PlayerService).GetMethod("IsAudioDeviceDisconnectLog", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check((bool)deviceErrMethod.Invoke(null, ["mmdevice", "session disconnected: device removed"])! &&
              (bool)deviceErrMethod.Invoke(null, ["wasapi", "cannot get current padding (error 0x88890004)"])! &&
              !(bool)deviceErrMethod.Invoke(null, ["main", "normal playback"])!,
            "PlayerService detects WASAPI/MMDevice audio output disconnects (0x88890004)");

        var tenBitMethod = typeof(TV.Controls.EnhancedVideoRenderer).GetMethod("IsTenBitFourCc", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check((bool)tenBitMethod.Invoke(null, ["P010"])! &&
              (bool)tenBitMethod.Invoke(null, ["I0AL"])! &&
              (bool)tenBitMethod.Invoke(null, ["DX10"])! &&
              !(bool)tenBitMethod.Invoke(null, ["NV12"])!,
            "EnhancedVideoRenderer.IsTenBitFourCc detects 10-bit FourCCs to avoid 8-bit swscale recursion");

        using var diagPlayer = new PlayerService { AudioOutputMode = 1 };
        var diagSnap = diagPlayer.CaptureDiagnosticsSnapshot();
        Check(diagSnap.AudioBackend == "DirectSound (mmdevice)",
            "PlayerService.CaptureDiagnosticsSnapshot reports configured audio output backend");
        var sport = new PlaybackRequest { SiteKey = "FeiqLive", Url = "rtmp://example.invalid/stream" };
        var regular = new PlaybackRequest { SiteKey = "AiGua", Url = "https://example.invalid/test.m3u8" };
        Check(diagPlayer.PreferCompleteLiveFrames(sport, 1) && !diagPlayer.PreferCompleteLiveFrames(sport, 2) &&
              !diagPlayer.PreferCompleteLiveFrames(regular, 1) &&
              !diagPlayer.PreferCompleteLiveFrames(new PlaybackRequest { SiteKey = sport.SiteKey, Url = sport.Url, IsMusic = true }, 1),
            "Normal-speed Feiq RTMP video can retain late frames while music, accelerated playback and ordinary VOD stay isolated");
        var hd = new PlaybackRequest { MainVideoHeight = 1080, ResolvedQuality = new QualityOption("HD", 1080) { FrameRate = 30 } };
        var uhd = new PlaybackRequest { MainVideoHeight = 2160 };
        Check(PlayerService.DecoderThreads(hd, false, 1, 1) == 1 &&
            PlayerService.DecoderThreads(new PlaybackRequest { MainVideoHeight = 480 }, false, 2, 1) == 2 &&
            PlayerService.DecoderThreads(hd, false, 2, 1) == 4 &&
            PlayerService.DecoderThreads(hd, false, 4, 1) == 4 &&
            PlayerService.DecoderThreads(hd, false, 24, 1) == 4 &&
            PlayerService.DecoderThreads(hd, false, 24, 2) > 4 &&
            PlayerService.DecoderThreads(uhd, false, 8, 1) == 6 &&
            PlayerService.DecoderThreads(uhd, false, 24, 1) == 12 &&
            PlayerService.DecoderThreads(uhd, true, 24, 1) == 2,
            "Software decoder workers follow available processors, resolution and speed instead of the display refresh rate");
        var budgetControl = new AdaptivePlaybackController();
        var cpuBudget = budgetControl.CpuBudget;
        cpuBudget.Observe(1000, 0, 4, true);
        cpuBudget.Observe(2000, 3200, 4, true);
        var ignoresSpike = !cpuBudget.Busy;
        cpuBudget.Observe(3000, 6400, 4, true);
        var limited = cpuBudget.Busy && budgetControl.UpdateEnhancement(1, 16, false) <= 0.60;
        for (var seconds = 4; seconds <= 6; seconds++) cpuBudget.Observe(seconds * 1000, 6400, 4, true);
        var held = cpuBudget.Busy;
        cpuBudget.Observe(7000, 6400, 4, true);
        Check(ignoresSpike && limited && held && !cpuBudget.Busy && budgetControl.UpdateEnhancement(1, 16, false) > 0.60,
            "CPU guard ignores single spikes, limits optional work after sustained load and releases with hysteresis");
        await diagPlayer.EnsureOutputModeAsync(sport, 1, CancellationToken.None);
        var sportCore = diagPlayer.MediaPlayer;
        await diagPlayer.EnsureOutputModeAsync(sport, 1, CancellationToken.None);
        var retained = ReferenceEquals(sportCore, diagPlayer.MediaPlayer);
        await diagPlayer.EnsureOutputModeAsync(regular, 1, CancellationToken.None);
        var vodCore = diagPlayer.MediaPlayer;
        await diagPlayer.EnsureOutputModeAsync(regular, 1, CancellationToken.None);
        Check(retained && !ReferenceEquals(sportCore, vodCore) && ReferenceEquals(vodCore, diagPlayer.MediaPlayer) &&
              diagPlayer.AudioOutputMode == 1, "Leaving sports live restores default VOD timing once and preserves the selected audio backend");

        // Beta6 regressions: HLS discontinuity seek preview, same-site verification upgrade, spider placeholder guard,
        // 2.39:1 letterbox-immune HDR metering, and byte-weighted ABR throughput stability.
        var discontPlaylist = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXTINF:5.0,\nseg0.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:5.0,\nseg1.ts\n#EXT-X-ENDLIST\n";
        var discontSeg = HlsManifest.FindPreviewSegment(discontPlaylist, new Uri("https://cdn.example/vod/index.m3u8"), 6_500);
        Check(discontSeg == new HlsPreviewSegment("https://cdn.example/vod/seg1.ts", 5_000),
            "HlsManifest.FindPreviewSegment resolves standalone segments across EXT-X-DISCONTINUITY playlists");

        Check(NativeSiteToolkit.IsSameSiteOrUpgrade(new Uri("http://example.com/vod"), new Uri("https://www.example.com/vod")) &&
              NativeSiteToolkit.IsSameSiteOrUpgrade(new Uri("https://www.example.com/vod"), new Uri("https://example.com/vod")) &&
              !NativeSiteToolkit.IsSameSiteOrUpgrade(new Uri("https://example.com/vod"), new Uri("http://example.com/vod")) &&
              !NativeSiteToolkit.IsSameSiteOrUpgrade(new Uri("https://example.com/vod"), new Uri("https://evil.invalid/vod")),
            "NativeSiteToolkit.IsSameSiteOrUpgrade accepts http->https and apex<->www while rejecting downgrade/cross-site");

        var loadingOnlyResp = new CmsResponse
        {
            List = [new VodItem { Id = "0", Name = "爬虫正在加载", Remarks = "请稍后刷新" }]
        };
        var mixedResp = new CmsResponse
        {
            List = [new VodItem { Id = "0", Name = "爬虫正在加载", Remarks = "请稍后刷新" }, new VodItem { Id = "1", Name = "三体", Remarks = "全30集" }]
        };
        Check(SpiderVodClient.IsLoadingPlaceholderOnly(loadingOnlyResp) &&
              !SpiderVodClient.IsLoadingPlaceholderOnly(mixedResp) &&
              TV.ViewModels.VodViewModel.NormalizeHomeResponse(loadingOnlyResp) is null &&
              TV.ViewModels.VodViewModel.NormalizeHomeResponse(mixedResp)?.List.Count == 1,
            "Spider loading placeholder detection catches placeholder-only responses and strips placeholder items cleanly");

        // 2.39:1 letterboxed HDR scene should yield nearly identical average nits to the un-letterboxed active scene
        var fullBright = new ushort[48 * 27];
        var letterboxed = new ushort[48 * 27];
        for (var r = 0; r < 27; r++)
        {
            for (var c = 0; c < 48; c++)
            {
                fullBright[r * 48 + c] = (ushort)(520 << 6);
                letterboxed[r * 48 + c] = (ushort)((r < 4 || r >= 23 ? 64 : 520) << 6);
            }
        }
        var restorerFull = new VideoColorRestorer();
        var restorerBox = new VideoColorRestorer();
        restorerFull.Reset(1000, false);
        restorerBox.Reset(1000, false);
        var pinFull = System.Runtime.InteropServices.GCHandle.Alloc(fullBright, System.Runtime.InteropServices.GCHandleType.Pinned);
        var pinBox = System.Runtime.InteropServices.GCHandle.Alloc(letterboxed, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var sFull = restorerFull.ObserveP010(pinFull.AddrOfPinnedObject(), 48 * 2, 48, 27, VideoColorKind.Hdr10, 1.0, 1000, false, 1000);
            var sBox = restorerBox.ObserveP010(pinBox.AddrOfPinnedObject(), 48 * 2, 48, 27, VideoColorKind.Hdr10, 1.0, 1000, false, 1000);
            Check(Math.Abs(sFull.AverageNits - sBox.AverageNits) < 1.0,
                "VideoColorRestorer excludes top/bottom cinemascope black bars from HDR luminance metering");
        }
        finally
        {
            pinFull.Free();
            pinBox.Free();
        }

        var weightedMeter = new NetworkThroughputMeter();
        for (var k = 0; k < 6; k++)
            weightedMeter.Record(1024 * 1024, TimeSpan.FromSeconds(1), 1000 + k * 1000);
        var beforeProbe = weightedMeter.Snapshot(7000);
        weightedMeter.Record(4096, TimeSpan.FromMilliseconds(5), 7500);
        var afterProbe = weightedMeter.Snapshot(7500);
        Check(afterProbe.Stability > 0.70 && Math.Abs(afterProbe.BytesPerSecond - beforeProbe.BytesPerSecond) / beforeProbe.BytesPerSecond < 0.20,
            "NetworkThroughputMeter byte-weights EWMA and variance so tiny probes do not distort stability");
    }

    {
        // DiagnosticBundleService export + strict secret redaction (works while Diagnostics writer holds diagnostic.log open!)
        Diagnostics.Log("LibVLC Warning main: playback way too early (-219001): playing silence");
        Diagnostics.Log("LibVLC Error main: option quiet does not exist");
        var logFile = Path.Combine(AppPaths.Root, "diagnostic.log");
        using (var appendStream = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var sw = new StreamWriter(appendStream, new UTF8Encoding(false)))
        {
            await sw.WriteLineAsync("[2026-12-06T19:28:30+08:00] LeakProbe sk-SecretKey1234567890 Bearer SecretJwtToken999 SESSDATA=BiliSecretCookie https://alice:SuperPass@example.invalid/x?token=QuerySecret");
        }
        var bundlePath = Path.Combine(args[0], "exported-diagnostics.zip");
        using var diagServices = new AppServices(playerOnly: true);
        var bundle = await DiagnosticBundleService.ExportAsync(diagServices, bundlePath);
        Check(File.Exists(bundle.OutputPath) && bundle.FileCount >= 3 && bundle.LogErrorLines >= 1 && bundle.LogWarningLines >= 1,
            "DiagnosticBundleService exports a valid ZIP bundle with parsed error and audio warning counts");
        using (var zip = ZipFile.OpenRead(bundlePath))
        {
            var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(entryNames.Contains("summary.txt") && entryNames.Contains("diagnostics.json") &&
                  entryNames.Contains("logs/diagnostic.log") && !entryNames.Any(n => n.EndsWith(".db", StringComparison.OrdinalIgnoreCase)),
                "Diagnostic bundle includes summary.txt, diagnostics.json, and diagnostic.log while excluding database files");
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                Check(!body.Contains("SecretKey1234567890", StringComparison.Ordinal) &&
                      !body.Contains("SecretJwtToken999", StringComparison.Ordinal) &&
                      !body.Contains("BiliSecretCookie", StringComparison.Ordinal) &&
                      !body.Contains("SuperPass", StringComparison.Ordinal) &&
                      !body.Contains("QuerySecret", StringComparison.Ordinal),
                    "Diagnostic bundle entry " + entry.FullName + " strictly redacts API keys, tokens, cookies, and URL secrets");
            }
        }
    }

    {
        // Unified special-site classification across all 7 repos
        var classify = typeof(SourceSite).GetMethod("ClassifyTool", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check(classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_FishConfig" }])!.ToString() == "Settings" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_AAConfigAmns" }])!.ToString() == "Settings" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_MyPanAmns" }])!.ToString() == "CloudDrive" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_MyAllAmns" }])!.ToString() == "CloudDrive" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_PanQuark" }])!.ToString() == "CloudDrive" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_Emby" }])!.ToString() == "Files" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_PushCAT" }])!.ToString() == "Push" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_MarketCAT" }])!.ToString() == "Market" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_Store" }])!.ToString() == "Market" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_Guazi" }])!.ToString() == "None",
            "SourceSite.ClassifyTool maps Settings/CloudDrive/Files/Push/Market special sites across all repos without catching normal VOD sites");
        foreach (var suffix in new[] { "", "GuArD", "CAT", "Amns" })
        {
            string? Kind(string stem) => classify.Invoke(null, [new SourceSite { Type = 3, Api = $"csp_{stem}{suffix}" }])?.ToString();
            Check(Kind("EmbyDiy") == "Files" && Kind("WebDav") == "Files" && Kind("PushAgent") == "Push" &&
                Kind("WPBzm") == "Market" && Kind("ConfigCenter") == "Settings" && Kind("MyDrive") == "CloudDrive",
                $"Complete app tool protocol names support one variant suffix '{suffix}'");
        }
        Check(new[] { "csp_LocalMovie", "csp_PushFilm", "csp_PushCATGuard", "csp_XConfig",
                "csp_MovieSetting", "csp_MyCloudSeries", "csp_StoreVideo", "csp_WallpaperVideo",
                "csp_PanSearch", "https://example.org/csp_Config" }.All(api =>
                classify.Invoke(null, [new SourceSite { Type = 3, Api = api }])?.ToString() == "None") &&
              classify.Invoke(null, [new SourceSite { Type = 1, Api = "csp_Push" }])?.ToString() == "None" &&
              classify.Invoke(null, [new SourceSite { Type = 3, Api = "csp_Local", Ext = JsonSerializer.SerializeToElement("https://example.org/list") }])?.ToString() == "None",
              "Keyword collisions and configured remote lists must not take over desktop navigation");

        // ImageCacheService inline header suffix unwrapping, Douban CDN referer & cover upgrade
        var unwrapMethod = typeof(TV.Services.Imaging.ImageCacheService).GetMethod("Unwrap", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check((string?)unwrapMethod.Invoke(null, ["https://img3.doubanio.com/p1.jpg@Referer=https://api.douban.com/@User-Agent=Mozilla"]) == "https://img3.doubanio.com/p1.jpg" &&
              (string?)unwrapMethod.Invoke(null, ["https://img3.doubanio.com/p2.jpg@Headers={\"Referer\":\"https://www.douban.com/\"}"]) == "https://img3.doubanio.com/p2.jpg",
            "ImageCacheService.Unwrap strips TVBox inline @Referer/@User-Agent/@Headers suffixes");
        Check(TV.Services.Imaging.ImageCacheService.ResolveReferer(new Uri("https://img9.doubanio.com/view/photo/s_ratio_poster/public/p123.jpg")) == "https://movie.douban.com/" &&
              TV.Services.Imaging.ImageCacheService.ResolveReferer(new Uri("https://i0.hdslb.com/bfs/archive/x.jpg")) == "https://www.bilibili.com/" &&
              TV.Services.Metadata.DoubanService.UpgradeDoubanCoverUrl("http://img1.doubanio.com/view/photo/s_ratio_poster/public/p1.jpg") == "https://img1.doubanio.com/view/photo/m_ratio_poster/public/p1.jpg",
            "ImageCacheService resolves doubanio/hdslb referers and DoubanService upgrades poster URLs to HTTPS m_ratio_poster");

        // BilibiliVodProvider gzip decompression + expanded native provider routing
        using (var gzBuf = new MemoryStream())
        {
            using (var gz = new GZipStream(gzBuf, CompressionLevel.Fastest, leaveOpen: true))
                gz.Write(Encoding.UTF8.GetBytes("{\"class\":[{\"type_id\":\"1\",\"type_name\":\"测试\"}]}"));
            var gunzipMethod = typeof(BilibiliVodProvider).GetMethod("MaybeGunzip", BindingFlags.NonPublic | BindingFlags.Static)!;
            var plain = Encoding.UTF8.GetString((byte[])gunzipMethod.Invoke(null, [gzBuf.ToArray()])!);
            Check(plain.Contains("\"type_name\":\"测试\"", StringComparison.Ordinal),
                "BilibiliVodProvider.MaybeGunzip transparently inflates gzip-compressed Bilibili category configs");
        }

        using var extDoc = JsonDocument.Parse("{\"site\":\"https://example.invalid\"}");
        Check(WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_PanWebShare", Ext = extDoc.RootElement }) &&
              WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_MoggCAT", Ext = extDoc.RootElement }) &&
              WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_WobgAmns", Ext = extDoc.RootElement }) &&
              WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_AiNewWoggGuard", Ext = extDoc.RootElement }) &&
              GuaziVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_GuaziAmns" }) &&
              GuaziVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_WexAiGuaZiGuard" }) &&
              DoubanVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_NewDouBanGuard" }) &&
              DoubanVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Douban2" }) &&
              BilibiliVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_BiliAmns" }) &&
              BilibiliVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_BiliYS" }),
            "Native VOD providers support expanded 7-repo aliases (PanWebShare/MoggCAT/WobgAmns/AiNewWoggGuard/GuaziAmns/NewDouBanGuard/Douban2/BiliAmns/BiliYS)");

        // Phase 1 & 3 regressions: XbpqVodProvider, CMS10 HttpSpiderProvider, Rebo AppRJ, and smart desktop-first recovery priority
        using var xbpqExt = JsonDocument.Parse("{\"分类\":\"电影$1#剧集$2\",\"分类url\":\"https://example.invalid/list/{cateId}-{catePg}.html\"}");
        Check(XbpqVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_XBPQ", Ext = xbpqExt.RootElement }) &&
              XbpqVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBPQCAT", Ext = xbpqExt.RootElement }),
            "XbpqVodProvider supports csp_XBPQ and csp_HBPQCAT rules natively");

        var xbpqSample = "<div class=\"card\"><a href=\"/v/1\" title=\"三体\"></a></div><div class=\"card\"><a href=\"/v/2\" title=\"流浪地球\"></a></div>";
        var xbpqBlocks = XbpqVodProvider.ExtractAll(xbpqSample, "<div class=\"card\">&&</div>");
        Check(xbpqBlocks.Count == 2 &&
              XbpqVodProvider.ExtractFirst(xbpqBlocks[0], "title=\"&&\"") == "三体" &&
              XbpqVodProvider.ExtractFirst(xbpqBlocks[1], "missing&&x||href=\"&&\"") == "/v/2",
            "XbpqVodProvider rule extractor handles && slicing and || branch fallbacks accurately");

        using var cms10Ext = JsonDocument.Parse("\"https://vs.okcdn100.top/api.php/provide/vod/\"");
        Check(HttpSpiderProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBcms10CAT", Ext = cms10Ext.RootElement }),
            "HttpSpiderProvider natively supports csp_HBcms10CAT standard MacCMS v10 JSON endpoints");

        using var reboRjExt = JsonDocument.Parse("{\"url\":\"http://v.rbotv.cn\"}");
        using var otherRjExt = JsonDocument.Parse("{\"url\":\"http://other.example.invalid\"}");
        Check(ReboVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_AppRJ", Ext = reboRjExt.RootElement }) &&
              !ReboVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_AppRJ", Ext = otherRjExt.RootElement }),
            "ReboVodProvider handles csp_AppRJ endpoints pointing to rbotv/rebozj without hijacking unrelated AppRJ URLs");

        var slowJavaSite = new SourceSite { Type = 3, Key = "so-first", Api = "csp_UnknownSo", Jar = "https://example.invalid/spider.jar" };
        var fastNativeSite = new SourceSite { Type = 3, Key = "guazi-native", Api = "csp_GuaziAmns" };
        var xbpqSite = new SourceSite { Type = 3, Key = "xbpq-native", Api = "csp_XBPQ", Ext = xbpqExt.RootElement };
        var ranked = SourceRecoveryService.SelectCandidateSites([slowJavaSite, xbpqSite, fastNativeSite], "current", 3);
        Check(ranked.Count == 3 && ranked[0].Key != "so-first" && ranked[^1].Key == "so-first",
            "SourceRecoveryService prioritizes fast desktop-native/XBPQ sites ahead of generic Java spiders");
        using var recServices = new AppServices(playerOnly: true);
        recServices.SourceRecovery.MarkUnsupportedNativeSite(slowJavaSite);
        var filtered = SourceRecoveryService.SelectCandidateSites([slowJavaSite, fastNativeSite], "current", 3, recServices.SourceRecovery.IsUnsupportedNativeSite);
        Check(filtered.Count == 1 && filtered[0].Key == "guazi-native",
            "SourceRecoveryService excludes session-recorded unsupported Android-native (.so) sites from subsequent auto-recovery");
        Check(!recServices.SourceRecovery.IsUnsupportedNativeSite(new SourceSite
            { Type = 3, Key = slowJavaSite.Key, Api = slowJavaSite.Api, RepositoryFingerprint = "updated-repository" }),
            "A native failure in one repository identity does not suppress the same site key in an updated repository");
        recServices.SourceRecovery.MarkUnsupportedNativeSite(slowJavaSite, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        var retried = SourceRecoveryService.SelectCandidateSites([slowJavaSite, fastNativeSite], "current", 3, recServices.SourceRecovery.IsUnsupportedNativeSite);
        Check(retried.Count == 2,
            "Expired native failure suppression permits recovery to retry a station after adapters may have changed");
    }
}

// --- Step 6b targeted coverage: proxy caches, persisted cloud state and provider retry contracts ---
{
    using var hlsSessionOrigin = new SegmentFixture();
    using var hlsSessionProxy = new CloudMediaProxy(cleanHls: () => false);
    using var hlsSessionClient = new HttpClient();
    const string hlsSessionPlaylist = "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\n0.ts\n#EXTINF:2,\n1.ts\n#EXTINF:2,\n2.ts\n#EXT-X-ENDLIST\n";
    var hlsSessionAddress = hlsSessionProxy.Register(
        new CloudPlayResult(hlsSessionOrigin.BaseUrl + "sessions.m3u8", new Dictionary<string, string>(), "application/vnd.apple.mpegurl"),
        null, 1, 1, hlsSessionPlaylist);
    var hlsSessionBody = await hlsSessionClient.GetStringAsync(hlsSessionAddress);
    var hlsSessionSegment = hlsSessionBody.Split('\n').First(line => line.StartsWith("http", StringComparison.Ordinal)).Trim();
    var hlsSessionId = new Uri(hlsSessionSegment).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last().Split('.', 2)[0];
    var hlsSessionSessions = typeof(CloudMediaProxy).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(hlsSessionProxy)!;
    object?[] hlsSessionArgs = [hlsSessionId, null];
    var hlsSessionFound = (bool)hlsSessionSessions.GetType().GetMethod("TryGetValue")!.Invoke(hlsSessionSessions, hlsSessionArgs)!;
    var hlsSession = hlsSessionArgs[1]!;
    var hlsSessionOwner = hlsSession.GetType().GetProperty("PlaylistOwnerId")!.GetValue(hlsSession) as string;
    using (var hlsSessionRequest = new HttpRequestMessage(HttpMethod.Get, hlsSessionSegment))
    {
        hlsSessionRequest.Headers.TryAddWithoutValidation("Range", "bytes=0-");
        using var hlsSessionResponse = await hlsSessionClient.SendAsync(hlsSessionRequest);
        var hlsSessionBytes = await hlsSessionResponse.Content.ReadAsByteArrayAsync();
        var hlsSessionCache = hlsSession.GetType().GetProperty("BlockCache")!.GetValue(hlsSession);
        Check(hlsSessionFound && hlsSessionOwner is not null && hlsSessionBytes.Length == 32 * 1024 && hlsSessionCache is null,
            "An HLS segment Range bytes=0- request is served by the prefetch path without allocating CloudBlockCache");
    }
    hlsSessionProxy.ReleaseAddress(hlsSessionAddress);
}

{
    using var origin = new SegmentFixture();
    using var proxy = new CloudMediaProxy(cleanHls: () => false);
    using var local = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var manifest = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
        string.Concat(Enumerable.Range(0, 100).Select(i => $"#EXTINF:4,\n{i}.ts\n")) + "#EXT-X-ENDLIST\n";
    string Playlist(string name) => proxy.Register(
        new CloudPlayResult(origin.BaseUrl + name + ".m3u8", new Dictionary<string, string>(), "application/vnd.apple.mpegurl"),
        null, 1, 1, manifest);
    var address = Playlist("main");
    var other = Playlist("other");
    var urls = (await local.GetStringAsync(address, deadline.Token)).Split('\n')
        .Where(line => line.StartsWith("http", StringComparison.Ordinal)).Select(line => line.Trim()).ToArray();
    _ = await local.GetByteArrayAsync(urls[65], deadline.Token);
    Check(proxy.NotifyVodSeek(other, 261000, 42000, VodSeekPhase.Commit) == null &&
          proxy.NotifyVodSeek(address, 261000, 42000, VodSeekPhase.Draining) == null,
        "Neither an unrelated session nor a provisional thumb movement starts a speculative download");
    var paused = proxy.NotifyVodSeek(address, 261000, 42000, VodSeekPhase.PausedTarget);
    while (origin.Count(10) == 0) await Task.Delay(10, deadline.Token);
    var adopted = proxy.NotifyVodSeek(address, 261000, 42000, VodSeekPhase.Commit);
    Check(paused != null && ReferenceEquals(adopted, paused) && !paused.IsCompleted,
        "Paused seek warms the chosen segment once and resumes against that same download");
    await Task.Delay(90, deadline.Token);
    proxy.ApplyMemoryBudget(64L << 20, 32L << 20);
    _ = await local.GetByteArrayAsync(urls[66], deadline.Token);
    proxy.ApplyMemoryBudget(64L << 20, 32L << 20);
    Check(adopted is { IsCompleted: false }, "A late packet on the previous timeline cannot acknowledge a new seek");
    var target = await local.GetByteArrayAsync(urls[10], deadline.Token);
    Check(adopted is { IsCompletedSuccessfully: true } && target.Length == 32768 && target.All(b => b == 10) && origin.Count(10) == 1,
        "A completed distant target survives cache trimming while the player finishes its old read");
    var abandoned = proxy.NotifyVodSeek(address, 42000, 300000, VodSeekPhase.Commit);
    var latest = proxy.NotifyVodSeek(address, 42000, 160000, VodSeekPhase.Commit);
    if (abandoned != null) await abandoned.WaitAsync(deadline.Token);
    Check(abandoned is { IsCompleted: true } && latest is { IsCompleted: false },
        "Replacing a pending seek retires only the previous target");
    proxy.CancelVodReads(address);
    if (latest != null) await latest.WaitAsync(deadline.Token);
    Check(latest is { IsCompleted: true }, "Stop wakes a pending HLS destination without waiting for the network");
    proxy.ReleaseAddress(address);
    proxy.ReleaseAddress(other);
}

{
    using var refreshOrigin = new WeakNetworkFixture();
    using var refreshProxy = new CloudMediaProxy();
    using var refreshClient = new HttpClient();
    var refreshCalls = 0;
    var refreshAddress = refreshProxy.Register(
        new CloudPlayResult(refreshOrigin.BaseUrl + "range-video.mp4", new Dictionary<string, string>(), "video/mp4", ".mp4")
            { UseBoundedRanges = true },
        null, 1, 1,
        refresh: _ =>
        {
            Interlocked.Increment(ref refreshCalls);
            return Task.FromResult(new CloudPlayResult(refreshOrigin.BaseUrl + "range-video.mp4", new Dictionary<string, string>(), "video/mp4", ".mp4")
                { UseBoundedRanges = true });
        });
    async Task<byte[]> ReadRefreshHeadAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, refreshAddress);
        request.Headers.Range = new RangeHeaderValue(0, 4095);
        using var response = await refreshClient.SendAsync(request);
        return await response.Content.ReadAsByteArrayAsync();
    }
    var firstHead = await ReadRefreshHeadAsync();
    var refreshId = new Uri(refreshAddress).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last().Split('.', 2)[0];
    var refreshSessions = typeof(CloudMediaProxy).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(refreshProxy)!;
    object?[] refreshSessionArgs = [refreshId, null];
    var refreshFound = (bool)refreshSessions.GetType().GetMethod("TryGetValue")!.Invoke(refreshSessions, refreshSessionArgs)!;
    var refreshSession = refreshSessionArgs[1]!;
    var refreshResultProperty = refreshSession.GetType().GetProperty("Result")!;
    var refreshCacheProperty = refreshSession.GetType().GetProperty("BlockCache")!;
    var refreshRetiredProperty = refreshSession.GetType().GetProperty("RetiredCaches")!;
    var activeCache = refreshCacheProperty.GetValue(refreshSession) as CloudBlockCache;
    var firstResult = (CloudPlayResult)refreshResultProperty.GetValue(refreshSession)!;
    refreshResultProperty.SetValue(refreshSession, firstResult with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
    byte[] inFlightBytes = new byte[4096];
    await using (var inFlightReader = activeCache!.OpenRangeStream(0, 4095))
    {
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, refreshAddress);
        using var headResponse = await refreshClient.SendAsync(headRequest);
        headResponse.EnsureSuccessStatusCode();
        var readOffset = 0;
        while (readOffset < inFlightBytes.Length)
        {
            var n = await inFlightReader.ReadAsync(inFlightBytes.AsMemory(readOffset));
            if (n <= 0) break;
            readOffset += n;
        }
        Check(readOffset == 4096 && inFlightBytes.SequenceEqual(firstHead),
            "An in-flight OpenRangeStream reader finishes cleanly after session refresh retires its CloudBlockCache");
    }
    var secondHead = await ReadRefreshHeadAsync();
    var refreshedCache = refreshCacheProperty.GetValue(refreshSession) as CloudBlockCache;
    var retired = refreshRetiredProperty.GetValue(refreshSession) as System.Collections.IList;
    var retiredCache = retired is { Count: 1 } ? retired[0] as CloudBlockCache : null;
    Check(refreshFound && firstHead.Length == 4096 && secondHead.Length == 4096 && refreshCalls == 1 &&
          activeCache is { IsDisposed: false } && retiredCache == activeCache &&
          refreshedCache is { IsDisposed: false } && !ReferenceEquals(refreshedCache, activeCache),
        "A direct-stream refresh retires the previous CloudBlockCache instead of disposing it while readers may still use it");
    refreshProxy.ReleaseAddress(refreshAddress);
    Check(activeCache is { IsDisposed: true } && refreshedCache is { IsDisposed: true } && retiredCache is { IsDisposed: true },
        "Releasing a refreshed proxy session disposes both the active and retired CloudBlockCache instances");
}

{
    using var savedBaiduHttp = new CloudHttpClient(new BaiduDriveApiFixture(), allowAutoRedirect: true);
    using var savedBaidu = new BaiduCloudProvider(savedBaiduHttp, _ => Task.FromResult("BDUSS=owned-fixture"), database);
    const string savedCredential = "BDUSS=owned-fixture";
    var savedAccount = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(savedCredential)))[..12];
    const string savedShareId = "1saved-share";
    const string savedFileId = "456";
    await database.SetSettingAsync($"cloud.saved.Baidu.{savedAccount}/{savedShareId}/{savedFileId}", "saved-fs-456");
    savedBaidu.ClearShareCache();
    var savedPlayback = await savedBaidu.PlayAsync(
        new CloudFile(CloudProviderKind.Baidu, savedShareId, savedFileId, "", "saved.mp4", 100), "原画");
    var savedContexts = typeof(BaiduCloudProvider).GetField("_shareContexts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(savedBaidu)!;
    var savedContextCount = (int)savedContexts.GetType().GetProperty("Count")!.GetValue(savedContexts)!;
    Check(savedPlayback.Url == "https://download.example.invalid/media.mp4" && savedContextCount == 0,
        "A persisted Baidu saved-file mapping resolves playback without a live share context");
}

{
    using var markerHttp = new CloudHttpClient(new StaticTextFixture("{}"), allowAutoRedirect: true);
    using var markerProvider = new AliCloudProvider(markerHttp);
    var recordMarker = typeof(AliCloudProvider).GetMethod("RecordMarker", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var clearMarkers = typeof(AliCloudProvider).GetMethod("ClearMarkers", BindingFlags.Instance | BindingFlags.NonPublic)!;
    for (var markerIndex = 0; markerIndex < 600; markerIndex++)
        recordMarker.Invoke(markerProvider, new object?[] { $"bulk/{markerIndex}", 2, $"marker-{markerIndex}" });
    var markersField = typeof(AliCloudProvider).GetField("_markers", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var markers = markersField.GetValue(markerProvider)!;
    var markerCount = (int)markers.GetType().GetProperty("Count")!.GetValue(markers)!;
    recordMarker.Invoke(markerProvider, new object?[] { "list/drive/root", 2, "stale-page-2" });
    recordMarker.Invoke(markerProvider, new object?[] { "list/drive/root", 3, "stale-page-3" });
    recordMarker.Invoke(markerProvider, new object?[] { "search/drive/term", 2, "keep-search" });
    recordMarker.Invoke(markerProvider, new object?[] { "list/drive/root/last", 2, "keep-nonnumeric" });
    clearMarkers.Invoke(markerProvider, new object?[] { "list/drive/root" });
    var markerKeys = ((System.Collections.IEnumerable)markers.GetType().GetProperty("Keys")!.GetValue(markers)!)
        .Cast<string>().ToHashSet(StringComparer.Ordinal);
    Check(markerCount <= 512 && markerKeys.Count <= 512 &&
          !markerKeys.Contains("list/drive/root/2") && !markerKeys.Contains("list/drive/root/3") &&
          markerKeys.Contains("search/drive/term/2") && markerKeys.Contains("list/drive/root/last/2"),
        "AliCloudProvider bounds marker retention and page 1 clears only stale numeric markers for its own key");
}

{
    // Exercise two registered providers so this also verifies the portable field store.
    AggregateDanmakuService Toggles(DatabaseService db) => new([
        new FakeAggregateDanmakuSource("renren", "并发 A", () => new AggregateDanmakuResult("并发 A", "三体", "第1集", [])),
        new FakeAggregateDanmakuSource("iqiyi", "并发 B", () => new AggregateDanmakuResult("并发 B", "三体", "第1集", []))], db);
    using var toggleService = Toggles(database);
    await Task.WhenAll(toggleService.SetSourceEnabledAsync("renren", true), toggleService.SetSourceEnabledAsync("iqiyi", true));
    Check((await toggleService.GetDisabledSourcesAsync()).Count == 0, "Concurrent provider toggles start enabled");
    await Task.WhenAll(toggleService.SetSourceEnabledAsync("renren", false), toggleService.SetSourceEnabledAsync("iqiyi", false));
    using var reopened = new DatabaseService();
    using var freshToggles = Toggles(reopened);
    var disabledToggles = await freshToggles.GetDisabledSourcesAsync();
    Check(await reopened.GetSettingAsync("dm.provider.renren") == "false" &&
          await reopened.GetSettingAsync("dm.provider.iqiyi") == "false" &&
          await reopened.GetSettingAsync(AggregateDanmakuService.DisabledSourcesSettingKey) == null &&
          disabledToggles.SetEquals(["renren","iqiyi"]),
        "Concurrent AggregateDanmakuService source toggles persist both disabled flags without lost updates");
    await toggleService.SetSourceEnabledAsync("renren", true);
    Check((await toggleService.GetDisabledSourcesAsync()).SetEquals(["iqiyi"]),
        "Restoring one provider does not reset the other");
    await toggleService.SetSourceEnabledAsync("iqiyi", true);
}

{
    var wbiStateField = typeof(BilibiliVodProvider).GetField("_wbiState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var wbiStateType = wbiStateField.FieldType;
    void ResetWbiState() => wbiStateField.SetValue(null, Activator.CreateInstance(wbiStateType,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
        new object?[] { "", "", "", "", DateTimeOffset.MinValue }, null));
    (string Buvid3, string Img, DateTimeOffset ExpiresAt) ReadWbiState()
    {
        var state = wbiStateField.GetValue(null)!;
        var type = state.GetType();
        return ((string)type.GetProperty("Buvid3")!.GetValue(state)!,
            (string)type.GetProperty("Img")!.GetValue(state)!,
            (DateTimeOffset)type.GetProperty("ExpiresAt")!.GetValue(state)!);
    }

    using (var ttlFixture = new BilibiliWbiFixture { ProvideBuvid3 = false })
    using (var ttlHttp = new SourceHttpClient(ttlFixture))
    {
        ResetWbiState();
        var ttlProvider = new BilibiliVodProvider(ttlHttp, null);
        await ttlProvider.SearchAsync(new SourceSite { Type = 3, Api = "csp_Bili" }, "测试", 1);
        var (buvid3, _, expiresAt) = ReadWbiState();
        Check(buvid3.Length == 0 && expiresAt > DateTimeOffset.UtcNow && expiresAt - DateTimeOffset.UtcNow <= TimeSpan.FromSeconds(60),
            "Bilibili WBI context without buvid3 uses a short 45-second TTL instead of caching for 30 minutes");
    }

    using (var noKeyFixture = new BilibiliWbiFixture { ProvideWbiKeys = false })
    using (var noKeyHttp = new SourceHttpClient(noKeyFixture))
    {
        ResetWbiState();
        var noKeyProvider = new BilibiliVodProvider(noKeyHttp, null);
        await CheckThrows<InvalidDataException>(() => noKeyProvider.SearchAsync(new SourceSite { Type = 3, Api = "csp_Bili" }, "测试", 1),
            "Bilibili refuses an unsigned WBI search when the signature keys are unavailable");
        Check(noKeyFixture.SearchCalls == 0,
            "An unavailable WBI key set never sends an unsigned /x/web-interface/wbi/search/type request");
    }

    using (var favoriteFixture = new BilibiliWbiFixture())
    using (var favoriteHttp = new SourceHttpClient(favoriteFixture))
    {
        ResetWbiState();
        var favoriteProvider = new BilibiliVodProvider(favoriteHttp, null);
        var personal = BilibiliVodProvider.NewLibrarySite();
        var item = await favoriteProvider.GetDetailAsync(personal, "1234");
        Check(item.PlayFrom == "B站" && item.PlayUrl == "上$1234+56#下$1234+57" &&
              item.Picture == "https://i0.hdslb.com/a.jpg",
            "Favorites use the selected upload parts only, with no related-feed request or fallback");
        await CheckThrows<InvalidDataException>(() => favoriteProvider.GetDetailAsync(personal, "1235"),
            "A favorite must not silently play another upload");
    }

    using (var json412Fixture = new BilibiliWbiFixture { RejectSearchWithJson412First = true })
    using (var json412Http = new SourceHttpClient(json412Fixture))
    {
        ResetWbiState();
        var json412Provider = new BilibiliVodProvider(json412Http, null);
        var json412Result = await json412Provider.SearchAsync(new SourceSite { Type = 3, Api = "csp_Bili" }, "测试", 1);
        var (_, _, json412ExpiresAt) = ReadWbiState();
        Check(json412Result.List.Count == 0 && json412Fixture.SearchCalls == 2 && json412Fixture.NavCalls >= 2 &&
              json412Fixture.SpiCalls >= 2 &&
              json412Fixture.LastSearchQuery?.Contains("w_rid=", StringComparison.Ordinal) == true &&
              json412ExpiresAt - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(20),
            "A JSON -412 WBI rejection clears the cached keys, refreshes them and succeeds on the single retry");
    }

    using (var http412Fixture = new BilibiliWbiFixture { RejectSearchWithHttp412First = true })
    using (var http412Http = new SourceHttpClient(http412Fixture))
    {
        ResetWbiState();
        var http412Provider = new BilibiliVodProvider(http412Http, null);
        var http412Result = await http412Provider.SearchAsync(new SourceSite { Type = 3, Api = "csp_Bili" }, "测试", 1);
        Check(http412Result.List.Count == 0 && http412Fixture.SearchCalls == 2 && http412Fixture.NavCalls >= 2,
            "An HTTP 412 WBI rejection also refreshes the keys and retries once");
    }

    using (var always412Fixture = new BilibiliWbiFixture { AlwaysRejectSearch412 = true })
    using (var always412Http = new SourceHttpClient(always412Fixture))
    {
        ResetWbiState();
        var always412Provider = new BilibiliVodProvider(always412Http, null);
        await CheckThrows<SiteVerificationRequiredException>(() => always412Provider.SearchAsync(new SourceSite { Type = 3, Api = "csp_Bili" }, "测试", 1),
            "Bilibili stops after one WBI refresh and requests in-app official verification when 412 persists");
        Check(always412Fixture.SearchCalls == 2,
            "A persistent WBI 412 performs exactly one retry instead of looping");
    }

    using (var loginFixture = new BilibiliWbiFixture { RejectSearchWithLogin101First = true })
    using (var loginHttp = new SourceHttpClient(loginFixture))
    {
        ResetWbiState();
        var loginProvider = new BilibiliVodProvider(loginHttp, null);
        var loginSite = new SourceSite
        {
            Type = 3, Api = "csp_Bili",
            Header = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["Cookie"] = "SESSDATA=private; bili_jct=secret" })
        };
        var loginResult = await loginProvider.SearchAsync(loginSite, "测试", 1);
        Check(loginResult.List.Count == 0 && loginFixture.SearchCalls == 2 &&
              loginFixture.SearchCookies.Count == 2 &&
              loginFixture.SearchCookies[0].Contains("SESSDATA=private", StringComparison.Ordinal) &&
              loginFixture.SearchCookies[1] == "buvid3=fixture-buvid3",
            "A Bilibili -101 login rejection retries once with only the buvid3 cookie and succeeds");
    }
    ResetWbiState();
}

await DebugRegressions.RunAsync(args[0], Check);
ShaderRegressions.Run(Check);
Console.WriteLine($"{checks} checks passed");

static string EncryptTvBoxAesHex(string plainText, string key, string iv)
{
    var keyBytes = Encoding.UTF8.GetBytes(key.PadRight(16, '0')[..16]);
    var ivBytes = Encoding.UTF8.GetBytes(iv.PadRight(16, '0')[..16]);
    using var aes = Aes.Create();
    aes.Mode = CipherMode.CBC;
    aes.Padding = PaddingMode.PKCS7;
    aes.Key = keyBytes;
    aes.IV = ivBytes;
    using var encryptor = aes.CreateEncryptor();
    var plainBytes = Encoding.UTF8.GetBytes(plainText);
    var cipher = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
    var prefixHex = Convert.ToHexString(Encoding.UTF8.GetBytes($"$#{key}#$")).ToLowerInvariant();
    var cipherHex = Convert.ToHexString(cipher).ToLowerInvariant();
    var ivHex = Convert.ToHexString(Encoding.UTF8.GetBytes(iv)).ToLowerInvariant();
    return prefixHex + cipherHex + ivHex;
}

sealed class RemoteMediaRangeFixture(byte[] media, bool ignoreTailRange = false) : HttpMessageHandler
{
    internal long BytesSent { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var range = request.Headers.Range?.Ranges.SingleOrDefault();
        if (range?.From is > 0 && ignoreTailRange)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(media) });
        var from = range?.From ?? 0;
        var to = Math.Min(range?.To ?? media.Length - 1, media.Length - 1);
        var body = media[(int)from..(int)(to + 1)];
        BytesSent += body.Length;
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, media.Length);
        return Task.FromResult(response);
    }
}

sealed class StaticTextFixture(string body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
}

sealed class LocalPreviewFixture : HttpMessageHandler
{
    internal int Calls { get; private set; }
    internal bool AllPreview { get; private set; } = true;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Calls++;
        AllPreview &= request.Headers.UserAgent.ToString() == SeekThumbnailService.SegmentPreviewUserAgent &&
                      request.Headers.Range == null && !request.Headers.Contains("Cookie");
        if (request.RequestUri!.AbsolutePath != "/redirect")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x47]) });
        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
        redirect.Headers.Location = new Uri("http://127.0.0.1:29456/test");
        return Task.FromResult(redirect);
    }
}

sealed class SiteSessionCaptureFixture : HttpMessageHandler
{
    internal List<(Uri Uri, string? Cookie, string? UserAgent)> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        request.Headers.TryGetValues("Cookie", out var cookies);
        Requests.Add((request.RequestUri!, cookies?.SingleOrDefault(), request.Headers.UserAgent.ToString()));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
    }
}

sealed class AudioTypeProbeFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Head) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        if (request.Headers.Range?.Ranges.SingleOrDefault() is not { From: 0, To: 4095 })
            throw new InvalidOperationException("Media detection must use a bounded byte range.");
        if (request.RequestUri?.Host == "player.example.invalid")
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("https://cdn.example.invalid/media");
            return Task.FromResult(redirect);
        }
        if (request.Headers.Contains("Cookie"))
            throw new InvalidOperationException("A page cookie must never be forwarded to a CDN.");
        var payload = new ByteArrayContent("fLaCsample"u8.ToArray());
        payload.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        payload.Headers.ContentRange = new ContentRangeHeaderValue(0, 9, 10);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = payload });
    }
}

sealed class SegmentFixture : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, int> _requests = [];
    private readonly Task _acceptLoop;
    private readonly string? _playlist;

    internal SegmentFixture(string? playlist = null)
    {
        _playlist = playlist;
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        _acceptLoop = AcceptAsync();
    }

    internal string BaseUrl { get; }

    internal int Count(int index)
    {
        lock (_requests) return _requests.GetValueOrDefault(index);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = RespondAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task RespondAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1, false, 1024, leaveOpen: true);
                var request = await reader.ReadLineAsync(_cts.Token);
                if (request is null) return;
                var hasRange = false;
                while (await reader.ReadLineAsync(_cts.Token) is { Length: > 0 } line)
                    hasRange |= line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase);
                var parts = request.Split(' ');
                if (parts.Length >= 2 && parts[1] == "/gone.m3u8")
                {
                    await stream.WriteAsync("HTTP/1.1 410 Gone\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _cts.Token);
                    return;
                }
                if (parts.Length >= 2 && parts[1] == "/radio.mp3")
                {
                    if (hasRange) return;
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: audio/mpeg\r\nConnection: close\r\n\r\n"u8.ToArray(), _cts.Token);
                    if (parts[0] != "HEAD") await stream.WriteAsync(new byte[1024], _cts.Token);
                    return;
                }
                if (_playlist is not null && parts.Length >= 2 && parts[1] == "/child.m3u8")
                {
                    var manifest = Encoding.UTF8.GetBytes(_playlist);
                    var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: {manifest.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, _cts.Token);
                    if (parts[0] != "HEAD") await stream.WriteAsync(manifest, _cts.Token);
                    return;
                }
                if (parts.Length < 2 || !int.TryParse(parts[1].Trim('/').Split('/').Last().Split('.')[0], out var index)) return;
                lock (_requests) _requests[index] = _requests.GetValueOrDefault(index) + 1;
                var payload = new byte[32 * 1024];
                Array.Fill(payload, (byte)index);
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _cts.Token);
                if (parts[0] != "HEAD") await stream.WriteAsync(payload, _cts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}

sealed class GuideFixture(DateTimeOffset now) : HttpMessageHandler
{
    internal int Requests { get; private set; }
    internal bool FailNext { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        if (FailNext) { FailNext = false; throw new HttpRequestException("Fixture guide unavailable"); }
        string Stamp(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0800";
        string Program(string title, int start, int end) =>
            $"<programme channel=\"fixture\" start=\"{Stamp(now.AddMinutes(start))}\" stop=\"{Stamp(now.AddMinutes(end))}\"><title>{title}</title><desc>说明</desc></programme>";
        var xml = "<tv>" + Program("稍后", 15, 60) + Program("回看", -60, -15) + Program("直播", -15, 15) + "</tv>";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") });
    }
}

sealed class OnlineMusicFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        HttpResponseMessage response;
        if (uri.IdnHost == "lrclib.net" && uri.AbsolutePath == "/api/get") response = new(HttpStatusCode.NotFound);
        else if (uri.IdnHost == "lrclib.net" && uri.AbsolutePath == "/api/search")
            response = new(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    [
                      {"trackName":"星海","artistName":"其他歌手","duration":184,"syncedLyrics":"[00:01.00]错误"},
                      {"trackName":"星海","artistName":"测试歌手","duration":218,"syncedLyrics":"[00:01.00]错误版本"},
                      {"trackName":"星海","artistName":"测试歌手","albumName":"样本专辑","duration":184,"syncedLyrics":"[00:01.00]星光"}
                    ]
                    """)
            };
        else if (uri.IdnHost == "musicbrainz.org")
            response = new(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"recordings":[{"title":"星海","artist-credit":[{"name":"测试歌手"}],
                       "releases":[{"title":"样本专辑","id":"fd6ffec7-63cd-4a74-ae17-342032c7b2d1"}]}]}
                    """)
            };
        else if (uri.IdnHost == "coverartarchive.org")
        {
            response = new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8]) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        }
        else throw new InvalidOperationException("Unexpected online music route.");
        return Task.FromResult(response);
    }
}

sealed class AuditTranslationFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("""{"choices":[{"message":{"content":"translated"}}]}""") });
}

sealed class BailianMusicFixture : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (uri.IdnHost == "music-fixture.oss-cn-beijing.aliyuncs.com")
        {
            if (request.Headers.Authorization is not null)
                throw new InvalidOperationException("The service key must stay on the Bailian API origin.");
            if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/result")
                return Response("""{"transcripts":[{"sentences":[{"begin_time":1000,"end_time":1800,"text":"Hallo"},{"begin_time":3000,"end_time":4700,"text":"Nacht"}]}]}""");
            if (request.Method == HttpMethod.Post && request.Content is MultipartFormDataContent form &&
                form.LastOrDefault()?.Headers.ContentDisposition?.Name?.Trim('"') == "file" &&
                (await form.Last().ReadAsByteArrayAsync(token)).Length > 1024)
                return Response("{}");
            throw new InvalidOperationException("Unexpected temporary music storage request.");
        }
        if (uri.IdnHost != "dashscope.aliyuncs.com" || request.Headers.Authorization?.Parameter != "fixture-key")
            throw new InvalidOperationException("Unexpected Bailian request.");
        if (uri.AbsolutePath == "/api/v1/uploads" && uri.Query.Contains("action=getPolicy&model=", StringComparison.Ordinal))
            return Response("""{"data":{"upload_host":"https://music-fixture.oss-cn-beijing.aliyuncs.com","upload_dir":"music","oss_access_key_id":"test","policy":"example","signature":"example"}}""");
        if (uri.AbsolutePath == "/api/v1/tasks/lyric-fixture")
            return Response("""{"output":{"task_status":"SUCCEEDED","result":{"transcription_url":"https://music-fixture.oss-cn-beijing.aliyuncs.com/result"}}}""");
        using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        if (uri.AbsolutePath == "/api/v1/services/audio/asr/transcription")
        {
            var input = payload.RootElement.GetProperty("input");
            var audio = input.TryGetProperty("file_url", out var file) ? file.GetString() : input.GetProperty("file_urls")[0].GetString();
            if (audio?.StartsWith("oss://music/audio-", StringComparison.Ordinal) == true &&
                request.Headers.TryGetValues("X-DashScope-OssResourceResolve", out var resolver) && resolver.Single() == "enable")
                return Response("""{"output":{"task_id":"lyric-fixture"}}""");
            throw new InvalidOperationException("Music ASR did not reference its temporary upload.");
        }
        if (uri.AbsolutePath != "/compatible-mode/v1/chat/completions")
            throw new InvalidOperationException("Unexpected music translation route.");
        var opts = payload.RootElement.GetProperty("translation_options");
        var text = payload.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
        if (opts.GetProperty("source_lang").GetString() != "auto" || opts.GetProperty("target_lang").GetString() != "Japanese" ||
            text is null || !text.Contains("[1] Hallo", StringComparison.Ordinal) || !text.Contains("[2] Nacht", StringComparison.Ordinal))
            throw new InvalidOperationException("Music translation did not retain the selected language or cue order.");
        return Response("""{"choices":[{"message":{"content":"[1] こんにちは\n[2] 夜"}}]}""");
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
}

sealed class PanProtocolFixture(string magnet) : HttpMessageHandler
{
    internal int DeniedRequests { get; private set; }
    internal int MirrorRequests { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (uri.IdnHost == "unavailable-search.example.invalid")
        {
            DeniedRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("denied") });
        }
        if (uri.IdnHost != "mirror-search.example.invalid" || uri.AbsolutePath != "/api/search" || !uri.Query.EndsWith(",magnet", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected search route");
        MirrorRequests++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                code = 0, data = new { merged_by_type = new { magnet = new[] { new { url = magnet, note = "示例影片" } } } }
            }), Encoding.UTF8, "application/json")
        });
    }
}

sealed class AndroidDesktopFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (uri.Host != "desktop.example.invalid" || uri.AbsolutePath != "/desktop/v1" ||
            !uri.Query.Contains("client=desktop", StringComparison.Ordinal) || uri.Query.Contains("private-app-data", StringComparison.Ordinal) ||
            request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization"))
            throw new InvalidOperationException("Desktop adapter request escaped its public endpoint contract.");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.Query.Contains("play=episode&flag=HD", StringComparison.Ordinal)
                ? """{"url":"https://desktop.example.invalid/song.mp3","contentType":"audio/mpeg","parse":0}"""
                : """{"list":[{"vod_id":"item","vod_name":"演示资源"}]}""")
        });
    }
}

sealed class InternationalHostFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.Host + "|" + uri.Port + "|" + uri.PathAndQuery + "|" + request.Headers.Referrer?.AbsoluteUri)
        });
    }
}

sealed class AutomaticDiscoveryFixture : HttpMessageHandler
{
    internal int HtmlHomeReads { get; private set; }
    internal int AudioReadAttempts { get; private set; }
    internal bool PrimaryCmsAvailable { get; set; } = true;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        var query = uri.Query;
        return Task.FromResult(Reply());

        HttpResponseMessage Reply()
        {
            if (uri.Host == "media.example.invalid" && path == "/files/audio")
            {
                AudioReadAttempts++;
                var audio = Response("", "audio/flac");
                audio.Content.Headers.ContentLength = 16 * 1024 * 1024;
                return audio;
            }
            if (uri.Host != "archive.example.invalid") return Response("", status: HttpStatusCode.NotFound);
            if (path == "/repositories/depot.json") return Response("""
                {"urls":[{"name":"HTML","url":"./a/leaf.json"},{"name":"重复","url":"./alias.json"},
                {"name":"分发","url":"./nested.json"},{"name":"失效","url":"./gone.json"}]}
                """);
            if (path == "/repositories/alias.json")
            {
                var redirect = Response("", status: HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("./a/leaf.json", UriKind.Relative);
                return redirect;
            }
            if (path == "/repositories/nested.json")
                return Response("""{"storeHouse":[{"sourceName":"CMS","sourceUrl":"./b/leaf.json"}],"urls":[{"name":"循环","url":"./depot.json"}]}""");
            if (path == "/repositories/a/leaf.json") return Response("""
                {"sites":[null,{"key":"shared","name":"子目录","type":"3","api":"csp_FixtureUnknown","searchable":true,
                "filterable":false,"header":{"Cookie":"fixture=opaque"},
                "ext":{"config":{"sites":["./old/","./catalog/"]}}}]}
                """);
            if (path == "/repositories/b/leaf.json") return Response("""
                {"sites":[{"key":"shared","name":"无首页接口","type":3,"api":"csp_FixtureUnknown",
                "ext":"{\"site\":[\"./api.php/provide/vod/?source=archive\",\"./backup/api/vod?source=archive\"]}"}]}
                """);
            if (path == "/repositories/a/old/") return Response("", status: HttpStatusCode.ServiceUnavailable);
            if (path == "/repositories/a/catalog/")
            {
                HtmlHomeReads++;
                return Response("""
                    <html><header><nav><a href="category/science/">科学</a></nav></header>
                      <form method="get" action="search?collection=lab"><input type="search" name="keyword"></form>
                    """ + Card("first", "太空站") + "</html>", "text/html");
            }
            if (path == "/repositories/a/catalog/search" && query.Contains("collection=lab", StringComparison.Ordinal) &&
                Uri.UnescapeDataString(query).Contains("keyword=科学 站", StringComparison.Ordinal))
                return Response("<html>" + Card("first", "科学搜索结果") + "</html>", "text/html");
            if (path == "/repositories/a/catalog/category/science/")
                return query == "?cursor=next"
                    ? Response("<html>" + Card("second", "第二页") + "</html>", "text/html")
                    : Response("<html>" + Card("first", "第一页") + "<nav><a rel='next' href='?cursor=next'>下一页</a></nav></html>", "text/html");
            if (path == "/repositories/a/catalog/movie/first")
                return Response("""
                    <html><h1>太空站</h1><video><source src="https://media.example.invalid/files/stream" type="video/mp4"></video></html>
                    """, "text/html");
            if (path is "/repositories/b/api.php/provide/vod/" or "/repositories/b/backup/api/vod")
            {
                if (!query.Contains("source=archive", StringComparison.Ordinal))
                    return Response("", status: HttpStatusCode.NotFound);
                if (path.EndsWith("/vod/", StringComparison.Ordinal) && !PrimaryCmsAvailable)
                    return Response("", status: HttpStatusCode.PreconditionFailed);
                return Response(path.EndsWith("/vod/", StringComparison.Ordinal)
                    ? """{"class":[{"type_id":"1","type_name":"短片"}],"pagecount":1,"list":[{"vod_id":"cms-one","vod_name":"纸飞机"}]}"""
                    : """{"data":{"pagecount":"1","list":[{"vod_id":"cms-backup","vod_name":"备用纸飞机"}]}}""");
            }
            if (path == "/blank/") return Response("<html><h1>没有公开目录</h1></html>", "text/html");
            if (path == "/verification/") return Response("<html><h1 id='cf-browser-verification'>请人工验证</h1></html>", "text/html", HttpStatusCode.Forbidden);
            return Response("", status: HttpStatusCode.NotFound);
        }

        HttpResponseMessage Response(string body, string mime = "application/json", HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, mime), RequestMessage = request };

        static string Card(string id, string title) =>
            $"<main><article><a href='/repositories/a/catalog/movie/{id}'><img src='poster.jpg' alt='{title}'></a></article></main>";
    }
}

sealed class RelayAndUniversalFixture : HttpMessageHandler
{
    internal int DeadRelayCalls { get; private set; }
    internal bool DirectDeliveryHeaderSeen { get; private set; }
    internal bool DirectCdnFetched { get; private set; }
    internal bool DirectCdnSawRelayHeader { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var host = uri.Host;
        var path = uri.AbsolutePath;

        if (host == "dead-relay.example.invalid")
        {
            DeadRelayCalls++;
            return Reply(HttpStatusCode.BadGateway, """{"success":false,"errorMessage":"upstream timeout"}""");
        }
        if (host == "denied-relay.example.invalid")
            return Reply(HttpStatusCode.Forbidden, """{"success":false,"errorMessage":"edge route denied"}""");
        if (host == "healthy-relay.example.invalid")
        {
            if (path.EndsWith("/api/v2/search/episodes", StringComparison.Ordinal))
            {
                return Reply(HttpStatusCode.OK, """{"success":true,"animes":[{"animeId":2026,"animeTitle":"葬送的芙莉莲","episodes":[{"episodeId":98765,"episodeTitle":"第1话"}]}]}""");
            }
            if (path.EndsWith("/api/v2/comment/98765", StringComparison.Ordinal))
            {
                DirectDeliveryHeaderSeen = request.Headers.TryGetValues("X-Relay-Delivery", out var v) && v.Contains("direct");
                return Reply(HttpStatusCode.OK, """{"success":true,"deliveryUrl":"https://cas2.dandanplay.net/api/comment/98765?sig=ok"}""");
            }
        }
        if (host == "cdn-fixture.example.invalid" && path == "/api/comment/98765")
        {
            DirectCdnFetched = true;
            DirectCdnSawRelayHeader = request.Headers.Contains("X-Relay-Delivery") || request.Headers.Contains("X-Signature");
            return Reply(HttpStatusCode.OK, """{"count":1,"comments":[{"cid":1,"p":"12.5,1,16777215,u1","m":"国内CDN直连弹幕测试"}]}""");
        }
        if (host == "repo-fixture.example.invalid")
        {
            return path switch
            {
                "/multi.json" => Reply(HttpStatusCode.OK, """{"urls":[{"name":"仓库甲","url":"./sub/a.json"},{"name":"仓库乙","url":"./sub/b.json"}]}"""),
                "/sub/a.json" => Reply(HttpStatusCode.OK, """{"spider":"../jars/a.jar;md5;1111","sites":[{"key":"repo_a_site","name":"甲站点","type":3,"api":"csp_CustomAGuard"}]}"""),
                "/sub/b.json" => Reply(HttpStatusCode.OK, """{"spider":"../jars/b.jar;md5;2222","sites":[{"key":"repo_b_site","name":"乙站点","type":3,"api":"csp_CustomBGuard"}]}"""),
                _ => Reply(HttpStatusCode.NotFound, "{}")
            };
        }
        if (host == "appys.example.invalid")
        {
            if (path.EndsWith("/nav", StringComparison.Ordinal))
                return Reply(HttpStatusCode.OK, """{"code":1,"list":[{"type_id":"1","type_name":"电影"}]}""");
            if (path.EndsWith("/index_video", StringComparison.Ordinal))
                return Reply(HttpStatusCode.OK, """{"code":1,"list":[{"vlist":[{"vod_id":"101","vod_name":"星际穿越","vod_pic":"https://img.example.invalid/101.jpg","vod_remarks":"4K"}]}]}""");
            if (path.EndsWith("/video_detail", StringComparison.Ordinal))
                return Reply(HttpStatusCode.OK, """{"code":1,"data":{"vod_id":"101","vod_name":"星际穿越","vod_url_with_player":[{"name":"直链","url":"正片$https://cdn.example.invalid/interstellar.m3u8"}]}}""");
        }
        if (host == "drpy.example.invalid")
        {
            if (path == "/js/sample.js")
            {
                const string script = """
                    var rule = {
                        title: 'Drpy示例',
                        host: 'https://drpy.example.invalid',
                        url: '/list/fyclass-fypage.html',
                        class_name: '电影&剧集',
                        class_url: '1&2',
                        推荐: '.vod-card;a&&Text;img&&data-original;.badge&&Text;a&&href',
                        一级: '.vod-card;a&&Text;img&&data-original;.badge&&Text;a&&href',
                        二级: { title: 'h1&&Text', tabs: '.line-tab', lists: '.ep-box:eq(#id) a' }
                    };
                    """;
                return Reply(HttpStatusCode.OK, script, "application/javascript");
            }
            if (path == "/js/catvod_module.js")
            {
                const string mod = """
                    export default {
                        init(ext) {},
                        home(filter) {
                            return JSON.stringify({
                                class: [{ type_id: 'movie', type_name: '电影' }],
                                list: [{ vod_id: 'js_vod_99', vod_name: '沙盒测试片', vod_pic: 'https://img.example.invalid/99.jpg', vod_remarks: 'HD' }]
                            });
                        }
                    };
                    """;
                return Reply(HttpStatusCode.OK, mod, "application/javascript");
            }
            if (path == "/")
            {
                const string html = """
                    <html><body>
                    <div class="vod-card"><a href="/detail/1.html">流光测试剧</a><img data-original="/img/1.jpg" /><span class="badge">更新至12集</span></div>
                    </body></html>
                    """;
                return Reply(HttpStatusCode.OK, html, "text/html");
            }
            if (path == "/play/1-1-1.html")
            {
                const string html = """<html><script>var player_aaaa={"flag":"play","encrypt":0,"url":"https://stream.example.invalid/ep1.m3u8"};</script></html>""";
                return Reply(HttpStatusCode.OK, html, "text/html");
            }
        }
        if (host == "autohtml.example.invalid")
        {
            const string html = """
                <html><body>
                <nav class="nav-links"><a href="/vodtype/1/">电影</a><a href="/vodtype/2/">连续剧</a></nav>
                <form action="/vodsearch/-------------/"><input name="wd" /></form>
                <div class="video-grid">
                  <a href="/voddetail/9001/" class="video-card" title="银河漫游">
                    <div class="video-poster"><img src="/upload/9001.jpg" /><div class="video-episode">4K</div></div>
                    <div class="video-info"><div class="video-title">银河漫游</div></div>
                  </a>
                </div>
                </body></html>
                """;
            return Reply(HttpStatusCode.OK, html, "text/html");
        }
        return Reply(HttpStatusCode.NotFound, "{}");
    }

    private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string body, string mediaType = "application/json") =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
}

sealed class CloudBlockFixture(long totalSize, int slowRangeDelayMs = 5000) : HttpMessageHandler
{
    internal long LastFrom { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var range = request.Headers.Range?.Ranges.FirstOrDefault();
        var from = range?.From ?? 0;
        LastFrom = from;
        var to = Math.Min(range?.To ?? (totalSize - 1), totalSize - 1);
        var length = (int)(to - from + 1);
        // Simulate slow network for speculative lookahead blocks (blocks 1..5) so a distant seek jump cancels them mid-flight
        if (from >= 1024 * 1024 && from < 6 * 1024 * 1024)
            await Task.Delay(slowRangeDelayMs, token).ConfigureAwait(false);
        var data = new byte[length];
        Array.Fill(data, (byte)(from / (1024 * 1024) + 1));
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, totalSize);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }
}

sealed class CloudFixture : HttpMessageHandler
{
    internal const int MiB = 1024 * 1024;
    internal const int PromoSize = 146 * MiB / 10;
    internal string Mode { get; set; } = "normal";
    internal string LastDownloadCookie { get; private set; } = "";
    internal string LastTranscodeCookie { get; private set; } = "";
    internal int TranscodeCalls { get; private set; }
    internal bool CrossOriginSawCredentials { get; private set; }
    internal bool CrossOriginRedirectReceived { get; private set; }
    internal bool SameOriginSawCredentials { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/file/download", StringComparison.Ordinal))
        {
            LastDownloadCookie = ReadCookie(request);
            if (Mode == "expired") return Reply(HttpStatusCode.Unauthorized, "{}");
            if (Mode is "denied" or "denied-all" or "lower-quality") return Reply(HttpStatusCode.Forbidden, """{"message":"需要会员权限"}""");
            if (Mode == "business-denial") return Reply(HttpStatusCode.OK, """{"code":"vip_required"}""");
            var asset = Mode switch { "clip" or "explicit-title" => "clip.mp4", "html" => "blocked.html", _ => "original.mp4" };
            return Reply(HttpStatusCode.OK, $$"""{"code":0,"data":[{"download_url":"https://cdn.uc.cn/{{asset}}"}]}""", "fixture=rotated; Path=/");
        }
        if (path.Contains("/file/v2/play", StringComparison.Ordinal))
        {
            LastTranscodeCookie = ReadCookie(request);
            TranscodeCalls++;
            if (Mode == "denied-all") return Reply(HttpStatusCode.Forbidden, "{}");
            if (Mode == "original-only") return Reply(HttpStatusCode.OK, """{"code":0,"data":{"video_list":[]}}""");
            return Reply(HttpStatusCode.OK, """
                {"code":0,"data":{"video_list":[
                    {"resolution":"high","video_info":{"url":"https://cdn.example.invalid/720.mp4"}},
                    {"resolution":"super","video_info":{"url":"https://cdn.example.invalid/1080.mp4"}}
                ]}}
                """);
        }
        if (path == "/same-origin") return Redirect(HttpStatusCode.Found, "/same-origin-target");
        if (path == "/same-origin-target")
        {
            SameOriginSawCredentials = request.Headers.Contains("Cookie") && request.Headers.Contains("Authorization");
            return Reply(HttpStatusCode.OK, "{}");
        }
        if (path == "/redirect") return Redirect(HttpStatusCode.Found, "https://cdn.example.invalid/redirect-target");
        if (path == "/redirect-307") return Redirect(HttpStatusCode.TemporaryRedirect, "https://cdn.example.invalid/redirect-target");
        if (path == "/redirect-target")
        {
            CrossOriginRedirectReceived = true;
            CrossOriginSawCredentials = request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization");
            return Reply(HttpStatusCode.OK, "{}", "fixture=external; Path=/");
        }
        if (path == "/blocked.html")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("开通会员才能在当前浏览器播放", Encoding.UTF8, "text/html") });
        if (path == "/1080.mp4" && Mode == "lower-quality") return Reply(HttpStatusCode.NotFound, "{}");
        if (path.EndsWith(".mp4", StringComparison.Ordinal))
        {
            var content = new ByteArrayContent([0]);
            content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, path == "/clip.mp4" ? PromoSize : 7L * MiB);
            if (Mode == "explicit-title" && path == "/clip.mp4") content.Headers.ContentDisposition = new ContentDispositionHeaderValue("inline") { FileNameStar = "开通会员.mp4" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        }
        throw new InvalidOperationException("Unexpected fixture route.");
    }

    private static string ReadCookie(HttpRequestMessage request) =>
        request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : string.Empty;

    private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string body, string? cookie = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (cookie is not null) response.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        return Task.FromResult(response);
    }

    private static Task<HttpResponseMessage> Redirect(HttpStatusCode status, string url)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(url, UriKind.RelativeOrAbsolute);
        return Task.FromResult(response);
    }
}

sealed class RepoPackFixtureHandler(string manifestJson, byte[] zipBytes) : HttpMessageHandler
{
    internal bool SawMirrorDownload { get; private set; }
    internal bool SawOriginManifest { get; private set; }
    internal bool SawApiManifest { get; private set; }
    internal bool RawUnavailable { get; set; }
    internal bool ApiUnavailable { get; set; }
    internal bool UseApiEnvelope { get; set; }
    internal bool CancelManifest { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
        if (request.RequestUri?.AbsolutePath.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase) == true)
        {
            var raw = request.RequestUri.Host == "raw.githubusercontent.com";
            SawOriginManifest |= raw;
            SawApiManifest |= !raw && request.RequestUri.Host == "api.github.com" &&
                request.Headers.Accept.Any(media => media.MediaType == "application/vnd.github.raw+json");
            if (CancelManifest)
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("The operation was canceled."));
            if (raw ? RawUnavailable : ApiUnavailable)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(!raw && UseApiEnvelope
                    ? JsonSerializer.Serialize(new { encoding = "base64", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifestJson)) })
                    : manifestJson, Encoding.UTF8, "application/json")
            });
        }
        if (url.EndsWith("demo-pack.zip", StringComparison.OrdinalIgnoreCase))
        {
            SawMirrorDownload |= request.RequestUri is { } uri && GitHubMirrorService.IsAllowedMirrorHost(uri.Host);
            var content = new ByteArrayContent(zipBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            content.Headers.ContentLength = zipBytes.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}


sealed class BaiduShareOwnerFixture : HttpMessageHandler
{
    internal bool ExplicitOwner = true;
    internal bool OwnerMatched;
    internal bool ShareCookieRetained;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        string body, type = "application/json";
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (uri.AbsolutePath == "/share/verify")
        {
            body = "{\"errno\":0}";
            response.Headers.TryAddWithoutValidation("Set-Cookie", "BDCLND=owned-verified-share; Path=/; Secure; HttpOnly");
        }
        else if (uri.AbsolutePath.StartsWith("/s/", StringComparison.Ordinal))
        {
            type = "text/html";
            body = ExplicitOwner ? """<script>locals.mset({"uk":111,"share_uk":222,"shareid":333,"bdstoken":"owned-token"});</script>"""
                : """<script>locals.mset({"uk":222,"shareid":333,"bdstoken":"owned-token"});</script>""";
        }
        else if (uri.AbsolutePath == "/share/list")
        {
            OwnerMatched = uri.Query.Contains("uk=222&", StringComparison.Ordinal);
            ShareCookieRetained = request.Headers.TryGetValues("Cookie", out var cookies) && cookies.Single().Contains("BDCLND=owned-verified-share", StringComparison.Ordinal);
            body = OwnerMatched && ShareCookieRetained ? """{"errno":0,"list":[{"fs_id":456,"server_filename":"sample.mp4","path":"/sample.mp4","size":100,"isdir":0}]}""" : "{\"errno\":-7}";
        }
        else throw new InvalidOperationException("Unexpected endpoint in owned Baidu share fixture");
        response.Content = new StringContent(body, Encoding.UTF8, type);
        return Task.FromResult(response);
    }
}

sealed class BaiduDriveApiFixture : HttpMessageHandler
{
    internal string? LastDirectory;
    internal string? LastPage;
    internal bool SawBaiduCookie;
    internal int TransferRequests;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.IdnHost != "pan.baidu.com") throw new InvalidOperationException("Unexpected credential destination");
        SawBaiduCookie |= request.Headers.TryGetValues("Cookie", out var cookies) && cookies.Single() == "BDUSS=owned-fixture";
        var query = uri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2)).Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]), StringComparer.Ordinal);
        string json;
        if (uri.AbsolutePath == "/api/list")
        {
            LastDirectory = query.GetValueOrDefault("dir"); LastPage = query.GetValueOrDefault("page");
            json = string.IsNullOrWhiteSpace(LastDirectory) ? "{\"errno\":2}" : """
                {"errno":0,"list":[{"fs_id":1,"server_filename":"剧集","path":"/剧集","isdir":1},{"fs_id":123,"server_filename":"sample.mp4","isdir":0,"size":100}]}
                """;
        }
        else if (uri.AbsolutePath == "/api/filemetas") json = "{\"errno\":0,\"list\":[{\"dlink\":\"https://download.example.invalid/media.mp4\"}]}";
        else { if (uri.AbsolutePath == "/share/transfer") TransferRequests++; throw new InvalidOperationException("Unexpected cloud mutation or endpoint"); }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}

sealed class CmsVariationsFixture : HttpMessageHandler
{
    internal string Query = "";
    internal int Detail;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Query = request.RequestUri!.Query;
        string json = """{"page":"2","total":41,"per_page":"20","filters":{"6":[]},"class":[{"type_id":6,"type_name":"剧集"}],"data":{"list":[{"vod_id":41,"vod_name":"示例","vod_year":2026,"vod_remarks":8,"vod_actor":null,"vod_pic":"/41.jpg"}]}}""";
        if (Query.Contains("ids=", StringComparison.Ordinal))
        {
            Detail++;
            json = Query.Contains("ac=detail", StringComparison.Ordinal)
                ? """{"result":{"list":[{"vod_id":42,"vod_name":"新版"}]}}"""
                : """{"list":[{"vod_id":9,"vod_name":"不相关"},{"vod_id":41,"vod_name":"匹配"}]}""";
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}

sealed class PartialDetailCmsFixture : HttpMessageHandler
{
    internal int SearchReads;
    internal int DetailReads;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = request.RequestUri!.Query;
        string json;
        if (query.Contains("wd=", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref SearchReads);
            json = """
                {"list":[
                  {"vod_id":"known","vod_name":"列表标题","vod_pic":"https://images.example.invalid/known.jpg","vod_remarks":"列表备注","vod_year":"2023","vod_play_from":"旧线路","vod_play_url":"旧集$https://media.example.invalid/old.mp4"},
                  {"vod_id":"no-lines","vod_name":"无线路条目","vod_play_from":"旧线路","vod_play_url":"旧集$https://media.example.invalid/old.mp4"}
                ]}
                """;
        }
        else
        {
            Interlocked.Increment(ref DetailReads);
            json = query.Contains("ids=no-lines", StringComparison.Ordinal) ? "{\"list\":[{}]}" : """
                {"list":[{"vod_year":"2024","vod_actor":"详情演员","vod_play_from":"详情线路","vod_play_url":"第1集$https://media.example.invalid/fresh.mp4"}]}
                """;
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}

sealed class CoalescingCmsFixture : HttpMessageHandler
{
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Reads;
    internal bool Cancelled;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Reads);
        Started.TrySetResult();
        try { await Task.Delay(300, cancellationToken); }
        catch (OperationCanceledException) { Cancelled = true; throw; }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"list\":[{\"vod_id\":\"1\",\"vod_name\":\"合并结果\"}]}", Encoding.UTF8, "application/json")
        };
    }
}

sealed class ParserLatencyFixture : HttpMessageHandler
{
    internal int FastCalls { get; private set; }
    internal int SlowCalls { get; private set; }
    internal bool SlowCancelled { get; private set; }
    internal bool SawCrossOriginCredential { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        SawCrossOriginCredential |= request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization");
        if (request.RequestUri!.Host.StartsWith("slow", StringComparison.Ordinal))
        {
            SlowCalls++;
            try { await Task.Delay(TimeSpan.FromSeconds(3), token); }
            catch (OperationCanceledException)
            {
                SlowCancelled = true;
                throw;
            }
            return Reply("https://slow.example.invalid/video.mp4");
        }
        FastCalls++;
        await Task.Delay(TimeSpan.FromMilliseconds(60), token);
        return Reply("https://fast.example.invalid/video.mp4");
    }

    private static HttpResponseMessage Reply(string url) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { url }), Encoding.UTF8, "application/json")
    };
}

sealed class BilibiliDolbyFixtureHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
        if (url.Contains("/x/player/wbi/playurl", StringComparison.Ordinal) || url.Contains("/x/player/playurl", StringComparison.Ordinal))
        {
            const string json = """
                {
                  "code": 0,
                  "data": {
                    "accept_quality": [126, 80],
                    "accept_description": ["杜比视界", "高清 1080P"],
                    "support_formats": [
                      { "quality": 126, "new_description": "杜比视界" },
                      { "quality": 80, "new_description": "高清 1080P" }
                    ],
                    "dash": {
                      "video": [
                        { "id": 126, "baseUrl": "https://cdn.example.invalid/dv5.m4s", "mimeType": "video/mp4", "codecs": "dvh1.05.06", "height": 2160, "bandwidth": 12000000 },
                        { "id": 80,  "baseUrl": "https://cdn.example.invalid/1080.m4s", "mimeType": "video/mp4", "codecs": "avc1.640028", "height": 1080, "bandwidth": 4000000 }
                      ],
                      "audio": [
                        { "id": 30280, "baseUrl": "https://cdn.example.invalid/aac.m4s", "mimeType": "audio/mp4", "codecs": "mp4a.40.2", "bandwidth": 192000 }
                      ],
                      "dolby": {
                        "type": 2,
                        "audio": [
                          { "id": 30250, "baseUrl": "https://cdn.example.invalid/eac3.m4s", "mimeType": "audio/eac3", "codecs": "ec-3", "bandwidth": 384000 }
                        ]
                      }
                    }
                  }
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
        if (url.Contains("/x/web-interface/nav", StringComparison.Ordinal))
        {
            const string nav = """{"code":0,"data":{"wbi_img":{"img_url":"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png","sub_url":"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png"}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(nav, Encoding.UTF8, "application/json")
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        });
    }
}

sealed class WeakNetworkFixture : IDisposable
{
    internal const int SegmentSize = 64 * 1024;
    internal const int RangeVideoSize = 6 * 1024 * 1024;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, int> _segmentRequests = [];
    private readonly Dictionary<(string, long), int> _splitRequests = [];

    public int SplitCount(string? path = null, long start = 0)
    {
        lock (_splitRequests)
            return path == null ? _splitRequests.Values.Sum() : _splitRequests.GetValueOrDefault((path, start));
    }
    private readonly Task _acceptLoop;
    private long _firstInterrupted;
    private int _droppedSegment1Once;
    private int _rangeResumeCount;

    internal WeakNetworkFixture()
    {
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        _acceptLoop = AcceptAsync();
    }

    internal string BaseUrl { get; }
    internal int RangeResumeCount => Volatile.Read(ref _rangeResumeCount);

    internal int SegmentRequests(int index)
    {
        lock (_segmentRequests) return _segmentRequests.GetValueOrDefault(index);
    }

    internal static byte[] BuildSegmentBytes(int index)
    {
        var data = new byte[SegmentSize];
        for (var i = 0; i < data.Length; i++) data[i] = (byte)((index * 31 + i) & 0xFF);
        return data;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = RespondAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task RespondAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1, false, 1024, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(_cts.Token);
                if (requestLine is null) return;
                string? rangeHeader = null;
                while (await reader.ReadLineAsync(_cts.Token) is { Length: > 0 } line)
                {
                    if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        rangeHeader = line["Range:".Length..].Trim();
                }
                var parts = requestLine.Split(' ');
                if (parts.Length < 2) return;
                var path = parts[1];

                if (path.Equals("/range-video.mp4", StringComparison.OrdinalIgnoreCase) ||
                    path is "/split-video.mp4" or "/split-audio.m4a" or "/split-slow.mp4" or "/split-fast.mp4")
                {
                    long from = 0, to = RangeVideoSize - 1;
                    var isPartial = TryParseRange(rangeHeader, RangeVideoSize, out var rf, out var rt);
                    if (isPartial) { from = rf; to = rt; }
                    if (path.StartsWith("/split-", StringComparison.Ordinal))
                    {
                        lock (_splitRequests)
                            _splitRequests[(path, from)] = _splitRequests.GetValueOrDefault((path, from)) + 1;
                        if (path == "/split-slow.mp4") await Task.Delay(5_000, _cts.Token);
                    }
                    var mediaType = path == "/split-audio.m4a" ? "audio/mp4" : "video/mp4";
                    var len = (int)(to - from + 1);
                    var status = isPartial ? "206 Partial Content" : "200 OK";
                    var contentRange = isPartial ? $"Content-Range: bytes {from}-{to}/{RangeVideoSize}\r\n" : string.Empty;
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\nContent-Type: {mediaType}\r\nAccept-Ranges: bytes\r\n{contentRange}Content-Length: {len}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, _cts.Token);
                    if (parts[0] != "HEAD")
                    {
                        var chunk = new byte[Math.Min(len, 65536)];
                        Array.Fill(chunk, (byte)0x5A);
                        var rem = len;
                        while (rem > 0)
                        {
                            var n = Math.Min(rem, chunk.Length);
                            await stream.WriteAsync(chunk.AsMemory(0, n), _cts.Token);
                            rem -= n;
                        }
                    }
                    return;
                }

                if (path.StartsWith("/segment/", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(path.Split('/').Last().Split('.')[0], out var index))
                {
                    lock (_segmentRequests) _segmentRequests[index] = _segmentRequests.GetValueOrDefault(index) + 1;
                    if (index == 72)
                    {
                        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _cts.Token);
                        return;
                    }
                    if (index == 71) Interlocked.CompareExchange(ref _firstInterrupted, Environment.TickCount64, 0);
                    if (index == 73 || index == 71 && Environment.TickCount64 - Volatile.Read(ref _firstInterrupted) < 3000)
                    {
                        // Abort mid-header so SendAsync cannot return a usable response.
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: "u8.ToArray(), _cts.Token);
                        return;
                    }
                    var payload = BuildSegmentBytes(index);
                    if (TryParseRange(rangeHeader, payload.Length, out var from, out var to))
                    {
                        Interlocked.Increment(ref _rangeResumeCount);
                        var sliceLen = (int)(to - from + 1);
                        var header = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 206 Partial Content\r\nContent-Type: video/mp2t\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {from}-{to}/{payload.Length}\r\nContent-Length: {sliceLen}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(header, _cts.Token);
                        if (parts[0] != "HEAD")
                            await stream.WriteAsync(payload.AsMemory((int)from, sliceLen), _cts.Token);
                        return;
                    }

                    // Inject a genuine mid-segment TCP drop at 50% on the first full fetch of segment 1!
                    var dropMidStream = index == 1 && parts[0] != "HEAD" &&
                        Interlocked.CompareExchange(ref _droppedSegment1Once, 1, 0) == 0;
                    var fullHeader = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nAccept-Ranges: bytes\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(fullHeader, _cts.Token);
                    if (parts[0] != "HEAD")
                    {
                        if (dropMidStream)
                        {
                            await stream.WriteAsync(payload.AsMemory(0, payload.Length / 2), _cts.Token);
                            await stream.FlushAsync(_cts.Token);
                            client.Client.LingerState = new LingerOption(true, 0);
                            return; // Hard-close mid-body to force CloudMediaProxy Range resume!
                        }
                        await stream.WriteAsync(payload, _cts.Token);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private static bool TryParseRange(string? header, long totalLength, out long from, out long to)
    {
        from = 0; to = totalLength - 1;
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var spec = header["bytes=".Length..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;
        if (!long.TryParse(spec[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out from)) return false;
        var toText = spec[(dash + 1)..];
        if (!string.IsNullOrEmpty(toText) && long.TryParse(toText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTo))
            to = Math.Min(parsedTo, totalLength - 1);
        return from >= 0 && from <= to;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}

sealed class MediaServerFixtureHandler : HttpMessageHandler
{
    internal bool ExpireNextEmbyToken { get; set; }
    internal int EmbyAuthCalls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var host = uri.Host;
        var path = uri.AbsolutePath;

        if (host == "emby.example.invalid")
        {
            if (path == "/System/Info/Public")
                return Json("""{"ServerName":"HomeEmby","Version":"4.8.10"}""");
            if (path == "/Users/AuthenticateByName" && request.Method == HttpMethod.Post)
            {
                EmbyAuthCalls++;
                return Json("{\"AccessToken\":\"tok-" + EmbyAuthCalls + "\",\"User\":{\"Id\":\"u-emby\",\"Name\":\"alice\"}}");
            }
            if (ExpireNextEmbyToken)
            {
                ExpireNextEmbyToken = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            if (path == "/Users/u-emby/Views")
                return Json("""{"Items":[{"Id":"v-movies","Name":"电影","CollectionType":"movies"},{"Id":"v-tv","Name":"剧集","CollectionType":"tvshows"}]}""");
            if (path == "/Users/u-emby/Items")
                return Json("""{"TotalRecordCount":2,"Items":[{"Id":"ser-1","Name":"三体","Type":"Series","ProductionYear":2023,"CommunityRating":8.7,"Overview":"科幻剧集","ImageTags":{"Primary":"abc"}},{"Id":"mov-1","Name":"流浪地球2","Type":"Movie","ProductionYear":2023,"CommunityRating":8.3,"MediaSources":[{"Id":"src-mov1","Container":"mkv"}]}]}""");
            if (path == "/Shows/ser-1/Episodes")
                return Json("""{"Items":[{"Id":"ep-101","Name":"科学边界","ParentIndexNumber":1,"IndexNumber":1,"MediaSources":[{"Id":"src-ep1"}]}]}""");
            if (path == "/Users/u-emby/Items/ep-101")
                return Json("""{"Id":"ep-101","Name":"科学边界","MediaSources":[{"Id":"src-ep1","Container":"mkv","MediaStreams":[{"Type":"Subtitle","IsExternal":true,"Index":3,"Codec":"srt"}]}]}""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        if (host == "jellyfin.example.invalid")
        {
            if (path == "/System/Info/Public")
                return Json("""{"ServerName":"LivingJellyfin","Version":"10.9.11"}""");
            var hasKey = request.Headers.TryGetValues("X-Emby-Token", out var vals) && vals.Contains("jf-api-key-99");
            if (!hasKey) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (path == "/Users")
                return Json("""[{"Id":"u-jf","Name":"family"}]""");
            if (path == "/Users/u-jf/Items")
                return Json("""{"TotalRecordCount":1,"Items":[{"Id":"jf-1","Name":"星际穿越","Type":"Movie","ProductionYear":2014,"CommunityRating":9.4,"MediaSources":[{"Id":"jf-src1","Container":"mp4"}]}]}""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        if (host == "dav.example.invalid")
        {
            var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("davuser:davpass"));
            if (request.Headers.Authorization?.Scheme != "Basic" || request.Headers.Authorization.Parameter != expected)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (request.Method.Method.Equals("PROPFIND", StringComparison.OrdinalIgnoreCase))
            {
                const string xml = """
                    <?xml version="1.0" encoding="utf-8"?>
                    <D:multistatus xmlns:D="DAV:">
                      <D:response>
                        <D:href>/dav/</D:href>
                        <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                      </D:response>
                      <D:response>
                        <D:href>/dav/%E5%9B%BD%E5%89%A7%204K/</D:href>
                        <D:propstat><D:prop><D:displayname>国剧 4K</D:displayname><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                      </D:response>
                      <D:response>
                        <D:href>/dav/%E4%B8%89%E4%BD%93%20%E7%AC%AC1%E9%9B%86%20%5B4K%5D.mkv</D:href>
                        <D:propstat><D:prop><D:getcontentlength>1073741824</D:getcontentlength><D:resourcetype/></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                      </D:response>
                      <D:response>
                        <D:href>/dav/%E4%B8%89%E4%BD%93%20%E7%AC%AC1%E9%9B%86%20%5B4K%5D.srt</D:href>
                        <D:propstat><D:prop><D:getcontentlength>4096</D:getcontentlength><D:resourcetype/></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
                      </D:response>
                    </D:multistatus>
                    """;
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207)
                {
                    Content = new StringContent(xml, Encoding.UTF8, "application/xml")
                });
            }
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static Task<HttpResponseMessage> Json(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    });
}

sealed class FakeAggregateDanmakuSource(string id, string displayName, Func<AggregateDanmakuResult> handler) : IAggregateDanmakuSource
{
    public string Id => id;
    public string DisplayName => displayName;
    public int Calls { get; private set; }
    public Task<AggregateDanmakuResult> MatchAndLoadAsync(MediaIdentity identity, string episodeName, int episodeIndex, CancellationToken token)
    {
        Calls++;
        return Task.FromResult(handler());
    }
}

sealed class BilibiliWbiFixture : HttpMessageHandler
{
    internal bool ProvideBuvid3 = true;
    internal bool ProvideWbiKeys = true;
    internal bool RejectSearchWithJson412First;
    internal bool RejectSearchWithHttp412First;
    internal bool AlwaysRejectSearch412;
    internal bool RejectSearchWithLogin101First;
    internal int SpiCalls;
    internal int NavCalls;
    internal int SearchCalls;
    internal string? LastSearchQuery;
    internal List<string> SearchCookies { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.Host != "api.bilibili.com") throw new InvalidOperationException("Unexpected Bilibili host " + uri.Host);
        if (uri.AbsolutePath == "/x/frontend/finger/spi")
        {
            SpiCalls++;
            return Json(ProvideBuvid3
                ? """{"code":0,"data":{"b_3":"fixture-buvid3"}}"""
                : """{"code":0,"data":{}}""");
        }
        if (uri.AbsolutePath == "/x/web-interface/nav")
        {
            NavCalls++;
            return Json(ProvideWbiKeys
                ? """{"code":0,"data":{"wbi_img":{"img_url":"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png","sub_url":"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png"}}}"""
                : """{"code":0,"data":{}}""");
        }
        if (uri.AbsolutePath == "/x/web-interface/view")
            return Json("""{"code":0,"data":{"aid":1234,"title":"示例","pic":"http://i0.hdslb.com/a.jpg","pages":[{"cid":56,"part":"上"},{"cid":57,"part":"下"}]}}""");
        if (uri.AbsolutePath == "/x/web-interface/wbi/search/type")
        {
            SearchCalls++;
            LastSearchQuery = uri.Query;
            SearchCookies.Add(request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(';', cookies) : string.Empty);
            if (AlwaysRejectSearch412 || SearchCalls == 1 && RejectSearchWithJson412First)
                return Json("""{"code":-412}""");
            if (SearchCalls == 1 && RejectSearchWithHttp412First)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
                {
                    Content = new StringContent("""{"code":-412}""", Encoding.UTF8, "application/json")
                });
            if (SearchCalls == 1 && RejectSearchWithLogin101First)
                return Json("""{"code":-101}""");
            return Json("""{"code":0,"data":{"result":[],"numPages":0,"numResults":0}}""");
        }
        throw new InvalidOperationException("Unexpected Bilibili endpoint " + uri.AbsolutePath);
    }

    private static Task<HttpResponseMessage> Json(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    });
}
