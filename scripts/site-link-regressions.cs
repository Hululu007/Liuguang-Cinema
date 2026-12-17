using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Http;
using TV.Services.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Link;
using TV.Services.Persistence;
using TV.Services.Vod;

internal static class SiteLinkRegressions
{
    private static readonly CastInterface Loop = new(IPAddress.Loopback, 0, 8, "Cinema regression");
    private static readonly SourceSite Site = new()
    {
        RepositoryUrl = "https://example.org/box.json", Key = "link-fixture", Name = "目录验收",
        Type = 3, Api = "csp_NiuLai", Jar = "https://example.org/example.jar",
        Ext = JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[] { 1 }.Concat(new byte[64]).ToArray()))
    };
    private static readonly string Hash = LinkIdentity.Digest(Site);

    private static string Field(string invite, string name) => new Uri(invite).Query[1..].Split('&')
        .Single(pair => pair.StartsWith(name + "=", StringComparison.Ordinal)).Split('=')[1];

    private static async Task CheckSyncAsync(AppServices services, Action<bool,string> check, CancellationToken token)
    {
        var db = services.Database;
        foreach (var forbidden in new[] { "file:///test", "https://intranet/", "https://user:pass@example.org/box",
                         "https://example.org/box?key=abc", "http://10.0.0.1/file", "https://127.0.0.1:9443/secret" })
            check(!LinkSyncPolicy.PublicRepository(forbidden), "Private, local and credential-bearing subscriptions cannot be synchronized");
        var repo = new ImportedRepository(Site.RepositoryUrl,"目录验收",new ConfigDocument { Sites = [Site] });
        await db.SetSettingAsync("source.imports", JsonSerializer.Serialize(new[] {repo},JsonUtil.Options),token);
        await services.Config.InvalidateImportsCacheAsync(token);
        check(LinkIdentity.Digest(services.Config.FindSite(Site.Key)!) == Hash, "Stored and in-memory repository identities agree");
        var prefs = new TypePreferences { Scale = 113.42, Body = "Local Typeface", Caption = "My Subtitle Font" };
        await db.SetSettingAsync(TypePreferences.StorageKey,JsonSerializer.Serialize(prefs),token);
        var stamp = await db.GetSettingAsync(LinkSyncPolicy.ClockKey(TypePreferences.StorageKey),token);
        await db.SetSettingAsync(TypePreferences.StorageKey,JsonSerializer.Serialize(prefs with { Body = "Local Font" }),token);
        check(stamp == await db.GetSettingAsync(LinkSyncPolicy.ClockKey(TypePreferences.StorageKey),token) &&
            LinkSyncPolicy.Preference("scale","1.251",true) == null && LinkSyncPolicy.Preference("scale","1e0",true) == null,
            "Local font changes do not publish a scale revision and invalid scales are rejected");
        await db.SetSettingAsync("ui.theme","3",token);
        await db.SetSettingAsync("playback.resume","true",token);
        await db.SetSettingAsync("ui.animations","false",token);
        var id = DatabaseService.GetVodId(Site.Key, "pc-17");
        var vod = new VodItem { Id = "pc-17", Name = "电脑进度", SiteKey = Site.Key, SiteName = Site.Name };
        var play = new PlaybackRequest { SiteKey = Site.Key, VodId = vod.Id, Title = vod.Name, Item = vod,
            Url = "https://media.example.org/test?private=fixture", Headers = new() { ["Authorization"] = "test-only" },
            Lines = [new PlaybackLine { Name = "main", Episodes = [new Episode { Name = "第1集" }] }] };
        await db.SaveHistoryAsync(play, 24120, 100000, token);
        await db.SetFavoriteAsync(id,vod.Name,"","Vod",Site.Name,JsonSerializer.Serialize(vod,JsonUtil.Options),true,token);
        var sync = new LinkSync(db, () => services.Config);
        var sent = await sync.SnapshotAsync(LinkScope.All, token);
        var json = JsonSerializer.Serialize(sent, JsonSerializerOptions.Web);
        check(!json.Contains("private") && !json.Contains("Authorization") && !json.Contains("test-only") &&
            sent.Count(r => r.Id == "pc-17") == 2, "Playback URL and headers stay local for history and favorites");
        check(sent.Any(r => r.Scope == 1 && r.Id == Site.RepositoryUrl) && sent.Any(r => r.Id == "motion" && r.Value == "true") &&
            sent.Any(r => r.Id == "theme" && r.Value == "summerLight"), "Portable repositories and preference units use the Android contract");
        check(sent.Any(r => r.Id == "scale" && r.Value == "1.1342") && !json.Contains("Local Font") &&
            !json.Contains("My Subtitle Font"), "Only the scale crosses the connection");
        var pc = sent.Single(r => r.Id == "pc-17" && r.Scope == 2);
        var time = pc.At;
        var reply = JsonSerializer.SerializeToElement(new { rows = new[] {
            pc with { Position = 500, At = time - 1 }, pc with { Id = "android-1", Position = 9100 },
            pc with { Id = "android-1", At = time - 2, Position = 1000 },
            pc with { Id = "https://example.org/video?secret", Position = 100000 },
            pc with { Id = "negative", Position = -5 }, pc with { Id = "future", At = time + 86400000 },
            new SyncItem(8,"source.allowExternalExecutables",time,Value:"true"),
            new SyncItem(8,"scale",time+5,Value:"1.0843"),
            new SyncItem(8,"theme",time+5,Value:"classicLight") } }, JsonSerializerOptions.Web);
        check(LinkSyncPolicy.Decode(reply,LinkScope.History,time).Count == 2, "Rejects invalid identities, future clocks, duplicates and denied categories");
        var (applied,_) = await sync.MergeAsync(LinkScope.History, sent, reply, token);
        var fresh = await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,"android-1"), token);
        check(applied == 1 && fresh?.PositionMs == 9100 && fresh.ReadRequest() is { LinkedSiteDigest: not null, Url: "" } &&
            (await db.GetHistoryEntryAsync(id, token))?.PositionMs == 24120, "Newest episode wins and imported records contain no stream address");
        check((await db.GetSettingAsync("ui.theme", token)) == "3", "History grant cannot update preferences");
        var second = await sync.MergeAsync(LinkScope.History,sent,reply,token);
        check(second.Applied == 0, "Replay of an acknowledged snapshot is idempotent");
        await db.DeleteHistoryAsync(fresh!.Id,token);
        check((await sync.MergeAsync(LinkScope.History,sent,reply,token)).Applied == 0 &&
            await db.GetHistoryEntryAsync(fresh.Id,token) == null, "Removed history is not resurrected by the other device");
        await Task.Delay(15,token);
        await db.SetSettingAsync("ui.theme","4",token);
        await sync.MergeAsync(LinkScope.Preferences,sent,reply,token);
        var adjusted = JsonSerializer.Deserialize<TypePreferences>((await db.GetSettingAsync(TypePreferences.StorageKey,token))!);
        check(adjusted is { Scale: 108.43, Body: "Local Font", Caption: "My Subtitle Font" },
            "A phone scale update preserves the desktop font selections");
        check((await db.GetSettingAsync("ui.theme", token)) == "4", "An in-flight reply cannot overwrite a later local preference");
        check((await sync.MergeAsync(LinkScope.History,sent,reply,token,"second-device")).Applied == 1 &&
            (await db.GetHistoryEntryAsync(fresh.Id,token))?.PositionMs == 9100, "New device starts with independent sync acknowledgements");
        await db.DeleteHistoryAsync(fresh.Id,token);
    }

    private static async Task<SslStream> OpenAsync(string pin, string proofKey, string key, CancellationToken token)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, LinkWire.Port, token);
        var tls = new SslStream(client.GetStream(), false,
            (_, cert, _, _) => cert != null && cert.GetCertHashString(HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "cinema" }, token);
            var hello = await LinkWire.ReadAsync(tls, token);
            await LinkWire.WriteAsync(tls, new
            {
                kind = "auth", version = 1, name = "Android QA", key,
                proof = LinkWire.Proof(proofKey, hello.String("nonce")),
                sites = new[] { new { hash = Hash, search = true } }
            }, token);
            if ((await LinkWire.ReadAsync(tls, token)).String("kind") != "ready") throw new IOException();
            return tls;
        }
        catch { tls.Dispose(); client.Dispose(); throw; }
    }

    private static async Task ExpectRejectedAsync(string pin, string proof, CancellationToken token)
    {
        try { using var unexpected = await OpenAsync(pin, proof, LinkWire.RandomKey(), token); }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { return; }
        throw new InvalidOperationException("Unexpected link authentication");
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(30, token);
    }

    private static Task SendAsync(SslStream tls, JsonElement frame, string id, CancellationToken token) =>
        LinkWire.WriteAsync(tls, new
        {
            kind = "result", id = frame.GetProperty("id").GetInt64(), hash = Hash,
            data = new { page = 1, pagecount = 2, @class = new[] { new { type_id = "1", type_name = "电影" } },
                list = new[] { new { vod_id = id, vod_name = "目录验收", vod_play_from = "主线$$$备用",
                    vod_play_url = id == "search" ? "第一集$https://media.example.org/one.mp4#第二集$https://media.example.org/two.mp4$$$第一集$https://media.example.org/other.mp4" :
                        "第一集$https://media.example.org/one.mp4#恶意$http://127.0.0.1/p.mp4#本机$file:///private$$$第一集$https://media.example.org/two.m3u8",
                    vod_pic = "http://192.168.0.1/private", SiteKey = "forged" } } }
        }, token);

    private static async Task VerifyLinkedPlaybackAsync(AppServices services, PlaybackRequest resume,
        Action<bool,string> check, CancellationToken token)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        guard.CancelAfter(TimeSpan.FromSeconds(80));
        var request = await services.Playback.ResolveAsync(resume, new QualityOption("自动", 0), guard.Token);
        var pcm = new PlaybackStabilityRegressions.PcmMeter();
        using var player = pcm.CreatePlayer(true);
        player.HardwareDecoding = false;
        PlaybackStabilityRegressions.ConfigureHeadlessVideo(player);
        await player.PlayAsync(request, guard.Token);
        while (true)
        {
            var current = await player.ReadSnapshotAsync(guard.Token);
            if (current.State == LibVLCSharp.Shared.VLCState.Error)
                throw new IOException("Native playback of the synchronized selection failed.");
            if (!current.PositionPending && current.TimeMs >= 44412 && current.State == LibVLCSharp.Shared.VLCState.Playing &&
                current.AudioTrack >= 0 && current.VideoFormat != null && pcm.Frames >= 48000 && pcm.HasSignal)
            {
                using var observed = player.MediaPlayer.Media!;
                var stats = observed.Statistics;
                Console.WriteLine($"Linked Android media: t={current.TimeMs} video={stats.DecodedVideo} audio={stats.DecodedAudio} pcm={pcm.Frames}");
                check(stats.DecodedVideo > 20 && stats.DecodedAudio > 20 && current.TimeMs < 57000,
                    "Android-selected stream resumes near the saved time with decoded video and audible PCM");
                var lastVideo = stats.DecodedVideo;
                var lastPcm = pcm.Frames;
                var lastTime = current.TimeMs;
                var length = current.LengthMs;
                while (true)
                {
                    await Task.Delay(100, guard.Token);
                    var sample = await player.ReadSnapshotAsync(guard.Token);
                    if (sample.State == LibVLCSharp.Shared.VLCState.Error) throw new IOException("Linked playback interrupted.");
                    if (sample.State == LibVLCSharp.Shared.VLCState.Ended) break;
                    lastTime = Math.Max(lastTime, sample.TimeMs);
                }
                var final = observed.Statistics;
                Console.WriteLine($"Linked Android end: t={lastTime}/{length} video={final.DecodedVideo} audio={final.DecodedAudio} pcm={pcm.Frames}");
                check(length > 50000 && lastTime > length - 2500 && final.DecodedVideo > lastVideo + 90 && pcm.Frames > lastPcm + 200000,
                    "Android-selected media reaches its natural end with ongoing video and audio");
                await player.StopAsync();
                break;
            }
            await Task.Delay(100, guard.Token);
        }
    }

    private sealed class EpisodeFixture(string body, string? redirect = null) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public HttpRequestMessage? Request { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Count++;
            Request = request;
            var response = new HttpResponseMessage(redirect == null ? HttpStatusCode.OK : HttpStatusCode.Found)
            {
                RequestMessage = request, Content = new StringContent(body)
            };
            if (redirect != null) response.Headers.Location = new Uri(redirect);
            return Task.FromResult(response);
        }
    }

    private sealed class SlowEpisodeFixture : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite,token);
            throw new InvalidOperationException();
        }
    }

    private static async Task CheckEpisodesAsync(Action<bool,string> check, SourceSite sample, CancellationToken token)
    {
        var t4 = new SourceSite { RepositoryUrl = Site.RepositoryUrl, Key = "t4", Type = 4,
            Api = "https://catalog.example.org/api?source=box&play=old&flag=x&extend=old",
            Header = sample.Header, Ext = JsonSerializer.SerializeToElement("desktop") };
        var endpoint = LinkEpisode.Endpoint(t4,"精选 & A","p2=a.b");
        check(endpoint?.Query == "?source=box&play=p2%3Da.b&flag=%E7%B2%BE%E9%80%89%20%26%20A&extend=desktop",
            "Desktop T4 query keeps local parameters and escapes episode, line and extension");
        foreach (var id in new[] { "", ".", "..", "=x", "http://example.org", "../file", "a?secret", "b&flag=z", "test\r\n", new string('x',513) })
            check(LinkEpisode.Endpoint(t4,"A",id) == null, "Directory identifier is not a URL or request template");
        foreach (var prefix in new[] { "https://{url}.example.org/", "file:///a/", "//private/", "https://localhost/", "https://127.0.0.1/play?id=" })
        {
            t4.PlayUrl = prefix;
            check(LinkEpisode.Endpoint(t4,"A","item") == null, "Local prefix must have a fixed public origin");
        }
        t4.PlayUrl = "json:/play?id={url}";
        check(LinkEpisode.Endpoint(t4,"A","item")?.AbsoluteUri == "https://catalog.example.org/play?id=item",
            "Relative direct JSON prefix stays on the locally configured origin");
        var data = JsonSerializer.SerializeToElement(new { list = new[] { new { vod_id = "1", vod_name = "剧集",
            vod_play_from = "蓝光", vod_play_url = "第一集$lgc-id:one#第二集$lgc-id:two#第三集$lgc-id:../private" } } });
        var detail = LinkCatalog.Parse(data, t4, "detail", "1").List.Single();
        var episodes = PlaybackParsing.ParseLines(detail).Single().Episodes;
        var address = episodes[1].Url;
        check(episodes.Count == 2 && address == LinkEpisode.Marker + LinkIdentity.Digest(t4) + ":two" &&
            LinkCatalog.Parse(data, t4, "search", "").List.Single().PlayUrl == "" &&
            LinkCatalog.Parse(data, Site, "detail", "1").List.Single().PlayUrl == "",
            "Only recognized local playback routes accept scoped IDs and partial lists are not cached");
        const string ok = """{"parse":0,"data":{"url":"/media/movie.mp4","headers":{"Cookie":"never","User-Agent":"Fixture","Referer":"https://example.org/user?private=1"}}}""";
        var fixture = new EpisodeFixture(ok);
        using var http = new SourceHttpClient(fixture);
        var media = await LinkEpisode.ResolveAsync(t4,"蓝光",address,http,token);
        check(media.Url == "https://catalog.example.org/media/movie.mp4" && media.Headers.Count == 2 &&
            media.Headers["Referer"] == "https://example.org/" && media.Headers["User-Agent"] == "Fixture" &&
            fixture.Request?.RequestUri?.Query == "?id=two" && !fixture.Request.Headers.Contains("Cookie") &&
            !fixture.Request.Headers.Contains("Authorization"), "No desktop login state or arbitrary provider headers during playback");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,http,stop.Token); throw new IOException("Cancellation lost"); }
        catch (OperationCanceledException) { check(fixture.Count == 1,"Cancellation prevents an episode lookup"); }
        foreach (var body in new[] { """{"parse":1,"url":"https://example.org/ok.mp4"}""", """{"jx":1,"data":{"url":"https://example.org/ok.mp4"}}""",
            "http://10.0.0.1/file.mp4", "https://example.org/page.html", "file:///secret.mp4", "//example.org/ok.mp4" })
        {
            using var bad = new SourceHttpClient(new EpisodeFixture(body));
            try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,bad,token); throw new IOException("Unsafe media accepted"); }
            catch (SiteUnavailableException ex) { check(ex.Reason == "link-media","Unsupported playback result stays unavailable"); }
        }
        var bounce = new EpisodeFixture("", "https://other.example.org/redirect");
        using var redirect = new SourceHttpClient(bounce);
        try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,redirect,token); throw new IOException("Untrusted redirect accepted"); }
        catch (HttpRequestException) { check(bounce.Count == 1,"A parser cannot redirect away from the desktop endpoint"); }
        var slow = new SlowEpisodeFixture();
        using var waiting = new SourceHttpClient(slow);
        using var session = new LinkSession(new MemoryStream(),token) { Ready = true };
        session.SetSites(JsonSerializer.SerializeToElement(new { sites = new[] { new { hash = LinkIdentity.Digest(t4), search = true } } }));
        var pending = LinkEpisode.ResolveCurrentAsync(session,t4,"蓝光",address,waiting,token);
        await slow.Started.Task.WaitAsync(token);
        session.Dispose();
        try { await pending; throw new IOException("Lookup survived disconnection"); }
        catch (SiteUnavailableException ex) { check(ex.Reason == "android-link-unavailable","A disconnect cancels a pending ID lookup"); }
        check((await LinkEpisode.ResolveCurrentAsync(session,t4,"蓝光","https://media.example.org/one.mp4",null,token)).Url.EndsWith("one.mp4"),
            "Already selected independent public media never needs the phone's transport");
        t4.PlayUrl = "https://new.example.org/?id=";
        try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,http,token); throw new IOException("Old configuration reused"); }
        catch (SiteUnavailableException) { check(fixture.Count == 1,"Changing a repository invalidates stale episode identifiers"); }
    }

    // A scripted smart socket exercises parsing, no-rebind ownership and cleanup without
    // starting SDK tools or selecting any device in ordinary release tests.
    private sealed class AdbFixture
    {
        internal string Route = "";
        internal int Added, Removed;
        internal bool Deny;
        internal string DenyReason = "unauthorized";
        internal Task<Stream> Open(CancellationToken token) => Task.FromResult<Stream>(new Request(this));

        private sealed class Request(AdbFixture fixture) : MemoryStream
        {
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> memory,CancellationToken token=default)
            {
                token.ThrowIfCancellationRequested();
                var command=System.Text.Encoding.ASCII.GetString(memory.Span);
                if (command[..4]!= (command.Length-4).ToString("x4")) throw new InvalidDataException("ADB request length");
                string reply;
                if (fixture.Deny) reply="FAIL" + fixture.DenyReason.Length.ToString("x4") + fixture.DenyReason;
                else switch (command[4..])
                {
                    case "reverse:list-forward":
                        var list="host-12 tcp:41799 tcp:45670\n"+fixture.Route;
                        reply="OKAY"+list.Length.ToString("x4")+list;
                        break;
                    case "reverse:forward:norebind:tcp:41767;tcp:41767":
                        if (fixture.Route!="") throw new InvalidOperationException("Must never replace an existing mapping");
                        fixture.Added++;
                        fixture.Route="host-12 tcp:41767 tcp:41767\n";
                        reply="OKAYOKAY000541767";
                        break;
                    case "reverse:killforward:tcp:41767":
                        if (fixture.Route!="host-12 tcp:41767 tcp:41767\n") throw new InvalidOperationException("Unexpected USB removal");
                        fixture.Removed++;
                        fixture.Route="";
                        reply="OKAYOKAY";
                        break;
                    default: throw new InvalidOperationException("Unexpected ADB command");
                }
                base.Write(System.Text.Encoding.ASCII.GetBytes(reply));
                Position=0;
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task CheckBridgeAsync(Action<bool,string> check,CancellationToken token)
    {
        var fixture=new AdbFixture { Deny=true };
        var pipe=new UsbBridge(fixture.Open);
        try { await pipe.EnsureAsync(token); throw new Exception("Expected denial"); }
        catch (UsbBridge.NotReady denied) { check(denied.Message.Contains("授权"),"Unauthorized USB has a specific recovery prompt"); }
        fixture.DenyReason="more than one device/emulator"; fixture.Added=0; fixture.Removed=0;
        try { await pipe.EnsureAsync(token); throw new Exception("Expected multi-device rejection"); }
        catch (UsbBridge.NotReady multiple) { check(multiple.Message.Contains("一台"),"Multiple USB devices have a clear single-device prompt"); }
        fixture.DenyReason="unauthorized";
        fixture.Deny=false;
        fixture.Route="host-12 tcp:41767 tcp:45810\n";
        try { await pipe.EnsureAsync(token); throw new Exception("Expected conflict"); }
        catch (UsbBridge.NotReady) { }
        await pipe.RemoveAsync(token);
        check(fixture.Removed==0 && fixture.Added==0,"Preserve another application's USB reverse mapping");
        fixture.Route="host-12 tcp:41767 tcp:41767\n";
        await pipe.EnsureAsync(token);
        await pipe.RemoveAsync(token);
        check(fixture.Removed==0,"An existing identical mapping is not owned by this process");
        fixture.Route="";
        await pipe.EnsureAsync(token);
        await pipe.EnsureAsync(token);
        await pipe.RemoveAsync(token);
        check(fixture.Added==1 && fixture.Removed==1,"One mapping for repeated checks, scoped USB cleanup");
        await pipe.EnsureAsync(token);
        fixture.Route="host-12 tcp:41767 tcp:45678\n";
        try { await pipe.RemoveAsync(token); } catch (UsbBridge.NotReady) { }
        check(fixture.Removed==1 && fixture.Route.Contains("45678"),"Changed USB mapping survives shutdown");
    }

    // Only built by the regression harness. Production always sends host:transport-usb.
    private static async Task<Stream> EmulatorAsync(string serial,CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(serial,@"\Aemulator-[0-9]{4,5}\z"))
            throw new InvalidOperationException("The cable test requires an isolated emulator");
        var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback,5037,token);
            var stream=new NetworkStream(socket,true);
            var request="host:transport:"+serial;
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request.Length.ToString("x4")+request),token);
            var status=new byte[4];
            await stream.ReadExactlyAsync(status,token);
            if (System.Text.Encoding.ASCII.GetString(status)!="OKAY") throw new InvalidDataException("Emulator offline");
            return stream;
        }
        catch { socket.Dispose(); throw; }
    }

    public static async Task RunAsync(Action<bool,string> check)
    {
        var peerDirectory = Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_DIR");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(peerDirectory == null ? 35 : 210));
        var token = timeout.Token;
        using var services = new AppServices();
        var link = services.SiteLink;
        var router = services.Vod;
        var device = peerDirectory != null && Environment.GetEnvironmentVariable("CINEMA_LINK_DEVICE") == "1";
        var serial=device ? Environment.GetEnvironmentVariable("CINEMA_LINK_CABLE") : null;
        var emulatedCable=!string.IsNullOrWhiteSpace(serial);
        await CheckBridgeAsync(check,token);
        var mock=new AdbFixture();
        link.TestUsbTransport=mock.Open;
        await CheckSyncAsync(services,check,token);
        if (device) link.SetScopes(LinkScope.All);
        check(!link.Enabled && !link.Connected && !router.CanSearch(Site), "Link is opt-in and desktop limits remain intact");
        check(!LinkIdentity.Eligible(new SiteUnavailableException("", "external-code-disabled")) &&
            !LinkIdentity.Eligible(new SiteUnavailableException("", "missing-site-api")), "Link never bypasses user-disabled code or a missing API");
        check(LinkCatalog.PublicUrl("http://localhost/a.mp4") == "" && LinkCatalog.PublicUrl("http://10.0.0.8/a.mp4") == "" &&
            LinkCatalog.PublicUrl("file:///tmp/x.mp4") == "" && LinkCatalog.PublicUrl("http://u:p@example.org/video.mp4") == "" &&
            LinkCatalog.PublicUrl("http://[::1]/hls.m3u8") == "", "Device media excludes local resources and credentials");
        var privateSite = new SourceSite { Header = JsonSerializer.SerializeToElement(new Dictionary<string,string> {
            ["Cookie"] = "private=fixture", ["Authorization"] = "test", ["Referer"] = "https://example.org/show/?private=fixture",
            ["User-Agent"] = "Cinema test", ["X-Private"] = "test" }) };
        var publicHeaders = LinkCatalog.MediaHeaders(privateSite, true);
        await CheckEpisodesAsync(check, privateSite, token);
        check(publicHeaders.Count == 2 && publicHeaders["User-Agent"] == "Cinema test" && publicHeaders["Referer"] == "https://example.org/" &&
            LinkCatalog.MediaHeaders(privateSite, false).Count == 5, "Android catalog limits playback headers without changing desktop sources");
        check(!link.Bluetooth && !link.BluetoothReady, "No Bluetooth listener before explicit opt-in");
        if (Environment.GetEnvironmentVariable("CINEMA_VERIFY_RFCOMM") == "1")
        {
            try
            {
                link.Configure(true, null, bluetooth: true);
                await WaitAsync(() => link.BluetoothReady || !link.BluetoothStatus.StartsWith("正在"), token);
                check(link.BluetoothReady && link.BluetoothOnly && link.Address == "", "Start authenticated RFCOMM-only listener: " + link.BluetoothStatus);
                var radioCode = link.NewPairing();
                check(Field(radioCode, "host") == "" && Field(radioCode,"bt") == "1", "Bluetooth enrollment has no network dependency");
                link.Configure(true,null,bluetooth:true,usb:true);
                await WaitAsync(()=>link.CableReady,token);
                var mixed = link.NewPairing();
                check(link.BluetoothReady && !link.BluetoothOnly && Field(mixed,"bt") == "1" && Field(mixed,"cable") == "1" && Field(mixed,"host")=="" &&
                    Field(mixed,"pin") == Field(radioCode,"pin"), "USB plus Bluetooth share one pinned identity");
            }
            finally
            {
                link.Configure(false, null);
            }
            check(!link.BluetoothReady && !link.PairingValid, "Disabling stops RFCOMM and revokes pending enrollment");
        }
        link.Configure(true, Loop, usb:true);
        await WaitAsync(()=>link.CableReady,token);
        var cable = link.NewPairing();
        check(Field(cable,"cable")=="1" && Field(cable,"host")=="" && !cable.Contains("bt=") && link.Address=="" &&
            link.SavedNetwork == Loop.Name, "Dedicated USB enrollment contains no network adapter or radio and preserves the saved LAN adapter");
        link.Configure(true,Loop);
        await link.CableStopped.WaitAsync(token);
        check(mock.Route=="" && mock.Added>0 && mock.Removed==mock.Added,"Switching to LAN releases the USB mapping");
        check(link.Address==Loop.Address.ToString() && link.SavedNetwork==Loop.Name,"LAN adapter is restored after USB");
        link.Configure(true, Loop, usb:true);
        await WaitAsync(()=>link.CableReady,token);
        link.Configure(true,Loop);
        link.Configure(true, Loop, usb:true);
        await WaitAsync(()=>link.CableReady && mock.Route=="host-12 tcp:41767 tcp:41767\n",token);
        check(mock.Added==mock.Removed+1,"Rapid USB/LAN switching waits for old mapping cleanup before installing a new one");
        link.Configure(true,Loop);
        await link.CableStopped.WaitAsync(token);
        check(mock.Route=="" && mock.Removed==mock.Added,"Rapid channel switch leaves no stale USB mapping");
        var old = link.NewPairing();
        check(!old.Contains("cable=") && Field(cable, "pin") == Field(old, "pin") && Field(cable, "code") != Field(old, "code"),
            "Network transition changes enrollment code and retains the certificate");
        if (emulatedCable)
        {
            link.TestUsbTransport = string.Equals(serial, "usb", StringComparison.OrdinalIgnoreCase)
                ? null
                : ct => EmulatorAsync(serial!, ct);
            link.Configure(true,null,usb:true);
            await WaitAsync(()=>link.CableReady,token);
        }
        var invite = link.NewPairing();
        check(invite.Length > 0 && invite != old && link.PairingValid, "Single pending QR with fresh key (" + link.Status + ")");
        var pin = Field(invite, "pin");
        var code = Field(invite, "code");
        var key = LinkWire.RandomKey();
        try
        {
            if (peerDirectory != null)
            {
                var path = Path.GetFullPath(peerDirectory);
                var root = Path.GetFullPath("artifacts") + Path.DirectorySeparatorChar;
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(path))
                    throw new InvalidOperationException("Site-link fixture must stay under artifacts");
                var handoff = Path.Combine(path, "invite.tmp");
                try
                {
                    await File.WriteAllTextAsync(handoff, invite.Replace("host=127.0.0.1", "host=10.0.2.2"), token);
                    await WaitAsync(() => link.Connected, token);
                    if (emulatedCable) check(link.CurrentSession?.Usb==true && link.Address=="" && !link.Bluetooth,
                        "ADB USB-only channel carries the authenticated Android session");
                    check(router.CanSearch(Site), "Android and Windows agree on site identity");
                    var remoteHome = await router.GetHomeAsync(Site, token);
                    check(remoteHome.Categories.Single().Id == "cinema", "Android home reaches the desktop router");
                    var category = await router.GetCategoryAsync(Site, "cinema", 2, new Dictionary<string,string> { ["year"] = "2026" }, token);
                    check(category.List.Single().Id == "cinema-2026-2", "Desktop pagination and filters reach Android");
                    var search = await router.SearchAsync(Site, "星光", 1, token);
                    check(search.List.Single().Name == "星光", "Chinese query and result survive TLS framing");
                    var movie = await router.GetDetailAsync(Site, search.List.Single().Id, token);
                    var playable = PlaybackParsing.ParseLines(movie);
                    check(playable.Count == 2 && playable.All(line => line.Episodes.Count == 2),
                        "Android detail offers two lines with matching episodes");
                    var resolved = await router.ResolvePlayAsync(Site, playable[1].Name, playable[1].Episodes[1].Url, cancellationToken: token);
                    check(resolved.Url == (device ? "https://media.w3.org/2010/05/sintel/trailer.mp4" : "https://media.example.org/backup/2.mp4"),
                        "C# resolves the selected episode on the alternate line");
                    if (device)
                    {
                        await WaitAsync(() => link.SyncStatus.Contains("已同步"), token);
                        var entry = await services.Database.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key, "42"), token);
                        check(entry?.PositionMs == 41412 && entry.ReadRequest()?.LinkedSiteDigest == Hash, "Android progress entered the Windows library");
                        var resume = entry!.CreateResumeRequest()!;
                        await LinkSync.ResolveResumeAsync(services,resume,token);
                        check(resume.StartPositionMs == 41412 && resume.Url == resolved.Url && resume.LineIndex == 1 &&
                            resume.EpisodeIndex == 1, "Windows resolves the synchronized episode again and preserves the exact position");
                        check(await services.Database.IsFavoriteAsync(entry.Id,token) &&
                            await services.Database.GetSettingAsync("playback.autoNext",token) == "false",
                            "Android favorite and auto-next choice merge into Windows");
                        if (Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_MEDIA") == "1")
                            await VerifyLinkedPlaybackAsync(services, resume, check, token);
                    }
                    link.Configure(false,null);
                    if (emulatedCable)
                    {
                        await link.CableStopped.WaitAsync(token);
                        link.Configure(true,null,usb:true);
                    }
                    else link.Configure(true,Loop);
                    await WaitAsync(()=>link.Connected,token);
                    if (emulatedCable) check(link.CurrentSession?.Usb==true,"USB reconnect retains the binding and route");
                    check((await router.GetHomeAsync(Site, token)).List.Count > 0, "Android reconnects with the saved binding and reads again");
                }
                finally { File.Delete(handoff); }
                return;
            }
            await ExpectRejectedAsync(pin, Field(old, "code"), token);
            await ExpectRejectedAsync(LinkWire.RandomKey(), code, token);
            check(!link.Paired && !link.Connected, "Stale QR and wrong certificate do not enroll a device");
            using var tls = await OpenAsync(pin, code, key, token);
            await WaitAsync(() => link.Connected, token);
            check(link.Paired && !link.PairingValid && router.CanBrowse(Site) && router.CanSearch(Site) &&
                router.DescribeCatalog(Site) == "AndroidLink", "Successful pairing changes only a matching restricted route");
            await ExpectRejectedAsync(pin, code, token);
            check(link.Connected && link.NewPairing() == "", "Consumed code cannot evict an authenticated phone");
            var before = Site.RepositoryUrl;
            Site.RepositoryUrl += "?revision=2";
            check(!link.Supports(Site) && !router.CanSearch(Site), "Repository revision change blocks search before sending");
            Site.RepositoryUrl = before;
            var ext = Site.Ext;
            Site.Ext = JsonSerializer.SerializeToElement("new");
            check(!link.Supports(Site), "Same key with new extension cannot inherit authorization");
            Site.Ext = ext;
            var home = router.GetHomeAsync(Site, token);
            var homeFrame = await LinkWire.ReadAsync(tls, token);
            check(homeFrame.String("op") == "home" && !homeFrame.GetRawText().Contains(Site.RepositoryUrl),
                "Link sends a hash and operation instead of repository or credentials");
            await SendAsync(tls, homeFrame, "42", token);
            var page = await home;
            check(page.FromLinkedDevice && page.List.Single().Copy().FromLinkedDevice && page.List.Single().SiteKey == Site.Key && page.List.Single().Picture == "" &&
                page.List.Single().PlayUrl == "" && page.Categories.Count == 1, "Remote cards cannot supply local art, site identity or implicit playback");
            var first = router.SearchAsync(Site, "甲", 1, token);
            var second = router.GetCategoryAsync(Site, "1", 2, new Dictionary<string,string> { ["year"] = "2026" }, token);
            var a = await LinkWire.ReadAsync(tls, token);
            var b = await LinkWire.ReadAsync(tls, token);
            check(a.String("op") == "search" && b.String("op") == "category" &&
                b.GetProperty("filters").String("year") == "2026", "Explicit search, filters and paging share the same session");
            await SendAsync(tls, b, "category", token);
            await SendAsync(tls, a, "search", token);
            check((await first).List.Single().Id == "search" && (await second).List.Single().Id == "category",
                "Interleaved frames return to the correct request");
            var reusable = (await first).List.Single().Copy();
            check(router.HasSearchPlayback(Site,reusable,router.CatalogRevision(Site)) &&
                !router.HasSearchPlayback(Site,reusable,router.CatalogRevision(Site)+1),
                "Complete linked search episodes are reusable within this revision and connection");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var obsolete = router.SearchAsync(Site, "取消", 1, cancel.Token);
            var dropped = await LinkWire.ReadAsync(tls, token);
            cancel.Cancel();
            try { await obsolete; throw new InvalidOperationException("Canceled link request succeeded"); }
            catch (OperationCanceledException) { }
            check((await LinkWire.ReadAsync(tls, token)).String("kind") == "cancel", "Caller cancellation reaches Android");
            await SendAsync(tls, dropped, "old", token);
            var detail = router.GetDetailAsync(Site, "42", token);
            var d = await LinkWire.ReadAsync(tls, token);
            await SendAsync(tls, d, "42", token);
            var lines = PlaybackParsing.ParseLines(await detail);
            check(lines.Count == 2 && lines.All(line => line.Episodes.Count == 1) &&
                (await router.ResolvePlayAsync(Site, lines[0].Name, lines[0].Episodes[0].Url, cancellationToken: token)).Url ==
                "https://media.example.org/one.mp4", "Two direct lines enter desktop C# playback without device proxy or file addresses");
            var unfinished = router.GetHomeAsync(Site, token);
            _ = await LinkWire.ReadAsync(tls, token);
            link.Configure(false, null);
            try { await unfinished; throw new InvalidOperationException("Old session succeeded"); }
            catch (SiteUnavailableException) { }
            check(!link.Connected && link.Paired && !router.CanSearch(Site), "Opt-out stops pending work and removes search eligibility");
            check(!File.ReadAllText(Path.Combine(AppPaths.Root, "site-link.bin")).Contains(key), "Binding secret is not stored in plain text");
            link.Configure(true, Loop);
            using var rejoin = await OpenAsync(pin, key, "", token);
            await WaitAsync(() => link.Connected, token);
            check(link.Supports(Site), "Challenge authentication reconnects without scanning again");
            check(!router.HasSearchPlayback(Site,reusable,router.CatalogRevision(Site)), "Reconnection invalidates old search media");
            link.Forget();
            await ExpectRejectedAsync(pin, key, token);
            check(!link.Paired && !link.Connected, "Forgetting rotates identity and rejects the former device");
        }
        finally
        {
            if (link.Paired) link.Forget();
            link.Configure(false, null);
            await services.Database.DeleteHistoryAsync(new[] { DatabaseService.GetVodId(Site.Key, "pc-17"), DatabaseService.GetVodId(Site.Key, "42") },token);
            foreach (var id in new[] { "pc-17", "42" })
                await services.Database.SetFavoriteAsync(DatabaseService.GetVodId(Site.Key,id),"","","Vod","","",false,token);
            foreach (var setting in new[] { "source.imports","link.received.v1","ui.theme","ui.animations","playback.resume","playback.autoNext",TypePreferences.StorageKey })
            {
                await services.Database.DeleteSettingAsync(setting,token);
                await services.Database.DeleteSettingAsync(LinkSyncPolicy.ClockKey(setting),token);
            }
        }
    }
}
