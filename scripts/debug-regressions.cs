using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Diagnostics;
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

internal static class DebugRegressions
{
    internal static async Task RunAsync(string directory, Action<bool, string> check)
    {
        check(new SiteUnavailableException("fixture", "native-crypto-unverified").Cause.Contains("解密", StringComparison.Ordinal) &&
            new SiteUnavailableException("fixture", "android-native-library").Cause.Contains("Windows", StringComparison.Ordinal) &&
            new SiteUnavailableException("fixture", "external-code-disabled").Cause.Contains("未启用", StringComparison.Ordinal),
            "Unified site notices state a concrete native, cryptography or configuration cause instead of a generic unavailable label");
        var unsupportedCrypto = new SiteUnavailableException("fixture", "native-crypto-unverified");
        unsupportedCrypto.Data["adapterErrorSite"] = "com.github.catvod.spider.MyCrypto.awSign: native method";
        check(unsupportedCrypto.Cause.Contains("MyCrypto.awSign", StringComparison.Ordinal),
            "An unsupported native operation is named in the unified notice");
        unsupportedCrypto.Data["adapterErrorSite"] = "com.github.catvod.spider.MyCrypto.unsafe/path?secret";
        check(!unsupportedCrypto.Cause.Contains("secret", StringComparison.Ordinal) &&
            new SiteUnavailableException("fixture", "external-operation-blocked").Cause.Contains("安全策略阻止", StringComparison.Ordinal),
            "Notices reject unsafe operation text and explain blocked external executable behavior");
        var nullLists = JsonSerializer.Deserialize<CmsResponse>("{\"class\":null,\"list\":null}", JsonUtil.Options)!;
        check(nullLists.Categories.Count == 0 && nullLists.List.Count == 0,
            "Explicit null CMS category and media lists normalize to empty collections before provider/router processing");
        using (var stalled = new StalledIsoOrigin())
        using (var playerService = new PlayerService())
        {
            var opening = playerService.PlayAsync(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = stalled.Url, IsDiscImage = true });
            await stalled.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var clock = Stopwatch.StartNew();
            await playerService.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
            check(clock.Elapsed < TimeSpan.FromSeconds(1) && await ThrowsAsync<OperationCanceledException>(() => opening),
                "Stopping cancels stalled remote ISO preparation promptly without waiting for the playback native gate");
        }
        var origin = new Uri("http://example.invalid/");
        check(NativeSiteToolkit.TryParsePlayerAaaa("<script>var player_aaaa={\"url\":\"https://media.invalid/{episode}.m3u8\",\"nested\":{\"a\":1},\"from\":\"main\"};next();</script>", out var player) &&
            player.DecodedUrl == "https://media.invalid/{episode}.m3u8" && !NativeSiteToolkit.TryParsePlayerAaaa("var player_aaaa = []", out _),
            "MacCMS player parsing respects nested JSON and braces inside strings without depending on script-line endings");
        foreach (var json in new[] { "{\"code\" : 4001}", "{\"code\": \"4001\"}", "\uFEFF {\"code\":4001}" })
        {
            var exchange = new HttpExchangeResult(new HttpPayload(Encoding.UTF8.GetBytes(json), "application/json",
                new Uri("https://www.example.invalid/")), HttpStatusCode.OK, [], false);
            check(!NativeSiteToolkit.IsVerifiedResponse(origin, exchange), "Whitespace/string/BOM verification denial remains unverified: " + json.TrimStart('\uFEFF'));
        }
        check(!NativeSiteToolkit.IsSameSiteOrUpgrade(new Uri("https://example.invalid/"), origin) &&
            !NativeSiteToolkit.IsSameSiteOrUpgrade(origin, new Uri("https://example.invalid:444/")) &&
            NativeSiteToolkit.IsSameSiteOrUpgrade(origin, new Uri("https://www.example.invalid/")),
            "Verification allows the canonical HTTPS upgrade while rejecting downgrades and unrelated ports");
        check(SiteSessionStore.MergeCookies("session=old", ["session=new; Max-Age=01200"]) == "session=new" &&
            SiteSessionStore.MergeCookies("session=old", ["session=new; Max-Age = -1"]) == string.Empty &&
            SiteSessionStore.MergeCookies("session=old", ["session=new; x-max-age=0"]) == "session=new",
            "Cookie expiry parses the exact Max-Age attribute and keeps positive ages with leading zeroes");
        await CheckProxyRouteAsync(check);
        var fake = IPAddress.Parse("198.18.0.24");
        check(SourceHttpClient.NeedsPublicDnsFallback("example.invalid", [fake]) &&
            !SourceHttpClient.NeedsPublicDnsFallback("198.18.0.24", [fake]) &&
            !SourceHttpClient.NeedsPublicDnsFallback("media.local", [fake]) &&
            !SourceHttpClient.NeedsPublicDnsFallback("example.invalid", [fake, IPAddress.Loopback]) &&
            !SourceHttpClient.IsPublicAddress(fake),
            "Fake-IP DNS invokes verified public resolution only for external hostnames and never admits private or literal synthetic targets");
        var dnsJson = "{\"Status\":0,\"Question\":[{\"name\":\"example.invalid.\",\"type\":1}],\"Answer\":[{\"type\":1,\"data\":\"8.8.8.8\"}]}";
        check(DnsResolverService.ParseDohResponse(Encoding.UTF8.GetBytes(dnsJson), "example.invalid").Single().Equals(IPAddress.Parse("8.8.8.8")) &&
            DnsResolverService.ParseDohResponse(Encoding.UTF8.GetBytes(dnsJson.Replace("[{\"name\":\"example.invalid.\",\"type\":1}]", "{\"name\":\"example.invalid.\",\"type\":1}")), "example.invalid").Length == 1 &&
            DnsResolverService.ParseDohResponse(Encoding.UTF8.GetBytes(dnsJson), "other.invalid").Length == 0 &&
            DnsResolverService.ParseDohResponse("{\"Status\":\"0\",\"Answer\":null}"u8.ToArray(), "example.invalid").Length == 0,
            "Bounded DoH parsing verifies the original question and rejects mismatched or malformed envelopes");

