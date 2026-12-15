using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Http;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

internal static class AmnsNativeRegressions
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        // Fixed independent hashlib/PyCryptodome observations, not implementation round trips.
        check(AmnsVodProvider.QmDigest(new Dictionary<string, string> { ["page"] = "2", ["wd"] = "三体", ["extend"] = "", ["read_preference"] = "0", ["track_id"] = "test" }) == "68ee5d7b527d2910886e5ae34e98c041",
            "Qm request signing matches an independent sorted UTF-8 MD5 vector");
        check(AmnsVodProvider.YifanSign(new Dictionary<string, string> { ["categoryId"] = "2", ["region"] = "" }, 1700000000) == "a41a575714a6d1c73ba9ee603129722d",
            "Yifan signing preserves empty values and the exact timestamp wire format");
        var yifanOrdered = AmnsVodProvider.YifanSign(new Dictionary<string, string> { ["z"] = "汉字", ["a"] = "x+y%2F" }, 1700000000);
        check(yifanOrdered == "7a7e7261875a5b599ac0bb0fd1ebeabb",
            "Yifan signing preserves request insertion order and decoded literal plus/percent values instead of alphabetically sorting them (actual " + yifanOrdered + ")");
        check(AmnsVodProvider.AiguaSign(new Dictionary<string, string> { ["udid"] = "test", ["time"] = "1700000000", ["empty"] = "", ["tag"] = "hot" }) == "0E19AA0FC95F5C10C90B84073B0E1B06",
            "Aigua signing matches an independent nonempty-field uppercase MD5 vector");
        check(AmnsVodProvider.FeiqEncrypt("C# 原生协议") == "lO5gSdWs6IuOUwJF2LJ8qw==" && AmnsVodProvider.FeiqDecrypt("lO5gSdWs6IuOUwJF2LJ8qw==") == "C# 原生协议",
            "Feiq standard AES-CBC matches an independent native-protocol vector");
        check(await Throws<InvalidDataException>(() => Task.FromResult(AmnsVodProvider.FeiqDecrypt("bad ciphertext"))), "Feiq rejects malformed encrypted responses without executable fallback");

        using var fixture = new ProtocolFixture();
        using var http = new SourceHttpClient(fixture);
        using var provider = new AmnsVodProvider(http);
        using var runtime = new SpiderRuntime(new DatabaseService());
        runtime.Dispose(); // Any accidental Java dispatch now fails deterministically.
        using var router = new VodClientRouter(new CmsClient(http), new SpiderVodClient(runtime, http), new NativeVodProviderRouter([provider]));
        foreach (var api in new[] { "Bddj", "Qmdj", "Aiyf", "AiGua", "FeiqLive" })
        {
            var site = new SourceSite { Key = "native-" + api, Name = api, Type = 3, Api = "csp_" + api + "Amns", Jar = "https://never-download.example.invalid/adapter.jar" };
            check(provider.CanHandle(site), api + " selects an explicit C# protocol instead of loading its declared Android JAR");
            var home = await router.GetHomeAsync(site);
            check(home.Categories.Count > 0, api + " preserves source category labels through the production router");
            var category = await router.GetCategoryAsync(site, home.Categories[0].Id, 1);
            check(category.List.Count > 0, api + " maps real protocol-shaped catalog responses to media cards");
            var search = await router.SearchAsync(site, "测试 & ?", 1);
            check(search.List.Count > 0, api + " supports encoded search without invoking Java or Python");
            var detail = await router.GetDetailAsync(site, category.List[0].Id);
            var lines = PlaybackParsing.ParseLines(detail);
            check(lines.Count > 0 && lines[0].Episodes.Count > 0, api + " maps source episodes and lines without a backend player callback");
            var play = await router.ResolvePlayAsync(site, lines[0].Name, lines[0].Episodes[0].Url);
            check(play.Url.StartsWith("https://media.example.invalid/", StringComparison.Ordinal) && play.Parse == 0 && play.UseHttpProxy,
                api + " produces media with the Java runtime disposed, using only C# parsing/decryption and transport");
            if (api == "Aiyf")
            {
                var selected = await router.ResolvePlayAsync(site, lines[0].Name, lines[0].Episodes[0].Url, new QualityOption("720P", 720), null, false, null, false, default);
                check(selected.ProviderQualities?.Count == 2 && selected.Url.EndsWith("720.m3u8", StringComparison.Ordinal), "Yifan keeps all returned video qualities and resolves explicit C# quality selection");
            }
            if (api == "Bddj")
            {
                check(search.List.Count == 2 && search.List[0].Id == "bd" && search.List[1].Id == "18446744073709551612",
                    "Baidu search preserves legacy identifiers and reads sv_ nid as an opaque string");
                check(lines[0].Episodes.Count == 21 && fixture.BaiduPages.SequenceEqual(new[] { 0, 10, 20 }) &&
                    detail.Name == "拜拜详情" && detail.Picture.EndsWith("/cover.jpg", StringComparison.Ordinal),
                    "Baidu follows cmd=451 offsets, including a short last page, and maps collection metadata");
                var lastEpisode = await router.ResolvePlayAsync(site, lines[0].Name, lines[0].Episodes[^1].Url);
                check(lastEpisode.Url.EndsWith("/bd-21.mp4", StringComparison.Ordinal) && lastEpisode.ReplaceHeaders && !lastEpisode.Headers.ContainsKey("Cookie"),
                    "Baidu last episode resolves in C# without sending the catalog cookie to the CDN");
                check(await Throws<SiteUnavailableException>(() => provider.GetDetailAsync(new SourceSite { Api = site.Api, Type = 3 }, "bd")),
                    "Baidu details without the issued cookie surface a scoped session failure");
                check(await Throws<InvalidDataException>(() => provider.GetDetailAsync(site, "repeated")),
                    "Baidu stops on a repeated cursor instead of publishing an incomplete playlist");
                await provider.GetCategoryAsync(site, "其他", 1);
                await provider.GetCategoryAsync(site, home.Categories[0].Id, 2);
                check(fixture.BaiduCursor == "cursor-都市", "Baidu pagination cursor is isolated by category instead of shared globally");
            }
            if (api == "AiGua") check(lines.Count == 2 && fixture.GuestLogins == 1, "Aigua retains both source lines and initializes only one anonymous session");
        }
        check(fixture.SawQmSign && fixture.SawYifanSign && fixture.SawAiguaSign && fixture.SawFeiqCipher, "C# production requests carry the protocol-specific signatures and encrypted wire payloads");
        var anotherAigua = new SourceSite { Key = "separate-repository", Type = 3, Api = "csp_AiGua" };
        await provider.GetHomeAsync(anotherAigua);
        check(fixture.GuestLogins == 2 && fixture.GuestDevices.Count == 2, "Aigua guest sessions and app-owned identifiers cannot leak across source instances");
        fixture.FailOptionalMetadata = true;
        var optionalDetail = await provider.GetDetailAsync(anotherAigua, "1@ag");
        check(PlaybackParsing.ParseLines(optionalDetail).Count == 2, "An unavailable optional ad-metadata endpoint cannot discard Aigua's valid source lines");
        fixture.RequireFeiqLogin = true;
        var feiq = new SourceSite { Key = "login-only-event", Type = 3, Api = "csp_FeiqLive" };
        var fixtures = await provider.GetCategoryAsync(feiq, "1", 1);
        check(fixtures.List.Select(entry => entry.Id).SequenceEqual(["1@event", "1@later1", "1@later2"]) &&
            fixtures.List[1].Remarks.Contains("待开赛") && (await provider.GetDetailAsync(feiq, "0")).PlayUrl == "",
            "Feiq upcoming matches have stable individual IDs and do not collapse into the legacy zero placeholder");
        var loginDetail = await provider.GetDetailAsync(feiq, "1@event");
        check(await Throws<InvalidOperationException>(() => router.ResolvePlayAsync(feiq, "FeiLive", PlaybackParsing.ParseLines(loginDetail)[0].Episodes[0].Url)), "Feiq login-only flows fail explicitly instead of bypassing authentication");
        fixture.RequireFeiqLogin = false; fixture.FeiqRtmp = true;
        var rtmp = await router.ResolvePlayAsync(feiq, "FeiLive", PlaybackParsing.ParseLines(loginDetail)[0].Episodes[0].Url);
        check(rtmp.Url.StartsWith("rtmp://live.example.invalid/", StringComparison.Ordinal) && !rtmp.UseHttpProxy && AudioMedia.IsAudioType(rtmp.ContentType), "Feiq original-audio RTMP streams use the retained decoder directly after C# parsing and decryption");
        foreach (var api in new[] { "Bddj", "Hxq", "Hema", "TSty" })
        {
            var site = new SourceSite { Key = api, Type = 3, Api = "csp_" + api + "Amns",
                Header = JsonSerializer.SerializeToElement(new { Cookie = "private", Authorization = "private" }) };
            const string mediaUrl = "https://media.example.invalid/saved.m3u8?segment=1";
            var saved = await router.ResolvePlayAsync(site, "line", mediaUrl);
            check(saved.Url == mediaUrl && saved.UseHttpProxy && saved.ReplaceHeaders && saved.Parse == 0 &&
                !saved.Headers.ContainsKey("Cookie") && !saved.Headers.ContainsKey("Authorization"),
                api + " accepts saved public media in C# without forwarding catalog credentials");
            check(await Throws<InvalidDataException>(() => router.ResolvePlayAsync(site, "line", "http://127.0.0.1/private.mp4")),
                api + " rejects loopback in a saved URL");
            check(site.IsSupported && router.CanSearch(site) == (api == "Bddj") &&
                (api == "Bddj" || router.DescribeCatalog(site) == "AmnsPending"),
                api + " retains saved-link support and only dispatches search if the catalog has a mapping");
            if (api == "Bddj")
            {
                check(await Throws<InvalidDataException>(() => router.ResolvePlayAsync(site, "line", "malformed!")),
                    "Baidu malformed episode data reports a media error");
                continue;
            }
            SiteUnavailableException? failure = null;
            try { await router.ResolvePlayAsync(site, "line", "opaque-episode"); } catch (SiteUnavailableException ex) { failure = ex; }
            check(failure is not null && failure.Cause.Contains("awSign", StringComparison.Ordinal), api + " states the concrete unverified signature/session boundary before external execution");
        }
        var otherHanquan = new SourceSite { Key = "韩圈", Api = "csp_Hxq", Type = 3, Jar = "https://example.invalid/catalog.jar" };
        check(!provider.CanHandle(otherHanquan) && router.DescribeCatalog(otherHanquan) == "Java CatVod",
            "An independent Hanquan catalog is not captured by the AMNS boundary");
        var direct = new SourceSite { Type = 3, Api = "csp_Qmdj" };
        check(await Throws<InvalidDataException>(() => router.ResolvePlayAsync(direct, "line", "http://127.0.0.1:9978/proxy/media.m3u8")), "Native protocol mappings reject Android-owned loopback media proxies");
        fixture.BadDiscovery = true;
        check(await Throws<InvalidDataException>(() => provider.GetHomeAsync(new SourceSite { Type = 3, Api = "csp_Qmdj" })), "A new source cannot turn a discovery document into a local-network request");
        var pageHeaders = new Dictionary<string, string> { ["Cookie"] = "source-only=secret", ["Authorization"] = "source-only-auth" };
        foreach (var kind in new[] { "video", "mac", "base64", "frame", "audio" })
        {
            var media = await CSharpPagePlayback.ResolveAsync(http, "https://page.example.invalid/" + kind, pageHeaders, "test", "test", null, kind == "audio", default);
            check(media?.Url.StartsWith("https://media.example.invalid/", StringComparison.Ordinal) == true && !media.Headers.ContainsKey("Cookie") && !media.Headers.ContainsKey("Authorization"),
                kind + " playback pages resolve entirely in C# with credentials scoped away from the media origin");
        }
        check(fixture.ScopedFrame, "C# iframe parsing does not forward the source cookie or authorization to a different origin");
        check(await CSharpPagePlayback.ResolveAsync(http, "https://page.example.invalid/dynamic", pageHeaders, "test", "test", null, false, default) is null,
            "A script-only player page cannot silently re-enable WebView or JavaScript playback parsing");
        check(await CSharpPagePlayback.ResolveAsync(http, "https://page.example.invalid/loop", pageHeaders, "test", "test", null, false, default) is null && fixture.LoopRequests == 1,
            "C# iframe cycles stop after one request instead of recursing indefinitely");
        check(await Throws<SiteVerificationRequiredException>(async () => { await CSharpPagePlayback.ResolveAsync(http, "https://page.example.invalid/waf", pageHeaders, "test", "test", null, false, default); }),
            "A real browser-verification challenge is preserved without executing a player script");
        check(await CSharpPagePlayback.ResolveAsync(http, "http://127.0.0.1/player", pageHeaders, "test", "test", null, false, default) is null,
            "C# page parsing rejects local-network playback pages before HTTP dispatch");
    }
    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); return false; } catch (T) { return true; } }

    private sealed class ProtocolFixture : HttpMessageHandler
    {
        internal bool SawQmSign, SawYifanSign, SawAiguaSign, SawFeiqCipher, RequireFeiqLogin, BadDiscovery, FailOptionalMetadata, FeiqRtmp;
        internal int GuestLogins;
        internal readonly HashSet<string> GuestDevices = new(StringComparer.Ordinal);
        internal readonly List<int> BaiduPages = [];
        internal string BaiduCursor = "";
        internal bool ScopedFrame;
        internal int LoopRequests;
        private static Dictionary<string, string> Form(string text) => text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(v => v.Split('=', 2))
            .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => p.Length > 1 ? WebUtility.UrlDecode(p[1]) : "", StringComparer.Ordinal);
        private static HttpResponseMessage Json(object data, bool encrypted = false)
        {
            var value = JsonSerializer.Serialize(data);
            if (encrypted) value = Encrypt(value);
            return new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
        }
        private static string Encrypt(string text)
        {
            using var aes = Aes.Create(); aes.Key = Encoding.ASCII.GetBytes("zNuZTzWqOliEgJAL");
            return Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(text), aes.Key, PaddingMode.PKCS7));
        }
        private static string Digest(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!; var path = uri.AbsolutePath; var fields = Form(uri.Query);
            if (uri.Host is "page.example.invalid" or "other.example.invalid")
            {
                var body = path switch
                {
                    "/video" => "<video><source src='https://media.example.invalid/video.mp4'></video>",
                    "/mac" => "<script>var player_aaaa={\"encrypt\":2,\"url\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes("https://media.example.invalid/mac.m3u8")) + "\"};</script>",
                    "/base64" => "<iframe id='cciframe'></iframe><script>var now=base64decode('" + Convert.ToBase64String(Encoding.UTF8.GetBytes("https://media.example.invalid/base64.m3u8")) + "');</script>",
                    "/audio" => "<audio src='https://media.example.invalid/music.flac'></audio>",
                    "/frame" => "<iframe src='https://other.example.invalid/video'></iframe>",
                    "/loop" => "<iframe src='/loop'></iframe>",
                    "/waf" => "<html>Just a moment... challenge-platform</html>",
                    _ => "<script>fetch('/decrypt').then(runPlayer)</script>"
                };
                if (uri.Host == "other.example.invalid") ScopedFrame = !request.Headers.Contains("Cookie") && !request.Headers.Contains("Authorization");
                if (path == "/loop") LoopRequests++;
                var response = new HttpResponseMessage(path == "/waf" ? HttpStatusCode.Forbidden : HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };
                if (path == "/waf") response.Headers.Add("cf-mitigated", "challenge");
                return response;
            }
            if (request.Content is not null && request.Content.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded") fields = Form(await request.Content.ReadAsStringAsync(cancellationToken));
            if (uri.Host == "neptune.qmplaylet.com") return Json(new { data = new { bc = BadDiscovery ? "https://127.0.0.1/" : "https://qm-catalog.example.invalid", ks = "https://qm-player.example.invalid" } });
            if (uri.Host.StartsWith("qm-", StringComparison.Ordinal))
            {
                var signature = fields["sign"];
                fields.Remove("sign");
                if (Digest(string.Concat(fields.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)) + "d3dGiJc651gSQ8w1") != signature) throw new InvalidDataException("Incorrect Qm wire signature");
                SawQmSign = true;
                if (path.EndsWith("/info", StringComparison.Ordinal)) return Json(new { data = new { title = "喵喵测试", intro = "剧情", play_list = new[] { new { sort = 1, video_url = "https://media.example.invalid/qm.m3u8" } } } });
                if (path.EndsWith("/search", StringComparison.Ordinal)) return Json(new { data = new { list = new[] { new { id = "qm", title = fields["wd"], image_link = "", total_num = 2 } } } });
                return Json(new { data = new { tag_items = new[] { new { tag_id = "1", tag_name = "都市" } }, list = new[] { new { playlet_id = "qm", title = "喵喵测试", image_link = "", total_episode_num = 2 } } } });
            }
            if (uri.Host == "dataexbbff.github.io") return Json(new { api = "https://yf-api.example.invalid" });
            if (uri.Host == "yf-api.example.invalid")
            {
                if (fields.GetValueOrDefault("ids")?.Contains('%') == true || fields.GetValueOrDefault("mediaId")?.Contains('%') == true)
                    throw new InvalidDataException("Yifan fields must be encoded once, not twice");
                if (path.EndsWith("GetTitleGetData", StringComparison.Ordinal))
                {
                    if (request.Headers.Contains("x-sign") || request.Headers.GetValues("bundleid").Single() != "com.cqcsy.ifvod") throw new InvalidDataException("Yifan search must use its mobile RSA protocol, not the signed TV protocol");
                    using var key = RSA.Create(); key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(request.Headers.GetValues("x-pub").Single()), out _);
                    if (key.KeySize != 2048) throw new InvalidDataException("Yifan search public-key size mismatch");
                    return Json(new { data = new { list = new[] { new { mediaId = "yf", title = "壹帆搜索", coverImgUrl = "" } } } });
                }
                if (request.Headers.TryGetValues("x-sign", out var signs) && request.Headers.TryGetValues("x-timestamp", out var times))
                {
                    var canonical = string.Join("&", fields.Select(p => p.Key + "=" + p.Value));
                    if (Digest(canonical + times.Single() + "57688*1-331@") != signs.Single()) throw new InvalidDataException("Incorrect Yifan signature");
                    SawYifanSign = true;
                }
                if (path.EndsWith("GetFilterTagsData", StringComparison.Ordinal)) return Json(new { data = new { list = new[] { new { name = "全部版块", list = new[] { new { classifyId = "2", classifyName = "电视剧" } } } } } });
                if (path.EndsWith("GetNavigationPage", StringComparison.Ordinal)) return Json(new { data = new { list = new[] { new { rows = new[] { new { mediaId = "yf", title = "壹帆测试", coverImgUrl = "" } } } } } });
                if (path.EndsWith("VideoDetails", StringComparison.Ordinal)) return Json(new { data = new { title = "壹帆测试", description = "剧情", episodes = new[] { new { title = "第1集", id = "ep" } } } });
                if (path.EndsWith("getplayData", StringComparison.Ordinal)) return Json(new { data = new { list = new[] { new { resolutionDes = "1080P", mediaUrl = "https://media.example.invalid/1080.m3u8" }, new { resolutionDes = "720P", mediaUrl = "https://media.example.invalid/720.m3u8" } } } });
                return Json(new { data = new { list = new[] { new { mediaId = "yf", title = "壹帆测试", coverImgUrl = "" } } } });
            }
            if (uri.Host.Contains("magicetech", StringComparison.Ordinal))
            {
                if (request.Content?.Headers.ContentType?.MediaType != "application/json") throw new InvalidDataException("Aigua requires a JSON request body");
                fields = JsonSerializer.Deserialize<Dictionary<string, string>>(await request.Content.ReadAsStringAsync(cancellationToken))!;
                var signature = fields["sign"]; fields.Remove("sign");
                var canonical = string.Join("&", fields.Where(p => p.Value.Length > 0).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));
                if (Digest("jI7POOBbmiUZ0lmi" + canonical + "D9ShYdN51ksWptpkTu11yenAJu7Zu3cR").ToUpperInvariant() != signature) throw new InvalidDataException("Incorrect Aigua signature");
                SawAiguaSign = true;
                if (path.EndsWith("auth-login", StringComparison.Ordinal)) { GuestLogins++; GuestDevices.Add(fields["udid"]); return Json(new { data = new { user_token = "guest-" + fields["udid"], authcode = "auth-" + fields["udid"] } }); }
                if (fields["token"] != "guest-" + fields["udid"]) throw new InvalidDataException("Guest session crossed source boundaries");
                if (path.EndsWith("filter-header", StringComparison.Ordinal)) return Json(new { data = new[] { new { channel_id = "1", channel_name = "电影", search_box = Array.Empty<object>() } } });
                var card = new { channel_id = "1", video_id = "ag", video_name = "爱瓜测试", cover = "", flag = "更新" };
                if (path.EndsWith("index-tv", StringComparison.Ordinal)) return Json(new { data = new[] { new { banner = new[] { card } } } });
                if (path.EndsWith("filter-video", StringComparison.Ordinal)) return Json(new { data = new { list = new[] { card } } });
                if (path.EndsWith("watchlog-videoid", StringComparison.Ordinal)) return FailOptionalMetadata ? new(HttpStatusCode.BadGateway) { Content = new StringContent("unavailable") } : Json(new { data = new { detailadvert = new { play_before = new { ad_skip_url = "https://aigua8.com/player" } } } });
                return Json(new { data = new { video_name = "爱瓜测试", chapters = new[] { new { title = "第1集", sourcelist = new[] { new { source_name = "主线", source_url = "https://media.example.invalid/ag.mp4" }, new { source_name = "超清", source_url = "https://media.example.invalid/ag-hd.mp4" } } } } } });
            }
            if (uri.Host == "m.aigua8.com") return Json(new { data = new { list = new[] { new { channel_id = "1", video_id = "ag", video_name = "爱瓜搜索", cover = "" } } } });
            if (uri.Host == "pullcfg.butueaa.cn") return Json(new[] { "https://feiq-api.example.invalid" }, true);
            if (uri.Host.StartsWith("feiq-", StringComparison.Ordinal))
            {
                if (path.EndsWith("domain", StringComparison.Ordinal)) return Json(new { data = new { openim_zb_api_list = new[] { "https://feiq-player.example.invalid" } } }, true);
                var cipher = fields["data"];
                using var aes = Aes.Create(); aes.Key = Encoding.ASCII.GetBytes("zNuZTzWqOliEgJAL");
                using var body = JsonDocument.Parse(aes.DecryptCbc(Convert.FromBase64String(cipher), aes.Key, PaddingMode.PKCS7));
                SawFeiqCipher = body.RootElement.ValueKind == JsonValueKind.Object;
                var match = new { sport_id = "1", match_id = "event", id = "event", home_name = "甲队", away_name = "乙队", match_status = 2 };
                if (path.EndsWith("schedule", StringComparison.Ordinal))
                {
                    var next = new[] { "later1", "later2" }.Select(value => new
                    {
                        sport_id = "1", match_id = value, id = value, home_name = "乙队", away_name = "甲队", match_status = 1
                    }).ToArray();
                    return Json(new { data = new { list = new[] { new { tab = "notStarted", list = next }, new { tab = "matching", list = new[] { match } } } } });
                }
                if (path.EndsWith("getlist", StringComparison.Ordinal)) return Json(new { data = new { matches = new[] { new { list = new[] { match } } } } }, true);
                if (path.EndsWith("matchs_live", StringComparison.Ordinal)) return Json(new { data = new[] { new { chatroom_id = "888888888", user_nickname = "原声" } } }, true);
                if (path.EndsWith("room", StringComparison.Ordinal)) return Json(new { data = new { play_flow = new[] { new { login_status = RequireFeiqLogin ? 1 : 0, code_id = "HD" } } } }, true);
                return Json(new { data = new { play_url = FeiqRtmp ? "rtmp://live.example.invalid/stream" : "https://media.example.invalid/live.m3u8" } }, true);
            }
            if (uri.Host == "mbd.baidu.com")
            {
                using var packet = JsonDocument.Parse(fields["data"]);
                if (path.EndsWith("/search", StringComparison.Ordinal))
                {
                    if (packet.RootElement.GetProperty("query").GetString() != "测试 & ?") throw new InvalidDataException("Baidu search query was not preserved");
                    var result = Json(new { data = new { itemList = new object[] { new { collId = "bd", title = "拜拜搜索" },
                        new { nid = "sv_18446744073709551612", title = "新格式" }, new { nid = "sv_bd", title = "重复" } } } });
                    result.Headers.TryAddWithoutValidation("Set-Cookie", "BAIDUCUID=fixture; Path=/searchbox; Secure");
                    return result;
                }
                var data = packet.RootElement.GetProperty("data");
                if (path.EndsWith("/sn", StringComparison.Ordinal)) return Json(new { data = new { itemlist = new { items = new[] { new { layout = "dramaTab", data = new { themes = new[] { new { kind = "综合", types = new[] { new { name = "都市" } } } } } } } }, cards = new[] { new { collection_id = "sv_bd", title = "拜拜测试", img = "" } } } });
                if (path == "/searchbox")
                {
                    var page = data.GetProperty("pn").GetInt32(); BaiduPages.Add(page);
                    if (!request.Headers.TryGetValues("Cookie", out var cookies) || cookies.Single() != "BAIDUCUID=fixture")
                        return Json(new { errno = -1, data = new { } });
                    var items = Enumerable.Range(page + 1, Math.Min(10, 21 - page)).Select(n => new { data = new {
                        title = "第" + n + "集", playUrl = n == 21 ? "https://media.example.invalid/bd-21.mp4" : "",
                        prefetch = new { videoPrefetch = new { prefetchInfo = new[] { new { url = n == 21 ? "http://127.0.0.1/no.mp4" : "https://media.example.invalid/bd-" + n + ".mp4" } } } }
                    } });
                    return Json(new { data = new Dictionary<string, object> { ["451"] = new {
                        collNum = 21, resourceTitle = "拜拜详情", cover = "https://media.example.invalid/cover.jpg",
                        nextPn = data.GetProperty("coll_id").GetString() == "repeated" ? 0 : page + 10, items
                    } } });
                }
                var category = data.GetProperty("themes")[0].GetProperty("names")[0].GetString();
                if (data.GetProperty("version").GetString() != Digest(data.GetProperty("timestamp").GetRawText() + "v2")) throw new InvalidDataException("Baidu rejects unsigned version fields");
                BaiduCursor = data.GetProperty("cursor").GetString()!;
                return Json(new { data = new { freshCursor = "cursor-" + category, items = new[] { new { collId = "bd", title = "拜拜测试" } } } });
            }
            throw new InvalidDataException("Unexpected protocol fixture request: " + uri.Host + path);
        }
    }
}
