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
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

internal static class RepositoryAdaptationRegressions
{
    internal static async Task RunAsync(string directory, Action<bool, string> check)
    {
        await AmnsNativeRegressions.RunAsync(check);
        using (var services = new TV.Services.AppServices())
            check(services.NativeVod is not null && services.Vod is not null && services.Playback is not null,
                "Actual provider graph initializes without requiring a WinUI dispatcher for HTTP and Java adapters");
        var wrappedHls = "http://127.0.0.1:9997/m3u8?url=" + Uri.EscapeDataString("https://media.example.invalid/index.m3u8?token=a%2Bb");
        check(AndroidHostMedia.TryGetHlsTarget(wrappedHls, out var hlsTarget) && hlsTarget.AbsoluteUri == "https://media.example.invalid/index.m3u8?token=a%2Bb",
            "The Android host HLS wrapper preserves the complete escaped upstream address");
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
            var jianpianSite = new SourceSite { Key = "jianpian-modern", Api = "csp_JianPian", Type = 3,
                Ext = JsonSerializer.SerializeToElement(new { site = new[] { jianpianFixture.Url + "offline/", jianpianFixture.Url + "modern/" } }) };
            var jianpianHome = await jianpianClient.GetHomeAsync(jianpianSite);
            var jianpianPage1 = await jianpianClient.GetCategoryAsync(jianpianSite, "1", 1);
            var jianpianPage2 = await jianpianClient.GetCategoryAsync(jianpianSite, "1", 2);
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
            check((await nativeOnly.ResolvePlayAsync(external, "原线", wrapper)).Url == "https://media.example.invalid/index.m3u8",
                "The exact Android host HLS wrapper is mapped to its public target in C# without contacting that host");
        }
        check(await ThrowsAsync<InvalidDataException>(() => Task.FromResult(AndroidAppVodProvider.Decrypt("invalid", AppFixture.Key, AppFixture.Key))), "AES decoder rejects malformed ciphertext");
        var jsonText = "{\"list\":[{\"vod_id\":\"v1\"}]}";
        check(RepoPackProtocolProvider.Decode(Convert.ToBase64String(Encoding.UTF8.GetBytes(jsonText)), "base64", "", "", "") == jsonText,
            "Declarative protocol decodes Base64 JSON");
        check(RepoPackProtocolProvider.Decode("{\"outer\":{\"list\":[]}}", "json-path", "", "", "outer") == "{\"list\":[]}",
            "Declarative JSON path unwraps nested responses");
        using var dns = new DnsResolverService(database);
        using var cloud = new CloudDriveService(database, dns);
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
        internal const string Key = "0123456789abcdef";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/repository")
            {
                if (request.RequestUri.Host == "original.example.invalid" && PrimaryUnavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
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
}
