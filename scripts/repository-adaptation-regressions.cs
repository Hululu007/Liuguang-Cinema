using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

internal static class RepositoryAdaptationRegressions
{

    private sealed class SubscriptionFixture : HttpMessageHandler
    {
        internal readonly System.Collections.Concurrent.ConcurrentBag<string> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (path == "/entry")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) {
                    Headers = { Location = new Uri("/folder/index",UriKind.Relative) } });
            string body = path switch
            {
                "/folder/index" => "<br />\n<b>Warning</b>: test<br />\r\n" +
                    """{"storeHouse":[{"sourceName":"主","sourceUrl":"a"},{"sourceName":"备用","sourceUrl":"b"},{"sourceUrl":"clan://localhost/a"}]}""",
                "/folder/a" => """{"urls":[{"url":"/a/1","name":"甲"},{"url":"/a/2","name":"乙"}]}""",
                "/folder/b" => """{"urls":[{"url":"/b/2","name":"乙"},{"url":"/b/1","name":"甲"}]}""",
                "/a/1" => throw new HttpRequestException("Fixture offline"),
                "/a/2" or "/b/1" => """{"sites":[{"key":"v","type":1,"api":"./vod"}],"urls":["/entry"]}""",
                _ => throw new InvalidOperationException("Unexpected fixture path " + path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body) });
        }
    }

    private static async Task CheckSubscriptionsAsync(DatabaseService database,Action<bool,string> check)
    {
        const string rows = """
        [{"name":"电影","api":"../api.php/provide/vod","type":"0"},
         {"name":"频道","api":"//tv.example.invalid/live.txt","type":10},
         {"name":"重复","api":"https://tv.example.invalid/live.txt","type":10},
         {"name":"视频","api":"./vod.txt","type":100,"instance":"secret"},
         {"name":"新版","api":"./vod.txt","type":101,"env":"secret","codeID":"secret"},
         {"name":"荐","api":"rec.txt","type":200},
         {"name":"网盘","api":"drive.txt","type":300,"env":["secret"]},
         {"name":"弹幕","api":"danmu.txt","type":400,"remark":"secret"},
         {"name":"停用","api":"gone.txt","deprecated":1,"type":101},
         {"name":"无效","api":"file:///private/x","type":10},
         {"name":"无效","api":"https://u:p@example.invalid/j","type":100},
         {"name":"未知","api":"./other","type":600}]
        """;
        const string origin = "https://list.example.invalid";
        foreach (var source in new[] { rows, "{\"data\":" + rows + "}", "{\"data\":{\"sites\":" + rows + "}}",
            "abcdefgh**" + Convert.ToBase64String(Encoding.UTF8.GetBytes(rows)) })
        {
            var doc = SourceConfigService.Parse(SourceConfigService.DecodeConfig(Encoding.UTF8.GetBytes(source)));
            SourceConfigService.NormalizeLinks(doc,new Uri(origin + "/a/index"));
            var saved = JsonSerializer.Serialize(doc,JsonUtil.Options);
            var restored = JsonSerializer.Deserialize<ConfigDocument>(saved,JsonUtil.Options)!;
            check(restored.Sites is [{ Type: 1, Api: "https://list.example.invalid/api.php/provide/vod" }] &&
                  restored.Lives is [{ Url:"https://tv.example.invalid/live.txt" }] &&
                  restored.UzExtensions?.Count == 5 && restored.UzExtensions[0].Api == origin + "/a/vod.txt" &&
                  !saved.Contains("secret") && restored.Urls.Count == 0,
                "UZ data roles remain separate from non-executing host module descriptions after reload");
        }
        var mixed = SourceConfigService.Parse("""[{"key":"s","type":0,"api":"./vod.xml"},"a",{"sourceUrl":"b","sourceName":"乙"},{"地址":"c","名称":"丙"}]""");
        check(mixed.Sites.Single().Type == 0 && mixed.Urls.Select(x => x.Url).SequenceEqual(["a","b","c"]),
            "Bare TVBox arrays preserve native types and child aliases");
        const string label = "{\"sites\":[{\"key\":\"v\",\"name\":\"上\n下\t一\",\"type\":1,\"api\":\"./vod\"}],\"lives\":[[],[{},\"./list.m3u\"]]}";
        var multiline = SourceConfigService.Parse(label);
        check(multiline.Sites.Single().Name == "上\n下\t一" && multiline.Lives.Single().Url == "./list.m3u",
            "Literal line breaks inside strings survive normalization while empty live rows do not count");
        foreach (var html in new[] { "<html>" + label + "</html>", "<script>" + label + "</script>",
            "<b>Warning</b>: gateway\n" + label + "<p>end</p>" })
        {
            try { SourceConfigService.DecodeConfig(Encoding.UTF8.GetBytes(html)); check(false,"Embedded web page rejected"); }
            catch (InvalidDataException) { check(true,"Embedded web page rejected"); }
        }
        using var fixture = new SubscriptionFixture();
        using var http = new SourceHttpClient(fixture);
        using var service = new SourceConfigService(http,database);
        await service.ImportAsync(origin + "/entry");
        var items = (await service.GetImportsAsync()).Where(e => e.GroupUrl == origin + "/entry").ToArray();
        check(items.Length == 2 && items[0].Url == origin + "/a/1" && items[1].Url == origin + "/a/2" &&
              items[0].ResolvedUrl == origin + "/b/1" && items[0].Document.Sites.Single().Api == origin + "/b/vod" &&
              items[1].BackupUrl == origin + "/b/2" && !fixture.Requests.Contains("/b/2") && fixture.Requests.Count == 7,
            "Multi-warehouse import resolves relative links after redirect, keeps primary identity and avoids a spurious mirror fetch");
        foreach (var entry in items) await service.RemoveImportAsync(entry.Url);
    }

    private sealed class SeedChallengeFixture : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Count);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request,
                Content = new StringContent("<title>Just a moment...</title><div id='challenge-platform'></div>") };
            response.Headers.TryAddWithoutValidation("cf-mitigated", "challenge");
            return Task.FromResult(response);
        }
    }

    private static async Task CheckSeedCatalogAsync(CloudDriveService cloud, Action<bool, string> check)
    {
        using var challenge = new SeedChallengeFixture();
        using var http = new SourceHttpClient(challenge);
        var visits = new List<Uri>();
        bool expired = false;
        Task<string?> Render(Uri page, string selector, TimeSpan timeout, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            visits.Add(page);
            return Task.FromResult<string?>(expired ? "<title>Just a moment...</title><div id='challenge-stage'></div>" :
                """
                <title>SeedHub</title>
                <a href="/movies/101/"><img alt="海报" data-src="/img/101.webp"></a>
                <a href="/movies/101/"># 影片甲</a><a href="/movies/7/">影片乙</a>
                <a href="/categories/1/movies/">分类</a><a href="https://other.example/movies/2/">外站</a>
                <a href="/movies/77/spoof">无关链接</a>
                """);
        }
        var provider = new SeedhubVodProvider(http, cloud, Render);
        var site = new SourceSite
        {
            Key = "seed-qa", Name = "Seed", Type = 3, Api = "csp_SeedhubGuard",
            Ext = JsonSerializer.SerializeToElement(new { site = new[] { "https://seeduck.cc/", "https://sidhub.cc/" } })
        };
        SiteVerificationRequiredException? required = null;
        try { await provider.GetHomeAsync(site); }
        catch (SiteVerificationRequiredException ex) { required = ex; }
        Uri origin = new("https://sidhub.cc/");
        string[] links = ["/movies/101/", "/movies/7/"];
        check(required?.Kind == SiteVerificationKind.SeedCatalog && required.TargetUri.Host == "seeduck.cc" &&
            visits.Count == 0 && !provider.ConfirmBrowserCatalog(origin, new Uri("https://sidhub.cc.example.org/"), links)
            && !provider.ConfirmBrowserCatalog(origin, new Uri("https://sidhub.cc:9000/"), links)
            && !provider.ConfirmBrowserCatalog(origin, new Uri("http://sidhub.cc/"), links)
            && !provider.ConfirmBrowserCatalog(origin, origin, [links[0], links[0]]) &&
            provider.ConfirmBrowserCatalog(origin, origin, links), "Seed catalog requires distinct films and a verified HTTPS origin");
        var before = challenge.Count;
        var home = await provider.GetHomeAsync(site);
        var search = await provider.SearchAsync(site, "月 光", 2);
        await provider.GetCategoryAsync(site, "2", 3);
        check(before == challenge.Count && visits.Count == 3 && visits.All(u => u.Host == "sidhub.cc") &&
            visits[1].PathAndQuery == "/s/%E6%9C%88%20%E5%85%89/?page=2" && visits[2].PathAndQuery == "/categories/2/movies/?page=3" &&
            home.List.Count == 2 && home.List[0].Name == "影片甲" && home.List[0].Picture == "https://sidhub.cc/img/101.webp" &&
            search.List.Count == 2, "Seed catalog prefers the verified mirror and merges split poster and title links");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        check(await ThrowsAsync<OperationCanceledException>(() => provider.GetHomeAsync(site, canceled.Token)) &&
            await ThrowsAsync<InvalidDataException>(() => provider.GetDetailAsync(site, "//other.example/movies/7/")) &&
            visits.Count == 3, "Seed browser navigation respects cancellation and rejects unrelated detail URLs");
        expired = true;
        check(await ThrowsAsync<SiteVerificationRequiredException>(() => provider.GetHomeAsync(site)) &&
            await ThrowsAsync<SiteVerificationRequiredException>(() => provider.GetHomeAsync(site)) &&
            visits.Count == 4 && challenge.Count > before,
            "A new browser challenge invalidates only the affected visit and stays a verification request");
    }


    internal static async Task RunAsync(string directory, Action<bool, string> check)
    {
        await SiteLinkRegressions.RunAsync(check);
        CheckAnimeTransport(check);
        await CheckRepeatedInsertAsync(check);
        using (var abandoned = new ProgressiveSegmentBuffer())
        {
            var failure = new IOException("abandoned look-ahead");
            abandoned.Fail(failure);
            check(!await abandoned.Ready && ReferenceEquals(abandoned.Error, failure),
                "An unclaimed failed prefetch reports its error without leaving a faulted readiness task");
            try
            {
                await abandoned.ReadAsync(0, new byte[4], CancellationToken.None);
                check(false, "Failed buffers cannot present a false EOF");
            }
            catch (IOException ex) { check(ReferenceEquals(failure, ex), "A reader receives the original prefetch error"); }
        }
        await AmnsNativeRegressions.RunAsync(check);
        await CheckCatalogExtensionsAsync(check);
        using (var services = new TV.Services.AppServices())
            check(services.NativeVod is not null && services.Vod is not null && services.Playback is not null,
                "Actual provider graph initializes without requiring a WinUI dispatcher for HTTP and Java adapters");
        var wrappedHls = "http://127.0.0.1:9997/m3u8?url=" + Uri.EscapeDataString("https://media.example.invalid/index.m3u8?token=a%2Bb");
        check(AndroidHostMedia.TryGetHlsTarget(wrappedHls, out var hlsTarget) && hlsTarget.AbsoluteUri == "https://media.example.invalid/index.m3u8?token=a%2Bb",
            "The Android host HLS wrapper preserves the complete escaped upstream address");
        const string hostPrefix = "http://127.0.0.1:9997/m3u8?url=";
        const string signedMedia = "https://media.example.invalid/part%2Findex.m3u8?signature=a+b%2Fc%3D";
        const string nestedMedia = signedMedia + "&expires=2576505600";
        var encodedMedia = Convert.ToBase64String(Encoding.UTF8.GetBytes(nestedMedia));
        check(AndroidHostMedia.TryGetHlsTarget(hostPrefix + signedMedia, out var rawMedia) && rawMedia.AbsoluteUri == signedMedia &&
              AndroidHostMedia.TryGetHlsTarget(hostPrefix + Uri.EscapeDataString(nestedMedia), out var escapedMedia) && escapedMedia.AbsoluteUri == nestedMedia &&
              AndroidHostMedia.TryGetHlsTarget(hostPrefix + encodedMedia, out var binaryMedia) && binaryMedia.AbsoluteUri == nestedMedia &&
              AndroidHostMedia.TryGetHlsTarget(hostPrefix + encodedMedia.TrimEnd('=').Replace('+','-').Replace('/','_'), out var urlMedia) && urlMedia.AbsoluteUri == nestedMedia,
            "HLS unwrapping decodes the outer layer once and preserves signed paths, literal plus and nested query fields");
        check(new[] { "http://192.168.2.1/index.m3u8", "http://169.254.169.254/video", "http://[::ffff:10.0.0.2]/index.m3u8",
                "http://player.lan./movie", "https://media.example.invalid/playlist#part", "https://media.example.invalid/a b",
                "https://media.example.invalid/\\host", "https://media.example.invalid/" + new string('x', 16384) }
            .All(inner => !AndroidHostMedia.TryGetHlsTarget(hostPrefix + Uri.EscapeDataString(inner), out _)) &&
              !AndroidHostMedia.TryGetHlsTarget(hostPrefix.Replace("/m3u8", "/a/../m3u8") + signedMedia, out _) &&
              !AndroidHostMedia.TryGetHlsTarget(hostPrefix + Uri.EscapeDataString(hostPrefix + signedMedia), out _),
            "HLS envelopes reject non-public hosts, hidden paths, fragments, nested wrappers and oversized targets");
        check(!AndroidHostMedia.TryGetHlsTarget(wrappedHls.Replace("9997", "9998"), out _) &&
              !AndroidHostMedia.TryGetHlsTarget(wrappedHls.Replace("/m3u8?", "/proxy?"), out _) &&
              !AndroidHostMedia.TryGetHlsTarget(wrappedHls + "&decrypt=custom", out _),
            "Spider-owned proxies and unknown transformations are not unwrapped heuristically");
        check(!AndroidHostMedia.TryGetHlsTarget("http://127.0.0.1:9997/m3u8?url=file:///private", out _) &&
              !AndroidHostMedia.TryGetHlsTarget("http://127.0.0.1:9997/m3u8?url=http://127.0.0.1/private", out _) &&
              !AndroidHostMedia.TryGetHlsTarget("http://127.0.0.1:9997/m3u8?url=https://user:secret@example.invalid/private", out _),
            "Android HLS wrappers cannot grant local-file access, nested loopback access or embedded credentials");
        check(TV.Services.Updates.AppUpdateService.ShouldOfferRelease(new Version(2, 1, 8), true, new Version(2, 1, 8)) &&
            !TV.Services.Updates.AppUpdateService.ShouldOfferRelease(new Version(2, 1, 8), false, new Version(2, 1, 8)) &&
            !TV.Services.Updates.AppUpdateService.ShouldOfferRelease(new Version(2, 1, 8), true, new Version(2, 1, 7)),
            "Beta can upgrade to the same numeric final version without reinstall or downgrade loops");
        var fullTopics = SpiderVodClient.PostProcess(new SourceSite { Type = 3, Api = "csp_AppYQK" },
            new CmsResponse { Page = 1, PageCount = 2, Total = 2, List = [new VodItem { Id = "1" }, new VodItem { Id = "2" }] },
            normalizePagination: true, action: "category");
        var pagedTopics = SpiderVodClient.PostProcess(new SourceSite { Type = 3, Api = "csp_AppYQK" },
            new CmsResponse { Page = 1, PageCount = 3, Total = 6, List = [new VodItem { Id = "1" }, new VodItem { Id = "2" }] },
            normalizePagination: true, action: "category");
        check(fullTopics.PageCount == 1 && fullTopics.List.Count == 2 && pagedTopics.PageCount == 3,
            "AppYQK full-topic responses become a single page without flattening genuinely paged responses");
        using var handler = new AppFixture();
        using var http = new SourceHttpClient(handler);
        var database = new DatabaseService();
        await CheckSubscriptionsAsync(database,check);
        await CheckDiyCmsAsync(database, check);
        var huaziSessions = new SiteSessionStore(database);
        await huaziSessions.SaveAsync(new Uri("https://www.huazidm.com/"), "verified=1", "Verified UA");
        var huaziFixture = new HuaziSearchFixture();
        using (var huaziHttp = new SourceHttpClient(huaziFixture, huaziSessions))
        {
            using var huaziRuntime = new SpiderRuntime(database);
            var huaziClient = new SpiderVodClient(huaziRuntime, huaziHttp);
            var huaziSite = new SourceSite { Key = "huazi", Name = "花子动漫", Type = 3, Api = "csp_AnimeHuazi" };
            SiteVerificationRequiredException? huaziChallenge = null;
            try { await huaziClient.SearchAsync(huaziSite, "鬼灭", 1); }
            catch (SiteVerificationRequiredException ex) { huaziChallenge = ex; }
            var huaziEmpty = await huaziClient.SearchAsync(huaziSite, "鬼灭", 1);
            var huaziValid = await huaziClient.SearchAsync(huaziSite, "鬼灭", 1);
            check(huaziChallenge is { Kind: SiteVerificationKind.BrowserChallenge } && huaziChallenge.TargetUri.Host == "www.huazidm.com" &&
                  huaziEmpty.List.Count == 0 && huaziValid.List.Count == 1 && huaziValid.List[0].Id == "723" &&
                  huaziFixture.RequestCookie == "verified=1" && huaziFixture.RequestUserAgent == "Verified UA" &&
                  huaziFixture.RequestReferer == "https://www.huazidm.com/" && huaziFixture.Query?.Contains("q=%E9%AC%BC%E7%81%AD") == true,
                "Huazi search preserves CAPTCHA state, legitimate empty results, numeric IDs and the verified same-origin session");
        }
        using (var jianpianFixture = new ModernJianpianFixture())
        using (var jianpianHttp = new SourceHttpClient())
        {
            var jianpianClient = new JianpianVodProvider(jianpianHttp);
            foreach (var ext in new[] { JsonSerializer.SerializeToElement(jianpianFixture.Url + "modern/"),
                JsonSerializer.SerializeToElement(new[] { jianpianFixture.Url + "modern/" }) })
            {
                var variant = new SourceSite { Key = "jp", Type = 3, Api = "csp_Jianpian", Ext = ext };
                check(jianpianClient.CanHandle(variant) && (await jianpianClient.GetHomeAsync(variant)).Categories.Count > 0,
                    "Jianpian accepts a top-level string or list as well as an object profile");
            }
            var jianpianSite = new SourceSite { Key = "jianpian-modern", Api = "csp_JianPian", Type = 3,
                Ext = JsonSerializer.SerializeToElement(new { site = new[] { jianpianFixture.Url + "offline/", jianpianFixture.Url + "modern/" } }) };
            var jianpianHome = await jianpianClient.GetHomeAsync(jianpianSite);
            var jianpianPage1 = await jianpianClient.GetCategoryAsync(jianpianSite, "1", 1);
            var jianpianPage2 = await jianpianClient.GetCategoryAsync(jianpianSite, "1", 2);
            var jianpianList = await jianpianClient.GetCategoryAsync(jianpianSite, "3", 1);
            check(jianpianList.List.Count == 15 && jianpianList.PageCount == 2 && jianpianList.Limit == 15 &&
                  jianpianList.List[0].WidePicture == "https://img.cqkgy.com/wide.jpg" && jianpianList.List[0].SiteRating == "7.9" &&
                  jianpianList.List[1].SiteRating == "",
                "Jianpian full 15-card pages keep scrolling and retain landscape artwork without a zero rating");
            var jianpianSearch = await jianpianClient.SearchAsync(jianpianSite, "测试 & ?", 1);
            var jianpianDetail = await jianpianClient.GetDetailAsync(jianpianSite, jianpianSearch.List[0].Id);
            var episode = PlaybackParsing.ParseLines(jianpianDetail).First().Episodes.First().Url;
            var jianpianPlay = await jianpianClient.ResolvePlayAsync(jianpianSite, jianpianDetail.PlayFrom, episode, default);
            check(jianpianHome.Categories.Count == 5 && jianpianHome.List.Single().Name == "首页影片" &&
                  jianpianPage1.List[0].Id != jianpianPage2.List[0].Id && jianpianPage2.PageCount == 2 &&
                  jianpianSearch.List.Single().Id.StartsWith("556545$$$", StringComparison.Ordinal) &&
                  jianpianDetail.PlayFrom == "主线$$$备用线" && jianpianDetail.Actor == "演员甲,演员乙" &&
                  jianpianPlay.Url == "https://media.example.invalid/video.m3u8" && jianpianPlay.Parse == 0 &&
                  jianpianPlay.Jx == 0 && jianpianPlay.Headers.Count == 0 && jianpianFixture.SawModernUserAgent && jianpianFixture.SawEncodedSearch,
                "Jianpian site-list protocol runs home, pagination, search, metadata, lines and playback entirely in C#");
            var shortPage = await jianpianClient.GetCategoryAsync(jianpianSite, "67", 1);
            var shortDetail = await jianpianClient.GetDetailAsync(jianpianSite, shortPage.List.Single().Id);
            check(shortDetail.PlayFrom == "常规线路" && PlaybackParsing.ParseLines(shortDetail).Single().Episodes.Single().Name == "短剧01" &&
                (await jianpianClient.ResolvePlayAsync(jianpianSite, "常规线路", PlaybackParsing.ParseLines(shortDetail).Single().Episodes.Single().Url, default)).Url.EndsWith("short.mp4", StringComparison.Ordinal),
                "C# Jianpian mapping preserves the distinct short-drama category, detail and playlist schema");
        }
        using var config = new SourceConfigService(http, database);
        var zip = Path.Combine(directory, "local-repository.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Write(archive, "nested/config.json", """{"spider":"./jar/1.png;md5;abc","sites":[{"key":"local","name":"本地","type":3,"api":"./scripts/test.js","ext":"./ext/data.json"}],"lives":[{"name":"本地直播","url":"./live/list.m3u"}]}""");
            Write(archive, "nested/jar/1.png", "inert jar fixture");
            Write(archive, "nested/scripts/test.js", "var rule={title:'fixture'};");
            Write(archive, "nested/ext/data.json", "{\"fixture\":true}");
            Write(archive, "nested/live/list.m3u", "#EXTM3U\n#EXTINF:-1,fixture\nhttps://example.invalid/live.m3u8");
            Write(archive, "nested/live/channels.php", "fixture,https://example.invalid/live.m3u8");
        }
        await config.ImportLocalAsync(zip, "本地测试");
        var site = config.Current!.Sites.Single();
        check(new Uri(site.Api).IsFile && File.Exists(new Uri(site.Api).LocalPath) && site.RepositorySpider.Contains(";md5;abc"), "Local ZIP imports nested config, relative JS, JAR checksum suffix and resources");
        check((await http.GetStringAsync(site.Ext.GetString()!)).Contains("fixture"), "Native HTTP pipeline reads imported local resources");
        var channelsPhp = new Uri(new Uri(site.Ext.GetString()!), "../live/channels.php");
        check((await http.GetStringAsync(channelsPhp.AbsoluteUri)) == "fixture,https://example.invalid/live.m3u8",
            "A PHP-suffixed channel list imports and reads as static data");
        var active = config.ActiveRepositoryId;
        await config.LoadAsync(force: true);
        check(config.ActiveRepositoryId == active && config.Current.Sites.Single().RepositoryFingerprint.Length == 64, "Local repositories refresh without network and retain identity and fingerprint");
        using (var reopened = new SourceConfigService(http, database))
        {
            var repositories = await reopened.GetRepositoriesAsync();
            check(repositories.Any(r => r.Id == active), "Imported local repository survives service restart");
        }
        var evil = Path.Combine(directory, "local-traversal.zip");
        using (var archive = ZipFile.Open(evil, ZipArchiveMode.Create)) Write(archive, "../escape.json", "{}");
        check(await ThrowsAsync<InvalidDataException>(() => config.ImportLocalAsync(evil)) && config.ActiveRepositoryId == active,
            "Rejected local ZIP traversal preserves the previous active repository");
        check(await ThrowsAsync<InvalidDataException>(() => http.GetStringAsync(new Uri(Path.Combine(directory, "outside.json")).AbsoluteUri)),
            "Local resource pipeline rejects files outside imported roots");
        var outside = Path.Combine(directory, "outside.json");
        await File.WriteAllTextAsync(outside, "{}");
        check(await ThrowsAsync<ArgumentException>(() => config.ImportAsync(new Uri(outside).AbsoluteUri)), "Online import cannot grant local file access");
        var nestedLive = SourceConfigService.Parse("""{"lives":[[],[{"name":"inline","channels":[{"name":"demo","url":"https://example.invalid/live.m3u8"}]}]]}""");
        check((await new TV.Services.Live.LiveService(http).LoadAsync(nestedLive.Lives)).Single().Name == "demo", "Nested TVBox live configuration preserves inline channels");
        var appended = new byte[] { 0xFF, 0xD8, 0x00, 0xFF, 0xD9 }.Concat(Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sites\":[]}")))).ToArray();
        check(SourceConfigService.DecodeConfig(appended).Contains("sites"), "JPEG EOI-appended Base64 configuration decodes natively");
        check(UniversalAutoHtmlVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Duopan", Ext = JsonSerializer.SerializeToElement(new { site_urls = new[] { "https://example.invalid/" } }) }),
            "Generic address discovery recognizes Android site_urls arrays");
        var firstFingerprint = RepoPackService.ComputeRepositoryFingerprint(config.Current);
        var childImport = new ImportedRepository("https://child.example.invalid/one", "子仓", config.Current,
            "https://group.example.invalid/all", "https://unused.example.invalid/no")
        { ResolvedUrl = "https://mirror.example.invalid/current" };
        static RepoPackManifestEntry Scoped(string host) => new() { MatchHosts = [host] };
        check(!RepoPackService.HasCorrespondingRepository(Scoped("child.example.invalid"), []) &&
            !RepoPackService.HasCorrespondingRepository(Scoped("unused.example.invalid"), [childImport]) &&
            !RepoPackService.HasCorrespondingRepository(Scoped("other.example.invalid"), [childImport]),
            "Missing repository reminder covers an empty profile, an unrelated warehouse and an unused backup");
        check(RepoPackService.HasCorrespondingRepository(Scoped("child.example.invalid"), [childImport]) &&
            RepoPackService.HasCorrespondingRepository(Scoped("group.example.invalid"), [childImport]) &&
            RepoPackService.HasCorrespondingRepository(Scoped("mirror.example.invalid"), [childImport]) &&
            RepoPackService.HasCorrespondingRepository(new() { RepositoryFingerprints = [firstFingerprint] }, [childImport]) &&
            RepoPackService.HasCorrespondingRepository(new(), []),
            "Grouped child URL, parent, used mirror, local fingerprint and generic extensions do not trigger a false warning");
        check(RepoPackService.MatchManifestEntries(new RepoPackManifest { Packs = [new() { Id = "a", RepositoryFingerprints = [firstFingerprint] }, new() { Id = "b", RepositoryFingerprints = [firstFingerprint] }] }, config.ActiveUrl, config.Current).Count == 2,
            "Local repository fingerprints match every applicable package");
        await config.ImportAsync("https://original.example.invalid/repository", "测试镜像仓库");
        var warehouseIdentity = config.Current!.Sites[0].RepositoryFingerprint;
        var warehouseSignature = RepoPackService.ComputeRepositorySignature(config.Current);
        await config.SetBackupUrlAsync(config.ActiveUrl, "https://brand-new-mirror.example.invalid/repository");
        handler.PrimaryUnavailable = true;
        await config.LoadAsync(force: true);
        check(config.Current!.Sites.Count == 4 && config.Current.Sites.All(s => s.RepositoryFingerprint == warehouseIdentity) && config.LastRefreshNotice is not null,
            "A changing backup URL and updated site list retain the original warehouse adaptation identity");
        check(RepoPackService.HasCorrespondingRepository(new() { RepositoryFingerprints = [warehouseIdentity] }, await config.GetImportsAsync()),
            "Package reminder recognizes the original identity on a refreshed mirror");
        using (var restartedMirror = new SourceConfigService(http, database))
        {
            var warehouses = await restartedMirror.GetRepositoriesAsync();
            check(warehouses.Single(r => r.Name == "测试镜像仓库").Document.Sites[0].RepositoryFingerprint == warehouseIdentity,
                "Warehouse adaptation identity persists across restart after backup refresh");
        }
        check(RepoPackService.MatchManifestEntries(new RepoPackManifest { Packs = [new() { Id = "warehouse", RepositorySignature = warehouseSignature.ToList() }] },
            "https://another-new-domain.example.invalid/anything", config.Current).Count == 1,
            "Content signatures recognize the same warehouse at a previously unknown URL despite small catalog changes");
        check(!RepoPackService.MatchesRepositorySignature(warehouseSignature.ToArray(), new[] { "unrelated\tcsp_AppQi", "other\tcsp_AppGet", "third\tcsp_Douban" }),
            "Shared generic protocols alone do not identify an unrelated warehouse");
        var oldMirrorSite = config.FindSite("mirror-a")!;
        var oldCache = SourceConfigService.HomeCatalogKey(oldMirrorSite);
        var mirrorId = config.ActiveRepositoryId;
        var changed = 0;
        config.Changed += (_, _) => changed++;
        handler.Revised = true;
        await config.LoadAsync(true);
        var newMirrorSite = config.FindSite("mirror-a")!;
        check(changed == 1 && config.Current.Sites.Select(x => x.Key).SequenceEqual(["mirror-a", "new-e"]) &&
            newMirrorSite is { Name: "新名字", Api: "csp_TestNew", Searchable: 0, QuickSearch: 0 } &&
            newMirrorSite.Categories.Single() == "新分类" && newMirrorSite.Header.GetProperty("test").GetString() == "revision" &&
            newMirrorSite.RepositoryFingerprint == warehouseIdentity && config.FindSite("mirror-d") == null &&
            oldCache != SourceConfigService.HomeCatalogKey(newMirrorSite),
            "Upstream revision atomically adopts names, API, flags, categories, headers, additions and removals with isolated home cache");
        var currentCache = SourceConfigService.HomeCatalogKey(newMirrorSite);
        await config.LoadAsync(true);
        check(ReferenceEquals(newMirrorSite, config.FindSite("mirror-a")) &&
            database.TryGetCachedSetting(SourceConfigService.RefreshSetting(mirrorId)) != null &&
            database.TryGetCachedSetting(SourceConfigService.RefreshSetting(active)) != null,
            "Identical refresh keeps site identity and independent refresh clocks for both repositories");
        using (var restarted = new SourceConfigService(http, database))
        {
            var persisted = (await restarted.GetRepositoriesAsync()).Single(s => s.Id == mirrorId).Document.Sites[0];
            check(persisted.Api == "csp_TestNew" && currentCache == SourceConfigService.HomeCatalogKey(persisted) &&
                persisted.RepositoryUrl == "https://original.example.invalid/repository" &&
                (await restarted.GetImportsAsync()).Single(r => SourceConfigService.ComputeRepositoryId(r.Url) == mirrorId)
                    .ResolvedUrl?.StartsWith("https://brand-new-mirror.example.invalid/", StringComparison.Ordinal) == true,
                "Restart retains subscription identity and separately remembers the effective mirror");
        }
        handler.PauseNext = true;
        var previousRequest = config.LoadAsync(true);
        await handler.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            handler.Revised = false;
            handler.PrimaryUnavailable = false;
            await config.ImportAsync("https://original.example.invalid/repository", "重新导入");
        }
        finally { handler.Resume.TrySetResult(); }
        await previousRequest.WaitAsync(TimeSpan.FromSeconds(5));
        check(config.FindSite("mirror-a")?.Api == "csp_TestA" && config.FindSite("new-e") == null,
            "An older in-flight refresh cannot overwrite a newer import of the same repository");
        var fallback = new RepoPackSiteRule { Key = "test", Api = "csp_AppQi", Kind = "info", Message = "旧版" };
        var extended = new RepoPackSiteRule { Key = "test", Api = "csp_AppQi", Kind = "alias", AliasApi = "csp_AppQi", Requires = ["android-app-v1"] };
        var definition = new RepoPackDefinition { Sites = [fallback], Extensions = new() { Sites = [extended] } };
        check(RepoPackService.EffectiveRules(definition).Single() == extended, "Supported extension replaces exactly its legacy fallback");
        extended.Requires = ["future-unsupported-capability"];
        check(RepoPackService.EffectiveRules(definition).Single() == fallback, "Unknown extension capability keeps its legacy fallback");
        extended.Requires = ["android-app-v1"]; definition.Extensions.SchemaVersion = 999;
        check(RepoPackService.EffectiveRules(definition).Single() == fallback, "Unknown extension schema keeps legacy rules");
        using var legacyJson = JsonDocument.Parse(JsonSerializer.Serialize(definition));
        check(legacyJson.RootElement.GetProperty("sites")[0].GetProperty("kind").GetString() == "info", "Serialized package keeps a legacy-readable sites array");

        using (var cmsHandler = new CmsFallbackFixture())
        using (var cmsHttp = new SourceHttpClient(cmsHandler))
        {
            var cmsFallback = new AndroidCompatCmsFallback(cmsHttp);
            var cmsSite = new SourceSite { Api = "csp_GuardFixture", Type = 3,
                Ext = JsonSerializer.SerializeToElement("https://cms.example.invalid/?token=local&ac=obsolete"),
                Header = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["Cookie"] = "fixture=local", ["X-Session"] = "local" }) };
            var cmsHome = await cmsFallback.TryFetchAsync(cmsSite, "home", new Dictionary<string, object?>(), CancellationToken.None);
            check(cmsHome?.List.Single().Id == "cms-fixture" && cmsHandler.SawHomeQuery,
                "Android CMS fallback sends a real query string and preserves source query credentials");
            check(cmsHandler.SawSiteHeaders && !cmsHandler.LeakedHeaders,
                "Android CMS fallback uses source headers and strips credentials on cross-origin redirects");
            var emptySearch = await cmsFallback.TryFetchAsync(cmsSite, "search", new Dictionary<string, object?> { ["keyword"] = "无匹配", ["pg"] = 2 }, CancellationToken.None);
            check(emptySearch is { List.Count: 0 } && cmsHandler.SawSearchQuery, "A valid CMS empty search result remains empty instead of becoming a native-library failure");
            cmsHandler.TimeoutFirst = true;
            check((await cmsFallback.TryFetchAsync(cmsSite, "home", new Dictionary<string, object?>(), CancellationToken.None))?.List.Count == 1,
                "An individual CMS probe timeout still allows the next candidate endpoint");
            cmsHandler.TimeoutFirst = false;
            var beforeDirect = cmsHandler.Requests;
            cmsSite.Ext = JsonSerializer.SerializeToElement("https://cms.example.invalid/provide/vod/?token=local&ac=obsolete");
            check((await cmsFallback.TryFetchAsync(cmsSite, "home", new Dictionary<string, object?>(), CancellationToken.None))?.List.Count == 1 && cmsHandler.Requests == beforeDirect + 1,
                "An explicitly configured CMS endpoint is used directly rather than nesting another API path");
            cmsHandler.AlwaysError = true;
            check(await cmsFallback.TryFetchAsync(cmsSite, "home", new Dictionary<string, object?>(), CancellationToken.None) is null,
                "HTTP-success denial JSON and non-CMS objects cannot masquerade as a working fallback");
        }

        var provider = new AndroidAppVodProvider(http);
        foreach (var api in new[] { "csp_AppGet", "csp_AppQi" })
        {
            var app = new SourceSite { Key = "test", Name = "测试", Type = 3, Api = api,
                Ext = JsonSerializer.SerializeToElement(new { url = "https://app.example.invalid", dataKey = AppFixture.Key, dataIv = AppFixture.Key, init = "initV122" }) };
            check(provider.CanHandle(app), api + " recognizes object ext crypto parameters");
            var home = await provider.GetHomeAsync(app);
            check(home.Categories.Count == 1 && home.List.Single().Id == "v1", api + " decrypts category and recommendation data");
            check((await provider.SearchAsync(app, "汉字 & ?", 2)).List.Single().Name == "测试片", api + " sends JSON search and decrypts results");
            var detail = await provider.GetDetailAsync(app, "v1");
            check(detail.PlayFrom == "主线" && detail.PlayUrl.Contains("lgapp:"), api + " preserves encrypted-protocol episodes and line names");
            var episode = detail.PlayUrl.Split('$', 2)[1];
            check((await provider.ResolvePlayAsync(app, "主线", episode, CancellationToken.None)).Url == "https://media.example.invalid/test.m3u8", api + " resolves a returned episode to playable media");
            using var nativeRuntime = new SpiderRuntime(database);
            using var nativeRouter = new VodClientRouter(new CmsClient(http), new SpiderVodClient(nativeRuntime, http), new NativeVodProviderRouter([provider]));
            check((await nativeRouter.ResolvePlayAsync(app, "主线", episode)).Url == "https://media.example.invalid/test.m3u8",
                api + " resolves encrypted episodes through the production C# playback route without Java");
        }
        using (var unusedRuntime = new SpiderRuntime(database))
        using (var nativeOnly = new VodClientRouter(new CmsClient(http), new SpiderVodClient(unusedRuntime, http), new NativeVodProviderRouter([])))
        {
            var external = new SourceSite { Key = "external-play", Type = 3, Api = "csp_UnmappedFixture", Jar = "https://example.invalid/never-download.jar" };
            check((await nativeOnly.ResolvePlayAsync(external, "原线", "https://media.example.invalid/test.m3u8?token=a%2Bb")).Url.EndsWith("token=a%2Bb", StringComparison.Ordinal),
                "Already resolved media uses C# directly even when its catalog came from an Android adapter");
            check(await ThrowsAsync<SiteUnavailableException>(() => nativeOnly.ResolvePlayAsync(external, "原线", "encrypted-episode")) &&
                await ThrowsAsync<SiteUnavailableException>(() => unusedRuntime.SendAsync(external, "play", [])) &&
                await ThrowsAsync<SiteUnavailableException>(() => unusedRuntime.SendAsync(external, "proxy", [])),
                "Unmapped playback and low-level Java play/proxy calls fail before any external bridge can start");
            check(await ThrowsAsync<SiteUnavailableException>(() => nativeOnly.ResolvePlayAsync(external, "原线", "http://127.0.0.1:9978/proxy/media.m3u8")) &&
                await ThrowsAsync<SiteUnavailableException>(() => nativeOnly.ResolvePlayAsync(external, "原线", "https://user:secret@example.invalid/media.mp4")),
                "C# direct playback does not accept external loopback proxies or embedded credentials");
            var wrapper = "http://127.0.0.1:9997/m3u8?url=" + Uri.EscapeDataString("https://media.example.invalid/index.m3u8");
            external.Header = JsonSerializer.SerializeToElement(new Dictionary<string, string> {
                ["User-Agent"] = "TestPlayer", ["Cookie"] = "fixture", ["Authorization"] = "test", ["X-Api-Key"] = "test"
            });
            var unwrapped = await nativeOnly.ResolvePlayAsync(external, "原线", wrapper);
            check(unwrapped.Url == "https://media.example.invalid/index.m3u8" && unwrapped.UseHttpProxy &&
                unwrapped.ReplaceHeaders && unwrapped.Headers.Count == 1 && unwrapped.Headers["User-Agent"] == "TestPlayer",
                "The Android host HLS wrapper maps to its public target without forwarding site or player credentials");
        }
        check(await ThrowsAsync<InvalidDataException>(() => Task.FromResult(AndroidAppVodProvider.Decrypt("invalid", AppFixture.Key, AppFixture.Key))), "AES decoder rejects malformed ciphertext");
        var jsonText = "{\"list\":[{\"vod_id\":\"v1\"}]}";
        check(RepoPackProtocolProvider.Decode(Convert.ToBase64String(Encoding.UTF8.GetBytes(jsonText)), "base64", "", "", "") == jsonText,
            "Declarative protocol decodes Base64 JSON");
        check(RepoPackProtocolProvider.Decode("{\"outer\":{\"list\":[]}}", "json-path", "", "", "outer") == "{\"list\":[]}",
            "Declarative JSON path unwraps nested responses");
        using var dns = new DnsResolverService(database);
        using var cloud = new CloudDriveService(database, dns);
        await CheckSeedCatalogAsync(cloud, check);
        using (var directoryFixture = new CloudCatalogFixture())
        using (var directoryHttp = new SourceHttpClient(directoryFixture))
        using (var directoryProvider = new WoggNativeProvider(directoryHttp, cloud))
        {
            var zh = new ZhinanVodProvider(directoryHttp, cloud);
            var zhSite = new SourceSite { Type = 3, Name = "原盘|4K", Key = "Zhinan", Api = "csp_ZhinanAmns",
                Ext = JsonSerializer.SerializeToElement("Zhinan") };
            check(zh.CanHandle(zhSite) && zh.CanHandle(new SourceSite { Type = 3, Key = "原盘", Name = "原盘 4K",
                Api = "csp_AiNewZhiNan4KGuard" }) && zh.CanHandle(new SourceSite { Type = 3, Key = "指南", Name = "指南 4K",
                Api = "csp_4KZhinan", Ext = JsonSerializer.SerializeToElement(new { site = new[] { "https://4kzn.cc" } }) }) &&
                !zh.CanHandle(new SourceSite { Type = 3, Key = "小丑", Name = "小丑 4K", Api = "csp_4KZhinan",
                    Ext = JsonSerializer.SerializeToElement(new { site = new[] { "https://4kxc.com" } }) }),
                "Zhinan identifies the directory by its explicit API, key and endpoint, not an unrelated namesake");
            var movies = await zh.GetCategoryAsync(zhSite, "dianying", 2);
            var film = await zh.GetDetailAsync(zhSite, movies.List.Single().Id);
            check(movies.PageCount == 3 && movies.List[0] is { Picture: "https://img.hddtool.com/a.jpg", Id: "/book/2.html" }
                && film is { Name: "星夜", Director: "甲", Actor: "乙", Year: "2020", PlayUrl: "" } &&
                film.Content.Contains("湖边", StringComparison.Ordinal) && film.SourceShares.Count == 0,
                "WordPress book cards, paging and metadata ignore offsite IDs and shares in comments");
            var source = new SourceSite { Key = "花卷", Name = "花卷 4K", Api = "csp_AiNewHuaJuanGuard", Type = 3 };
            var other = new SourceSite { Key = source.Key, Name = "自定义", Api = "csp_PanWebShare", Type = 3,
                Ext = JsonSerializer.SerializeToElement(new { site = "https://other.example.invalid" }) };
            var sourceHome = await directoryProvider.GetHomeAsync(source);
            var otherHome = await directoryProvider.GetHomeAsync(other);
            var sourcePage = await directoryProvider.GetCategoryAsync(source, "22", 2);
            var otherPage = await directoryProvider.GetCategoryAsync(other, "1", 1);
            check(sourceHome.Categories.Single().Id == "22" && sourceHome.List.Single().Name == "横幅片名" &&
                sourceHome.List[0].Picture == "https://img.example.invalid/poster.jpg" && sourceHome.List[0].Remarks == "完结",
                "Cloud directory parses anchor cards, navigation and real lazy-load artwork");
            check(sourcePage.PageCount == 9 && otherHome.List.Count == 1 && otherPage.List.Count == 1 &&
                directoryFixture.DashCategory && directoryFixture.SlashCategory,
                "Identical site keys in different repositories never share URI, slash style or page count");
            source.Ext = other.Ext;
            await directoryProvider.GetCategoryAsync(source, "1", 1);
            check(directoryFixture.DashRequests == 2, "Replacing an extension invalidates a learned site style");
            check(WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_WobgAmns", Key = "ddWobg",
                      Name = "多多", Ext = JsonSerializer.SerializeToElement("ddWobg") }) &&
                  !WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_WobgAmns", Key = "ddWobg",
                      Name = "多多", Ext = JsonSerializer.SerializeToElement("other") }) &&
                  !WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = "csp_AiNewWoggGuard", Key = "自定义", Name = "玩偶" }),
                "Guarded cloud aliases require the exact public registry identity");
            check(JianpianVodProvider.Supports(new SourceSite { Type = 3, Key = "JPian", Name = "荐片", Api = "csp_JPianAmns",
                      Ext = JsonSerializer.SerializeToElement("JPian") }) &&
                  !JianpianVodProvider.Supports(new SourceSite { Type = 3, Key = "JPian", Name = "荐片", Api = "csp_JPianAmns",
                      Ext = JsonSerializer.SerializeToElement("JPian"), Header = JsonSerializer.SerializeToElement(new { example = "local" }) }) &&
                  !JianpianVodProvider.Supports(new SourceSite { Type = 3, Key = "JPian", Name = "荐片", Api = "csp_JPianAmns",
                      Ext = JsonSerializer.SerializeToElement("custom") }),
                "The public Jianpian profile never repurposes an unrelated extension or carries custom headers");
        }
        using (var bevaFixture = new BevaFixture())
        using (var bevaHttp = new SourceHttpClient(bevaFixture))
        {
            var channel = new BilibiliVodProvider(bevaHttp, cloud);
            var firstSite = new SourceSite
            {
                Key = "ChildrenAiBeiWa", Name = "贝贝┃儿歌", Type = 3, Api = "csp_ChildrenAiBeiWaGuard",
                Header = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["X-Local-Test"] = "test" })
            };
            var secondSite = new SourceSite
            {
                Key = "erge_beiwa", Name = "贝贝|儿歌", Type = 3, Api = "csp_HBErGeCAT", Searchable = 0,
                Ext = JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[24]))
            };
            check(channel.CanHandle(firstSite) && channel.CanHandle(secondSite) &&
                  !channel.CanHandle(new SourceSite { Key = "erge_baobao", Name = secondSite.Name, Type = 3, Api = secondSite.Api, Ext = secondSite.Ext }) &&
                  !channel.CanHandle(new SourceSite { Key = secondSite.Key, Name = secondSite.Name, Type = 3, Api = secondSite.Api,
                      Ext = JsonSerializer.SerializeToElement("https://new-source.invalid/catalog.json") }) &&
                  !channel.CanHandle(new SourceSite { Key = firstSite.Key, Name = "兔兔儿歌", Type = 3, Api = firstSite.Api }),
                "Only the two Beva entries with their original configuration shape use the official selection");
            var homes = await Task.WhenAll(channel.GetHomeAsync(firstSite), channel.GetHomeAsync(secondSite));
            check(homes.All(h => h.HomeCategoryName == "贝瓦儿歌官方 · B站精选" && h.List.Count == 3 &&
                      h.List.All(x => x.Director == "贝瓦儿歌官方") && h.List.Select(x => x.Id).Distinct().Count() == 3) &&
                  homes[0].List.All(x => x.SiteKey == firstSite.Key) && homes[1].List.All(x => x.SiteKey == secondSite.Key) &&
                  bevaFixture.Total == 4, "Beva deduplicates official videos and filters paid or unrelated recommendations across concurrent loads");
            homes[0].List[0].Name = "changed";
            var results = await channel.SearchAsync(firstSite, "小喇叭", 1);
            check(results.List.Single().Name == "小喇叭" &&
                  (await channel.GetCategoryAsync(secondSite, "123/{pg}", 1)).List.Count == 0 &&
                  (await channel.SearchAsync(firstSite, "儿歌", 2)).List.Count == 0 && bevaFixture.Total == 4,
                "Selection search uses fresh cards, never a different author or global search");
            var song = await channel.GetDetailAsync(firstSite, results.List.Single().Id);
            check(song.PlayFrom == "B站" && song.PlayUrl == "正片$11+12" && song.TypeName.Contains("B站精选") &&
                  await ThrowsAsync<InvalidDataException>(() => channel.GetDetailAsync(firstSite, "BV1eF411e72y@99")) &&
                  await ThrowsAsync<InvalidDataException>(() => channel.GetDetailAsync(firstSite, "55")) &&
                  await ThrowsAsync<InvalidDataException>(() => channel.ResolvePlayAsync(secondSite, "B站", "11+999", default(CancellationToken))) &&
                  await ThrowsAsync<InvalidDataException>(() => channel.ResolvePlayAsync(firstSite, "B站", "55+56", default(CancellationToken))),
                "Beva verifies the publishing account, video and part before allowing playback, including after a restart");
        }
        var bili = new BilibiliVodProvider(http, cloud);
        var js = new JsSpiderClient(http);
        using var packs = new RepoPackService(http, dns, Path.Combine(directory, "extension-packs"));
        var protocolZip = Path.Combine(directory, "protocol-pack.zip");
        using (var archive = ZipFile.Open(protocolZip, ZipArchiveMode.Create)) Write(archive, "pack.json", """
            {"id":"protocol-test","name":"声明式测试","version":"1.0.0","sites":[{"key":"protocol","api":"csp_ProtocolFixture","kind":"info","message":"升级客户端以启用协议"}],
             "extensions":{"schemaVersion":1,"sites":[{"key":"protocol","api":"csp_ProtocolFixture","kind":"protocol","requires":["http-json-v1"],"protocol":{"requests":{"home":{"url":"https://app.example.invalid/recipe","mapping":{"list":"payload.list","class":"payload.class"}}},"decode":[{"kind":"json-path","path":"data"},{"kind":"aes-cbc","key":"{ext.key}","iv":"{ext.key}"}]}}]}}
            """);
        await packs.ImportPackAsync(protocolZip);
        var packedProvider = new RepoPackVodProvider(packs, NativeVodProviderRouter.CreateDefault(http, cloud, bili), bili, js, new CmsClient(http), http);
        var protocolHome = await packedProvider.GetHomeAsync(new SourceSite { Key = "protocol", Api = "csp_ProtocolFixture", Type = 3, Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key }) });
        check(protocolHome.List.Single().Id == "recipe", "Imported declarative pack performs real HTTP, AES, mapping and media-model dispatch");
        var aliasZip = Path.Combine(directory, "stateful-alias.zip");
        using (var archive = ZipFile.Open(aliasZip, ZipArchiveMode.Create)) Write(archive, "pack.json", """
            {"id":"session-alias","name":"会话别名","version":"1.0.0","sites":[{"api":"csp_WarehouseSession","kind":"alias","aliasApi":"csp_SessionFixture"}]}
            """);
        await packs.ImportPackAsync(aliasZip);
        var sessionNative = new SessionNativeFixture();
        var sessionPack = new RepoPackVodProvider(packs, new NativeVodProviderRouter([sessionNative]), bili, js, new CmsClient(http));
        var sessionSite = new SourceSite { Key = "session", Api = "csp_WarehouseSession", Type = 3, Jar = "https://reference.example.invalid/spider.jar",
            RepositorySpider = "https://reference.example.invalid/fallback.jar", PlayUrl = "https://parser.example.invalid/?url=", Click = "#play", Categories = ["分类"], Changeable = 0,
            Header = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["X-Session"] = "first" }) };
        await sessionPack.GetHomeAsync(sessionSite);
        await sessionPack.GetCategoryAsync(sessionSite, "1", 1);
        await sessionPack.SearchAsync(sessionSite, "三体", 1);
        await sessionPack.GetDetailAsync(sessionSite, "fixture");
        var sessionPlay = await sessionPack.ResolvePlayAsync(sessionSite, "主线", "episode", CancellationToken.None);
        check(sessionPlay.Url.EndsWith("fixture.mp4", StringComparison.Ordinal), "Warehouse alias preserves native session from home through category, search, detail and play");
        check(sessionNative.LastSite is { Changeable: 0, Click: "#play" } forwarded && forwarded.Jar == sessionSite.Jar &&
            forwarded.RepositorySpider == sessionSite.RepositorySpider && forwarded.PlayUrl == sessionSite.PlayUrl && forwarded.Categories.SequenceEqual(sessionSite.Categories),
            "Warehouse alias forwards repository resources, parser prefix and site settings");
        var firstAlias = sessionNative.LastSite;
        sessionSite.Header = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["X-Session"] = "second" });
        check(await ThrowsAsync<InvalidOperationException>(() => sessionPack.GetDetailAsync(sessionSite, "fixture")), "Changing alias credentials does not reuse an old native session");
        await sessionPack.GetHomeAsync(sessionSite);
        check(!ReferenceEquals(firstAlias, sessionNative.LastSite), "Updated site parameters create a fresh alias context");
        var secondAlias = sessionNative.LastSite;
        await packs.ImportPackAsync(aliasZip);
        await sessionPack.GetHomeAsync(sessionSite);
        check(!ReferenceEquals(secondAlias, sessionNative.LastSite), "Hot-reloading a pack refreshes its aliased provider context");
        var duplicateSite = new SourceSite { Key = "original-key", Api = "csp_Overlap", Type = 3, RepositoryUrl = "https://warehouse-a.example.invalid/", Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key, url = "https://same-site.example.invalid/" }) };
        var duplicateIdentity = RepoPackService.ComputeSiteIdentity(duplicateSite);
        async Task InstallDuplicate(string id, string kind, string verification, bool shared, int priority)
        {
            var fallbackRule = new RepoPackSiteRule { Key = shared ? "different-display-key" : duplicateSite.Key, Api = duplicateSite.Api, Kind = "info", Message = "fallback" };
            var duplicate = new RepoPackDefinition { Id = id, Name = id, Version = "1.0.0", RestrictToRepository = true, MatchHosts = [shared ? "warehouse-b.example.invalid" : "warehouse-a.example.invalid"], Sites = [fallbackRule] };
            if (kind != "info") duplicate.Extensions = new() { Sites = [new RepoPackSiteRule
            {
                Key = fallbackRule.Key, Api = duplicateSite.Api, Kind = "protocol", Verification = verification, Priority = priority,
                Requires = ["http-json-v1", "rule-reuse-v1"], ReuseIdentities = [duplicateIdentity], Features = ["home", "search", "detail", "play"],
                Protocol = JsonSerializer.SerializeToElement(new { requests = new { home = new { url = "https://app.example.invalid/recipe", mapping = new Dictionary<string, string> { ["list"] = "payload.list", ["class"] = "payload.class" } } },
                    decode = new[] { new { kind = "json-path", path = "data", key = "", iv = "" }, new { kind = "aes-cbc", path = "", key = "{ext.key}", iv = "{ext.key}" } } })
            }] };
            var path = Path.Combine(directory, id + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) Write(archive, "pack.json", JsonSerializer.Serialize(duplicate));
            await packs.ImportPackAsync(path);
        }
        await InstallDuplicate("duplicate-a", "info", "unverified", false, 0);
        await InstallDuplicate("duplicate-b", "protocol", "catalog", true, 0);
        await InstallDuplicate("duplicate-c", "protocol", "unverified", true, 1000);
        check(packs.TryFindRule(duplicateSite, false, out var bestDuplicate, out _) && bestDuplicate.Definition.Id == "duplicate-b",
            "Duplicate adaptation reuses the better verified implementation across warehouse packs before import order or priority");
        check((await packedProvider.GetHomeAsync(duplicateSite)).List.Single().Id == "recipe", "Cross-pack reuse executes the selected pack with the current site's configuration");
        duplicateSite.Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key, url = "https://different-site.example.invalid/" });
        check(packs.TryFindRule(duplicateSite, false, out bestDuplicate, out _) && bestDuplicate.Definition.Id == "duplicate-a", "Different ext parameters cannot reuse an unrelated site's adapter");
        duplicateSite.Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key, url = "https://same-site.example.invalid/" });
        await packs.RemovePackAsync("duplicate-b");
        check(packs.TryFindRule(duplicateSite, false, out bestDuplicate, out _) && bestDuplicate.Definition.Id == "duplicate-c", "Removing the preferred pack restores the next usable duplicate without an info card taking precedence");
        // W4/D7 regressions: preferredFlag, JS file:// isolation, >16B AES IV, local repo dir cleanup
        var prefVod = new VodItem { PlayFrom = "线路A$$$4K蓝光$$$备用线", PlayUrl = "1$a.m3u8$$$1$4k.m3u8$$$1$b.m3u8" };
        RepoPackVodProvider.ApplyPreferredFlag(prefVod, "4K蓝光");
        check(prefVod.PlayFrom == "4K蓝光$$$线路A$$$备用线" && prefVod.PlayUrl == "1$4k.m3u8$$$1$a.m3u8$$$1$b.m3u8",
            "RepoPack preferredFlag promotes matching line and keeps paired episodes intact");
        var remoteFileSite = new SourceSite
        {
            Key = "evil-js", Type = 3, Api = new Uri(outside).AbsoluteUri,
            RepositoryUrl = "https://remote.example.invalid/repo.json"
        };
        check(await ThrowsAsync<InvalidDataException>(() => js.GetHomeAsync(remoteFileSite)),
            "JsSpiderClient blocks remote repositories from loading local file:// scripts");
        var longIvRule = """
            var rule = {
                title: (function(){
                    var c = CryptoJS.AES.encrypt('ok', CryptoJS.enc.Utf8.parse('0123456789abcdef'), { iv: CryptoJS.enc.Utf8.parse('0123456789abcdef0123456789abcdef'), mode: CryptoJS.mode.CBC, padding: CryptoJS.pad.Pkcs7 });
                    return CryptoJS.AES.decrypt(c, CryptoJS.enc.Utf8.parse('0123456789abcdef'), { iv: CryptoJS.enc.Utf8.parse('0123456789abcdef0123456789abcdef'), mode: CryptoJS.mode.CBC, padding: CryptoJS.pad.Pkcs7 }).toString();
                })(),
                host: 'https://example.invalid',
                class_name: '测试',
                class_url: '1'
            };
            """;
        var longIvHome = await js.ExecuteInlineHomeAsync(new SourceSite { Key = "iv-test", Name = "IV测试", Type = 3, Api = "drpy" }, longIvRule);
        check(longIvHome.Categories.Count == 1, "JsSpiderClient normalizes AES IV length to 16 bytes without throwing");

        // Verify local repository folder cleanup on RemoveImportAsync
        var localCleanupUrl = config.Repositories.First(r => new Uri(r.Url).IsFile).Url;
        var localCleanupDir = Path.GetDirectoryName(Path.GetDirectoryName(new Uri(localCleanupUrl).LocalPath)!)!;
        await config.RemoveImportAsync(localCleanupUrl);
        check(!Directory.Exists(localCleanupDir), "Removing a local imported repository deletes its managed LocalRepositories directory");

        // --- Step 6b targeted coverage: new C# native providers and confirmed-unadaptable routing ---
        using (var tuXiaoBeiHandler = new TuXiaoBeiFixture())
        using (var tuXiaoBeiHttp = new SourceHttpClient(tuXiaoBeiHandler))
        {
            var tuXiaoBei = new TuXiaoBeiVodProvider(tuXiaoBeiHttp);
            check(TuXiaoBeiVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_TuXiaoBei" }) &&
                  TuXiaoBeiVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_TuxiaobeiGuard" }) &&
                  !TuXiaoBeiVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Other" }),
                "TuXiaoBeiVodProvider.Supports recognizes only its verified API names");
            var tuSite = new SourceSite { Key = "tu-xiaobei", Name = "兔小贝", Type = 3, Api = "csp_TuXiaoBei" };
            var tuHome = await tuXiaoBei.GetHomeAsync(tuSite);
            var tuSubject = await tuXiaoBei.GetCategoryAsync(tuSite, "sub_17", 1);
            var tuSearch = await tuXiaoBei.SearchAsync(tuSite, "儿歌 & ?", 1);
            var tuDetail = await tuXiaoBei.GetDetailAsync(tuSite, tuSearch.List.Single().Id);
            var tuPlay = await tuXiaoBei.ResolvePlayAsync(tuSite, tuDetail.PlayFrom, "202", CancellationToken.None);
            check(tuHome.Categories.Count == 8 && tuHome.List.Single().Id == "101|||api_2" &&
                  tuSubject.List.Single() is { Id: "201|||sub_17", Name: "主题视频" } &&
                  tuSearch.List.Single() is { Id: "202|||search", Name: "搜索结果" } &&
                  tuDetail.Name == "搜索结果" && tuDetail.PlayUrl.Contains("202.mp4", StringComparison.Ordinal) &&
                  tuPlay is { Parse: 0, Url: "https://resource-cdn.tuxiaobei.com/video/202.mp4" } &&
                  tuXiaoBeiHandler.SawSubject && tuXiaoBeiHandler.SawSearch && tuXiaoBeiHandler.SawPlayPage,
                "TuXiaoBei catalog, subject, search, detail and direct MP4 playback run fully in C#");
            var pairs = await tuXiaoBei.GetCategoryAsync(tuSite, "sub_16", 1);
            check(pairs.List is [{ Id: "301|||sub_16", Name: "第一首", TypeName: "儿歌", Remarks: "01:22",
                      Picture: "https://resource-cdn.tuxiaobei.com/video/301.jpg" },
                    { Id: "302|||sub_16", Name: "第二首", Picture: "https://bd.tuxiaobei.com/cover/302.jpg" }] &&
                  (await tuXiaoBei.GetCategoryAsync(tuSite, "sub_16", 2)).List.Count == 0,
                "Pairs title and cover anchors by TuXiaoBei id in either order and ignores empty, foreign or script-only links");
            check(await ThrowsAsync<InvalidDataException>(() => tuXiaoBei.GetDetailAsync(tuSite, "v202-invalid")) &&
                  await ThrowsAsync<InvalidDataException>(() => tuXiaoBei.ResolvePlayAsync(tuSite, "", "https://other.invalid/video/202.mp4", default)) &&
                  await ThrowsAsync<InvalidDataException>(() => tuXiaoBei.ResolvePlayAsync(tuSite, "", "https://resource-cdn.tuxiaobei.com.evil.invalid/video/202.mp4", default)),
                "TuXiaoBei never borrows numbers from unrelated links or resolves media on third-party hosts");
        }

        var app99Uuid = Guid.NewGuid().ToString("D");
        var app99Ext = JsonSerializer.SerializeToElement(new
        {
            host = "https://app99.example.invalid", name = "App99测试", buildSignature = "sig-fixture",
            buildNumber = "100", versionName = "1.0.0", package = "com.app99.fixture", version = "1.0.0", uuid = app99Uuid
        });
        var app99Loopback = JsonSerializer.SerializeToElement(new
            { host = "http://127.0.0.1:8080", name = "x", buildSignature = "x", buildNumber = "1", versionName = "1", package = "x" });
        var app99Missing = JsonSerializer.SerializeToElement(new { host = "https://app99.example.invalid" });
        check(App99VodProvider.Supports(new SourceSite { Type = 3, Api = "csp_App99", Ext = app99Ext }) &&
              App99VodProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBApp99CAT", Ext = app99Ext }) &&
              !App99VodProvider.Supports(new SourceSite { Type = 3, Api = "csp_App99", Ext = app99Loopback }) &&
              !App99VodProvider.Supports(new SourceSite { Type = 3, Api = "csp_App99", Ext = app99Missing }),
            "App99VodProvider.Supports requires a complete public HTTPS profile and rejects loopback or incomplete configurations");
        var app99Plain = """{"ok":true,"name":"测试"}""";
        var app99RoundTrip = App99VodProvider.DecryptPayload(App99VodProvider.EncryptPayload(app99Plain, app99Uuid), app99Uuid);
        var app99ZlibPlain = CompressZlib(Encoding.UTF8.GetBytes(app99Plain));
        byte[] app99ZlibCipher;
        using (var app99Aes = Aes.Create())
        {
            app99Aes.Key = Encoding.UTF8.GetBytes(app99Uuid.Replace("-", string.Empty));
            app99Aes.IV = RandomNumberGenerator.GetBytes(16);
            app99ZlibCipher = app99Aes.IV.Concat(app99Aes.EncryptCbc(app99ZlibPlain, app99Aes.IV, PaddingMode.PKCS7)).ToArray();
        }
        check(app99RoundTrip == app99Plain &&
              App99VodProvider.DecryptPayload(Convert.ToBase64String(app99ZlibCipher), app99Uuid) == app99Plain,
            "App99 AES-256-CBC payloads round-trip and zlib-compressed responses inflate to the original JSON");
        using (var app99Handler = new App99Fixture())
        using (var app99Http = new SourceHttpClient(app99Handler))
        {
            var app99 = new App99VodProvider(app99Http);
            var app99Site = new SourceSite { Key = "app99", Name = "App99", Type = 3, Api = "csp_App99", Ext = app99Ext };
            var app99Home = await app99.GetHomeAsync(app99Site);
            var app99Category = await app99.GetCategoryAsync(app99Site, "1", 1);
            var app99Search = await app99.SearchAsync(app99Site, "测试", 1);
            var app99Detail = await app99.GetDetailAsync(app99Site, "1001");
            var app99Play = await app99.ResolvePlayAsync(app99Site, app99Detail.PlayFrom, app99Detail.PlayUrl.Split('$')[1], CancellationToken.None);
            check(app99Home.Categories.Single().Id == "1" && app99Home.List.Single().Id == "1001" &&
                  app99Category.List.Single().Name == "App99电影" && app99Search.List.Single().Name == "搜索片" &&
                  app99Detail is { Year: "2024", PlayFrom: "主线" } &&
                  app99Play is { Parse: 0, Url: "https://media.example.invalid/app99-play.m3u8" } &&
                  app99Handler.SignatureValid && app99Handler.BodyValid &&
                  app99Handler is { InitCalls: 1, ParserCalls: 1, SawUserToken: true },
                "App99 systemInit, catalog, search, detail and parser playback validate AES payloads and SHA-256 signatures in pure C#");
        }

        var m3uExt = JsonSerializer.SerializeToElement("https://cdn.example.invalid/live/list.m3u");
        check(UniversalProtocolVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBOttLiveCAT", Ext = m3uExt }) &&
              !UniversalProtocolVodProvider.Supports(new SourceSite
                  { Type = 3, Api = "csp_HBOttLiveCAT", Ext = JsonSerializer.SerializeToElement("http://127.0.0.1/list.m3u") }) &&
              !UniversalProtocolVodProvider.Supports(new SourceSite
                  { Type = 3, Api = "csp_HBOttLiveCAT", Ext = JsonSerializer.SerializeToElement("https://cdn.example.invalid/list.txt") }),
            "UniversalProtocolVodProvider M3U mode requires a public HTTPS playlist and rejects loopback or non-M3U addresses");
        using (var m3uHandler = new M3UPlaylistFixture())
        using (var m3uHttp = new SourceHttpClient(m3uHandler))
        {
            var m3u = new UniversalProtocolVodProvider(m3uHttp);
            var m3uSite = new SourceSite { Key = "hbo-m3u", Name = "M3U直播", Type = 3, Api = "csp_HBOttLiveCAT", Ext = m3uExt };
            var m3uHome = await m3u.GetHomeAsync(m3uSite);
            var m3uCategory = await m3u.GetCategoryAsync(m3uSite, "央视", 1);
            var m3uSearch = await m3u.SearchAsync(m3uSite, "CCTV", 1);
            var m3uDetail = await m3u.GetDetailAsync(m3uSite, "https://media.example.invalid/live/cctv1.m3u8");
            var m3uPlay = await m3u.ResolvePlayAsync(m3uSite, m3uDetail.PlayFrom, "https://media.example.invalid/live/cctv1.m3u8", CancellationToken.None);
            check(m3uHome.Categories.Select(category => category.Id).SequenceEqual(["央视", "卫视"]) &&
                  m3uHome.List.Count == 3 && m3uCategory.List.Count == 2 && m3uSearch.List.Count == 2 &&
                  m3uDetail is { Name: "CCTV-1", PlayFrom: "直播" } &&
                  m3uPlay is { Parse: 0, Url: "https://media.example.invalid/live/cctv1.m3u8" } &&
                  m3uHandler.PlaylistReads == 1,
                "HBOttLiveCAT M3U playlists expose grouped channels, search, detail and direct live playback in C#");
        }

        var androidPlainProfile = JsonSerializer.SerializeToElement("https://app.example.invalid|0123456789abcdef");
        var androidOpaqueProfile = JsonSerializer.SerializeToElement("A" + new string('A', 96));
        check(AndroidAppVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBgetappCAT", Ext = androidPlainProfile }) &&
              AndroidAppVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBAppQiCAT", Ext = androidPlainProfile }) &&
              !AndroidAppVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_HBgetappCAT", Ext = androidOpaqueProfile }),
            "AndroidAppVodProvider recognizes CAT plaintext profiles and rejects opaque encrypted extension blobs");
        var jianpianAliasExt = JsonSerializer.SerializeToElement(new { api = "https://jp.example.invalid" });
        check(new[] { "csp_JianpianCAT", "csp_JPJGuard", "csp_WexAiJianPianGuard", "csp_JPianAmns" }
                  .All(api => JianpianVodProvider.Supports(new SourceSite { Type = 3, Api = api, Ext = jianpianAliasExt })) &&
              !JianpianVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_JianpianCAT" }) &&
              !JianpianVodProvider.Supports(new SourceSite
                  { Type = 3, Api = "csp_JianpianCAT", Ext = JsonSerializer.SerializeToElement<object?>(null) }),
            "JianpianVodProvider recognizes every new alias and rejects empty or null extension configurations");
        check(new[] { "csp_WcaiCAT", "csp_WexAiWenCaiGuard", "csp_JinPaiAmns" }
                  .All(api => JpysVodProvider.Supports(new SourceSite { Type = 3, Api = api })),
            "JpysVodProvider recognizes the WenCai/JinPai alias APIs");
        var woggAliasExt = JsonSerializer.SerializeToElement(new { site_urls = new[] { "https://pan.example.invalid" } });
        check(new[] { "csp_Duopan", "csp_4KZhinan", "csp_PanWebShareGuangYa" }
                  .All(api => WoggNativeProvider.Supports(new SourceSite { Type = 3, Api = api, Ext = woggAliasExt })),
            "WoggNativeProvider recognizes new cloud CMS aliases with site_urls");
        check(SeedhubVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_SeedHubAmns" }) &&
              LibvioVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_LibvioAmns" }) &&
              LibvioVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_AiNewLibvioGuard" }) &&
              ChangZhangVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_CzzyAmns" }) &&
              ReboVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_RbysAmns" }) &&
              ReboVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_WexAiReBoGuard" }),
            "Seedhub, Libvio, ChangZhang and Rebo native providers recognize their new repository aliases");

        using var unadaptPacks = new RepoPackService(http, dns, Path.Combine(directory, "unadaptable-packs"));
        var unadaptPackZip = Path.Combine(directory, "unadaptable-pack.zip");
        using (var archive = ZipFile.Open(unadaptPackZip, ZipArchiveMode.Create))
            Write(archive, "pack.json", """
                {"id":"unadaptable-test","name":"不可适配测试","version":"1.0.0","sites":[
                 {"key":"unadaptable","api":"csp_UnadaptableFixture","kind":"info","unadaptable":true,"reason":"remote-dex-loader","message":"此站点确认不可适配。"},
                 {"key":"custom-reason","api":"csp_CustomReasonFixture","kind":"info","unadaptable":true,"reason":"custom-so-boundary","message":"自定义原因。"}]}
                """);
        await unadaptPacks.ImportPackAsync(unadaptPackZip);
        using var unadaptRuntime = new SpiderRuntime(database);
        using var unadaptNative = new NativeVodProviderRouter([new JpysVodProvider(http), new AmnsVodProvider(http)]);
        var unadaptProvider = new RepoPackVodProvider(unadaptPacks, new NativeVodProviderRouter([]), bili, js, new CmsClient(http));
        using var unadaptRouter = new VodClientRouter(new CmsClient(http), new SpiderVodClient(unadaptRuntime, http), unadaptNative,
            repoPack: unadaptProvider);

        var fishGuardSite = new SourceSite
        {
            Key = "fishguard", Name = "FishGuard 加密站点", Type = 3, Api = "csp_NiuLai",
            Ext = JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[] { 1 }.Concat(new byte[64]).ToArray()))
        };
        var fishGuardHome = await SiteUnavailableAsync(() => unadaptRouter.GetHomeAsync(fishGuardSite));
        var fishGuardSearch = await SiteUnavailableAsync(() => unadaptRouter.SearchAsync(fishGuardSite, "测试"));
        check(unadaptRouter.DescribeCatalog(fishGuardSite) == "Unadaptable" && !unadaptRouter.CanSearch(fishGuardSite) &&
              fishGuardHome is { Reason: "encrypted-native-ext", IsPermanent: true } &&
              fishGuardSearch is { Reason: "encrypted-native-ext", IsPermanent: true },
            "confirmed FishGuard envelope without an alternate rule is excluded from catalog and search");
        foreach (var candidate in new[] { "A" + new string('A', 96), new string('A', 108), Convert.ToBase64String(new byte[65]) })
        {
            var ambiguous = new SourceSite { Key = "other", Name = "其他", Api = "csp_NiuLai", Type = 3,
                Ext = JsonSerializer.SerializeToElement(candidate), Jar = "https://example.org/fixture.jar" };
            check(unadaptRouter.DescribeCatalog(ambiguous) != "Unadaptable", "a Base64-like identifier alone does not prove ARM protection");
        }

        var armoredArmJar = Path.Combine(directory, "armored-hban.jar");
        WriteOpaqueZipJar(armoredArmJar, "assets/hban.fuck");
        var armoredDexJar = Path.Combine(directory, "armored-dex.jar");
        WriteOpaqueZipJar(armoredDexJar, "assets/woshinidie.bin");
        var armoredUnknown = new SourceSite
            { Key = "armored-unknown", Name = "未知加固", Type = 3, Api = "csp_UnknownArmored", Jar = new Uri(armoredArmJar).AbsoluteUri };
        var armoredHome = await SiteUnavailableAsync(() => unadaptRouter.GetHomeAsync(armoredUnknown));
        var dexUnknown = new SourceSite
            { Key = "dex-unknown", Name = "远端加载", Type = 3, Api = "csp_UnknownArmored", Jar = new Uri(armoredDexJar).AbsoluteUri };
        var dexHome = await SiteUnavailableAsync(() => unadaptRouter.GetHomeAsync(dexUnknown));
        check(unadaptRouter.DescribeCatalog(armoredUnknown) == "Unadaptable" && !unadaptRouter.CanSearch(armoredUnknown) &&
              armoredHome is { Reason: "arm-so-protected", IsPermanent: true } &&
              unadaptRouter.DescribeCatalog(dexUnknown) == "Unadaptable" && !unadaptRouter.CanSearch(dexUnknown) &&
              dexHome is { Reason: "remote-dex-loader", IsPermanent: true },
            "PNG-prefixed ARM .so and remote-Dex armored JARs are confirmed unadaptable for unknown APIs");

        var armoredBuiltIn = new SourceSite
            { Key = "dm84-built-in", Name = "内置加固", Type = 3, Api = "csp_Dm84Guard", Jar = new Uri(armoredArmJar).AbsoluteUri };
        var armoredNative = new SourceSite
            { Key = "wcai-native", Name = "文采原生", Type = 3, Api = "csp_WcaiCAT", Jar = new Uri(armoredDexJar).AbsoluteUri };
        check(SpiderCatalog.IsBuiltIn("csp_Dm84Guard") &&
              unadaptRouter.DescribeCatalog(armoredBuiltIn) == "Java CatVod" && unadaptRouter.CanSearch(armoredBuiltIn) &&
              unadaptRouter.DescribeCatalog(armoredNative) == nameof(JpysVodProvider) && unadaptRouter.CanSearch(armoredNative),
            "Built-in Java spiders and native C# providers still win over armored JAR classification");

        var packUnadaptable = new SourceSite { Key = "unadaptable", Name = "不可适配", Type = 3, Api = "csp_UnadaptableFixture" };
        var packUnadaptableHome = await SiteUnavailableAsync(() => unadaptRouter.GetHomeAsync(packUnadaptable));
        var packUnadaptableSearch = await SiteUnavailableAsync(() => unadaptRouter.SearchAsync(packUnadaptable, "测试"));
        var customReasonSite = new SourceSite { Key = "custom-reason", Name = "自定义原因", Type = 3, Api = "csp_CustomReasonFixture" };
        var customReasonHome = await SiteUnavailableAsync(() => unadaptRouter.GetHomeAsync(customReasonSite));
        check(unadaptRouter.DescribeCatalog(packUnadaptable) == "Unadaptable" && !unadaptRouter.CanSearch(packUnadaptable) &&
              packUnadaptableHome is { Reason: "remote-dex-loader", IsPermanent: true } &&
              packUnadaptableSearch is { Reason: "remote-dex-loader", IsPermanent: true } &&
              unadaptRouter.DescribeCatalog(customReasonSite) == "Unadaptable" &&
              customReasonHome is { Reason: "custom-so-boundary" },
            "Pack-declared unadaptable rules honor explicit reasons and stay off search and the regular catalog");

        var unfinishedAmns = new SourceSite { Key = "amns-unfinished", Name = "韩剧未完成", Type = 3, Api = "csp_HxqAmns" };
        unfinishedAmns.PickerAccess = unadaptRouter.PickerAccess(unfinishedAmns);
        check(unadaptRouter.DescribeCatalog(unfinishedAmns) == "AmnsPending" && !unadaptRouter.CanSearch(unfinishedAmns) &&
              unfinishedAmns.DisplayName.EndsWith("（待适配）") && !unfinishedAmns.PickerAvailable,
            "Pending AMNS rows stay visible, skip failed automatic requests and keep their distinct status");
        packUnadaptable.PickerAccess = unadaptRouter.PickerAccess(packUnadaptable);
        check(!packUnadaptable.PickerAvailable && packUnadaptable.DisplayName.EndsWith("（受限）") &&
            !JsonSerializer.Serialize(packUnadaptable).Contains("PickerAccess"),
            "Site labels reflect active routing and never persist a restriction into the repository");

        var references = Environment.GetEnvironmentVariable("TV_REPO_REFERENCE_ROOT");
        if (!string.IsNullOrEmpty(references))
        {
            var inventory = new List<object>();
            var native = NativeVodProviderRouter.CreateDefault(http, cloud, bili);
            foreach (var folder in Directory.GetDirectories(references))
            {
                var file = Path.Combine(folder, "本地包.zip"); if (!File.Exists(file)) continue;
                await config.ImportLocalAsync(file, Path.GetFileName(folder));
                var doc = config.Current!;
                check(doc.Sites.Count > 0 && doc.Sites.All(s => s.RepositoryFingerprint.Length == 64) && File.Exists(new Uri(doc.Spider!.Split(';')[0]).LocalPath),
                    "Reference local package imports with its JAR and fingerprint: " + Path.GetFileName(folder));
                var auto = await packs.AutoInstallForRepositoryAsync(config.ActiveUrl, doc);
                var expectedPackId = Path.GetFileName(folder) switch
                {
                    "肥猫" => "feimao-desktop",
                    "摸鱼" => "moyu-desktop",
                    "潇洒" => "xiaosa-desktop",
                    "小虎斑" => "xiaohuban-desktop",
                    "饭太硬" => "fantaitang",
                    "嗷呜" => "aowu-desktop",
                    "王二小" => "wangerxiao-desktop",
                    _ => null
                };
                if (expectedPackId is not null)
                    check(auto.Matched && packs.TryGetInstalled(expectedPackId, out _), "Bundled catalog matches local repository and installs its verified offline adaptation: " + Path.GetFileName(folder));
                foreach (var s in doc.Sites)
                    inventory.Add(new { repository = Path.GetFileName(folder), s.Key, s.Api, native = native.TryGet(s, out var p) ? p.GetType().Name : null,
                        genericHtml = UniversalAutoHtmlVodProvider.Supports(s), js = JsSpiderClient.Supports(s), python = PySpiderClient.Supports(s), fingerprint = s.RepositoryFingerprint });
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "repository-inventory.json"), JsonSerializer.Serialize(inventory, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static void Write(ZipArchive archive, string name, string text) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write(text); }
    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); return false; } catch (T) { return true; } }
    private static async Task<SiteUnavailableException?> SiteUnavailableAsync(Func<Task> action)
    {
        try { await action(); return null; }
        catch (SiteUnavailableException ex) { return ex; }
    }
    private static byte[] CompressZlib(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(plain);
        return output.ToArray();
    }
    private static void WriteOpaqueZipJar(string path, string entryName)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = archive.CreateEntry(entryName).Open())
            entry.Write("armored-fixture"u8);
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        File.WriteAllBytes(path, png.Concat(buffer.ToArray()).ToArray());
    }
    private static void CheckAnimeTransport(Action<bool, string> check)
    {
        var avcIdr = Convert.FromHexString("0000000109F0000001676400000168A00000016588");
        var avcP = Convert.FromHexString("00000109F000000001419A");
        check(HlsAvcPreview.IsAccessUnit(avcIdr, true) && HlsAvcPreview.IsAccessUnit(avcP, false) &&
              !HlsAvcPreview.IsAccessUnit(avcP, true) && !HlsAvcPreview.IsAccessUnit(avcIdr.AsSpan(6), true),
            "TS thumbnail decoder accepts a delimited AVC access unit only after SPS, PPS and IDR");
        check(!HlsAvcPreview.IsAccessUnit([.. avcIdr, .. avcP], true) &&
              !HlsAvcPreview.IsAccessUnit([.. avcP, 0, 0, 1, 0x41, 0x88], false) &&
              !HlsAvcPreview.IsAccessUnit([.. avcIdr, 0, 0, 1], true) &&
              !HlsAvcPreview.IsAccessUnit([0, 0, 1, 0x46, 1, 0x50], true),
            "Multiple pictures per timestamp, truncated units and HEVC stay with the ordinary demuxer");
        var endPts = Convert.FromHexString("2FFFFFFFFF");
        check(HlsTransportClock.Timestamp(endPts, 2) && HlsTransportClock.ReadTimestamp(endPts) == (1L << 33) - 1 &&
              !HlsTransportClock.Timestamp(endPts.AsSpan(1), 2) && !HlsTransportClock.Timestamp([0x21, 0, 0, 0, 1], 2) &&
              !HlsTransportClock.Valid([0x47, 0, 0, 0x10]),
            "Preview and transport clock share 33-bit timestamps and reject partial packets or missing markers");
        var frame = Convert.FromHexString("FFF15880019FFC261D0C221C"); // SBR followed by one fill-data element
        byte[] AudioPacket(byte[] payload, bool continuation = false)
        {
            var packet = new byte[188];
            packet[0] = 0x47;
            packet[1] = continuation ? (byte)1 : (byte)0x41;
            packet[2] = 1;
            packet[3] = continuation ? (byte)0x31 : (byte)0x30;
            var header = continuation ? Array.Empty<byte>() : Convert.FromHexString("000001C0001B808000");
            packet[4] = (byte)(183 - header.Length - payload.Length);
            header.CopyTo(packet, 5 + packet[4]);
            payload.CopyTo(packet, 188 - payload.Length);
            return packet;
        }
        var ts = AudioPacket(frame[..8]).Concat(AudioPacket([.. frame[8..], .. frame], true)).ToArray();
        check(HlsAudioProbe.Has48KhzSbr(ts), "HE-AAC hint requires complete extension blocks, including across TS packets");
        check(!HlsAudioProbe.Has48KhzSbr(ts.AsSpan(0, 375)) &&
              !HlsAudioProbe.Has48KhzSbr(AudioPacket(frame)) &&
              !HlsAudioProbe.Has48KhzSbr(AudioPacket([.. frame, .. frame[..8], 0x20, .. frame[9..]])),
            "Truncated data, a single hint and ordinary 24 kHz LC carry no rate override");
        ts[191] = 0x32;
        check(!HlsAudioProbe.Has48KhzSbr(ts), "Broken continuity cannot authorize an AAC hint");
        var req = new PlaybackRequest { Has48KhzSbr = true };
        check(req.Copy().Has48KhzSbr && !JsonSerializer.Serialize(req).Contains("Has48KhzSbr", StringComparison.Ordinal),
            "The per-media audio hint survives engine restarts but does not leave the session");

        var root = new Uri("https://play.modujx17.com/hls/index.m3u8");
        string[] lines = ["#EXTM3U", "#EXT-X-KEY:METHOD=NONE", "#EXTINF:3.25,", "a.ts",
            "#EXT-X-DISCONTINUITY", "#EXTINF:3,", "https://bf.modujx11.com/b.ts", "#EXTINF:1,", "a.ts", "#EXT-X-ENDLIST"];
        var map = HlsTransportClock.Plan(root, lines)!;
        check(map[3]!.Target == 63_000 && map[6]!.Target == 355_500 && map[8]!.Target == 625_500 &&
              map[3]!.Period != map[6]!.Period && map[6]!.Period == map[8]!.Period,
            "Modu keeps duplicate segment positions separate, including after a period change");
        check(HlsTransportClock.Plan(new Uri("https://play.modujx17.com.invalid/a.m3u8"), lines) == null &&
              HlsTransportClock.Plan(root, lines[..^1]) == null &&
              new[] { "#EXT-X-KEY:METHOD=AES-128", "#EXT-X-BYTERANGE:188@0", "#EXT-X-MAP:URI=\"i.mp4\"",
                  "#EXT-X-GAP", "#EXT-X-PART:URI=\"a.ts\"" }.All(tag =>
                  HlsTransportClock.Plan(root, [lines[0], tag, .. lines[2..]]) == null) &&
              HlsTransportClock.Plan(root, [.. lines[..8], "https://elsewhere.example/one.ts", lines[9]]) == null,
            "Clock translation excludes unknown origins, incomplete, encrypted, byte-range, fragmented MP4 and partial playlists");

        var repeated = new List<string> { "#EXTM3U" };
        for (var n = 0; n < 81; n++)
        {
            if (n > 0 && n % 20 == 0) repeated.Add("#EXT-X-DISCONTINUITY");
            repeated.Add("#EXTINF:2.000,");
            repeated.Add((n == 80 ? "independent/" : "encode/") + n.ToString("D8", System.Globalization.CultureInfo.InvariantCulture) + ".ts");
        }
        repeated.Add("#EXT-X-ENDLIST");
        var template = repeated.ToArray();
        var badTail = repeated.Take(repeated.Count - 1).Append("#EXT-X-GAP").Append("#EXT-X-ENDLIST").ToArray();
        check(HlsTransportClock.Plan(root, badTail) == null && badTail.Count(x => x == "#EXT-X-DISCONTINUITY") == 4,
            "An unknown tail invalidates the entire plan before changing any marker");
        check(HlsTransportClock.Plan(root, template) != null && template.Count(x => x == "#EXT-X-DISCONTINUITY") == 1 &&
            HlsVodTimeline.Read(string.Join('\n', template)) is { DurationMs: 162000, DiscontinuitiesMs: [160000] } &&
            template.Where(s => s.EndsWith(".ts", StringComparison.Ordinal)).SequenceEqual(repeated.Where(s => s.EndsWith(".ts", StringComparison.Ordinal))),
            "A periodic in-encode split does not drain the decoder, while cross-directory switches retain the boundary and all media");
        static byte[] Packet(long clock)
        {
            var b = Enumerable.Repeat((byte)0x55, 188).ToArray();
            Convert.FromHexString("474100300710").CopyTo(b, 0);
            b[6] = (byte)(clock >> 25); b[7] = (byte)(clock >> 17);
            b[8] = (byte)(clock >> 9); b[9] = (byte)(clock >> 1);
            b[10] = (byte)((clock << 7) | 0x7e); b[11] = 11;
            Convert.FromHexString("000001E0000080C00A").CopyTo(b, 12);
            void Timestamp(int offset, int tag, long value)
            {
                b[offset] = (byte)(tag | ((int)(value >> 29) & 14) | 1);
                b[offset + 1] = (byte)(value >> 22); b[offset + 2] = (byte)((value >> 14) | 1);
                b[offset + 3] = (byte)(value >> 7); b[offset + 4] = (byte)((value << 1) | 1);
            }
            Timestamp(21, 0x30, clock + 69_000);
            Timestamp(26, 0x10, clock + 63_000);
            return b;
        }
        // Require a proof across the whole playlist before coalescing an encoder change.
        var splices = new List<string> { "#EXTM3U" };
        for (var n = 0; n < 2; n++)
        {
            if (n > 0) splices.Add("#EXT-X-DISCONTINUITY");
            splices.Add("#EXTINF:2.300,");
            splices.Add("body/1234567" + n + ".ts");
            splices.Add("#EXT-X-DISCONTINUITY");
            for (var k = 0; k < 6; k++)
            {
                splices.Add("#EXTINF:2.940,");
                splices.Add("other/1234567" + k + ".ts");
            }
        }
        splices.Add("#EXT-X-ENDLIST");
        string[] terminated = [.. splices.SkipLast(1), "#EXT-X-DISCONTINUITY", "#EXT-X-ENDLIST"];
        check(HlsTransportClock.Plan(root, terminated) != null && !terminated.Contains("#EXT-X-DISCONTINUITY") &&
              terminated[^1] == "#EXT-X-ENDLIST", "A verified repeated sequence can end in a closing marker before ENDLIST");
        var exact = splices.ToArray();
        var joined = HlsTransportClock.Plan(root, exact)!;
        check(!exact.Contains("#EXT-X-DISCONTINUITY") &&
              exact.Where(s => s.Length > 0).SequenceEqual(splices.Where(s => s != "#EXT-X-DISCONTINUITY")) &&
              joined.Where(s => s?.Splice == true).Select(s => s!.Index).SequenceEqual([1, 7, 8]) &&
              joined[2]!.Counters != null && joined[2]!.Counters == joined[^2]!.Counters,
            "Identical bounded TS splices preserve both presentations, duration and order while sharing a counter sequence");
        foreach (var change in new[] { "different/12345675.ts", "other/12345678.ts", "other/12345675.ts?q=1" })
        {
            var changed = splices.ToArray();
            changed[^2] = change;
            check(HlsTransportClock.Plan(root, changed) != null && changed.SequenceEqual(splices.SkipLast(2).Append(change).Append("#EXT-X-ENDLIST")),
                "An unmatched splice preserves decoder drain markers and does not rewrite query-bearing URIs");
        }
        var differentDuration = splices.ToArray();
        differentDuration[^3] = "#EXTINF:2.941,";
        check(HlsTransportClock.Plan(root, differentDuration) != null &&
              differentDuration.Count(x => x == "#EXT-X-DISCONTINUITY") == 3,
            "A duration mismatch prevents joining even if repeated segment URIs match");

        static byte[] WithCounter(int value)
        {
            var packet = Packet(63_000);
            packet[3] |= (byte)value;
            return packet;
        }
        var initial = WithCounter(12);
        new HlsTransportClock(joined[2]!).Transform(initial, true);
        var inserted = WithCounter(7);
        new HlsTransportClock(joined[5]!).Transform(inserted, true);
        var carried = WithCounter(10);
        new HlsTransportClock(joined[7]!).Transform(carried, true);
        check((inserted[3] & 15) == 13 && (carried[3] & 15) == 0,
            "A declared splice can translate a non-zero counter, then preserves true gaps and modulo wrap");

        var giri = new Uri("https://akua.girigirilove.com/a.m3u8");
        string[] jpg = ["#EXTM3U", "#EXTINF:2,", "a.jpg", "#EXTINF:2,", "b.jpg", "#EXTINF:2,", "c.jpg", "#EXT-X-ENDLIST"];
        var seq = HlsTransportClock.Plan(giri, jpg)!;
        check(HlsTransportClock.Plan(giri, [.. jpg[..6], "c.ts", jpg[7]]) == null &&
              HlsTransportClock.Plan(giri, [.. jpg[..6], "https://another.example/c.jpg", jpg[7]]) == null &&
              HlsTransportClock.Plan(giri, [.. jpg[..3], "#EXT-X-DISCONTINUITY", .. jpg[3..]]) == null &&
              HlsTransportClock.Plan(root, [.. lines[..9], "#EXT-X-DISCONTINUITY", lines[9]]) == null,
            "Counter recovery rejects foreign, mixed and discontinuous Giri streams and dangling discontinuities");
        new HlsTransportClock(seq[2]!).Transform(WithCounter(11), true);
        var restarted = WithCounter(0).Concat(WithCounter(3)).ToArray();
        var reader = new HlsTransportClock(seq[4]!);
        check(reader.Transform(restarted.AsSpan(0, 94), false) == 0 &&
              reader.Transform(restarted.AsSpan(0, 188), false) == 188 &&
              reader.Transform(restarted.AsSpan(188), true) == 188 &&
              restarted.SequenceEqual(WithCounter(12).Concat(WithCounter(15))),
            "Giri resumes a known zero-origin sequence across partial reads without hiding losses or touching payload");
        var noReset = WithCounter(9);
        new HlsTransportClock(seq[6]!).Transform(noReset, true);
        var unlinked = WithCounter(0);
        new HlsTransportClock(seq[4]!).Transform(unlinked, true);
        var isolated = WithCounter(0);
        new HlsTransportClock(HlsTransportClock.Plan(giri, jpg)![6]!).Transform(isolated, true);
        check(noReset.SequenceEqual(WithCounter(9)) && unlinked.SequenceEqual(WithCounter(0)) && isolated.SequenceEqual(WithCounter(0)),
            "Do not renumber non-zero Giri starts, out-of-order reads or another playback session");
        var broken = WithCounter(0);
        broken[5] |= 0x80;
        new HlsTransportClock(seq[6]!).Transform(broken, true);
        check(broken[3] == 0x30, "An explicit discontinuity indicator takes precedence over continuation");

        var bytes = Packet(63_000).Concat(Packet(64_800)).ToArray();
        var probe = new HlsTransportClock(map[6]!);
        check(probe.Transform(bytes.AsSpan(0, 143), false) == 0 &&
              probe.Transform(bytes.AsSpan(0, 199), false) == 188 &&
              probe.Transform(bytes.AsSpan(188), true) == 188 &&
              bytes.SequenceEqual(Packet(355_500).Concat(Packet(357_300))),
            "A split read shifts PCR, PTS and DTS together and preserves payload, clock extension and marker bits");
        var later = Packet(333_007);
        new HlsTransportClock(map[8]!).Transform(later, true);
        check(later.SequenceEqual(Packet(625_507)), "Shared offsets avoid per-segment rounding drift");
        var wrap = Packet((1L << 33) - 18_000);
        new HlsTransportClock(map[3]!).Transform(wrap, true);
        check(wrap.SequenceEqual(Packet(63_000)), "33-bit timestamps wrap without shifting A/V relative to one another");
        var malformed = Packet(63_000);
        malformed[4] = 255;
        var copy = malformed.ToArray();
        check(new HlsTransportClock(map[6]!).Transform(copy, true) == 188 && copy.SequenceEqual(malformed),
            "Malformed or unsupported transport payload is passed through byte-for-byte");
    }


    private static async Task CheckShortDramaCatalogAsync(Action<bool, string> check)
    {
        using var fixture = new DramaWebFixture();
        using var http = new SourceHttpClient(fixture);
        var provider = new ShortDramaCatalogProvider(http);
        var comic = new SourceSite { Type = 3, Api = "csp_ManJuAiHeMaGuard", Key = "ManJuAiHeMa", Name = "🍉漫短┃小马🍉" };
        var all = new SourceSite { Type = 3, Api = "csp_HBHeMaCAT", Key = "hema", Name = "河马|软件" };
        var red = new SourceSite { Type = 3, Api = "csp_ManJuAiHongGuoGuard", Key = "ManJuAiHongGuo", Name = "🍉漫短┃小红🍉" };
        var comics = await provider.GetHomeAsync(comic);
        var shows = await provider.GetHomeAsync(all);
        check(comics.UsesFirstCategory && comics.PageCount == 3 && comics.List.Single() is { Id: "41", Name: "流星" } &&
            comics.List.Single().Picture.StartsWith("https://seoali.zqkanshu.com/", StringComparison.Ordinal) &&
            shows.List.Count == 2 && shows.List.Last().Picture == "", "Hema comic catalog requires explicit genre and whitelisted artwork");
        try { await provider.GetCategoryAsync(comic, "1115-1589", 2); check(false, "repeated page"); }
        catch (InvalidDataException) { check(true, "Hema never loops back to a stale page"); }
        try { await provider.GetDetailAsync(comic, "42"); check(false, "non-comic"); }
        catch (InvalidDataException) { check(true, "A saved general-drama ID cannot be injected into the Hema comic route"); }
        var item = await provider.GetDetailAsync(comic, "41");
        check(item.PlayUrl == "第1集$41-101" && item.Remarks == "8 集 · 公开 1 集" && item.PlayFrom == "公开分集",
            "Only public Hema episodes survive mixed paid, duplicate, foreign and unknown fields");
        var video = await provider.ResolvePlayAsync(comic, "公开分集", "41-101", default);
        check(video.Url == "https://dzzt-video.cbread.cn/f/101.720p.test.mp4" && video.UseHttpProxy && video.ReplaceHeaders &&
            !video.Headers.ContainsKey("Cookie"), "Resolve free video only on the explicitly published HTTPS origin");
        fixture.Withdrawn = true;
        foreach (var id in new[] { "41-101", "41-102", "41-103", "41-104", "41-105", "41-106", "41-107", "41-108", "41-1/../101", "42-101" })
        {
            try { await provider.ResolvePlayAsync(comic, "公开分集", id, default); check(false, "unavailable drama " + id); }
            catch (InvalidDataException) { check(true, "Every drama selection revalidates public access, identity and media: " + id); }
        }
        var web = await provider.GetHomeAsync(red);
        var ranking = await provider.GetCategoryAsync(red, "hot-comic-drama", 2);
        var record = await provider.GetDetailAsync(red, web.List.Single().Id);
        check(web.PageCount == 34 && ranking.Page == 2 && ranking.PageCount == 5 &&
            ranking.List.Single().Id == record.Id && record is { Name: "星河", PlayUrl: "", Picture: "" } &&
            NativeVodProviderRouter.CatalogPage(red, record)?.AbsoluteUri == "https://hongguoduanju.com/detail?series_id=7700000000000000001",
            "Hongguo comic category, chart and official title link handle 19-digit IDs without importing protected players or signed artwork");
        try { await provider.GetCategoryAsync(red, "new-comic-drama", 1); check(false, "unrelated chart"); }
        catch (InvalidDataException) { check(true, "Ignore unrelated charts with a matching URL"); }
        try { await provider.ResolvePlayAsync(red, "", "41-101", default); check(false, "catalog player"); }
        catch (InvalidDataException) { check(true, "Hongguo comic never dispatches Hema media"); }
        comic.Ext = JsonSerializer.SerializeToElement("configured");
        check(!provider.CanHandle(comic) && !NativeVodProviderRouter.AllowsAutomaticTitleSearch(red.Key, red) &&
            ShortDramaCatalogProvider.TitlePage(red, "../other") == null &&
            !provider.CanHandle(new SourceSite { Type = 3, Api = "csp_BookHeMaGuard", Key = "BookHeMa", Name = "小马" }),
            "Short drama providers reject configured selectors, unrelated audiobook services and cross-site title search");
    }

    private sealed class DramaWebFixture : HttpMessageHandler
    {
        internal bool Withdrawn;
        private static string Hema(object body) => "<script id=\"__NEXT_DATA__\" type=\"application/json\">" +
            JsonSerializer.Serialize(new { props = new { pageProps = body } }) + "</script>";
        private static string Red(string route, object body) => "<script>_ROUTER_DATA = " +
            JsonSerializer.Serialize(new { loaderData = new Dictionary<string, object> { [route] = body } }) + ";</script>";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (request.Headers.Contains("Cookie") || request.Headers.Authorization != null) throw new InvalidOperationException();
            var book = new { bookId = "41", bookName = "流星", totalChapterNum = "8",
                bookTypeThree = new[] { new { name = "漫剧" } },
                coverWap = "https://seoali.zqkanshu.com/cppartner/41/41.jpg?t=1100999888777&imageView2/0/w/200/h/267" };
            var other = new { bookId = "42", bookName = "冬日", coverWap = "https://other.invalid/42.jpg" };
            object[] books = [book, book, other];
            const string origin = "https://dzzt-video.cbread.cn/f/";
            object Chapter(int n, string? free, string media) => new { chapterId = 100+n, chapterIndex = n, isCharge = free, chapterVideoVo = new { mp4 = media } };
            var series = new { series_id = "7700000000000000001", series_name = "星河", episode_cnt = 80,
                series_cover = "https://p3-novel.byteimg.com/novel-pic/poster?sig=private", vid_list = new[] { "opaque" } };
            var body = (uri.Host, uri.PathAndQuery) switch
            {
                ("www.kuaikaw.cn", "/browse") => Hema(new { bookList = books, typeThreeId = "", typeName = "全部", page = 1, pages = 3 }),
                ("www.kuaikaw.cn", "/browse/1115-1589" or "/browse/1115-1589/2") =>
                    Hema(new { bookList = books, typeThreeId = "1115-1589", typeName = "漫剧", page = 1, pages = 3 }),
                ("www.kuaikaw.cn", "/drama/42") => Hema(new { bookInfoVo = other }),
                ("www.kuaikaw.cn", "/drama/41") => Hema(new { bookInfoVo = book, chapterList = new object[]
                {
                    Chapter(1, Withdrawn ? "1" : "0", origin + "101.720p.test.mp4"),
                    Chapter(1, Withdrawn ? "1" : "0", origin + "101.720p.test.mp4"),
                    Chapter(2, "1", origin + "102.720p.test.mp4"), Chapter(3, null, origin + "103.720p.test.mp4"),
                    Chapter(4, "0", "https://dzzt-video.cbread.cn.example.net/f/104.720p.mp4"),
                    Chapter(5, "0", origin + "105.720p.mp4?user=private"), Chapter(6, "0", origin + "198.other.mp4"),
                    Chapter(7, "0", "http://dzzt-video.cbread.cn/107.720p.mp4"), Chapter(8, "0", origin + "108.page.html")
                } }),
                ("hongguoduanju.com", "/category/comic-drama") => Red("category_$", new
                {
                    canonicalUrl = uri.AbsoluteUri, categoryRoute = new { contentType = "comic-drama" }, isSuccess = true,
                    recommendList = new[] { series }, pagination = new { pageNum = 1, totalPages = 34 }
                }),
                ("hongguoduanju.com", "/rank/hot-comic-drama?page=2" or "/rank/new-comic-drama") =>
                    Red("rank_" + uri.Segments[^1] + "/page", new
                    {
                        canonicalUrl = uri.AbsoluteUri, rankKey = "comic", content = new { isSuccess = true,
                            rankList = new[] { new { title = "星河", seriesId = series.series_id, episodeCount = 80 } },
                            pagination = new { pageNum = uri.Query.Length > 0 ? 2 : 1, totalPages = 5 } }
                    }),
                ("hongguoduanju.com", "/detail?series_id=7700000000000000001") =>
                    Red("detail_page", new { isSuccess = true, seriesDetail = series }),
                _ => throw new InvalidOperationException("Unexpected public drama request")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static async Task CheckOleAndTangdouAsync(SourceHttpClient http, Action<bool, string> check)
    {
        var provider = new PublishedMacCmsProvider(http);
        var ole = new SourceSite { Type = 3, Key = "Olyy", Api = "csp_OlyyAmns", Name = "🌍┃欧乐┃墙外" };
        var search = await provider.SearchAsync(ole, "a & b", 1);
        check(search.List.Single() is { Id: "88", Name: "夏日", Picture: "" } && search.PageCount == 2,
            "Ole skips VIP, off-site art, malformed and duplicate titles, and escapes search");
        var detail = await provider.GetDetailAsync(ole, "88");
        check(detail is { Name: "夏日", PlayFrom: "欧乐", PlayUrl: "正片$88-1-1#第二集$88-1-2", Content: "回忆" },
            "Ole suppresses page scripts, hidden VIP links, foreign shows and repeated mobile playlists");
        var play = await provider.ResolvePlayAsync(ole, "欧乐", "88-1-1", default);
        check(play.Url == "https://cloud.yuntongclouds.com/clear.m3u8" && play.UseHttpProxy &&
            play.ReplaceHeaders && !play.Headers.ContainsKey("Cookie"), "Ole only accepts a public complete manifest on its own CDN");
        foreach (var id in new[] { "88-1-2", "88-1-3", "88-2-1", "89-1-1", "90-1-1", "../88-1-1" })
        {
            try { await provider.ResolvePlayAsync(ole, "欧乐", id, default); check(false, "Ole stale or restricted episode " + id); }
            catch (InvalidDataException) { check(true, "Ole revalidates free access, matching detail, episode and login status " + id); }
        }
        ole.Header = JsonSerializer.SerializeToElement(new { Cookie = "private" });
        check(!provider.CanHandle(ole), "A configured source cannot be claimed by the fixed Ole public route");
        var index = new PublicIndexProvider(http);
        var sugar = new SourceSite { Type = 3, Key = "HBXingKong4K", Api = "csp_HBTangDouCAT", Name = "糖豆|网站" };
        var list = await index.GetCategoryAsync(sugar, "movie", 1);
        check(list.PageCount == 2 && list.List.Single() is { Name: "极地", Id: "ji-di" } &&
            PublicIndexProvider.TitlePage(sugar, "ji-di/../other") == null && PublicIndexProvider.TitlePage(sugar, "archive") == null,
            "Tangdou limits pagination and title slugs to the public card directory");
        var result = await index.GetDetailAsync(sugar, "ji-di");
        var hash = new string('a', 40);
        check(result is { Name: "极地", Year: "2026", Content: "旅途", Actor: "小满" } &&
            result.PlayUrl == "1 · 正片＃1＄2$magnet:?xt=urn:btih:" + hash &&
            !result.PlayUrl.Contains("tracker"), "Tangdou strips non-visible markup, malformed magnets, trackers and duplicates");
        sugar.Name = "其他";
        check(!index.CanHandle(sugar), "A matching Tangdou API does not replace an unrelated site");
        var hxq = new SourceSite { Type = 3, Key = "Hxq", Api = "csp_HxqAmns", Name = "韩剧┃秒播" };
        var history = await index.ResolvePlayAsync(hxq, "收藏", "https://media.example.invalid/saved.m3u8", default);
        check(history.ReplaceHeaders && history.UseHttpProxy && !history.Headers.ContainsKey("Cookie"),
            "Public Hxq catalog preserves native saved episodes while isolating catalog headers");
        try { await index.ResolvePlayAsync(hxq, "收藏", "http://127.0.0.1/private.mp4", default); check(false, "Hxq local target"); }
        catch (InvalidDataException) { check(true, "Hxq refuses local media from external sources"); }
    }

    private static async Task CheckPublishedDirectoriesAsync(SourceHttpClient http, Action<bool, string> check)
    {
        var provider = new PublishedMacCmsProvider(http);
        await CheckShortDramaCatalogAsync(check);
        await CheckOleAndTangdouAsync(http, check);
        var factory = new SourceSite { Type = 3, Key = "nfgc", Api = "csp_HBNfgcCAT", Name = "奈飞|网站" };
        var home = await provider.GetHomeAsync(factory);
        check(home is { PageCount: 20, Total: 800, UsesFirstCategory: true } &&
            home.Categories[0].Id == "1" && home.List.Single() is { Id: "5", Picture: "" } &&
            JsonSerializer.Deserialize<CmsResponse>(JsonSerializer.Serialize(home))?.UsesFirstCategory == true,
            "Published feed limits match the public window, including cached first category and rejected artwork");
        home.HomeCategoryId = "2";
        check(!home.UsesFirstCategory && !new CmsResponse { Categories = home.Categories }.UsesFirstCategory,
            "An independent dashboard is never silently joined to the first category");
        try { await provider.GetCategoryAsync(factory, "1", 21); check(false, "anonymous cap"); }
        catch (InvalidDataException) { check(true, "never request inaccessible pages beyond the public feed"); }
        var item = await provider.GetDetailAsync(factory, "5");
        check(item.PlayFrom == "蓝光-5$$$蓝光-4" && item.PlayUrl == "正片$5-3-1$$$第1集$5-2-1#第2集$5-2-2" && item.Picture.StartsWith("https://img1.wsyzy.org/", StringComparison.Ordinal),
            "Preserve public line order and valid episodes despite duplicates, foreign tuples, unknown lines and delimiters");
        var result = await provider.ResolvePlayAsync(factory, "蓝光-4", "5-2-1", default);
        check(result.UseHttpProxy && result.ReplaceHeaders &&
              result.Url == "https://v15.wsyzym3u8.com/vod/clear.m3u8" && !result.Headers.ContainsKey("Cookie"),
            "Native route verifies a bounded, complete single-variant program before playback");
        foreach (var id in new[] { "5-2-2", "5-2-3", "5-2-4", "5-2-5", "5-2-6", "5-2-7", "5-2-8",
                     "5-2-9", "5-2-10", "5-2-11", "5-2-12", "5-02-1", "5-2-1/../", "https://invalid.example/" })
        {
            try { await provider.ResolvePlayAsync(factory, "蓝光-4", id, default); check(false, "protected episode " + id); }
            catch (InvalidDataException) { check(true, "restricted, malformed or unverified player rejected: " + id); }
        }
        var anime = new SourceSite { Type = 3, Key = "dmmiku", Api = "csp_YsjCAT", Name = "异世界|动漫" };
        var animeList = await provider.SearchAsync(anime, "a & b", 1);
        var animeItem = await provider.GetDetailAsync(anime, animeList.List.Single().Id);
        check(animeList.PageCount == 2 && animeItem is { Name: "新番", PlayUrl: "" } &&
            NativeVodProviderRouter.CatalogPage(anime, animeItem)?.AbsoluteUri == "https://www.dmmiku.com/index.php/vod/detail/id/7.html" &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch(anime.Key, anime),
            "Anime title pages support escaped search, exclude client downloads and never fabricate a stream for a site ID");
        var korea = new SourceSite { Type = 3, Key = "hanjudada", Api = "csp_HBHanJuDaCAT", Name = "韩剧|网站" };
        var latest = await provider.GetHomeAsync(korea);
        check(latest.Categories.Count == 2 && latest.HomeCategoryId == "127" && latest.List.Single().Id == "31" &&
            !PublishedMacCmsProvider.CanSearch(korea) && (await provider.GetDetailAsync(korea, "31")).Content == "秋日",
            "Year navigation follows the upstream IDs; unsupported anonymous search stays off");
        var asia = new SourceSite { Type = 3, Key = "rjtv", Api = "csp_HBReJuTVCAT", Name = "热剧|日韩" };
        var tv = await provider.GetDetailAsync(asia, "31");
        var episode = await provider.ResolvePlayAsync(asia, tv.PlayFrom, "31-4-2", default);
        check(tv.PlayFrom == "线路乙" && tv.PlayUrl == "第2集$31-4-2" &&
            episode.Url == "https://vod.ffzy-bofang.com/part.m3u8",
            "Reju matches the published tab by sid, even when display order differs from source order");
        var index = new PublicIndexProvider(http);
        var lun = new SourceSite { Key = "MusicAiLunHui", Name = "🎼轮回┃舞曲🎼", Type = 3, Api = "csp_MusicAiLunHuiGuard" };
        var mix = new DjMusicProvider(http);
        var playlist = await mix.GetCategoryAsync(lun, "2", 1);
        check(playlist.PageCount == 2 && playlist.List.Single().Id == "12" &&
            (await mix.GetDetailAsync(lun, "12")).PlayUrl == "试听$dj92:12",
            "LunHui playlists only include official track links and persist portable item numbers");
        var mp3 = await mix.ResolvePlayAsync(lun, "", "dj92:12", default);
        check(mp3.ContentType == "audio/mpeg" && mp3.ReplaceHeaders && mp3.UseHttpProxy &&
            mp3.MusicTitle == "晚风" && new Uri(mp3.Url).Host == "aod.tx.xmcdn.com",
            "A public DJ preview redirect sets its actual audio type without inheriting account headers");
        check(await ThrowsAsync<InvalidDataException>(() => mix.GetDetailAsync(lun, "13")) &&
            await ThrowsAsync<InvalidDataException>(() => mix.ResolvePlayAsync(lun, "", "dj92:14", default)) &&
            await ThrowsAsync<InvalidDataException>(() => mix.ResolvePlayAsync(lun, "", "dj36:12", default)),
            "Deleted songs, unrelated CDN redirects and crossed playlist prefixes are rejected");
        var wabi = new SourceSite { Type = 3, Key = "wbbb", Api = "csp_HBWaBiBaBuCAT", Name = "歪比|网站" };
        var picks = await index.GetHomeAsync(wabi);
        var wabiItem = await index.GetDetailAsync(wabi, picks.List.Single().Id);
        check(picks.Categories.Count == 4 && wabiItem.Name == "远方" && wabiItem.PlayUrl.Length == 0 &&
            PublicIndexProvider.TitlePage(wabi, wabiItem.Id)?.AbsoluteUri == "https://wbbb1.com/detail/77.html",
            "Public Wabi card reopens its own title page without requesting a gated episode");
        foreach (var site in new[] { asia, anime, korea, factory })
        {
            var label = site.Name;
            site.Name = "不同站点";
            check(!provider.CanHandle(site), "similar public keys do not override changed identities");
            site.Name = label;
            site.Ext = JsonSerializer.SerializeToElement("user-defined");
            check(!provider.CanHandle(site) && PublishedMacCmsProvider.TitlePage(site, "1") == null,
                "a repository update with an explicit selector invalidates public mapping and external links");
        }
    }

    private static async Task CheckRepeatedInsertAsync(Action<bool, string> check)
    {
        var origin = new Uri("https://video.example.invalid/vod/index.m3u8");
        const string marker = "#EXT-X-DISCONTINUITY\n";
        const string prefix = "#EXTM3U\n#EXT-X-TARGETDURATION:25\n#EXT-X-MEDIA-SEQUENCE:0\n";
        const string insert = "#EXTINF:2,\n../other/part1.ts\n#EXTINF:2,\n../other/part2.ts\n";
        const string first = "#EXTINF:25,\nfirst.ts\n";
        const string second = "#EXTINF:25,\nsecond.ts\n";
        const string end = "#EXT-X-ENDLIST\n";
        const string sample = prefix + first + marker + insert + marker + second + marker + insert + end;
        var repeated = HlsRepeatFilter.Inspect(origin, sample);
        check(repeated is { Verified: false, OriginalMs: 58000, CleanMs: 50000 } &&
            repeated.Repeats.SequenceEqual([new HlsRepeat(25000, 29000), new HlsRepeat(54000, 58000)]) &&
            repeated.Resume(43000, 58000, true) == (43000L, 58000L),
            "A repeated bumper, even one at EOF, does not prove advertising or change the resume time");
        try { _ = repeated!.Apply(); check(false, "Unverified insert was removed"); }
        catch (InvalidOperationException) { check(true, "Unverified runs cannot be automatically removed"); }
        foreach (var changed in new[] {
            sample.Replace(end, ""), sample.Replace(second, ""), sample.Replace(marker, ""),
            sample.Replace(second + marker + insert, second + marker + insert.Replace("part2", "different")),
            sample.Replace(second + marker + insert, second + marker + insert.Replace(":2,", ":3,")),
            sample.Replace("part2.ts", "part2.ts?signature=x"), sample.Replace("part1.ts", "part1.m4s"),
            sample.Replace(first, "#EXT-X-KEY:METHOD=AES-128,URI=\"content.key\"\n" + first),
            sample.Replace(insert, "#EXT-X-KEY:METHOD=NONE,URI=\"unexpected\"\n" + insert),
            sample.Replace(first, "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"main\"\n" + first),
            sample.Replace(first, "#EXT-X-MAP:URI=\"init.mp4\"\n" + first),
            sample.Replace(first, "#EXT-X-BYTERANGE:1234@4\n" + first),
            sample.Replace(first, "#EXT-X-PART:DURATION=0.1,URI=\"part.ts\"\n" + first),
            sample.Replace(first, "#EXT-X-START:TIME-OFFSET=4\n" + first),
            sample.Replace(first, "#EXT-X-GAP\n" + first),
            sample.Replace(first, first + marker + marker), sample.Replace("25,", "5,"),
            sample.Replace("other/", "vod/"), sample + first, sample + end
        })
            check(HlsRepeatFilter.Inspect(origin, changed) == null, "Changed, mixed, protected and ambiguous repeated segments are kept");
        check(HlsRepeatFilter.Inspect(origin, sample.Replace(insert, "#EXT-X-KEY:METHOD=NONE\n" + insert)) is { Verified: false } &&
            HlsRepeatFilter.Inspect(new Uri(origin, "?token=x"), sample) == null,
            "Only an exact clear declaration can be treated as unencrypted");
        var enabled = true;
        using var proxy = new CloudMediaProxy(cleanHls: () => enabled);
        using var http = new HttpClient();
        var url = proxy.Register(new CloudPlayResult(origin.AbsoluteUri, new Dictionary<string, string>()), null, 1, 1, sample);
        var body = await http.GetStringAsync(url);
        var timeline = proxy.GetVodTimeline(url)!;
        check(body.Split("#EXTINF:").Length == 7 && proxy.GetCleanupReport(url) == null && timeline.DurationMs == 58000 &&
            timeline.SkipTarget(24999, 58000) == 0 && timeline.SkipTarget(25000, 58000) == 29000 &&
            timeline.SkipTarget(28500, 58000) == 0 && timeline.SkipTarget(29000, 58000) == 0 &&
            timeline.SkipTarget(27100, 45000) == 0 && timeline.SkipTarget(56000, 58000) == 0,
            "Unknown repeats keep every segment. A manual jump stays inside the current VOD and never crosses EOF");
        var auxiliary = new HlsVodTimeline(58000, []);
        var shared = auxiliary.ForPlayback(timeline, true);
        check(shared.Repeats == null && shared.DiscontinuitiesMs.SequenceEqual(timeline.DiscontinuitiesMs) &&
            timeline.ForPlayback(auxiliary, true).Repeats == null && timeline.ForPlayback(timeline, false).Repeats != null &&
            auxiliary.ForPlayback(timeline, false).Repeats == null,
            "A second rendition keeps the discontinuity clock but cannot borrow a manual skip from a different playlist");
        enabled = false;
        var original = await http.GetStringAsync(url);
        check(original == body && proxy.GetVodTimeline(url)?.Repeats == null,
            "Disabling cleanup removes the repeat action from a subsequent read");
        proxy.ReleaseAddress(url);
        check(proxy.GetVodTimeline(url) == null, "Released media never shares its intermission map");
    }

    private static async Task CheckRenderedFeedAsync(Action<bool, string> check)
    {
        var left = new SourceSite { Type = 3, Key = "kanju", Name = "看剧|软件", Api = "csp_HBKanJuAICAT" };
        var right = new SourceSite { Type = 3, Key = "dongpian", Name = "懂片|软件", Api = "csp_HBDongPianCAT" };
        var key = "av_" + new string('a', 79);
        var poster = "https://gimg0.baidu.com/gimg/app=2001&n=0&g=0n&fmt=webp&src=img.baipiaozhe.com/assets/images/ab/" +
            new string('1', 64) + ".webp";
        var body = $$"""
            <section><h2 class="home-section-title">今日推荐</h2><div class="home-feed-rail">
            <article class="home-feed-card"><a class="home-feed-card-link" href="/player/{{key}}">
            <img src="{{poster}}"><h3 class="home-feed-card-title">作品<script>垃圾</script></h3>
            <span class="home-feed-card-status">第六集</span><p class="home-feed-card-meta">2025 · 动画</p></a></article>
            <article class="home-feed-card"><a class="home-feed-card-link" href="/player/{{key}}?token=invalid">
            <h3 class="home-feed-card-title">无效</h3></a></article>
            <article class="home-feed-card"><a class="home-feed-card-link" href="https://other.invalid/player/{{key}}">
            <h3 class="home-feed-card-title">外站</h3></a></article></div></section>
            <section class="home-watch-calendar-group"><div class="home-watch-calendar-group-header"><h3>动漫</h3></div>
            <a class="home-watch-calendar-item-link" href="/player/av_{{new string('b', 79)}}">
            <div class="home-watch-calendar-item-copy"><h4>明天</h4><p>更新中</p></div>
            <img src="{{poster}}?src=http://example.invalid/"></a></section>
            """;
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var provider = new RenderedFeedProvider((uri, ready, token) =>
        {
            if (uri.AbsoluteUri is not ("https://kanju30.com/" or "https://dongpian13.com/") ||
                !ready.Contains("home-feed-card-title")) throw new InvalidDataException();
            return ++reads == 1 ? pending.Task : Task.FromResult<string?>(body);
        });
        var stale = provider.GetHomeAsync(left);
        var home = await provider.GetHomeAsync(left);
        pending.SetResult(body.Replace("作品", "旧片"));
        _ = await stale;
        var item = home.List.Single();
        check(left.IsSupported && right.IsSupported && NativeVodProviderRouter.DynamicCatalog(left) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch(left.Key, left) && item.Name == "作品" &&
            item.Picture == poster && item.TypeName == "动画" && item.Year == "2025" && item.Remarks == "第六集" &&
            home.UsesFirstCategory && home.Categories.Count == 2, "Two verified public feeds use visible metadata and fixed artwork keys");
        item.Name = "";
        var detail = await provider.GetDetailAsync(left, item.Id);
        var week = (await provider.GetCategoryAsync(left, "本周追剧", 1)).List.Single();
        check(reads == 2 && detail.Name == "作品" && detail.PlayUrl.Length == 0 &&
            NativeVodProviderRouter.CatalogPage(left, detail)?.AbsoluteUri == "https://kanju30.com/player/" + key &&
            week.Name == "明天" && week.TypeName == "动漫" && week.Picture.Length == 0 && week.Remarks == "更新中" &&
            (await provider.GetCategoryAsync(left, "本周追剧", 2)).List.Count == 0,
            "A stale feed cannot overwrite a fresh snapshot, mutate detail or turn a link into a playable item");
        var other = (await provider.GetHomeAsync(right)).List.Single();
        check(RenderedFeedProvider.TitlePage(right, item.Id) == null && other.Id != item.Id &&
            NativeVodProviderRouter.CatalogPage(right, other)?.IdnHost == "dongpian13.com" &&
            await ThrowsAsync<InvalidDataException>(() => provider.GetDetailAsync(left, "kanju:../player/x")),
            "Public title links bind both origin and opaque ID");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        check(await ThrowsAsync<OperationCanceledException>(() => provider.GetDetailAsync(left, item.Id, cancel.Token)),
            "Cached public title reads honor cancellation");
        left.Ext = JsonSerializer.SerializeToElement("replacement");
        right.Name = "其他软件";
        check(!provider.CanHandle(left) && !provider.CanHandle(right) && RenderedFeedProvider.TitlePage(left, item.Id) == null,
            "Changed public feed identity never inherits a fixed origin");
    }

    private static async Task CheckScheduleAsync(Action<bool, string> check)
    {
        var site = new SourceSite { Type = 3, Key = "SportAiGuaZi", Api = "csp_SportAiGuaZiGuard", Name = "🌐瓜子┃体育🌐" };
        const string html = """
            <section class="match-list">
              <div class="match-item">
                <div class="match-info"><span>12-15 07:30</span><span>联赛</span></div>
                <div class="team">绿队</div><div class="score">1 - 0</div><div class="team">红队</div>
                <div class="match-actions">直播中</div>
              </div>
              <div class="match-item"><div class="team"><span class="team-name">西队</span></div>
                <div class="match-details"><div class="time">19:30</div><div class="league">杯赛</div></div>
                <div class="team">东队</div>未开赛</div>
              <div class="match-item"><div class="team">残缺</div>已完赛</div>
            </section>
            """;
        var earlier = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var renders = 0;
        check(site.IsSupported, "The Guazi schedule can be selected without an external adapter");
        var schedule = new GuaziScheduleProvider((page, selector, token) =>
        {
            if (page.AbsoluteUri != "https://gz360.tv/sport" || !selector.StartsWith(".match-list"))
                throw new InvalidOperationException();
            return ++renders == 1 ? earlier.Task : Task.FromResult<string?>(html.Replace("1 - 0", "2 - 0"));
        });
        var pending = schedule.GetHomeAsync(site);
        var current = await schedule.GetHomeAsync(site);
        earlier.SetResult(html);
        var old = await pending;
        var selected = current.List.First();
        check(current.UsesFirstCategory && current.Categories.Count == 3 && current.List.Count == 2 &&
            selected.Id == old.List.First().Id && (await schedule.GetCategoryAsync(site, "soon", 1)).List.Single().Name == "西队 vs 东队",
            "A score change keeps the same match ID across renders and invalid fixtures are excluded");
        selected.Content = "";
        var detail = await schedule.GetDetailAsync(site, selected.Id);
        check(renders == 2 && detail.Content.Contains("2 - 0") && detail.PlayUrl.Length == 0 &&
            NativeVodProviderRouter.CatalogPage(site, detail)?.AbsoluteUri == "https://gz360.tv/sport",
            "An earlier schedule must not overwrite a later refresh or share mutable cards");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        check(await ThrowsAsync<OperationCanceledException>(() => schedule.GetCategoryAsync(site, "live", 1, cancel.Token)) &&
            await ThrowsAsync<InvalidDataException>(() => schedule.GetDetailAsync(site, "https://example.invalid/")),
            "Schedule cache respects cancellation and opaque IDs");
        site.Name = "🌐瓜子┃秒播🌐";
        check(!schedule.CanHandle(site) && GuaziScheduleProvider.TitlePage(site, selected.Id) == null,
            "The on-demand service never inherits a sports directory");
    }

    private static async Task CheckDiyCmsAsync(DatabaseService database, Action<bool, string> check)
    {
        var site = new SourceSite { Api = "csp_DiyVodGuard", Type = 3, Key = "DiyVod", Name = "👁Vod┃DIY👁️", RepositoryUrl = "https://repo.example.org/a" };
        var other = new SourceSite { Api = site.Api, Type = 3, Key = site.Key, Name = site.Name, RepositoryUrl = "https://repo.example.org/b" };
        var handler = new DiyFixture();
        using var provider = new DiyVodProvider(database, new SourceHttpClient(handler));
        var key = DiyVodProvider.Setting(site);
        var api = "https://cms.example.org/api.php/provide/vod/";
        await database.SetSettingAsync(key, "");
        check(site.IsSupported && provider.CanHandle(site) && provider.Endpoint(site) == null &&
            DiyVodProvider.Setting(other) != key && !provider.CanHandle(new SourceSite
            { Api = site.Api, Type = 3, Key = site.Key, Name = site.Name, Ext = JsonSerializer.SerializeToElement(api) }),
            "DIY is user-configured per repository and never accepts a repository-supplied address");
        try { await provider.GetHomeAsync(site); check(false, "empty DIY"); }
        catch (SiteUnavailableException) { check(handler.Calls == 0, "An unconfigured DIY row cannot make a request"); }
        check(DiyVodProvider.Normalize(api) == api && new[] { "http://cms.example.org/api", "https://127.0.0.1/a",
            "https://10.1.1.3/a", "https://host.local/api", "https://user@cms.example.org/a", api + "?key=q", api + "#x",
            "https://cms.example.org:8080/api", "file:///etc/x", "https://localhost/a" }.All(x => DiyVodProvider.Normalize(x) == null),
            "DIY accepts a public queryless HTTPS interface, without credentials or LAN addresses");
        await database.SetSettingAsync(key, api);
        var home = await provider.GetHomeAsync(site);
        var card = home.List.Single();
        var category = home.Categories.Single();
        var list = await provider.GetCategoryAsync(site, category.Id, 2);
        var search = await provider.SearchAsync(site, "foo & bar", 3);
        var detail = await provider.GetDetailAsync(site, card.Id);
        check(card.Id == detail.Id && card.Id.EndsWith(":7") && card.PlayUrl == "" && card.Picture == "" &&
            category.Id.EndsWith(":1") && list.Page == 2 && search.Page == 3 && search.List.Single().Id == card.Id &&
            detail.PlayUrl.StartsWith("第 1 集$diy:") && !detail.PlayUrl.Contains("https") && !detail.PlayUrl.Contains('#'),
            "DIY scopes categories, searches and titles to the CMS, preserving pages and dropping unsafe episodes");
        var episode = detail.PlayUrl.Split('$')[1];
        var play = await provider.ResolvePlayAsync(site, "高清", episode, default);
        check(play.Url == "https://video.example.org/2.m3u8" && play.ReplaceHeaders && handler.Calls == 5,
            "DIY playback refreshes a scoped episode before returning its public media URL");
        handler.Swap = true;
        try { await provider.ResolvePlayAsync(site, "高清", episode, default); check(false, "moved episode"); }
        catch (InvalidDataException) { check(true, "DIY never plays the wrong episode after reordering"); }
        handler.DuringRead = () => database.SetSettingAsync(key, "https://changed.example.org/api");
        try { await provider.GetHomeAsync(site); check(false, "old in-flight CMS"); }
        catch (InvalidOperationException) { check(true, "Changing the endpoint invalidates in-flight requests"); }
        try { await provider.GetDetailAsync(site, card.Id); check(false, "old id"); }
        catch (InvalidDataException) { check(handler.Calls == 7, "Changing the endpoint rejects old IDs before dispatch"); }
        await database.SetSettingAsync(key, "");
    }

    private sealed class DiyFixture : HttpMessageHandler
    {
        internal bool Swap;
        internal int Calls;
        internal Func<Task>? DuringRead;
        private int _details;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var url = request.RequestUri!;
            if (url.Host != "cms.example.org" || request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization"))
                throw new InvalidDataException("Unexpected CMS request");
            if (DuringRead != null) await DuringRead();
            var page = url.Query switch
            {
                "?ac=class" => 1,
                "?ac=videolist&pg=2&t=1" => 2,
                "?ac=videolist&wd=foo%20%26%20bar&pg=3" => 3,
                "?ac=videolist&ids=7" => 0,
                _ => throw new InvalidDataException("Unexpected DIY query " + url.Query)
            };
            var play = page == 0 ? $"第 {(Swap ? 2 : 1)} 集$https://video.example.org/{++_details}.m3u8#x$https://127.0.0.1/a.mp4" : "bad";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                page, @class = new object?[] { null, new { type_id = 1, type_name = "电影" } },
                list = new object?[] { null, new { vod_id = 7, vod_name = "测试", vod_pic = "https://10.0.0.2/1.png",
                    vod_play_from = "高清", vod_play_url = play } }
            })) };
        }
    }

    private static async Task CheckSportsRoomsAsync(SourceHttpClient http, Action<bool, string> check)
    {
        var provider = new SportsRoomProvider(http);
        var coffee = new SourceSite { Key = "KafLive", Api = "csp_KafLiveAmns", Name = "🏆┃咖啡┃体育", Type = 3 };
        var kqt = new SourceSite { Key = "SportAiKanQiuTong", Api = "csp_SportAiKanQiuTongGuard", Name = "🌐球通┃体育🌐", Type = 3 };
        check(coffee.IsSupported && kqt.IsSupported, "Live schedules are not marked unsupported in the site picker");
        var home = await provider.GetHomeAsync(coffee);
        check(home.List.Count == 2 && home.UsesFirstCategory && home.List[0].Id == "81-7" &&
            home.List[0].Picture == "https://kafeizhibo.cc/static/screenshots/match.jpg" &&
            (await provider.GetCategoryAsync(coffee, "1", 1)).List.Single().Name == "半决赛" &&
            !JsonSerializer.Serialize(home).Contains("stream_url"), "Live cards group alternate commentators by active event and filter by sport");
        var detail = await provider.GetDetailAsync(coffee, "81-7");
        check(detail.PlayFrom == "现场$$$原声" && detail.PlayUrl == "直播$81-7$$$直播$81-11" &&
            !JsonSerializer.Serialize(detail).Contains("txSecret") && NativeVodProviderRouter.IsLiveRoom(coffee) &&
            NativeVodProviderRouter.CatalogPage(coffee, detail) == null, "Save event+room references only, never stream URLs");
        var live = await provider.ResolvePlayAsync(coffee, "现场", "81-7", default);
        check(live.ReplaceHeaders && live.UseHttpProxy && live.Url == "https://hdl4.hzzdkj.cn/live/game.m3u8" &&
            !live.Headers.ContainsKey("Cookie"), "Resolve only the currently assigned live match under the public origin");
        var webpage = await provider.GetDetailAsync(coffee, "82-12");
        check(webpage.PlayUrl.Length == 0 && NativeVodProviderRouter.CatalogPage(coffee, webpage)?.AbsoluteUri ==
            "https://kafeizhibo.cc/pc/room/12", "Unverified channels have an original page, never a direct line");
        foreach (var id in new[] { "81-12", "82-7", "81-9", "81-7-1", "81-07", "81-7/../", "83-13", "84-14" })
            check(await ThrowsAsync<InvalidDataException>(() => provider.ResolvePlayAsync(coffee, "现场", id, default)),
                "Reject switched, forged or expired event: " + id);
        check(await ThrowsAsync<InvalidDataException>(() => provider.ResolvePlayAsync(coffee, "另一频道", "81-7", default)),
            "Commentator change is not silently applied");
        var page = await provider.GetHomeAsync(kqt);
        var match = await provider.GetDetailAsync(kqt, page.List.Single().Id);
        check(page.PageCount == 2 && match.Name == "联赛" && match.PlayUrl == "" &&
            NativeVodProviderRouter.CatalogPage(kqt, match)?.AbsoluteUri == "https://kanqiutong.cc/live/room/368" &&
            await ThrowsAsync<InvalidDataException>(() => provider.ResolvePlayAsync(kqt, "", "99-368", default)) &&
            await ThrowsAsync<InvalidDataException>(() => provider.GetDetailAsync(kqt, "98-368")),
            "Sign-in and subscription prompts stay on Kqt. Never follow push or pull fields");
        coffee.Ext = JsonSerializer.SerializeToElement("switched");
        kqt.Name = "咖啡";
        check(!provider.CanHandle(coffee) && !provider.CanHandle(kqt) && SportsRoomProvider.TitlePage(kqt, "99-368") == null,
            "Refuse updated or mismatched sports selectors");
    }

    private static async Task CheckPublicIndexesAsync(SourceHttpClient http, Action<bool, string> check)
    {
        var index = new PublicIndexProvider(http);
        var hxq = new SourceSite { Key = "Hxq", Type = 3, Api = "csp_HxqAmns", Name = "🚀┃韩剧┃秒播" };
        check(PublicIndexProvider.Supports(hxq) && !PublicIndexProvider.CanSearch(hxq) &&
            PublicIndexProvider.TitlePage(hxq, "abc0123456789")?.Host == "www.hanxiaoquan.com",
            "Hxq uses the public series index only for its exact row and retains its original title page");
        var fan = new SourceSite { Key = "WexHanXiaoQuan", Name = "韩剧┃秒播", Type = 3, Api = "csp_WexAiHanXiaoQuanGuard" };
        var drama = (await index.GetHomeAsync(fan)).List.Single();
        check(drama is { Id: "abc0123456789", Picture: "", Name: "微光" } &&
            PublicIndexProvider.TitlePage(fan, drama.Id)?.AbsoluteUri == "https://www.hanxiaoquan.com/hxqdramas/abc0123456789" &&
            !PublicIndexProvider.CanSearch(fan) && !NativeVodProviderRouter.AllowsAutomaticTitleSearch(fan.Key, fan),
            "public index checks original series origin, ID, poster suffix and search capability");
        check((await index.GetDetailAsync(fan, drama.Id)) is { Name: "微光", PlayUrl: "", Content: "简介" } &&
            PublicIndexProvider.TitlePage(fan, "../other") == null, "public series detail never exposes a browser page as a playable line");
        fan.Header = JsonSerializer.SerializeToElement(new { Referer = "https://example.invalid/" });
        check(!index.CanHandle(fan), "explicit headers opt out of public mappings");
        var bot = new SourceSite { Key = "AiBot", Name = "爱看┃采集", Type = 3, Api = "csp_AiBotAmns" };
        await index.GetHomeAsync(bot);
        check((await index.GetDetailAsync(bot, "9")).Name == "星空", "restricted title uses the listing from this instance only");
        try { await index.GetDetailAsync(new SourceSite { Key = bot.Key, Type = 3, Name = bot.Name, Api = bot.Api }, "9");
            check(false, "public index card isolation"); }
        catch (InvalidDataException) { check(true, "public index card isolation"); }
        var snail = new SourceSite { Key = "蜗牛", Type = 3, Name = "蜗牛", Api = "csp_AiNewWoNiu4KGuard" };
        var movie = await index.GetCategoryAsync(snail, "1", 1);
        check(movie.PageCount == 2 && movie.List.Single().Id == "7" && PublicIndexProvider.CanSearch(snail) &&
            (await index.GetDetailAsync(snail, "7")).PlayUrl == "", "snail has true pagination without promoting locked shares");
        var port = new SourceSite { Key = "dyg", Type = 3, Name = "电影港", Api = "csp_HBDianYingGCAT" };
        var record = await index.GetDetailAsync(port, "ys/20260101/123");
        check(record.PlayUrl == "1 · 高清$magnet:?xt=urn:btih:" + new string('a',40) && PublicIndexProvider.TitlePage(port,"ys/../../other") == null,
            "magnet index restricts details, strips tracker parameters and deduplicates hashes");
        var station = new SourceSite { Key = "HB36DJ", Type = 3, Name = "摇滚|歌曲", Api = "csp_HB36DJCAT" };
        var dj = new DjMusicProvider(http);
        var track = (await dj.GetHomeAsync(station)).List.Single();
        var tune = await dj.GetDetailAsync(station, track.Id);
        var audible = await dj.ResolvePlayAsync(station, "", "dj36:42", default);
        check(tune.PlayUrl == "试听$dj36:42" && audible.UseHttpProxy && audible.MusicTitle == "乐曲" &&
            new Uri(audible.Url).Host == "tn2.72djapp.cn", "preview only renews its public session at playback");
        try { await dj.GetDetailAsync(station, "43"); check(false, "reject offsite DJ URL"); }
        catch (InvalidDataException) { check(true, "reject offsite DJ URL"); }
        var anime = new SourceSite { Key = "DMmodu", Type = 3, Name = "魔都┃动漫", Api = "csp_DMmoduAmns" };
        var modu = new ModuAnimeProvider(http);
        var listings = await modu.GetHomeAsync(anime);
        check(listings.Categories.Count == 5 && listings.List.Single() is { Id: "999", PlayUrl: "" } &&
            (await modu.SearchAsync(anime, "动画", 1)).List.Count == 1, "Modu filters mixed categories before rendering");
        check((await modu.GetDetailAsync(anime,"999")).PlayUrl == "第一集$https://play.modujx10.com/a/index.m3u8",
            "Modu publishes only scoped HLS episodes");
        try { await modu.GetDetailAsync(anime, "998"); check(false, "reject unrelated animation IDs"); }
        catch (InvalidDataException) { check(true, "reject unrelated animation IDs"); }
        check(!modu.CanHandle(new SourceSite { Api = anime.Api, Type = 3, Name = anime.Name, Key = "other" }) &&
              !WoggNativeProvider.Supports(new SourceSite { Api = "csp_WobgAmns", Type = 3, Key = "hbWobg", Name = "虎斑", Ext = JsonSerializer.SerializeToElement("custom") }),
            "unrelated keys and private selectors stay with their original provider");
        var giriSite = new SourceSite { Key = "giri", Type = 3, Name = "吉里|动漫", Api = "csp_HBAnimeGiriCAT" };
        var giri = new GiriVodProvider(http);
        var second = await giri.SearchAsync(giriSite, "abc", 2);
        check(second.PageCount == 3 && second.List.Single() is { Id: "7", PlayUrl: "", Picture: "" },
            "Giri keyword, offset pagination and untrusted artwork");
        var animation = await giri.GetDetailAsync(giriSite, "7");
        check(animation is { PlayFrom: "简中$$$繁中", PlayUrl: "01$https://akua.girigirilove.com/a.m3u8$$$01$https://akua.girigirilove.com/b.m3u8" } &&
            (await giri.GetDetailAsync(giriSite, "8")).PlayUrl == "", "Giri retains tracks and rejects restricted or offsite media");
        try { await giri.ResolvePlayAsync(giriSite, "", "https://akua.girigirilove.com.invalid/a.m3u8", default); check(false, "Giri rejects stale host"); }
        catch (InvalidDataException) { check(true, "Giri rejects stale host"); }
        var bus = new SourceSite { Key = "DMbus", Type = 3, Name = "贝斯┃动漫", Api = "csp_DMbusAmns" };
        var pansoo = new SourceSite { Key = "SoAiPanSoo", Type = 3, Name = "九七", Api = "csp_SoAiPanSooGuard" };
        var kaka = new SourceSite { Key = "SoKaKa", Type = 3, Name = "卡卡", Api = "csp_SoKaKaGuard" };
        check((await index.GetHomeAsync(bus)).List.Single().Id == "31" && (await index.GetDetailAsync(bus, "31")).PlayUrl == "" &&
            PublicIndexProvider.CanSearch(bus), "Bus excludes navigation links and embedded HTML players");
        var panResult = await PanSooVodProvider.QueryAsync(http, pansoo, "test-only-fixture", "one & two", 2, default);
        check(!index.CanHandle(pansoo) && NativeVodProviderRouter.IsSearchOnly(pansoo) && panResult.PageCount == 3 &&
            panResult.List.Single().Name == "测试" && panResult.List[0].Id.Contains("pan.quark.cn/s/"),
            "97 PanSoo API is search-only, respects pagination, filters unsupported links and deduplicates shares");
        try { await PanSooVodProvider.QueryAsync(http, pansoo, "test-only-fixture", "quota", 1, default); check(false, "quota"); }
        catch (InvalidOperationException ex) { check(ex.Message.Contains("限制"), "97 PanSoo reports HTTP 429 without exposing credentials"); }
        check((await index.GetDetailAsync(kaka, "31")).PlayUrl.Contains("pan.quark.cn/s/") &&
            (await index.GetDetailAsync(kaka, "32")).PlayUrl == "", "KaKa promotes only validated cloud shares");
        var flowers = new SourceSite { Key = "huazi", Type = 3, Name = "花子|动漫", Api = "csp_HBAnimeHuaziCAT" };
        var huazi = new HuaziCatalogProvider(http);
        check((await huazi.GetHomeAsync(flowers)).List.Single().Id == "31" && (await huazi.GetDetailAsync(flowers,"31")).PlayUrl == "" &&
            HuaziCatalogProvider.TitlePage(flowers,"31/other") == null, "Huazi identifiers are metadata only");
        var resetError = new HttpRequestException(HttpRequestError.ConnectionError);
        check(CloudMediaProxy.CanRetryBeforeHeaders(HttpMethod.Get, resetError, default) &&
            !CloudMediaProxy.CanRetryBeforeHeaders(HttpMethod.Get, resetError, new CancellationToken(true)) &&
            !CloudMediaProxy.CanRetryBeforeHeaders(HttpMethod.Post, resetError, default) &&
            !CloudMediaProxy.CanRetryBeforeHeaders(HttpMethod.Get, new HttpRequestException(HttpRequestError.SecureConnectionError), default) &&
            !CloudMediaProxy.CanRetryBeforeHeaders(HttpMethod.Head, new HttpRequestException("blocked", null, HttpStatusCode.Forbidden), default),
            "only transient connection failure before headers permits replay");
    }

    private static async Task CheckCatalogExtensionsAsync(Action<bool, string> check)
    {
        var site = new SourceSite { Type = 3, Key = "livebili", Name = "直播", Api = "csp_HBLiveAiCAT" };
        using var http = new SourceHttpClient(new LiveCatalogFixture());
        var live = new BilibiliLiveVodProvider(http);
        check(live.CanHandle(site) && live.CanHandle(new SourceSite { Type = 3, Api = "csp_BiliveAmns" }) &&
            live.CanHandle(new SourceSite { Type = 3, Api = "csp_LiveAiBiLiGuard" }) &&
            !live.CanHandle(new SourceSite { Type = 3, Api = site.Api, Key = "livehuya" }),
            "Bilibili live aliases do not claim unrelated HBLiveAiCAT rooms");
        var home = await live.GetHomeAsync(site);
        var search = await live.SearchAsync(site, "音乐", 1);
        var detail = await live.GetDetailAsync(site, home.List.Single().Id);
        var play = await live.ResolvePlayAsync(site, "", detail.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(search.List.Single().Name == "音乐直播" && detail.PlayUrl == "进入直播间$bili-room:456" &&
            play.Url == "https://e.bilivideo.com/show.m3u8" && play.ReplaceHeaders,
            "live detail persists room identity, not transient credentials, selects trusted HLS");
        var liveOrigin = new Uri("https://live.bilivideo.com/room/index.m3u8");
        string[] Window(long start) => (new[] { "#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-ALLOW-CACHE:NO",
                "#EXT-X-MEDIA-SEQUENCE:" + start, "#EXT-X-TARGETDURATION:6" })
            .Concat(Enumerable.Range(0, 3).SelectMany(i => new[] {
                $"#EXT-X-PROGRAM-DATE-TIME:2026-12-14T00:00:{i * 5:D2}.000Z", "#EXTINF:5,", (start + i) + ".ts" })).ToArray();
        long opening = -1;
        var initial = Window(55);
        CloudMediaProxy.SelectLiveOpeningWindow(initial, liveOrigin, ref opening);
        var repeat = Window(55);
        CloudMediaProxy.SelectLiveOpeningWindow(repeat, liveOrigin, ref opening);
        var rolling = Window(56);
        CloudMediaProxy.SelectLiveOpeningWindow(rolling, liveOrigin, ref opening);
        check(initial.SequenceEqual(repeat) && initial.Contains("#EXT-X-MEDIA-SEQUENCE:56") && !initial.Contains("55.ts") &&
            initial.Contains("56.ts") && initial.Contains("57.ts") && rolling.SequenceEqual(Window(56)),
            "Bilibili starts inside the live window while repeated reads and future sequences stay stable");
        var untouched = true;
        foreach (var extra in new[] { "#EXT-X-ENDLIST", "#EXT-X-DISCONTINUITY", "#EXT-X-KEY:METHOD=AES-128", "#EXT-X-BYTERANGE:32",
                                      "#EXT-X-MAP:URI=init.mp4", "#EXT-X-START:TIME-OFFSET=5" })
        {
            var complex = Window(55).Append(extra).ToArray();
            var original = complex.ToArray();
            CloudMediaProxy.SelectLiveOpeningWindow(complex, liveOrigin, ref opening);
            untouched &= complex.SequenceEqual(original);
        }
        var foreign = Window(55);
        CloudMediaProxy.SelectLiveOpeningWindow(foreign, new Uri("https://unrelated.example.com/x.m3u8"), ref opening);
        check(untouched && foreign.SequenceEqual(Window(55)), "complex playlists, on-demand titles and other networks preserve every segment");
        var ended = await live.GetDetailAsync(site, "654");
        check(ended.PlayUrl.Length == 0 && ended.Remarks == "未开播", "an offline room has no invented playable episode");
        using var directory = new LiveDirectoryVodProvider(http);
        var huya = new SourceSite { Type = 3, Key = "livehuya", Api = site.Api };
        var douyu = new SourceSite { Type = 3, Key = "livedouyu", Api = site.Api };
        check(NativeVodProviderRouter.IsLiveRoom(huya) && NativeVodProviderRouter.IsLiveRoom(site) &&
            !directory.CanHandle(site) && directory.CanHandle(huya) && directory.CanHandle(douyu) &&
            directory.CanHandle(new SourceSite { Type = 3, Api = "csp_LiveAiDouYuGuard" }) &&
            directory.CanHandle(new SourceSite { Type = 3, Api = "csp_HuyaLiveAmns" }),
            "shared room classes require a specific live platform");
        var rooms = await directory.GetHomeAsync(huya);
        check(rooms.PageCount == 3 && rooms.List.Single().Id == "456" &&
            (await directory.SearchAsync(huya, "测试", 1)).List.Single().Actor == "测试",
            "Huya exposes public rooms with paging and filters paid entries");
        var room = await directory.GetDetailAsync(huya, "456");
        var media = await directory.ResolvePlayAsync(huya, "", room.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(room.PlayUrl == "进入直播间$huya-room:456" && media.Url == "https://ok.hls.huya.com/src/room.m3u8?test=1" &&
            media.ReplaceHeaders, "Huya ignores foreign hosts and rejected or invalid manifests before returning a verified HLS stream");
        check(await ThrowsAsync<InvalidDataException>(() => directory.GetDetailAsync(huya, "456/../other")) &&
            await ThrowsAsync<InvalidDataException>(() => directory.GetDetailAsync(huya, "555")),
            "Huya room IDs are numeric and private rooms cannot start");
        var room2 = await directory.GetDetailAsync(douyu, (await directory.GetHomeAsync(douyu)).List.Single().Id);
        check(room2.Remarks == "仅目录" && room2.PlayUrl.Length == 0 &&
            await ThrowsAsync<InvalidDataException>(() => directory.ResolvePlayAsync(douyu, "", "huya-room:456", CancellationToken.None)),
            "Douyu directory does not invent episodes or dispatch another platform");
        var bus = new SourceSite { Type = 3, Key = "巴士", Api = "csp_Dm84CAT" };
        var busDetail = SpiderVodClient.PostProcess(bus, new CmsResponse
        { List = [new VodItem { Id = "1.html", Name = "一", PlayFrom = "站内", PlayUrl = "1$/p/1-1-1.html" }] }, action: "detail");
        check(SpiderCatalog.IsAvailable(bus.Api) && SpiderCatalog.IsBuiltIn(bus.Api) &&
            SpiderCatalog.BuiltInAlias(bus.Api, default) == "csp_Dm84" &&
            SpiderCatalog.BuiltInAlias("csp_OtherCAT", default) == null &&
            SpiderCatalog.BuiltInAlias(bus.Api, JsonSerializer.SerializeToElement("custom")) == null &&
            busDetail.List.Single() is { PlayFrom: "", PlayUrl: "", Remarks: "仅目录" },
            "DM84 uses the bundled catalogue only for the known empty extension and offers no iframe as direct media");
        var bt = new SourceSite { Type = 3, Key = "鼻涕", Name = "大鼻涕|网站", Api = "csp_WexbttwoCAT" };
        check(HtmlVodProvider.Supports(bt) && !HtmlVodProvider.Supports(new SourceSite { Type = 3, Key = "other", Api = bt.Api }) &&
            !HtmlVodProvider.Supports(new SourceSite { Type = 3, Api = bt.Api, Name = bt.Name, Key = bt.Key, Ext = JsonSerializer.SerializeToElement("custom") }),
            "Bttwo requires the repository identity and will not shadow user endpoints");
        var aid = new FirstAidVodProvider(http);
        var guide = new SourceSite { Type = 3, Api = "csp_FirstAidCAT", Key = "firstaid" };
        var manuals = await aid.GetHomeAsync(guide);
        check(aid.CanHandle(guide) && aid.CanHandle(new SourceSite { Type = 3, Api = "csp_FirstAidGuard" }) &&
            !aid.CanHandle(new SourceSite { Type = 3, Api = "csp_FirstAidCAT", Ext = JsonSerializer.SerializeToElement("unknown") }) &&
            manuals.Categories.Single().Id == "jijiu|1" && manuals.List.Single().Name == "示范" &&
            (await aid.GetCategoryAsync(guide, "jijiu|1", 2)).List.Count == 0 &&
            (await aid.SearchAsync(guide, "生活", 1)).List.Count == 1, "FirstAid follows the original public section, rejects offsite links and supports in-index search");
        var tutorial = await aid.GetDetailAsync(guide, manuals.List.Single().Id);
        var clip = await aid.ResolvePlayAsync(guide, "", tutorial.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(tutorial.Name == "示范视频" && tutorial.Picture == "https://file.youlai.cn/demo.jpg" &&
            clip.Url == "https://vod.youlai.cn/demo/video-1.mp4" && clip.ReplaceHeaders && clip.UseHttpProxy &&
            await ThrowsAsync<InvalidDataException>(() => aid.GetDetailAsync(guide, "https://m.youlai.cn/outside")) &&
            await ThrowsAsync<InvalidDataException>(() => aid.ResolvePlayAsync(guide, "", "https://vod.youlai.cn.bad.example/demo/x.mp4", CancellationToken.None)),
            "FirstAid uses fixed article and media hosts and carries no repository headers");

        await CheckScheduleAsync(check);
        await CheckRenderedFeedAsync(check);
        await CheckSportsRoomsAsync(http, check);
        await CheckPublishedDirectoriesAsync(http, check);
        await CheckPublicIndexesAsync(http, check);
        var xifan = new XifanCatalogProvider(http);
        var animeSite = new SourceSite { Type = 3, Api = "csp_HBxifanCAT", Key = "xifan", Name = "稀饭|动漫" };
        check(xifan.CanHandle(animeSite) && xifan.CanHandle(new SourceSite
            { Type = 3, Api = "csp_AnimeXiFanGuard", Key = "AnimeXiFan", Name = "稀饭┃动漫" }) &&
            !xifan.CanHandle(new SourceSite { Type = 3, Api = animeSite.Api, Key = animeSite.Key, Name = animeSite.Name,
                Ext = JsonSerializer.SerializeToElement("custom") }) &&
            !xifan.CanHandle(new SourceSite { Type = 3, Api = "csp_ManJuAiXiFanGuard", Key = "ManJuAiXiFan", Name = "漫短" }),
            "Xifan catalog matches only the original empty-extension anime identities");
        var recent = await xifan.GetHomeAsync(animeSite);
        var browse = await xifan.GetCategoryAsync(animeSite, "browse", 2);
        check(recent.Categories.Count == 5 && recent.List.Single() is { Id: "3", Picture: "", Name: "星光" } &&
            browse.PageCount == 9 && browse.List.Single().Remarks == "仅目录",
            "Structured catalog skips malformed data, duplicate titles, external IDs and cross-category page links");
        var show = await xifan.GetDetailAsync(animeSite, "3");
        check(show is { Id: "3", PlayUrl: "", PlayFrom: "", Year: "2026", Area: "日本", SiteRating: "8.6" } &&
            show.Picture == "https://img2.moedot.net/test.jpg" && show.Remarks.Contains("12", StringComparison.Ordinal),
            "Xifan reads verified series metadata without publishing a webpage or placeholder as media");
        try { await xifan.GetDetailAsync(animeSite, "../profile"); check(false, "invalid Xifan ID rejected"); }
        catch (InvalidDataException) { check(true, "invalid Xifan ID rejected"); }
        var aki = new AkiAnimeVodProvider(http);
        var akiSite = new SourceSite { Key = "aki", Api = "csp_HBAkiAnimeCAT", Type = 3, Name = "Aki动漫|动漫" };
        check(aki.CanHandle(akiSite) && !aki.CanHandle(new SourceSite { Key = "aki", Api = akiSite.Api,
            Name = akiSite.Name, Type = 3, Ext = JsonSerializer.SerializeToElement("https://other.invalid/") }) &&
            !aki.CanHandle(animeSite), "Aki only handles the unmodified repository entry");
        var akiHome = await aki.GetHomeAsync(akiSite);
        var akiList = await aki.GetCategoryAsync(akiSite, "20", 2);
        check(akiHome.List.Single() is { Name: "极夜", Picture: "", Id: "ABc123" } && akiHome.Categories.Count == 2 &&
            akiList.PageCount == 20 && akiList.List.Single() is { Id: "aBc123", Picture: "https://www.akianime.cc/upload/vod/sample.jpg" },
            "Aki uses case-sensitive detail paths, ignores off-site cards and collapses duplicates");
        check((await aki.SearchAsync(akiSite, "winter", 1)).List.Single() is { Name: "极夜", Year: "2026", Id: "ABc123" } &&
            (await aki.SearchAsync(akiSite, "winter", 2)).List.Count == 0, "Aki search keeps metadata and never repeats page one");
        check(await ThrowsAsync<InvalidDataException>(() => aki.GetCategoryAsync(akiSite, "20", 21)) &&
            await ThrowsAsync<InvalidDataException>(() => aki.GetCategoryAsync(akiSite, "../", 2)),
            "Aki stops at the public form limit without issuing invalid requests");
        var akiItem = await aki.GetDetailAsync(akiSite, "ABc123");
        var akiPlay = await aki.ResolvePlayAsync(akiSite, "", "aki:ABc123-1-2", CancellationToken.None);
        check(akiItem.PlayFrom == "原版$$$备用" && akiItem.PlayUrl == "第2集$aki:ABc123-1-2$$$01$aki:ABc123-3-1" &&
            akiPlay is { Url: "https://v.fengbao14.com/play/a.m3u8", UseHttpProxy: true, ReplaceHeaders: true },
            "Aki retains line labels without count badges and never mixes episodes across titles");
        check(await ThrowsAsync<InvalidDataException>(() => aki.GetDetailAsync(akiSite, "../bad")) &&
            await ThrowsAsync<InvalidDataException>(() => aki.ResolvePlayAsync(akiSite, "", "aki:ABc123-1-3", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => aki.ResolvePlayAsync(akiSite, "", "aki:ABc123-1-4", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => aki.ResolvePlayAsync(akiSite, "", "aki:ABc123-1-5", CancellationToken.None)),
            "Aki rejects path substitution, preview limits, off-site playlists and mismatched IDs");
        var acfun = new AcFunVodProvider(http);
        var ac = new SourceSite { Type = 3, Key = "acfun", Api = "csp_HBACFunCAT" };
        var rec = await acfun.GetHomeAsync(ac);
        check(acfun.CanHandle(ac) && !acfun.CanHandle(site) && rec.List.Single().Name == "影评" &&
            (await acfun.SearchAsync(ac, "影评", 2)).List.Single().Id == "888", "A station recommendations and paged searches use public content IDs");
        var video = await acfun.GetDetailAsync(ac, rec.List.Single().Id);
        var selected = await acfun.ResolvePlayAsync(ac, "", video.PlayUrl.Split('$').Last(), new QualityOption("720P", 720), false, CancellationToken.None);
        check(video.PlayUrl == "正片$acfun:888:1:7" && selected.ProviderQualities?.Count == 2 &&
            selected.ResolvedQuality?.Height == 720 && selected.Url == "https://cdn.acfun.cn/video.m3u8" && selected.ReplaceHeaders,
            "AcFun maps quality requests to trusted rendition URLs and refreshes ephemeral playlists at play time");
        check(await ThrowsAsync<InvalidDataException>(() => acfun.ResolvePlayAsync(ac, "", "acfun:888:1:6", CancellationToken.None)),
            "changing an AcFun part ID never plays a different episode");
        var duboku = new DubokuVodProvider(http);
        var dbkuSite = new SourceSite { Type = 3, Api = "csp_DubokuCAT", Key = "独播", Name = "独播" };
        var dbHome = await duboku.GetHomeAsync(dbkuSite);
        check(duboku.CanHandle(dbkuSite) && duboku.CanHandle(new SourceSite { Type = 3, Api = "csp_WexAiDuBoKuGuard" }) &&
            !duboku.CanHandle(new SourceSite { Type = 3, Api = "csp_HBDubkCAT" }) &&
            dbHome.List.Single().Id == "23" && dbHome.Categories.Count == 4, "Duboku uses explicit classes and deduplicates known title links");
        var dbCategory = await duboku.GetCategoryAsync(dbkuSite, "2", 2);
        var dbSearch = await duboku.SearchAsync(dbkuSite, "剧 & 集", 1);
        check(dbCategory.PageCount == 7 && dbSearch.List.Single().Picture == "https://image.tmdb.org/t/p/w300/x.jpg",
            "Duboku native category pages and searches keep the original catalogue and poster");
        var dbDetail = await duboku.GetDetailAsync(dbkuSite, "23");
        var dbMedia = await duboku.ResolvePlayAsync(dbkuSite, "", "dbku:23-1-2", CancellationToken.None);
        check(dbDetail.Name == "剧集" && dbDetail.Year == "2026" && dbDetail.Actor == "甲、乙" &&
            dbDetail.PlayUrl == "第2集$dbku:23-1-2" && dbMedia.Url == "https://vid.dbokutv.com/x.m3u8" &&
            dbMedia.UseHttpProxy && dbMedia.ReplaceHeaders, "Duboku parses exact episode IDs and public player data, ignoring unrelated links");
        check(await ThrowsAsync<InvalidDataException>(() => duboku.ResolvePlayAsync(dbkuSite, "", "dbku:23-1-3", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => duboku.ResolvePlayAsync(dbkuSite, "", "dbku:23-1-4", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => duboku.ResolvePlayAsync(dbkuSite, "", "dbku:23-1-5", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => duboku.ResolvePlayAsync(dbkuSite, "", "dbku:../1", CancellationToken.None)),
            "Duboku rejects points, unrelated play requests, hostile redirects and paths");

        var musicCharts = new MusicChartCatalogProvider(http);
        var kugouSite = new SourceSite { Type = 3, Api = "csp_KuGouAmns", Key = "KuGou" };
        var kuwoSite = new SourceSite { Type = 3, Api = "csp_MusicAiKuWoGuard", Key = "MusicAiKuWo" };
        check(musicCharts.CanHandle(kugouSite) && musicCharts.CanHandle(kuwoSite) &&
            musicCharts.CanHandle(new SourceSite { Type = 3, Api = "csp_KuwoAmns" }) &&
            !musicCharts.CanHandle(new SourceSite { Type = 3, Api = "csp_MusicAiKuWoaGuard" }) &&
            !musicCharts.CanHandle(new SourceSite { Type = 3, Api = "csp_KuwoAmns", Ext = JsonSerializer.SerializeToElement("other") }) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch(kuwoSite.Key, kuwoSite),
            "Music charts retain known source identities and stay out of automatic title search");
        var kgHits = await musicCharts.GetHomeAsync(kugouSite);
        var kwHits = await musicCharts.GetHomeAsync(kuwoSite);
        check(kgHits.List.Single() is { Id: "mix123", Name: "歌曲", Director: "歌手" } &&
            kwHits.List.Single() is { Id: "1234", Name: "曲目", Director: "A-B 乐队", Picture: "https://img2.kuwo.cn/art.jpg" },
            "Match public chart IDs to titles without evaluating scripts or accepting offsite links");
        var kgDetail = await musicCharts.GetDetailAsync(kugouSite, "mix123");
        var kwDetail = await musicCharts.GetDetailAsync(kuwoSite, "1234");
        check(kgDetail.PlayUrl.Length == 0 && kwDetail.PlayUrl.Length == 0 &&
            NativeVodProviderRouter.CatalogPage(kugouSite, kgDetail)?.AbsoluteUri == "https://www.kugou.com/mixsong/mix123.html" &&
            NativeVodProviderRouter.CatalogPage(kuwoSite, kwDetail)?.AbsoluteUri == "https://www.kuwo.cn/play_detail/1234" &&
            NativeVodProviderRouter.CatalogPage(kuwoSite, kgDetail) == null &&
            NativeVodProviderRouter.CatalogPage(animeSite, recent.List.Single())?.AbsoluteUri == "https://next.xifanacg.com/anime/3",
            "Read-only chart and anime detail actions explicitly point to the original website, never a playback session");
        check(MusicChartCatalogProvider.SongPage(kugouSite, "../../other") == null &&
            MusicChartCatalogProvider.SongPage(kuwoSite, "12?other") == null &&
            await ThrowsAsync<InvalidDataException>(() => musicCharts.GetDetailAsync(kuwoSite, "1235")) &&
            await ThrowsAsync<InvalidDataException>(() => musicCharts.GetDetailAsync(kugouSite, "mix456")) &&
            await ThrowsAsync<InvalidDataException>(() => musicCharts.GetCategoryAsync(kuwoSite, "https://outside.invalid", 1)),
            "Reject unrelated details, malformed chart categories and arbitrary website IDs");

        var highlights = new WweHighlightsProvider(http);
        var sportsSite = new SourceSite { Type = 3, Key = "SportAiWwe", Api = "csp_SportAiWweGuard" };
        var latestHighlights = await highlights.GetHomeAsync(sportsSite);
        check(highlights.CanHandle(sportsSite) && !NativeVodProviderRouter.IsLiveRoom(sportsSite) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch(sportsSite.Key, sportsSite) &&
            latestHighlights.List.Single() is { Name: "Match", Remarks: "04:13" } && latestHighlights.Categories.Single().Name == "Raw" &&
            (await highlights.GetCategoryAsync(sportsSite, "Raw", 1)).List.Count == 1 &&
            (await highlights.SearchAsync(sportsSite, "match", 1)).List.Count == 1,
            "Official WWE highlights only show public clips, with show groups and local text matching");
        var wrestling = await highlights.GetDetailAsync(sportsSite, latestHighlights.List[0].Id);
        var highlight = await highlights.ResolvePlayAsync(sportsSite, "", wrestling.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(highlight is { Url: "https://vod.wwe.com/vod/2026/highlight.m3u8", ReplaceHeaders: true, UseHttpProxy: true } &&
            await ThrowsAsync<InvalidDataException>(() => highlights.GetDetailAsync(sportsSite, "/videos/other")) &&
            await ThrowsAsync<InvalidDataException>(() => highlights.GetDetailAsync(sportsSite, "/videos/../other")) &&
            await ThrowsAsync<InvalidDataException>(() => highlights.ResolvePlayAsync(sportsSite, "", "wwe:/videos/blocked", CancellationToken.None)),
            "WWE validates the initial clip ID and path and does not fall back to autoplay items");

        var dance = new TangDouVodProvider(http);
        var lessonSite = new SourceSite { Type = 3, Key = "MusicAiTangDou", Api = "csp_MusicAiTangDouGuard",
            Header = JsonSerializer.SerializeToElement(new { Cookie = "fixture" }) };
        check(dance.CanHandle(lessonSite) && !NativeVodProviderRouter.AllowsAutomaticTitleSearch(lessonSite.Key, lessonSite) &&
            !dance.CanHandle(new SourceSite { Type = 3, Api = "csp_MusicAiTangDouGuard", Ext = JsonSerializer.SerializeToElement("other") }) &&
            !dance.CanHandle(new SourceSite { Type = 3, Api = "csp_MusicAiKuWoGuard" }),
            "Tangdou lessons have a dedicated video route and no movie metadata query");
        var lessons = await dance.GetHomeAsync(lessonSite);
        var practice = await dance.SearchAsync(lessonSite, "基础", 1);
        check(lessons.List.Single() is { Id: "20000014511453", Remarks: "4:38" } && lessons.PageCount == 2 &&
            practice.List.Count == 2 && practice.List[1].Picture == "",
            "Tangdou short first page still leads to page two, local tag match ignores foreign artwork");
        var lesson = await dance.GetDetailAsync(lessonSite, lessons.List[0].Id);
        var lessonVideo = await dance.ResolvePlayAsync(lessonSite, "", lesson.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(lessonVideo is { ReplaceHeaders: true, UseHttpProxy: true, ContentType: "video/mp4" } &&
            lessonVideo.Url == "https://aqiniuwx4.tangdou.com/202611/20000014511453_H720P.mp4" &&
            !lessonVideo.Headers.ContainsKey("Cookie"), "Tangdou resolves the original video without repository credentials");
        check(await ThrowsAsync<InvalidDataException>(() => dance.GetDetailAsync(lessonSite, "1&vid=2")) &&
            await ThrowsAsync<InvalidDataException>(() => dance.GetDetailAsync(lessonSite, "123")) &&
            await ThrowsAsync<InvalidDataException>(() => dance.ResolvePlayAsync(lessonSite, "", "tangdou:456", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => dance.ResolvePlayAsync(lessonSite, "", "tangdou:789", CancellationToken.None)),
            "Mismatched ID, invalid identifier, foreign media host and unrelated lesson are rejected");

        var netease = new NetEaseMusicProvider(http);
        var musicSite = new SourceSite { Type = 3, Api = "csp_MusicAi163Guard", Key = "MusicAi163", Name = "音乐" };
        check(netease.CanHandle(musicSite) && !netease.CanHandle(new SourceSite { Type = 3, Api = "csp_MusicAiIKtvGuard" }),
            "NetEase public embeds only claim their own music site");
        var chart = await netease.GetHomeAsync(musicSite);
        var songs = await netease.SearchAsync(musicSite, "歌曲 & demo", 2);
        check(chart.List.Single().Id == "123" && songs.PageCount == 3 &&
            songs.List.Select(s => s.Id).SequenceEqual(["123", "456"]) && songs.List[0].Picture == "https://p2.music.126.net/p.jpg",
            "music charts and a batch cover lookup filter restricted songs, preserve rank and encode keywords");
        var track = await netease.GetDetailAsync(musicSite, "123");
        var embed = await netease.ResolvePlayAsync(musicSite, "", track.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(embed.MusicArtist == "歌手" && embed.MusicAlbum == "专辑" && embed.Url == "https://m801.music.126.net/song.mp3" &&
            embed.ContentType == "audio/mpeg" && embed.ReplaceHeaders && embed.UseHttpProxy, "an official music redirect is upgraded on the same host with no user headers");
        check(await ThrowsAsync<InvalidDataException>(() => netease.ResolvePlayAsync(musicSite, "", "netease:456", CancellationToken.None)) &&
            await ThrowsAsync<InvalidDataException>(() => netease.GetDetailAsync(musicSite, "111")) &&
            await ThrowsAsync<InvalidDataException>(() => netease.GetDetailAsync(musicSite, "1&key")) &&
            await ThrowsAsync<InvalidDataException>(() => netease.GetCategoryAsync(musicSite, "101", 1)),
            "music playback refuses foreign redirects, paid or missing IDs and arbitrary playlists");

        var radio = new QingtingRadioProvider(http);
        var station = new SourceSite { Type = 3, Api = "csp_QTfmAmns", Key = "QTfm", Name = "电台" };
        check(NativeVodProviderRouter.IsLiveRoom(station) &&
            radio.CanHandle(new SourceSite { Type = 3, Api = "csp_MusicAiQingTingGuard" }) &&
            !radio.CanHandle(new SourceSite { Type = 3, Api = "csp_MusicAiKuWoGuard" }), "radio adapters keep station identities separate");
        var index = await radio.GetHomeAsync(station);
        check(index.Categories.Count == 2 && index.List.Single().Id == "339" &&
            index.List.Single().Picture == "https://pic.qtfm.cn/1.jpg" && index.List.Single().Remarks == "夜话",
            "Qingting reads only distinct radio stations and the live programme from page state");
        var regional = await radio.GetCategoryAsync(station, "3", 1);
        check(regional.PageCount == 3 && regional.List.Single().Picture == "" &&
            (await radio.SearchAsync(station, "北京音乐", 1)).List.Single().Id == "340", "regional radio filters albums and off-site artwork");
        var channel = await radio.GetDetailAsync(station, "339");
        var streaming = await radio.ResolvePlayAsync(station, "", channel.PlayUrl.Split('$').Last(), CancellationToken.None);
        check(channel.Name == "北京新闻" && streaming.Url == "https://lhttp.qingting.fm/live/339/64k.mp3" &&
            streaming.ReplaceHeaders && streaming.ContentType == "audio/mpeg", "radio station detail binds an audio stream with site-owned headers");
        check(await ThrowsAsync<InvalidDataException>(() => radio.GetDetailAsync(station, "999")) &&
            await ThrowsAsync<InvalidDataException>(() => radio.GetCategoryAsync(station, "../3", 1)) &&
            await ThrowsAsync<InvalidDataException>(() => radio.ResolvePlayAsync(station, "", "qt-radio:9/..", CancellationToken.None)) &&
            (await radio.GetDetailAsync(station, "341")).PlayUrl == "", "radio rejects mismatched channels, nonnumeric input and paid entries");

        using var amns = new AmnsVodProvider(http);
        var sport = new SourceSite { Type = 3, Api = "csp_HBSportAiCAT", Key = "feiqiu", Name = "飞球|体育",
            Ext = JsonSerializer.SerializeToElement(new string('A', 32)) };
        check(amns.CanHandle(sport) && NativeVodProviderRouter.IsLiveRoom(sport) &&
            amns.CanHandle(new SourceSite { Type = 3, Api = "csp_SportAiFeiQiuGuard" }) &&
            !amns.CanHandle(new SourceSite { Type = 3, Api = sport.Api, Key = "kqt", Name = "看球通|体育", Ext = sport.Ext }) &&
            !amns.CanHandle(new SourceSite { Type = 3, Api = sport.Api, Key = sport.Key, Name = sport.Name }),
            "Feiq requires a dedicated class or the matching sports hub identity and selector");
        check(amns.CanHandle(new SourceSite { Type = 3, Api = "csp_HBQimaoCAT", Key = "qimao", Name = "七猫|短剧" }) &&
            !amns.CanHandle(new SourceSite { Type = 3, Api = "csp_HBQimaoCAT", Key = "qimao", Name = "七猫漫|短剧" }),
            "short drama does not take over the animated Qimao catalogue");

        var local = new LocalCmsCatalogProvider();
        string root = Path.Combine(AppPaths.LocalRepositories, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "sample.json");
        await File.WriteAllTextAsync(path, """
            {"pagecount":717,"list":[
                {"vod_id":1,"vod_name":"片单","type_id":2,"type_name":"电影","vod_play_from":"原始","vod_play_url":"坏$file:///example.mp4#坏$http://127.0.0.1/a.mp4"},
                {"vod_id":2,"vod_name":"纪录","type_id":3,"type_name":"自然","vod_play_from":"直连","vod_play_url":"第一集$https://example.org/a.mp4"}]}
            """);
        var catalog = new SourceSite { Key = "cms", Type = 3, Api = "csp_HBcms10CAT",
            Ext = JsonSerializer.SerializeToElement(new Uri(path).AbsoluteUri) };
        var records = await local.GetHomeAsync(catalog);
        check(local.CanHandle(catalog) && records.Categories.Count == 2 && records.PageCount == 1 &&
            (await local.GetCategoryAsync(catalog,"3",1)).List.Single().Name == "纪录" &&
            (await local.SearchAsync(catalog,"片单",1)).List.Single().Remarks == "仅目录" &&
            (await local.GetCategoryAsync(catalog,"3",2)).List.Count == 0,
            "local CMS snapshot exposes real finite categories and search only");
        check((await local.GetDetailAsync(catalog, "1")).PlayUrl.Length == 0 &&
            (await local.GetDetailAsync(catalog,"2")).PlayUrl == "第一集$https://example.org/a.mp4",
            "snapshot does not invent a stream or accept a file or loopback media target");
        catalog.Ext = JsonSerializer.SerializeToElement(new Uri(Path.Combine(AppPaths.Root, "other.json")).AbsoluteUri);
        check(!local.CanHandle(catalog), "local CMS snapshot is restricted to managed repository directories");
    }

    private sealed class LiveCatalogFixture : HttpMessageHandler
    {
        private static string OleDetail(string path)
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var permission = id == "89" ? "会员" : "免费";
            var stamp = id == "90" ? "91" : id;
            return $"""
                <div class="detail_list_box"><a class="vodlist_thumb" dids="{stamp}"></a></div>
                <div class="content_detail"><h2 class="title"><script>var vod_id = 88;</script>夏日</h2>
                <ul><li class="data"><span class="text_muted">权限：</span><b>{permission}</b></li></ul></div>
                <div class="content_desc full_text">回忆<template>ignore</template></div>
                <ul class="content_playlist">
                <li><a href="/index.php/vod/play/id/{id}/sid/1/nid/1.html">立即播放</a></li>
                <li><a href="/index.php/vod/play/id/{id}/sid/1/nid/1.html">重复</a></li>
                <li><a href="/index.php/vod/play/id/{id}/sid/1/nid/2.html">第二集</a></li>
                <li><a href="/index.php/vod/play_vip/id/{id}/sid/1/nid/3.html">第三集</a></li>
                <li><a href="/index.php/vod/play/id/99/sid/1/nid/3.html">错集</a></li>
                </ul>
                """;
        }

        private static string OlePlayer(int number) => "var player_aaaa=" + JsonSerializer.Serialize(new
        {
            flag = "play", id = 88, sid = 1, nid = number, points = 0, trysee = 0, server = "no",
            from = "plyr", encrypt = 0, note = new string('a', 150) + "==", url = "https://cloud.yuntongclouds.com/clear.m3u8"
        }) + ";";

        private static string ExamplePlayer(string path)
        {
            var episode = int.Parse(path.Split('-')[2].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
            var link = episode switch
            {
                7 => "https://v15.wsyzym3u8.com.invalid/fake.m3u8",
                8 => "https://v15.wsyzym3u8.com/live.m3u8",
                9 => "https://v15.wsyzym3u8.com/long.m3u8",
                10 => "https://v15.wsyzym3u8.com/foreign.m3u8",
                _ => "https://v15.wsyzym3u8.com/root.m3u8"
            };
            var config = new Dictionary<string, object>
            {
                ["flag"] = "play", ["id"] = "5", ["sid"] = 2, ["nid"] = episode == 5 ? 1 : episode,
                ["points"] = episode == 2 ? 10 : 0, ["trysee"] = episode == 3 ? 30 : 100000, ["server"] = "no",
                ["from"] = "wsym3u8", ["encrypt"] = 2,
                ["url"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(link)))
            };
            if (episode == 4) config.Add("vip", 1);
            if (episode == 6) config.Remove("points");
            if (episode == 11) config.Add("vod_data", new { vod_points = 2 });
            var script = "var player_aaaa=" + JsonSerializer.Serialize(config) + ";";
            return episode == 12 ? script + script : script;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.Host == "pansoo.net" && url.Scheme == "https" && url.AbsolutePath == "/open/v1/search" &&
                request.Headers.Authorization?.ToString() == "Bearer test-only-fixture" && !request.Headers.Contains("Cookie"))
            {
                if (url.Query == "?q=quota&page=1&limit=20") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                if (url.Query != "?q=one%20%26%20two&page=2&limit=20") throw new InvalidDataException("unexpected query");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                    {"success":true,"data":{"total":41,"items":[{"title":"测试","original_url":"https://pan.quark.cn/s/abc123def456"},
                    {"title":"重复","original_url":"https://pan.quark.cn/s/abc123def456"},{"title":"误导","original_url":"https://pan.quark.cn.example.org/s/abc123def456"}]}}
                    """) });
            }
            if (request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization"))
                throw new InvalidOperationException("unexpected live request");
            if (url.Host == "mp4db.dj92cc.net" && url.AbsolutePath is "/m4a/1234.m4a" or "/m4a/4321.m4a")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(url.AbsolutePath == "/m4a/1234.m4a" ?
                    "https://aod.tx.xmcdn.com/demo.mp3" : "https://aod.tx.xmcdn.com.invalid/track.m4a");
                return Task.FromResult(redirect);
            }
            if (url.Host == "music.163.com" && url.AbsolutePath == "/song/media/outer/url")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(url.Query == "?id=123.mp3" ?
                    "http://m801.music.126.net/song.mp3" : "https://badmusic.126.net/song.mp3");
                return Task.FromResult(redirect);
            }
            if (url.Host != "api.live.bilibili.com")
            {
                var body = (url.Host, url.AbsolutePath) switch
                {
                    ("kafeizhibo.cc", "/api/v1/archor") when url.Query == "?type=all" => """
                        {"code":200,"data":[
                          {"status":"live","room_id":"7","match_id":81,"name":"现场","title":"决赛","match_info":{"status":"live","match_id":81,"type":"2"},
                           "screenshot":"/static/screenshots/match.jpg?cb=20","stream_url":"https://hdl4.hzzdkj.cn/live/game.m3u8"},
                          {"status":"live","room_id":"9","match_id":81,"name":"替换","title":"决赛","match_info":{"status":"live","match_id":81,"type":"2"},
                           "stream_url":"https://hdl4.hzzdkj.cn.invalid/live/game.m3u8"},
                          {"status":"live","room_id":"11","match_id":81,"name":"原声","title":"决赛","match_info":{"status":"live","match_id":81,"type":"2"},
                           "stream_url":"https://pul-tenm.gkykp.com/live/game.m3u8?txSecret=00000000000000000000000000000000&txTime=00000000"},
                          {"status":"live","room_id":"12","match_id":82,"name":"中文","title":"半决赛","match_info":{"status":"live","match_id":82,"type":"1"},
                           "stream_url":"https://hdl4.hzzdkj.cn/live/game.m3u8?redirect=x"},
                          {"status":"ended","room_id":"13","match_id":83,"name":"中文","title":"已结束","match_info":{"status":"live","match_id":83,"type":"2"}},
                          {"status":"live","room_id":"14","match_id":84,"name":"中文","title":"错场","match_info":{"status":"live","match_id":85,"type":"1"}}
                        ]}
                        """,
                    ("aapi20.xbncs.com", "/api/room/page") when url.Query.Contains("navId=&roomId=&word=&page=1&pageSize=30") => """
                        {"code":200,"data":{"pages":2,"total":31,"list":[
                         {"roomId":368,"matchId":99,"state":1,"title":"联赛","cover":"https://stkqing.bobac222.com/kqt//tv/1.jpg"},
                         {"roomId":369,"matchId":98,"state":0,"title":"结束"}]}}
                        """,
                    ("aapi20.xbncs.com", "/api/room/detail") when url.Query == "?roomId=368" => """
                        {"code":200,"data":{"roomId":368,"matchId":99,"state":1,"isEnable":1,"title":"联赛",
                        "is_pop_login":1,"pullUrl":"https://example.invalid/p.m3u8","pushUrl":"https://example.invalid/u.m3u8"}}
                        """,
                    ("www.olehdtv.com", "/index.php/vod/search.html") when url.Query == "?wd=a%20%26%20b" => """
                        <div class="searchlist_item">
                        <a class="vodlist_thumb" title="夏日" href="/index.php/vod/detail/id/88.html" data-original="https://outside.example/cover.jpg"></a>
                        <a class="vodlist_thumb" title="重复" href="/index.php/vod/detail/id/88.html"></a>
                        <a class="vodlist_thumb" title="会员" href="/index.php/vod/detail/id/89.html"><em>VIP</em></a>
                        <a class="vodlist_thumb" title="越界" href="/index.php/vod/detail/id/../90.html"></a></div>
                        <a href="/index.php/vod/search/page/2/wd/a%20%26%20b.html">下一页</a>
                        """,
                    ("www.olehdtv.com", var titlePath) when titlePath.StartsWith("/index.php/vod/detail/id/", StringComparison.Ordinal) => OleDetail(titlePath),
                    ("www.olehdtv.com", "/index.php/vod/play/id/88/sid/1/nid/1.html") => OlePlayer(1),
                    ("www.olehdtv.com", "/index.php/vod/play/id/88/sid/1/nid/2.html") => "登录后播放" + OlePlayer(2),
                    ("cloud.yuntongclouds.com", "/clear.m3u8") => "#EXTM3U\n#EXTINF:5,\nseg.ts\n#EXT-X-ENDLIST",
                    ("www.tangdoutv.com", "/movie") => """
                        <a class="movie-card" href="/movie/ji-di"><h3>极地<script>ignore()</script></h3></a>
                        <a class="movie-card" href="/movie/archive"><h3>推荐</h3></a>
                        <a class="movie-card" href="/movie/test/../foreign"><h3>其他</h3></a>
                        <a class="movie-card" href="/movie/abc?tracking=1"><h3>跟踪</h3></a>
                        <a class="movie-card" href="https://foreign.example/movie/a"><h3>外部</h3></a>
                        <a href="/movie/page/2">下一页</a>
                        """,
                    ("www.tangdoutv.com", "/movie/ji-di") => """
                        <div class="detail-content"><h1>极地<noscript>ignore</noscript></h1>
                        <div class="credit-line">主演 小满</div></div><div class="detail-tags"><b>2026</b></div>
                        <div class="synopsis-panel"><p>旅途<style>body{}</style></p></div>
                        <a href="magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb">广告</a>
                        <div class="resource-row"><h3>正片#1$2.torrent</h3><div class="resource-actions">
                        <a href="magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa&amp;tr=tracker"></a>
                        <a href="magnet:?xt=urn:btih:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"></a>
                        <a href="magnet:?xt=urn:btih:invalid"></a></div></div>
                        """,
                    ("netflixgc.tv", "/index.php/ds_api/vod") when request.Method == HttpMethod.Post => """
                        {"code":1,"page":1,"pagecount":1216,"limit":40,"total":48602,
                         "list":[{"vod_id":5,"vod_name":"春日","url":"/voddetail/5.html","vod_pic":"https://bad.example/upload/vod/p.jpg"},
                                 {"vod_id":6,"vod_name":"错配","url":"/voddetail/9.html"}]}
                        """,
                    ("netflixgc.tv", "/voddetail/5.html") => """
                        <div class="detail-pic"><img data-src="https://image.baidu.com/search/down?url=https://img1.wsyzy.org/upload/vod/5.jpg"></div>
                        <div class="detail-info"><h3 class="slide-info-title">春日</h3></div>
                        <div class="anthology-tab"><a class="swiper-slide">未知</a><a class="swiper-slide">蓝光-5</a><a class="swiper-slide">蓝光-4<span>3</span></a></div>
                        <ul class="anthology-list-play"><li><a href="/vodplay/5-1-1.html">第1集</a></li></ul>
                        <ul class="anthology-list-play"><li><a href="/vodplay/5-3-1.html">正片</a></li></ul>
                        <ul class="anthology-list-play"><li><a href="/vodplay/6-2-1.html">错配</a><a href="/vodplay/5-2-1.html">第1集</a>
                        <a href="/vodplay/5-3-2.html">其他线路</a><a href="/vodplay/5-2-2.html">第2集</a>
                        <a href="/vodplay/5-2-1.html">重复</a><a href="/vodplay/5-2-4.html">第4集$外链</a></li></ul>
                        """,
                    ("netflixgc.tv", var path) when path.StartsWith("/vodplay/5-2-", StringComparison.Ordinal) => ExamplePlayer(path),
                    ("v15.wsyzym3u8.com", "/root.m3u8") => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1400000\nvod/clear.m3u8",
                    ("v15.wsyzym3u8.com", "/vod/clear.m3u8") => "#EXTM3U\n#EXTINF:4.2,\n0.ts\n#EXT-X-ENDLIST",
                    ("v15.wsyzym3u8.com", "/live.m3u8") => "#EXTM3U\n#EXTINF:4.2,\n0.ts",
                    ("v15.wsyzym3u8.com", "/long.m3u8") => "#EXTM3U\n#EXTINF:50000,\n0.ts\n#EXTINF:50000,\n1.ts\n#EXT-X-ENDLIST",
                    ("v15.wsyzym3u8.com", "/foreign.m3u8") => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1400000\nhttps://bad.example/s.m3u8",
                    ("www.dmmiku.com", "/index.php/vod/search.html") when url.Query == "?wd=a%20%26%20b" => """
                        <div class="searchlist_item"><a class="vodlist_thumb" title="下载" href="/index.php/vod/detail/id/2965.html"></a>
                        <a class="vodlist_thumb" title="新番" href="/index.php/vod/detail/id/7.html"></a></div>
                        <a href="/index.php/vod/search/page/2/wd/a%20%26%20b.html">2</a>
                        """,
                    ("www.dmmiku.com", "/index.php/vod/detail/id/7.html") => """
                        <div class="content_detail"><h2 class="title">新番</h2></div>
                        <script>var player_aaaa={"url":"opaque-only"};</script>
                        """,
                    ("hanjudada.com", "/") => """
                        <a href="/vodtype/122.html">2026年韩剧</a><a href="/vodtype/127.html">2027年韩剧</a>
                        <a href="/vodtype/121.html">电视剧</a><a href="/vodtype/127.html">2027年韩剧</a>
                        """,
                    ("hanjudada.com", "/vodtype/127.html") => """
                        <ul class="img-list"><li><a class="lianzai-img" href="/hanju/31.html" title="秋日"><i>已完结</i></a></li></ul>
                        """,
                    ("hanjudada.com", "/hanju/31.html") => """
                        <div class="detail-title"><h1>秋日 已完结</h1></div><div class="detail-pic"><img alt="秋日"></div><div class="tjuqing">秋日</div>
                        """,
                    ("www.rjtvv.com", "/detail/31.html") => """
                        <h2 class="hl-dc-title">远山</h2><ul><li data-href="/play/31-4-1.html"><span class="hl-from-ffm3u8">线路乙</span></li></ul>
                        <ul class="hl-plays-list"><li><a href="/play/31-4-2.html">第2集</a></li></ul>
                        """,
                    ("www.rjtvv.com", "/play/31-4-2.html") => """
                        <script>var player_aaaa={"id":31,"sid":4,"nid":2,"flag":"play","server":"no","trysee":0,"points":0,"from":"ffm3u8",
                        "encrypt":1,"url":"https%3A%2F%2Fvod.ffzy-bofang.com%2Fpart.m3u8"};</script>
                        """,
                    ("m.dj92cc.net", "/dance/lists/id/2/1.html") => """
                        <ul class="dance_list"><li><a href="/dance/play/id/12.html"><span>晚风</span></a>
                        <a href="https://other.org/dance/play/id/15.html">伪造</a></li></ul><a title="下一页" href="/dance/lists/id/2/2.html">下一页</a>
                        """,
                    ("m.dj92cc.net", "/dance/play/id/12.html") => """
                        <div class="player"><h1>晚风</h1><div id="curDance" did="12" isdel="0"></div></div><script>var danceFilePath = 'm4a/1234';</script>
                        """,
                    ("m.dj92cc.net", "/dance/play/id/13.html") => """
                        <div class="player"><h1>下架</h1><div id="curDance" did="13" isdel="1"></div></div><script>var danceFilePath = 'm4a/1234';</script>
                        """,
                    ("m.dj92cc.net", "/dance/play/id/14.html") => """
                        <div class="player"><h1>其他</h1><div id="curDance" did="14" isdel="0"></div></div><script>var danceFilePath = 'm4a/4321';</script>
                        """,
                    ("wbbb1.com", "/") => JsonSerializer.Serialize("""
                        <a href="/detail/45.html" title="跳过"></a><a class="module-poster-item" href="/detail/77.html" title="远方"><img alt="远方"></a>
                        """),
                    ("www.hanxiaoquan.com", "/") => """
                        <a href="/hxqdramas/abc0123456789"><img alt="微光" src="https://bad.hanxiaoquan.com.example.org/poster"></a>
                        <a href="https://other.invalid/hxqdramas/abc0123456788"><img alt="外站"></a>
                        """,
                    ("www.hanxiaoquan.com", "/hxqdramas/abc0123456789") => """<meta name="description" content="简介"><h1 class="series-title">微光</h1>""",
                    ("www.ikanbot.com", "/") => """<a href="/play/9"><img alt="星空"></a>""",
                    ("wn4k.com", "/vodtype/1/") => """<a href="/voddetail/7/" title="片名"></a><a href="/vodtype/1-2/">下一页</a>""",
                    ("wn4k.com", "/voddetail/7/") => """<h1 class="premium-title">片名</h1><div>登录后查看</div>""",
                    ("www.dygangs.net", "/ys/20260101/123.htm") => """
                        <div class="title"><a>片名</a></div><div id="dede_content">
                        <a href="magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa&amp;tr=other">高清</a>
                        <a href="magnet:?xt=urn:btih:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA">高清</a>
                        <a href="magnet:?xt=urn:btih:bad">伪</a></div>
                        """,
                    ("www.36dj.com", "/") => """<a href="/play/42.html">乐曲</a><a href="/play/../bad.html">错误</a>""",
                    ("www.36dj.com", "/play/42.html") => """<h1>乐曲</h1><script>var info = {"playurl":"2026/tune/sample.m4a"};</script>""",
                    ("www.36dj.com", "/play/43.html") => """<h1>乐曲</h1><script>var info = {"playurl":"../external.m4a"};</script>""",
                    ("www.36dj.com", "/js/lb/a.js") => "var vsid = 'fixtureonly1234';",
                    ("m3u8.girigirilove.com", "/api.php/Vod/get_list") when url.Query == "?limit=20&offset=20&vod_name=abc" =>
                        """{"code":1,"info":{"offset":20,"total":42,"rows":[{"vod_id":7,"vod_name":"标题","vod_pic":"https://example.org/image"}]}}""",
                    ("m3u8.girigirilove.com", "/api.php/Vod/get_detail") when url.Query == "?vod_id=7" => """
                        {"code":1,"info":{"vod_id":7,"vod_name":"标题","vod_status":1,"vod_points":0,"vod_points_play":0,"group_id":0,"vod_copyright":0,"vod_trysee":0,
                        "vod_play_from":"chs$$$cht","vod_play_url":"01$https://akua.girigirilove.com/a.m3u8#02$https://example.org/e.m3u8$$$01$https://akua.girigirilove.com/b.m3u8"}}
                        """,
                    ("m3u8.girigirilove.com", "/api.php/Vod/get_detail") => """
                        {"code":1,"info":{"vod_id":8,"vod_name":"受限","vod_status":1,"vod_points":0,"vod_points_play":20,"group_id":0,"vod_copyright":0,"vod_trysee":0,
                        "vod_play_from":"chs","vod_play_url":"01$https://akua.girigirilove.com/a.m3u8"}}
                        """,
                    ("dmbus.cc", "/") => """<a href="/v/32.html" title="导航"></a><a href="/v/31.html" data-bg="" title="测试"></a>""",
                    ("dmbus.cc", "/v/31.html") => """<h1 class="v_title"><a>测试</a></h1><iframe src="https://example.org"></iframe>""",
                    ("www.kkpans.com", "/resources/31") => """<h1 itemprop="name">剧集</h1><a itemprop="contentUrl" href="https://pan.quark.cn/s/abc123def456"></a>""",
                    ("www.kkpans.com", "/resources/32") => """<h1 itemprop="name">剧集</h1><a itemprop="contentUrl" href="https://pan.quark.cn.example.org/s/abc123def456"></a>""",
                    ("www.huazidm.com", "/api/videos") => """{"list":[{"vodName":"花","vodId":31}],"total":1}""",
                    ("www.huazidm.com", "/api/videos/31") => """{"data":{"vodName":"花","vodId":31,"playUrl":"opaque"}}""",
                    ("www.mdzyapi.com", "/api.php/provide/vod/") => """
                        {"page":1,"pagecount":2,"list":[{"vod_id":999,"type_id":1,"vod_name":"动画","vod_play_from":"modum3u8",
                        "vod_play_url":"第一集$https://play.modujx10.com/a/index.m3u8#第二集$https://play.modujx10.com.example.org/b/index.m3u8"},
                        {"vod_id":998,"type_id":7,"vod_name":"其他"}]}
                        """,
                    ("www.kugou.com", "/yy/rank/home/1-6666.html") => """
                        <a class="pc_temp_songname" href="https://www.kugou.com/mixsong/mix123.html" title="歌手 - 歌曲"></a>
                        <a class="pc_temp_songname" href="https://other.invalid/mixsong/mix456.html" title="错误"></a>
                        """,
                    ("www.kugou.com", "/mixsong/mix123.html" or "/mixsong/mix456.html") =>
                        """<script>var dataFromSmarty = [{"encode_album_audio_id":"mix123","author_name":"歌手","song_name":"歌曲"}];</script>""",
                    ("m.kuwo.cn", "/newh5app/ranklist_detail/16") => """
                        <div class="singersMusicList"><div class="wordBody_title">曲目</div><div class="wordBody_body"><span class="small">A-B 乐队-专辑</span></div></div>
                        <script>window.__NUXT__=(function(){a[2]={id:3,name:t};a[0]={id:1234,name:t,pic:"https://img2.kuwo.cn/art.jpg",artist_name:"A-B 乐队"};})();</script>
                        """,
                    ("www.kuwo.cn", "/play_detail/1234" or "/play_detail/1235") =>
                        """<input id="songinfo-name" value="曲目"><script>var song={musicrid:"MUSIC_1234"};</script>""",
                    ("www.wwe.com", "/videos") => """
                        <a data-nid="12" data-duration="04:13" data-video='{"playlist":[{"nid":12,"title":"Match","show_name":"Raw","file":"//vod.wwe.com/vod/2026/highlight.m3u8","path":"/videos/match","wwe_network":false,"countries":[]}]}'></a>
                        <a data-nid="13" data-video='{"playlist":[{"nid":13,"title":"Else","file":"//vod.wwe.com/vod/2026/other.m3u8","path":"/videos/other","wwe_network":true,"countries":[]}]}'></a>
                        <a data-nid="14" data-video='{"playlist":[{"nid":14,"title":"Restricted","file":"//vod.wwe.com/vod/2026/other.m3u8","path":"/videos/restricted","wwe_network":false,"countries":["X"]}]}'></a>
                        <a data-nid="15" data-video='{"playlist":[{"nid":15,"title":"Offsite","file":"//foreign.invalid/vod/2026/m.m3u8","path":"/videos/offsite","wwe_network":false,"countries":[]}]}'></a>
                        """,
                    ("www.wwe.com", "/videos/blocked") =>
                        """{"WWEVideoLanding":{"initialVideoId":"17","initialVideo":{"playlist":[{"nid":18,"title":"Match","file":"//vod.wwe.com/vod/test.m3u8","path":"/videos/blocked","wwe_network":false,"countries":[]}]}}}""",
                    ("www.wwe.com", "/videos/match" or "/videos/other") =>
                        """{"WWEVideoLanding":{"initialVideoId":"12","initialVideo":{"playlist":[{"nid":12,"title":"Match","file":"//vod.wwe.com/vod/2026/highlight.m3u8","path":"/videos/match","wwe_network":false,"countries":[]}]}}}""",
                    ("api-h5.tangdou.com", "/mtangdou/home/feed") when url.Query == "?page=1&num=32" =>
                        """{"code":0,"data":[{"vid":20000014511453,"title":"广场舞","duration":"278","tags":[{"text":"零基础"}]},{"vid":20000014511453,"title":"重复"}]}""",
                    ("api-h5.tangdou.com", "/mtangdou/home/feed") when url.Query == "?page=2&num=32" =>
                        """{"code":0,"data":[{"vid":"2","title":"基础舞步","cover":"https://outside.invalid/photo.png"}]}""",
                    ("api-h5.tangdou.com", "/mtangdou/video/play") when url.Query == "?vid=456" =>
                        """{"code":0,"data":{"vid":456,"title":"教学","play_url":"https://outside.invalid/456_H720P.mp4"}}""",
                    ("api-h5.tangdou.com", "/mtangdou/video/play") when url.Query == "?vid=789" =>
                        """{"code":0,"data":{"vid":789,"title":"教学","play_url":"https://aqiniuwx4.tangdou.com/790_H720P.mp4"}}""",
                    ("api-h5.tangdou.com", "/mtangdou/video/play") =>
                        """{"code":0,"data":{"vid":20000014511453,"title":"教学","play_url":"https://aqiniuwx4.tangdou.com/202611/20000014511453_H720P.mp4"}}""",
                    ("m.youlai.cn", "/jijiu") =>
                        """<div class="jj-list-wrap"><img class="block100" src="https://static.cnkang.com/title_jtsh.png"><div class="list-br3"><a href="/jijiu/article/23a.html">示范</a><a href="//not-allowed.invalid/jijiu/article/23a.html">其他</a></div></div>""",
                    ("m.youlai.cn", "/jijiu/article/23a.html") =>
                        """<h2 class="video-title h1-title">示范视频</h2><video id="video" poster="https://file.youlai.cn/demo.jpg"><source src="https://vod.youlai.cn/demo/video-1.mp4"></video>""",
                    ("next.xifanacg.com", "/recent" or "/browse") =>
                        """
                        <script type="application/ld+json">{not-json}</script>
                        <script type="application/ld+json">{"@type":"ItemList","itemListElement":[
                        {"item":{"@type":"TVSeries","name":"星光","url":"https://next.xifanacg.com/anime/3","image":"https://img2.moedot.net.example.com/img.png"}},
                        {"item":{"@type":"Movie","name":"重复","url":"https://next.xifanacg.com/anime/3"}},
                        {"item":{"@type":"Movie","name":"外部","url":"https://other.invalid/anime/9"}}]}</script>
                        <a href="/browse?page=9">9</a><a href="/recent?page=10">10</a>
                        """,
                    ("next.xifanacg.com", "/anime/3") =>
                        """
                        <script type="application/ld+json">{"@type":"TVSeries","name":"星光","url":"https://next.xifanacg.com/anime/3",
                        "image":"https://img2.moedot.net/test.jpg","countryOfOrigin":"日本","datePublished":"2026-01-01",
                        "numberOfEpisodes":12,"aggregateRating":{"ratingValue":8.6}}</script><a href="/anime/3/play/1">播放</a>
                        """,
                    ("www.akianime.cc", "/") =>
                        """
                        <a class="public-list-exp" href="/bgmdetail/ABc123.html" title="极夜"><img data-src="//evil.invalid/upload/vod/test.png"></a>
                        <a class="public-list-exp" href="https://other.invalid/bgmdetail/ABc123.html" title="外部"></a>
                        """,
                    ("www.akianime.cc", "/index.php/ds_api/vod") =>
                        """
                        {"code":1,"pagecount":115,"list":[{"vod_id":3,"vod_name":"冬季","url":"/bgmdetail/aBc123.html","vod_pic":"/upload/vod/sample.jpg"},
                        {"vod_name":"重复","url":"/bgmdetail/aBc123.html"},{"vod_name":"外部","url":"//other.invalid/bgmdetail/Q123.html"}]}
                        """,
                    ("www.akianime.cc", "/bgmsearch/winter-------------.html") =>
                        """
                        <div class="search-list"><div class="detail-info"><a href="/bgmdetail/ABc123.html"><h3 class="slide-info-title">极夜</h3></a>
                        <span class="slide-info-remarks">02</span><span class="slide-info-remarks">2026</span></div></div>
                        """,
                    ("www.akianime.cc", "/bgmdetail/ABc123.html") =>
                        """
                        <div class="detail-info"><h3 class="slide-info-title">极夜</h3></div>
                        <div class="anthology-tab"><a class="swiper-slide">备用<span>7</span></a><a class="swiper-slide">原版<span>10</span></a></div>
                        <div class="anthology-list-box"><a href="/bgmplay/ABc123-3-1.html">01</a></div>
                        <div class="anthology-list-box"><a href="/bgmplay/ABc123-1-2.html">第2集</a><a href="/bgmplay/abc123-1-1.html">第1集</a></div>
                        """,
                    ("www.akianime.cc", "/bgmplay/ABc123-1-2.html") =>
                        """var player_aaaa={"id":"ABc123","sid":1,"nid":2,"flag":"play","points":0,"trysee":0,"encrypt":0,"link":"/bgmplay/ABc123-1-1.html","from":"bfzym3u8","url":"https://v.fengbao14.com/play/a.m3u8"}""",
                    ("www.akianime.cc", "/bgmplay/ABc123-1-3.html") =>
                        """var player_aaaa={"id":"ABc123","sid":1,"nid":3,"flag":"play","points":0,"trysee":1,"encrypt":0,"link":"/bgmplay/ABc123-1-3.html","from":"bfzym3u8","url":"https://v.fengbao14.com/play/a.m3u8"}""",
                    ("www.akianime.cc", "/bgmplay/ABc123-1-4.html") =>
                        """var player_aaaa={"id":"ABc123","sid":1,"nid":4,"flag":"play","points":0,"trysee":0,"encrypt":0,"link":"/bgmplay/ABc123-1-4.html","from":"bfzym3u8","url":"https://evilv.fengbao14.com/play/a.m3u8"}""",
                    ("www.akianime.cc", "/bgmplay/ABc123-1-5.html") =>
                        """var player_aaaa={"id":"ABc123","sid":1,"nid":4,"flag":"play","points":0,"trysee":0,"encrypt":0,"link":"/bgmplay/ABc123-1-5.html","from":"bfzym3u8","url":"https://v.fengbao14.com/play/a.m3u8"}""",
                    ("www.dbku.tv", "/" or "/vodshow/2--------2---.html" or "/vodsearch/-------------.html") =>
                        """<a data-original="//image.tmdb.org/t/p/w300/x.jpg" href="/voddetail/23.html" title="剧集"></a><a data-original="/test.jpg" href="/voddetail/23.html" title="重复"></a><div class="myui-page"><a href="/vodshow/2--------7---.html">尾页</a></div>""",
                    ("www.dbku.tv", "/voddetail/23.html") =>
                        """<div class="myui-content__detail"><h1>剧集</h1><p class="data"><span class="text-muted">年份：</span><a>2026</a></p><p class="data"><span class="text-muted">主演：</span><a>甲</a> <a>乙</a></p></div><div class="myui-content__list"><a href="/vodplay/23-1-2.html">第2集</a><a href="/vodplay/99-9-9.html">另一部</a></div>""",
                    ("www.dbku.tv", "/vodplay/23-1-2.html" or "/vodplay/23-1-3.html" or "/vodplay/23-1-4.html" or "/vodplay/23-1-5.html") =>
                        "var player_data = " + JsonSerializer.Serialize(new
                        {
                            flag = "play", id = 23, sid = 1, nid = url.AbsolutePath[^6] == '4' ? 2 : url.AbsolutePath[^6] - '0',
                            points = url.AbsolutePath[^6] == '3' ? 8 : 0, from = "vidjs25", encrypt = 2,
                            url = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(
                                url.AbsolutePath[^6] == '5' ? "https://other.invalid/stream.m3u8" : "https://vid.dbokutv.com/x.m3u8")))
                        }) + ";",
                    ("music.163.com", "/api/playlist/detail") => """{"code":200,"result":{"id":19723756,"tracks":[{"id":123,"name":"歌","fee":8,"status":0},{"id":111,"name":"VIP","fee":1,"status":0}]}}""",
                    ("music.163.com", "/api/search/get/web") when url.Query.Contains("offset=24") && url.Query.Contains("%26") =>
                        """{"code":200,"result":{"songCount":51,"songs":[{"id":123,"name":"歌曲","fee":8,"status":0},{"id":456,"name":"乐","fee":0,"status":0}]}}""",
                    ("music.163.com", "/api/song/detail/") => """{"code":200,"songs":[{"id":456,"name":"乐","fee":0,"status":0},{"id":123,"name":"歌曲","fee":8,"status":0,"album":{"name":"专辑","picUrl":"http://p2.music.126.net/p.jpg"},"artists":[{"name":"歌手"}]},{"id":111,"name":"VIP","fee":1,"status":0}]}""",
                    ("www.qtfm.cn", "/radiopage") => """window.__initStores={"RadioPageStore":{"classes":[{"id":433,"title":"资讯台"}],"regions":[{"id":3,"title":"北京"}],"radioPlaying":[{"to":"/radios/339","channelTitle":"北京新闻","imgUrl":"//pic.qtfm.cn/1.jpg","nowplaying":{"name":"夜话"}},{"to":"/radios/339","name":"重复"},{"to":"/radio/1","name":"其他"}]}};""",
                    ("www.qtfm.cn", "/radiopage/3/1") => """window.__initStores={"RadioPageStore":{"cid":3,"page":1,"count":26,"contents":[{"type":"channel_live","id":340,"title":"北京音乐","imgUrl":"https://example.invalid/a.jpg"},{"type":"channel_ondemand","id":123,"title":"专辑"}]}};""",
                    ("rapi.qingting.fm", "/channels/339" or "/channels/999") => """{"Success":"ok","Data":{"id":339,"content_type":"channel","channel_type":1,"title":"北京新闻","status":99}}""",
                    ("rapi.qingting.fm", "/channels/341") => """{"Success":"ok","Data":{"id":341,"content_type":"channel","channel_type":1,"title":"节目","status":99,"sale_type":1}}""",
                    ("www.huya.com", "/cache.php") => """{"data":{"totalPage":3,"datas":[{"profileRoom":456,"nick":"测试","introduction":"直播"},{"profileRoom":12,"introduction":"付费","isRoomPay":1}]}}""",
                    ("www.huya.com", "/555") => """stream: {"data":[{"gameLiveInfo":{"profileRoom":555,"isSecret":1}}]}""",
                    ("www.huya.com", "/456") => "stream: " + JsonSerializer.Serialize(new
                    {
                        data = new[] { new { gameLiveInfo = new { profileRoom = 456, isSecret = 0 },
                            gameStreamInfoList = new[] { "bad.example.org", "bad.hls.huya.com", "ok.hls.huya.com" }.Select(host =>
                                new { sHlsUrl = "http://" + host + "/src", sStreamName = "room", sHlsUrlSuffix = "m3u8", sHlsAntiCode = "test=1" }) } }
                    }) + ",",
                    ("bad.hls.huya.com", _) => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000\nother.m3u8",
                    ("ok.hls.huya.com", _) => "#EXTM3U\n#EXTINF:3,\nseg.ts",
                    ("www.douyu.com", "/gapi/rkc/directory/mixList/0_0/1") => """{"data":{"pgcnt":3,"rl":[{"rid":123,"rn":"游戏"}]}}""",
                    ("www.douyu.com", "/betard/123") => """{"room":{"room_id":123,"room_name":"游戏","show_status":1}}""",
                    ("www.acfun.cn", "/") => """bigPipe.onPageletArrive({"html":"<a href='/v/ac888'><img alt='影评'></a>"});""",
                    ("www.acfun.cn", "/rest/pc-direct/search/video") when url.Query.Contains("pCursor=2") =>
                        """{"result":0,"pageNum":3,"videoList":[{"contentId":888,"videoId":7,"title":"影评"}]}""",
                    ("www.acfun.cn", "/v/ac888") => "window.videoInfo = " + JsonSerializer.Serialize(new
                    {
                        dougaId = 888, title = "影评", videoList = new[] { new { id = 7 } },
                        currentVideoInfo = new { id = 7, ksPlayJson = """
                            {"adaptationSet":[{"representation":[{"qualityLabel":"2160P","url":"https://fakeacfun.cn/bad.m3u8"},
                            {"qualityLabel":"1080P","url":"https://cdn.acfun.cn/hd.m3u8"},{"qualityLabel":"720P","url":"https://cdn.acfun.cn/video.m3u8"}]}]}
                            """ }
                    }) + ";",
                    _ => throw new InvalidOperationException("unexpected catalog destination " + url.Host)
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
            }
            var data = url.AbsolutePath switch
            {
                "/room/v1/room/get_user_recommend" => """[{"roomid":123,"title":"音乐直播","uname":"音乐"},{"roomid":123,"title":"重复"}]""",
                "/room/v1/Room/get_info" when url.Query.Contains("654") => """{"room_id":654,"live_status":0}""",
                "/room/v1/Room/get_info" => """{"room_id":456,"title":"音乐直播","live_status":1}""",
                "/room/v1/Room/playUrl" => """{"durl":[{"url":"https://notbilivideo.com/fake.m3u8"},{"url":"https://e.bilivideo.com/show.m3u8"}]}""",
                _ => throw new InvalidOperationException(url.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"code\":0,\"data\":" + data + "}", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class CmsFallbackFixture : HttpMessageHandler
    {
        internal bool TimeoutFirst, AlwaysError, LeakedHeaders, SawSiteHeaders, SawHomeQuery, SawSearchQuery;
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var uri = request.RequestUri!;
            if (uri.Host == "foreign.example.invalid")
            {
                LeakedHeaders |= request.Headers.Contains("Cookie") || request.Headers.Contains("X-Session");
                return Json("""{"code":403,"class":[],"list":[],"message":"denied"}""");
            }
            if (uri.AbsolutePath == "/api.php/provide/vod/")
            {
                if (TimeoutFirst) return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Individual endpoint timeout"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://foreign.example.invalid/denied") } });
            }
            if (AlwaysError || uri.AbsolutePath != "/provide/vod/") return Json("""{"message":"not a CMS response"}""");
            SawSiteHeaders |= request.Headers.TryGetValues("Cookie", out var cookies) && cookies.Single() == "fixture=local" && request.Headers.Contains("X-Session");
            var fields = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
            SawHomeQuery |= fields.GetValueOrDefault("ac") == "list" && fields.GetValueOrDefault("pg") == "1" && fields.GetValueOrDefault("token") == "local";
            SawSearchQuery |= fields.GetValueOrDefault("ac") == "detail" && fields.GetValueOrDefault("wd") == "无匹配" && fields.GetValueOrDefault("pg") == "2";
            if (fields.GetValueOrDefault("wd") == "无匹配") return Json("""{"code":1,"list":[]}""");
            return Json("""{"code":1,"class":[{"type_id":"1","type_name":"电影"}],"list":[{"vod_id":"cms-fixture","vod_name":"测试片"}]}""");
        }
        private static Task<HttpResponseMessage> Json(string text) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") });
    }
    private sealed class SessionNativeFixture : INativePlaybackProvider
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SourceSite, object> _sessions = new();
        internal SourceSite? LastSite { get; private set; }
        public bool CanHandle(SourceSite site) => site.Api == "csp_SessionFixture";
        public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
        { LastSite = site; _sessions.GetValue(site, _ => new object()); return Task.FromResult(new CmsResponse()); }
        private void RequireSession(SourceSite site) { if (!_sessions.TryGetValue(site, out _)) throw new InvalidOperationException("Native session was discarded"); }
        public Task<CmsResponse> GetCategoryAsync(SourceSite site, string id, int page, CancellationToken cancellationToken = default)
        { RequireSession(site); return Task.FromResult(new CmsResponse()); }
        public Task<CmsResponse> SearchAsync(SourceSite site, string query, int page, CancellationToken cancellationToken = default)
        { RequireSession(site); return Task.FromResult(new CmsResponse()); }
        public Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
        { RequireSession(site); return Task.FromResult(new VodItem { Id = id }); }
        public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
        { RequireSession(site); return Task.FromResult(new SpiderPlayResult("https://media.example.invalid/fixture.mp4", site.GetHeaders(), 0, 0)); }
    }
    private sealed class HuaziSearchFixture : HttpMessageHandler
    {
        private int _index;
        internal string? RequestCookie { get; private set; }
        internal string? RequestUserAgent { get; private set; }
        internal string? RequestReferer { get; private set; }
        internal string? Query { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = _index++;
            RequestCookie = request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(';', cookies) : null;
            RequestUserAgent = request.Headers.UserAgent.ToString();
            RequestReferer = request.Headers.Referrer?.AbsoluteUri;
            Query = request.RequestUri?.Query;
            var json = index switch
            {
                0 => """{"code":4001,"message":"需要验证码"}""",
                1 => """{"list":[]}""",
                _ => """{"total":1,"pagecount":1,"list":[{"vodId":723,"vodName":"致不灭的你","vodPic":"https://img.example.invalid/723.jpg","vodRemarks":"20"}]}"""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class CloudCatalogFixture : HttpMessageHandler
    {
        internal bool SlashCategory, DashCategory;
        internal int DashRequests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.Host == "4kzn.com")
            {
                var markup = url.AbsolutePath switch
                {
                    "/books/dianying/page/2" => """
                        <article class="book-item"><h3 class="item-title"><a href="/book/2.html">星夜</a></h3>
                        <a class="item-image"><img data-src="https://img.hddtool.com/a.jpg"></a></article>
                        <article class="book-item"><h3 class="item-title"><a href="https://external.invalid/book/3.html">外链</a></h3></article>
                        <a href="/books/dianying/page/3">3</a><a href="/books/manwei/page/5">5</a>
                        """,
                    "/book/2.html" => """
                        <h1 class="site-name">星夜</h1><div class="site-content"><div class="panel-body single"><p>导演: 甲<br>
                        主演：乙<br>首播: 2020年<br>这是一个发生在湖边的故事。</p></div></div>
                        <div class="comments"><a href="https://pan.quark.cn/s/test123">评论</a></div>
                        """,
                    _ => throw new InvalidOperationException(url.AbsolutePath)
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(markup) });
            }
            var slash = url.Host == "www.huanjuanwp.shop";
            if (slash && url.AbsolutePath == "/index.php/vod/show/id/22/page/2.html") SlashCategory = true;
            if (url.Host == "other.example.invalid" && url.AbsolutePath.StartsWith("/index.php/vodshow/1-"))
            {
                DashCategory = true;
                DashRequests++;
            }
            var html = slash ? """
                <li class="navbar-item"><a href="/index.php/vod/type/id/22.html">电影</a></li>
                <a class="module-item module-poster-item" href="/index.php/vod/detail/id/5.html">
                    <div class="module-item-pic"><img src="/lazy.svg" data-original="https://img.example.invalid/poster.jpg"></div>
                    <div class="module-poster-item-title">横幅片名</div><div class="module-item-note">完结</div>
                </a>
                <div class="page"><a href="/index.php/vod/show/id/22/page/9.html">末页</a></div>
                """ : """
                <a class="nav-link" href="/vodtype/1.html">分类</a>
                <div class="module-item"><div class="video-name"><a href="/voddetail/5.html">备用片名</a></div></div>
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html") });
        }
    }

    private sealed class ModernJianpianFixture : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _loop;
        internal string Url { get; }
        internal bool SawModernUserAgent { get; private set; }
        internal bool SawEncodedSearch { get; private set; }

        internal ModernJianpianFixture()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _loop = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_lifetime.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(System.Net.Sockets.TcpClient client)
        {
            try
            {
                using (client)
                {
                    var token = _lifetime.Token;
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
                    var request = await reader.ReadLineAsync(token) ?? string.Empty;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                        SawModernUserAgent |= header.StartsWith("User-Agent: ", StringComparison.OrdinalIgnoreCase) && header.Contains("appVersion:422", StringComparison.Ordinal);
                    var path = request.Split(' ').ElementAtOrDefault(1) ?? string.Empty;
                    SawEncodedSearch |= path.Contains("key=%E6%B5%8B%E8%AF%95", StringComparison.OrdinalIgnoreCase) && path.Contains("%26", StringComparison.OrdinalIgnoreCase);
                    var page = path.Contains("page=2", StringComparison.Ordinal) ? 2 : 1;
                    var body = path.Contains("/api/dyTag/") ? """{"data":[{"dataList":[{"id":1,"title":"首页影片","path":"/poster/1.jpg","mask":"更新"}]}]}""" :
                        path.Contains("/api/v2/search/") ? """{"data":{"list":[{"id":556545,"title":"测试影片","thumbnail":"/poster/556545.jpg","mask":"全40集","top_category":{"id":2}}]}}""" :
                        path.Contains("/api/crumb/shortList") ? """{"data":[{"id":67,"title":"短剧","cover_image":"/poster/67.jpg"}]}""" :
                        path.Contains("/api/detail?") ? """{"data":{"playlist":[{"title":"短剧01","url":"https://media.example.invalid/short.mp4"}]}}""" :
                        path.Contains("/api/crumb/list?fcate_pid=3") ? JsonSerializer.Serialize(new { data = Enumerable.Range(0, 15)
                            .Select(i => new { id = 120 + i, title = "第三类" + i, path = "/cover.jpg", tvimg = "/wide.jpg", score = i == 0 ? "7.9" : "0.0" }) }) :
                        path.Contains("/api/crumb/list") ? JsonSerializer.Serialize(new { data = new[] { new { id = 100 + page, title = "第" + page + "页", path = "/poster/" + page + ".jpg", mask = "更新" } } }) :
                        path.Contains("/api/video/detailv2") ? """{"data":{"description":"详情","year":2023,"area":"中国大陆","actors":[{"name":"演员甲"},{"name":"演员乙"}],"source_list_source":[{"name":"主线","source_list":[{"source_name":"第01集","url":"https://media.example.invalid/video.m3u8"}]},{"name":"备用线","source_list":"备用01$https://media.example.invalid/backup.mp4"}]}}""" : null;
                    var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
                    var head = $"HTTP/1.1 {(body is null ? "503 Service Unavailable" : "200 OK")}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), token);
                    await stream.WriteAsync(bytes, token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _listener.Stop();
            try { _loop.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            _lifetime.Dispose();
        }
    }

    private sealed class AppFixture : HttpMessageHandler
    {
        internal bool PrimaryUnavailable { get; set; }
        internal bool Revised { get; set; }
        internal bool PauseNext { get; set; }
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal const string Key = "0123456789abcdef";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/repository")
            {
                if (request.RequestUri.Host == "original.example.invalid" && PrimaryUnavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (Revised)
                {
                    if (PauseNext)
                    {
                        PauseNext = false;
                        Paused.TrySetResult();
                        await Resume.Task.WaitAsync(token);
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                        {"sites":[{"key":"mirror-a","name":"新名字","type":3,"api":"csp_TestNew","searchable":0,"quickSearch":0,
                        "categories":["新分类"],"header":{"test":"revision"},"ext":{"version":2}},{"key":"new-e","type":3,"api":"csp_TestE"}]}
                        """, Encoding.UTF8, "application/json") };
                }
                var sites = new List<object> { new { key = "mirror-a", type = 3, api = "csp_TestA" }, new { key = "mirror-b", type = 3, api = "csp_TestB" }, new { key = "mirror-c", type = 3, api = "csp_TestC" } };
                if (request.RequestUri.Host != "original.example.invalid") sites.Add(new { key = "mirror-d", type = 3, api = "csp_TestD" });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { sites }), Encoding.UTF8, "application/json") };
            }
            if (request.Content is not null)
            {
                var text = await request.Content.ReadAsStringAsync(token);
                if (path.Contains("vodDetail") && !text.Contains("vod_id=v1", StringComparison.Ordinal)) throw new InvalidDataException("Expected a form-encoded vod_id");
                if (request.Content.Headers.ContentType?.MediaType != "application/x-www-form-urlencoded") throw new InvalidDataException("Expected form content type");
                if (path.Contains("vodParse"))
                {
                    var fields = text.Split('&').Select(part => part.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
                    if (fields["parse_api"] != "fixture-parser" || AndroidAppVodProvider.Decrypt(fields["url"], Key, Key) != "opaque-id" ||
                        AndroidAppVodProvider.Decrypt(request.Headers.GetValues("app-api-verify-sign").Single(), Key, Key) != request.Headers.GetValues("app-api-verify-time").Single())
                        throw new InvalidDataException("Expected AES URL and timestamp signature");
                }
            }
            var plain = path.Contains("recipe") ? """{"payload":{"class":[],"list":[{"vod_id":"recipe","vod_name":"Recipe"}]}}""" :
                path.Contains("vodParse") ? JsonSerializer.Serialize(new { json = "{\"url\":\"https://media.example.invalid/test.m3u8\"}" }) :
                path.Contains("vodDetail") ? """{"vod":{"vod_id":"v1","vod_name":"测试片"},"vod_play_list":[{"player_info":{"show":"主线","parse":"fixture-parser"},"urls":[{"name":"第一集","url":"opaque-id"}]}]}""" :
                """{"type_list":[{"type_id":"1","type_name":"电影"}],"recommend_list":[{"vod_id":"v1","vod_name":"测试片"}],"search_list":[{"vod_id":"v1","vod_name":"测试片"}]}""";
            using var aes = Aes.Create(); aes.Key = Encoding.UTF8.GetBytes(Key); aes.IV = aes.Key;
            var cipher = Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(plain), aes.IV));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { data = cipher }), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class BevaFixture : HttpMessageHandler
    {
        internal int Total;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Total);
            var uri = request.RequestUri!;
            if (uri.Host != "api.bilibili.com" || request.Headers.Contains("X-Local-Test") ||
                request.Headers.Contains("Cookie")) throw new InvalidOperationException("Unexpected Beva channel request");
            static object Video(int aid, string bvid, string name, bool same = true, int pay = 0) => new
            {
                aid, bvid, cid = aid + 1, title = name, rights = new { pay },
                owner = new { mid = same ? 628507740 : 999, name = "贝瓦儿歌官方" }
            };
            var first = Video(11, "BV1eF411e72y", "B站育儿｜小喇叭｜贝瓦儿歌");
            var other = Video(55, "BV1234567890", "不属于账号", false);
            object data = (uri.AbsolutePath, uri.Query) switch
            {
                ("/x/web-interface/view", "?bvid=BV1eF411e72y" or "?aid=11") => first,
                ("/x/web-interface/view", "?bvid=BV1Pu411f7d2") => Video(22, "BV1Pu411f7d2", "骑木马"),
                ("/x/web-interface/view", "?aid=55") => other,
                ("/x/web-interface/archive/related", _) => new[] { first, other, Video(33, "BV1200000000", "童谣"),
                    Video(44, "BV1300000000", "付费", true, 1) },
                _ => throw new InvalidOperationException("Unexpected Beva route " + uri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data }), Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TuXiaoBeiFixture : HttpMessageHandler
    {
        internal bool SawSubject { get; private set; }
        internal bool SawSearch { get; private set; }
        internal bool SawPlayPage { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "bd.tuxiaobei.com") throw new InvalidOperationException("Unexpected TuXiaoBei host " + uri.Host);
            if (uri.AbsolutePath == "/list/mip-data")
                return Html("""jsonp({"data":{"items":[{"video_id":"101","name":"儿歌视频","image":"//resource-cdn.tuxiaobei.com/cover/101.jpg","duration_string":"02:03","category_name":"儿歌"}]}});""");
            if (uri.AbsolutePath == "/subject/16")
                return Html("""
                    <div class="pic"><a href="/play/301"><mip-img src="https://resource-cdn.tuxiaobei.com/video/301.jpg"></a></div>
                    <div class="text"><a href="/play/302"><p class="title">第二首</p></a></div>
                    <a href="https://example.invalid/play/302"><img src="/wrong.jpg"></a>
                    <div class="text"><a href="/play/301"><p class="title">第一首</p><p class="sort">儿歌</p>
                       <span class="time">01:22</span><span class="number">20次播放</span></a></div>
                    <a href="/play/302"><img src="/cover/302.jpg"></a>
                    <a href="/play/303"><img src="/cover/303.jpg"></a>
                    <script><a href="/play/304">不属于正文</a></script>
                    <a href="/play/302"><img src="/wrong.jpg"></a>
                    """);
            if (uri.AbsolutePath == "/subject/17")
            {
                SawSubject = true;
                return Html("""<html><body><a href="/play/201"><img data-src="//resource-cdn.tuxiaobei.com/cover/201.jpg" alt="主题视频"></a></body></html>""");
            }
            if (uri.AbsolutePath == "/search/index")
            {
                SawSearch = true;
                return Html("""<html><body><a href="/play/202"><img src="/cover/202.jpg" title="搜索结果"></a></body></html>""");
            }
            if (uri.AbsolutePath == "/play/202")
            {
                SawPlayPage = true;
                return Html("""<html><head><title>兔小贝 - 儿歌</title></head><body><h1>搜索结果</h1><video poster="https://resource-cdn.tuxiaobei.com/video/202.jpg" video-src="https://resource-cdn.tuxiaobei.com/video/202.mp4"></video></body></html>""");
            }
            throw new InvalidOperationException("Unexpected TuXiaoBei path " + uri.AbsolutePath);
        }

        private static Task<HttpResponseMessage> Html(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            });
    }

    private sealed class App99Fixture : HttpMessageHandler
    {
        internal int InitCalls { get; private set; }
        internal int ParserCalls { get; private set; }
        internal bool SignatureValid { get; private set; } = true;
        internal bool BodyValid { get; private set; } = true;
        internal bool SawUserToken { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "app99.example.invalid") throw new InvalidOperationException("Unexpected App99 host " + uri.Host);
            var uuid = request.Headers.TryGetValues("uuid", out var uuids) ? uuids.Single() : string.Empty;
            var timestamp = request.Headers.TryGetValues("timestamp", out var stamps) ? stamps.Single() : string.Empty;
            var nonce = request.Headers.TryGetValues("nonce", out var nonces) ? nonces.Single() : string.Empty;
            var sign = request.Headers.TryGetValues("sign", out var signs) ? signs.Single() : string.Empty;
            var cipher = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(token);
            var plain = App99VodProvider.DecryptPayload(cipher, uuid);
            using var document = JsonDocument.Parse(plain);
            var body = document.RootElement;
            var requestToken = body.TryGetProperty("token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                ? tokenElement.GetString() ?? string.Empty : string.Empty;
            var expectedSign = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{cipher}:{timestamp}:{nonce}:{requestToken}"))).ToLowerInvariant();
            SignatureValid &= expectedSign == sign;
            SawUserToken |= requestToken.Length > 0;
            string json;
            switch (uri.AbsolutePath)
            {
                case "/app/systemInit":
                    InitCalls++;
                    BodyValid &= body.TryGetProperty("s", out var signature) && signature.GetString() == "sig-fixture" &&
                        body.TryGetProperty("n", out var appName) && appName.GetString() == "App99测试";
                    json = """{"categorys":{"data":[{"type_id":"1","type_name":"电影"}]},"player":{"line1":{"show":"主线","type":1,"parseUrl":"p1"}},"parser_api":[{"id":"p1","name":"解析1"}]}""";
                    break;
                case "/app/userInfo":
                    json = """{"userInfo":{"user_token":"app99-token"}}""";
                    break;
                case "/vod/search":
                    var keyword = body.TryGetProperty("kw", out var kw) && kw.ValueKind == JsonValueKind.String ? kw.GetString() ?? string.Empty : string.Empty;
                    if (keyword.Length == 0)
                    {
                        BodyValid &= body.TryGetProperty("isCategory", out var category) &&
                            category.ValueKind == JsonValueKind.Number && category.GetInt32() == 1;
                        json = """{"page_count":1,"data":[{"id":"1001","name":"App99电影","pic":"https://img.example.invalid/1001.jpg","remarks":"HD","class":"电影"}]}""";
                    }
                    else
                    {
                        json = """{"page_count":1,"data":[{"id":"1001","name":"搜索片","pic":"https://img.example.invalid/1001.jpg","remarks":"HD","class":"电影"}]}""";
                    }
                    break;
                case "/vod/detail":
                    BodyValid &= body.TryGetProperty("id", out var id) && id.GetString() == "1001";
                    json = """{"data":{"id":"1001","name":"App99电影","pic":"https://img.example.invalid/1001.jpg","year":"2024","area":"大陆","actor":"演员","director":"导演","content":"简介","remarks":"HD","class":"电影","play_from":"line1","play_url":"第01集$https://media.example.invalid/episode.m3u8@line1"}}""";
                    break;
                case "/app/vodParser":
                    ParserCalls++;
                    BodyValid &= body.TryGetProperty("id", out var parserId) && parserId.GetString() == "p1";
                    json = """{"data":"https://media.example.invalid/app99-play.m3u8"}""";
                    break;
                default:
                    throw new InvalidOperationException("Unexpected App99 path " + uri.AbsolutePath);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(App99VodProvider.EncryptPayload(json, uuid), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class M3UPlaylistFixture : HttpMessageHandler
    {
        internal int PlaylistReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "cdn.example.invalid" || uri.AbsolutePath != "/live/list.m3u")
                throw new InvalidOperationException("Unexpected M3U request " + uri);
            PlaylistReads++;
            const string playlist = """
                #EXTM3U
                #EXTINF:-1 tvg-logo="https://img.example.invalid/cctv1.png" group-title="央视",CCTV-1
                https://media.example.invalid/live/cctv1.m3u8
                #EXTINF:-1 tvg-logo="https://img.example.invalid/cctv2.png" group-title="央视",CCTV-2
                https://media.example.invalid/live/cctv2.m3u8
                #EXTINF:-1 group-title="卫视",湖南卫视
                https://media.example.invalid/live/hunan.m3u8
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(playlist, Encoding.UTF8, "application/vnd.apple.mpegurl")
            });
        }
    }
}
