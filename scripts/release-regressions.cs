using System;
using System.Collections.Generic;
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

var database = new DatabaseService();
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

    if (CastInterface.ReadAvailable().FirstOrDefault() is { } network)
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
using (var epgHttp = new SourceHttpClient(new GuideFixture(archiveNow)))
{
    archivedChannel.EpgId = "fixture";
    archivedChannel.EpgUrl = "https://iptv.example.invalid/guide.xml";
    var epg = new EpgService(epgHttp);
    var schedule = await epg.GetScheduleAsync(archivedChannel, default);
    Check(schedule.Select(program => program.Title).SequenceEqual(new[] { "回看", "直播", "稍后" }) &&
          schedule[0].Start < archiveNow && schedule[2].Start > archiveNow &&
          (await epg.GetCurrentProgramAsync(archivedChannel))?.StartsWith("直播", StringComparison.Ordinal) == true,
        "XMLTV guide retains chronological past, current and future entries with numeric time zones");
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
var settledTick = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 420_800, 1_000_000, 5), 420_000, 1550, false);
Check(settledTick.ShouldUpdatePosition && settledTick.DisplayPositionMs == 420_800,
    "Seek coordinator releases lock immediately once LibVLC converges near target");
var bufferingStatus = seekCoord.EvaluateTick(Snap(VLCState.Buffering, false, 420_800, 1_000_000, 5), 420_800, 1600, false);
Check(bufferingStatus.EffectivePlaying && !bufferingStatus.ShowBuffering,
    "Transient VLC Buffering preserves logical IsPlaying and debounces the loading spinner");
var backwardBefore = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 600_000, 1_000_000, 5), 600_000, 2000, false);
seekCoord.CommitSeek(targetMs: 120_000, durationMs: 1_000_000, seekGeneration: 6, nowMs: 2100);
var afterBackward = seekCoord.EvaluateTick(Snap(VLCState.Playing, true, 120_500, 1_000_000, 6), 120_000, 2500, false);
Check(backwardBefore.EffectivePlaying && afterBackward.EffectivePlaying && !afterBackward.ShowBuffering && !afterBackward.SuggestLowerQuality,
    "Backward seek resets progress baseline without triggering false stall or pause loops");
var rel1 = seekCoord.ComputeRelativeSeekTarget(5, snapshotTimeMs: 120_500, durationMs: 1_000_000, nowMs: 2600);
seekCoord.CommitSeek(rel1, 1_000_000, 7, 2600);
var rel2 = seekCoord.ComputeRelativeSeekTarget(5, snapshotTimeMs: 120_500, durationMs: 1_000_000, nowMs: 2650);
Check(rel2 - rel1 == 5000, "Rapid relative keyboard seeks accumulate from the active seek target");

// --- 1.9.7 Regression: CloudBlockCache seek-epoch prefetch cancellation ---
var blockFixture = new CloudBlockFixture(totalSize: 25 * 1024 * 1024);
using var blockHttp = new HttpClient(blockFixture);
using var providerGate = new SemaphoreSlim(3, 3);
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
Check(!PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ColorRestorationKey) &&
      !PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ClarityEnhancementKey) &&
      PlaybackFeatures.IsEnabled(database, PlaybackFeatures.SmartPrefetchKey),
    "Color restoration and clarity are opt-in while safe network optimizations default on");
await database.SetSettingAsync(PlaybackFeatures.ClarityEnhancementKey, "false");
Check(!PlaybackFeatures.IsEnabled(database, PlaybackFeatures.ClarityEnhancementKey) &&
      PlaybackFeatures.IsEnabled(database, PlaybackFeatures.SmartPrefetchKey),
    "Playback enhancement defaults are enabled and preserve an explicitly saved opt-out");
await database.SetSettingAsync(PlaybackFeatures.ColorRestorationKey, "true");
Check(!PlaybackFeatures.ColorRestorationAvailable &&
      !await PlaybackFeatures.IsEnabledAsync(database, PlaybackFeatures.ColorRestorationKey, default),
    "The hidden experimental color restoration cannot be activated by a legacy setting");