        using var database = new DatabaseService();
        var managedDirectory = Path.Combine(TV.Services.Persistence.AppPaths.LocalRepositories, "debug-policy");
        Directory.CreateDirectory(managedDirectory);
        var managedJar = Path.Combine(managedDirectory, "fixture.png");
        await File.WriteAllTextAsync(managedJar, "inert fixture");
        check(ExternalSpiderPolicy.TryExecutableUri(new Uri(managedJar).AbsoluteUri, out _) &&
            !ExternalSpiderPolicy.TryExecutableUri(new Uri(Path.Combine(directory, "outside.jar")).AbsoluteUri, out _),
            "Only files owned by imported repositories can be sent to the external Java runtime");
        using (var fixture = new SearchFixture())
        using (var http = new SourceHttpClient(fixture))
        {
            const string keyword = "三体 & 汉字=甲+乙%20";
            var site = new SourceSite { Type = 3, Api = "csp_XBPQ", Key = "post-rules", Ext = JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["主页url"] = "https://search.example.invalid/",
                ["搜索url"] = "https://search.example.invalid/search;post;wd={wd}&pg={pg}&fixed=a+b",
                ["搜索二次截取"] = "<scope>&&</scope>", ["搜索数组"] = "<result>&&</result>",
                ["搜索标题"] = "<name>&&</name>", ["搜索链接"] = "<link>&&</link>", ["搜索图片"] = "<image>&&</image>"
            }) };
            var result = await new XbpqVodProvider(http).SearchAsync(site, keyword, 2);
            check(fixture.Fields.Count == 3 && fixture.Fields["wd"] == keyword && fixture.Fields["pg"] == "2" && fixture.Fields["fixed"] == "a b",
                "XBPQ POST search preserves Unicode, ampersand, equals, plus and literal percent without injecting form fields");
            check(result.List.Count == 1 && result.List[0].Name == "范围内" && result.List[0].Id == "https://search.example.invalid/one",
                "XBPQ applies independent search scope, array, title and link rules");
            site.Ext = JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["主页url"] = "https://search.example.invalid/", ["搜索url"] = "https://search.example.invalid/search?wd={wd}&pg={pg};post"
            });
            await new XbpqVodProvider(http).SearchAsync(site, keyword, 3);
            check(fixture.Fields.Count == 2 && fixture.Fields["wd"] == keyword && fixture.Fields["pg"] == "3",
                "XBPQ query-style POST templates also preserve special characters exactly once");
        }
        using (var fixture = new AlternateAppFixture())
        using (var http = new SourceHttpClient(fixture))
        {
            var site = new SourceSite { Type = 3, Api = "csp_AppQi", Key = "alternate-challenge", Ext = JsonSerializer.SerializeToElement(new
                { url = "https://app.example.invalid", dataKey = "0123456789abcdef", dataIv = "0123456789abcdef" }) };
            check(await ThrowsAsync<SiteVerificationRequiredException>(() => new AndroidAppVodProvider(http).SearchAsync(site, "三体", 1)),
                "The alternate App endpoint's browser challenge is preserved after a primary 404");
        }
        using (var http = new SourceHttpClient(new SearchFixture()))
        using (var runtime = new SpiderRuntime(database))
        {
            var provider = new CacheFixture();
            using var router = new VodClientRouter(new CmsClient(http), new SpiderVodClient(runtime), new NativeVodProviderRouter([provider]));
            var site = new SourceSite { Key = "cache-generation", Type = 3, Api = "csp_CacheFixture" };
            var oldRead = router.GetHomeAsync(site);
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            router.InvalidateSiteCache(site);
            var current = await router.GetHomeAsync(site).WaitAsync(TimeSpan.FromSeconds(2));
            provider.First.TrySetResult(Response("old"));
            await oldRead;
            current.List[0].Name = "caller mutation";
            var cached = await router.GetHomeAsync(site);
            check(provider.Reads == 2 && cached.List.Single().Name == "new",
                "Verification invalidation detaches in-flight catalog requests and old completions cannot repopulate the current cache");
            check(!ReferenceEquals(current.List, cached.List), "Catalog cache returns isolated media lists to every caller");
        }
        var commented = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=1280x720\n\n# CDN comment\nvideo.m3u8\n";
        check(HlsManifest.SelectVariant(commented, 720)?.Contains("video.m3u8", StringComparison.Ordinal) == true,
            "HLS master selection accepts blank lines and comments between STREAM-INF and URI");
        check(HlsManifest.SelectVariant(commented.Replace("# CDN comment", "#EXT-X-ENDLIST"), 720) is null,
            "A missing HLS variant URI cannot consume another HLS tag as its URI");
        using (var dns = new DnsResolverService(database))
        using (var downloads = new VideoDownloadService(dns))
        using (var originServer = new SegmentFixture("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,RESOLUTION=1280x720\nchild.m3u8\n"))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            check(await ThrowsAsync<InvalidDataException>(() => downloads.SaveAsync(new PlaybackRequest { Kind = PlaybackKind.Vod,
                Url = originServer.BaseUrl + "child.m3u8" }, Path.Combine(directory, "cyclic-download.m3u8"), new Progress<double>(), timeout.Token)),
                "A self-referencing HLS download fails explicitly before acquiring a recursive resource lock");
            check(!File.Exists(Path.Combine(directory, "cyclic-download.m3u8")), "A rejected HLS cycle leaves no committed download");
        }
    }

    private sealed class DeferredProxy(Uri? route) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public bool IsBypassed(Uri host) => false;
        public Uri? GetProxy(Uri destination) => route;
    }

    private static async Task CheckProxyRouteAsync(Action<bool, string> check)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = stop.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var origin = new Uri("https://video.invalid/sample.ts?signature=private");
        var validated = IPAddress.Parse("8.8.8.8"); // only a header value, never contacted
        Task<Stream> Open(params IPAddress[] addresses) =>
            PublicHttpRoute.OpenAsync(origin, addresses, proxy, token).AsTask();

        var direct = new DeferredProxy(null);
        check(PublicHttpRoute.SelectProxy(origin, direct) is null &&
            PublicHttpRoute.SelectProxy(origin, proxy) == proxy.Address,
            "Windows proxy selection honors a deferred DIRECT result and a configured HTTP proxy");
        check(await ThrowsAsync<HttpRequestException>(() =>
            PublicHttpRoute.OpenAsync(origin, [IPAddress.Loopback], direct, token).AsTask()),
            "A deferred DIRECT result never permits private targets");
        foreach (var invalid in new[] { origin, new Uri("socks5://localhost:1080"), new Uri("https://user@localhost") })
            check(await ThrowsAsync<HttpRequestException>(() => Task.FromResult(
                    PublicHttpRoute.SelectProxy(origin, new DeferredProxy(invalid)))),
                "An unsupported explicit proxy never falls back to DIRECT: " + invalid.Scheme);

        check(await ThrowsAsync<HttpRequestException>(() => Open(IPAddress.Loopback)) &&
            await ThrowsAsync<HttpRequestException>(() => Open(validated, IPAddress.IPv6Loopback)) &&
            await ThrowsAsync<HttpRequestException>(() => Open(IPAddress.Parse("198.18.1.1"))) &&
            await ThrowsAsync<OperationCanceledException>(() =>
                PublicHttpRoute.OpenAsync(origin, [validated], proxy, new CancellationToken(true)).AsTask()) &&
            !listener.Pending(), "Public route rejects local, mixed, synthetic and cancelled requests before contacting a proxy");

        async Task<string> ServeAsync(string status)
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var text = new StringBuilder();
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line) text.AppendLine(line);
            var headers = $"HTTP/1.1 {status}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
            if (status.StartsWith("200", StringComparison.Ordinal))
            {
                var data = new byte[4];
                await stream.ReadExactlyAsync(data, token);
                await stream.WriteAsync(data, token);
            }
            return text.ToString();
        }

        var echo = ServeAsync("200 Connection established");
        await using (var socket = await Open(validated))
        {
            await socket.WriteAsync("ping"u8.ToArray(), token);
            var data = new byte[4];
            await socket.ReadExactlyAsync(data, token);
            var headers = await echo;
            check(headers.StartsWith("CONNECT 8.8.8.8:443 HTTP/1.1", StringComparison.Ordinal) &&
                !headers.Contains("video.invalid") && !headers.Contains("private") &&
                !headers.Contains("Authorization", StringComparison.OrdinalIgnoreCase) && data.AsSpan().SequenceEqual("ping"u8),
                "The local proxy receives only a validated IP and port, then returns a working duplex stream");
        }
        var refused = ServeAsync("407 Proxy Authentication Required\r\nContent-Length: 0\r\nConnection: close");
        try
        {
            using var unused = await Open(validated, IPAddress.Parse("8.8.4.4"));
            check(false, "Rejected proxy authentication must not fall back to direct access");
        }
        catch (HttpRequestException ex)
        {
            check(ex.HttpRequestError == HttpRequestError.ProxyTunnelError &&
                ex.StatusCode == HttpStatusCode.ProxyAuthenticationRequired && !listener.Pending(),
                "Explicit proxy refusal ends the attempt without direct fallback or authentication replay");
        }
        await refused;
    }

    private static CmsResponse Response(string name) => new() { List = [new VodItem { Id = "one", Name = name }] };
    private static async Task<bool> ThrowsAsync<T>(Func<Task> operation) where T : Exception
    { try { await operation(); return false; } catch (T) { return true; } }

    private sealed class SearchFixture : HttpMessageHandler
    {
        internal Dictionary<string, string> Fields = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Fields = (await request.Content!.ReadAsStringAsync(token)).Split('&').Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));
            const string html = "<result><name>范围外</name><link>/outside</link></result><scope><result><name>范围内</name><link>/one</link><image>/one.jpg</image></result></scope>";
            return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(html) };
        }
    }
    private sealed class AlternateAppFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(
            new HttpResponseMessage(request.RequestUri!.AbsolutePath.Contains("qijiappapi", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden)
            { RequestMessage = request, Content = new StringContent("<html>cf-browser-verification</html>") });
    }
    private sealed class CacheFixture : INativeVodProvider
    {
        internal int Reads;
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<CmsResponse> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CanHandle(SourceSite site) => site.Api == "csp_CacheFixture";
        public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Reads) != 1) return Task.FromResult(Response("new"));
            Started.TrySetResult(true);
            return First.Task;
        }
        public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
    private sealed class StalledIsoOrigin : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _serve;
        internal readonly TaskCompletionSource<bool> Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Url { get; }
        internal StalledIsoOrigin()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/stalled.iso";
            _serve = ServeAsync();
        }
        private async Task ServeAsync()
        {
            using var connection = await _listener.AcceptTcpClientAsync(_lifetime.Token);
            Accepted.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, _lifetime.Token);
        }
        public void Dispose()
        {
            _lifetime.Cancel(); _listener.Stop();
            try { _serve.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            _lifetime.Dispose();
        }
    }
}
