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
        await CheckCatalogExtensionsAsync(check);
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
        check(unadaptRouter.DescribeCatalog(unfinishedAmns) != "Unadaptable" && unadaptRouter.CanSearch(unfinishedAmns),
            "An unfinished AMNS protocol remains a visible, searchable C# route rather than a permanent unadaptable notice");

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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization"))
                throw new InvalidOperationException("unexpected live request");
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