await database.SetSettingAsync(PlaybackFeatures.ClarityEnhancementKey, "true");
Check(VideoColorMath.PqInverse(0) == 0 && Math.Abs(VideoColorMath.PqInverse(1) - 10_000) < 0.001 &&
      VideoColorMath.PqInverse(0.5) is > 80 and < 100 &&
      VideoColorMath.HlgInverse(0) == 0 && VideoColorMath.HlgInverse(1) > 999 &&
      VideoColorMath.ToneMap(100, 1000) < VideoColorMath.ToneMap(1000, 1000) &&
      Math.Abs(VideoColorMath.ToSrgb(1) - 1) < 0.000001,
    "Self-developed color math preserves PQ/HLG reference endpoints and monotonic tone mapping");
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
    var pythonScript = Path.Combine(Directory.CreateDirectory(Path.Combine(args[0], "测试 爬虫")).FullName, "本地.py");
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
          bundled.Manifest.Packs.Any(pack => pack.Id == "y456y") &&
          bundled.Manifest.Packs.Any(pack => pack.Id == "fantaitang"),
        "Both official endpoints cancel without preventing a clean Windows profile from listing the default packs");
    var offlineInstall = await offline.AutoInstallForRepositoryAsync("http://www.y456y.com", null);
    Check(offlineInstall.Installed && offline.TryGetInstalled("y456y", out _) && offlineInstall.RouteLabel == "客户端自带资源包",
        "A verified bundled ZIP can activate the matching repository without downloading");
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
var infoHome = await packVod.GetHomeAsync(new SourceSite { Key = "d1", Name = "演示", Type = 3, Api = "csp_DemoInfo" });
Check(infoHome.List.Count == 1 && infoHome.List[0].Content == "资源包生效", "RepoPackVodProvider executes installed pack rule immediately");
using var fallbackRuntime = new SpiderRuntime(customDb);
var routed = new VodClientRouter(new CmsClient(discoveryHttp), new SpiderVodClient(fallbackRuntime), packNative,
    autoHtml: autodetect, repoPack: packVod);
var unsupportedWeb = new SourceSite
{
    Key = "pack-fallback", Api = "csp_DemoInfo", Type = 3, Name = "通用不匹配",
    Ext = JsonSerializer.SerializeToElement("https://archive.example.invalid/blank/")
};
var fallbackHome = await routed.GetHomeAsync(unsupportedWeb);
var fallbackDetail = await routed.GetDetailAsync(unsupportedWeb, fallbackHome.List.Single().Id);
Check(fallbackDetail.Content == "资源包生效", "A matched package serves detail after a confirmed generic mismatch");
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
    Check(shared.List.Single().Name == "合并结果" && ReferenceEquals(shared, cached) &&
          coalescingFixture.Reads == 1 && !coalescingFixture.Cancelled,
        "Concurrent searches share one bounded read and reuse its fresh result");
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
Check(historyBadge.WatchedEpisodeLabel == "看到 第二集" &&
      new HistoryEntry { RequestJson = "not-json" }.WatchedEpisodeLabel.Length == 0,
    "History posters derive the watched episode and tolerate malformed legacy JSON");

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
foreach (var protectedPlaylist in new[]
{
    markedHls.Replace("#EXT-X-ENDLIST", ""), markedHls.Replace("#EXT-X-CUE-IN", ""),
    markedHls.Replace("content-a.ts", "#EXT-X-BYTERANGE:1024@0\ncontent-a.ts"),
    markedHls.Replace("#EXT-X-TARGETDURATION:6", "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"")
}) Check(HlsPlaylistCleaner.Clean(protectedPlaylist) == protectedPlaylist,
    "M3U8 cleaning preserves live, unbalanced, byte-range and encrypted manifests");
var cleanProxy = true;
using (var hlsProxy = new CloudMediaProxy(cleanHls: () => cleanProxy))
using (var hlsHttp = new HttpClient())
{
    var hlsUrl = hlsProxy.Register(new CloudPlayResult("https://media.example.invalid/index.m3u8", new Dictionary<string, string>()),
        null, 1, 1, markedHls);
    var cleanedResponse = await hlsHttp.GetStringAsync(hlsUrl);
    cleanProxy = false;
    var originalResponse = await hlsHttp.GetStringAsync(hlsUrl);
    Check(cleanedResponse.Split('\n').Count(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal)) == 2 &&
        originalResponse.Split('\n').Count(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal)) == 3,
        "The live proxy honours the cleanup setting across the same registered M3U8 URL");
}

using (var segmentServer = new SegmentFixture())
using (var liveProxy = new CloudMediaProxy())
using (var liveHttp = new HttpClient())
{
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
    using (var player = new PlayerService())
    {
        player.SetVolume(0);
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

sealed class SegmentFixture : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, int> _requests = [];
    private readonly Task _acceptLoop;

    internal SegmentFixture()
    {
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
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_cts.Token))) { }
                var parts = request.Split(' ');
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
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string Stamp(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0800";
        string Program(string title, int start, int end) =>
            $"<programme channel=\"fixture\" start=\"{Stamp(now.AddMinutes(start))}\" stop=\"{Stamp(now.AddMinutes(end))}\"><title>{title}</title></programme>";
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

sealed class CloudBlockFixture(long totalSize) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var range = request.Headers.Range?.Ranges.FirstOrDefault();
        var from = range?.From ?? 0;
        var to = Math.Min(range?.To ?? (totalSize - 1), totalSize - 1);
        var length = (int)(to - from + 1);
        // Simulate slow network for speculative lookahead blocks (blocks 1..5) so a distant seek jump cancels them mid-flight
        if (from >= 1024 * 1024 && from < 6 * 1024 * 1024)
            await Task.Delay(5000, token).ConfigureAwait(false);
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
