using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using TV.Models;
using TV.Services.Playback;

// CA1068 定向豁免：本类四个核心方法的 CancellationToken 参数位置已作为公共契约被全仓 60+ 站点适配器调用，
// 全量重排收益（纯 API 卫生）远小于回归风险，保持既有签名稳定。
#pragma warning disable CA1068

namespace TV.Services.Http;

public sealed record HttpPayload(byte[] Content, string ContentType, Uri FinalUri);
public sealed record HttpMediaRange(byte[] Content, long? TotalLength, Uri FinalUri);
public sealed record HttpExchangeResult(HttpPayload Payload, HttpStatusCode StatusCode, IReadOnlyList<string> SetCookies, bool HasCloudflareChallenge);

public sealed class SourceHttpClient : IDisposable
{
    public const string DefaultUserAgent = "okhttp/3.12.11";
    private readonly HttpClient _client;
    private readonly DnsResolverService _dns;
    private readonly bool _ownsDns;
    private readonly SiteSessionStore? _sessions;
    private readonly bool _publicOnly;
    private readonly bool _hasCustomHandler;

    public SourceHttpClient(DnsResolverService? dns = null, SiteSessionStore? sessions = null) : this(dns, sessions, false) { }

    internal SourceHttpClient(DnsResolverService? dns, SiteSessionStore? sessions, bool useSystemDns, bool publicOnly = false)
    {
        _dns = dns ?? new DnsResolverService(new Persistence.DatabaseService(), ownsDatabase: true);
        _ownsDns = dns is null;
        _sessions = publicOnly ? null : sessions;
        _publicOnly = publicOnly;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _client = CreateClient(useSystemDns);
    }

    internal SourceHttpClient(HttpMessageHandler handler, SiteSessionStore? sessions = null)
    {
        _dns = new DnsResolverService(new Persistence.DatabaseService(), ownsDatabase: true);
        _ownsDns = true;
        _hasCustomHandler = true;
        _sessions = sessions;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _client = new HttpClient(handler);
    }

    public SiteSessionStore? Sessions => _sessions;
    internal bool HasCustomHandler => _hasCustomHandler;

    private HttpClient CreateClient(bool useSystemDns) => new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 10,
            EnableMultipleHttp2Connections = true,
            UseProxy = !_publicOnly, // PublicHttpRoute applies the system route after validating the origin.
            ConnectCallback = _publicOnly ? ConnectPublicAsync : useSystemDns ? null : _dns.ConnectAsync,
            UseCookies = false
        });

    public async Task<HttpPayload> GetBytesAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        int maxBytes = 12 * 1024 * 1024,
        CancellationToken cancellationToken = default,
        bool scopeRedirectHeaders = false,
        TimeSpan? requestTimeout = null)
    {
        if (!_publicOnly && Uri.TryCreate(url, UriKind.Absolute, out var local) && local.IsFile)
            return new HttpPayload(await Configuration.LocalRepositoryStorage.ReadAsync(local, maxBytes, cancellationToken).ConfigureAwait(false),
                "application/octet-stream", local);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("仅支持有效的 HTTP/HTTPS 地址。", nameof(url));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout ?? TimeSpan.FromSeconds(20));
        try
        {
            using var response = await SendFollowingAsync(HttpMethod.Get, uri, headers, null, scopeRedirectHeaders, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await ReadPayloadAsync(response, uri, maxBytes, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("连接超时，请稍后重试或调整网络环境。", ex);
        }
    }

    /// <summary>
    /// Performs an HTTP GET returning status code, Set-Cookie headers, and body without throwing on 4xx/5xx,
    /// allowing providers to detect CAPTCHA / WAF verification challenges accurately.
    /// With a matching content-type predicate, a successful media response is returned without buffering its body.
    /// </summary>
    public async Task<HttpExchangeResult> GetExchangeAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        int maxBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default,
        bool scopeRedirectHeaders = false,
        TimeSpan? requestTimeout = null,
        Func<string, bool>? skipBodyForContentType = null)
    {
        if (!_publicOnly && Uri.TryCreate(url, UriKind.Absolute, out var local) && local.IsFile)
            return new HttpExchangeResult(new HttpPayload(await Configuration.LocalRepositoryStorage.ReadAsync(local, maxBytes, cancellationToken).ConfigureAwait(false),
                "application/octet-stream", local), HttpStatusCode.OK, [], false);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("仅支持有效的 HTTP/HTTPS 地址。", nameof(url));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout ?? TimeSpan.FromSeconds(20));
        try
        {
            using var response = await SendFollowingAsync(HttpMethod.Get, uri, headers, null, scopeRedirectHeaders, timeout.Token).ConfigureAwait(false);
            var setCookies = ReadSetCookies(response);
            var hasCf = response.Headers.TryGetValues("cf-mitigated", out var cfValues) &&
                cfValues.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));
            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var payload = response.IsSuccessStatusCode && !hasCf && skipBodyForContentType?.Invoke(contentType) == true
                ? new HttpPayload([], contentType, response.RequestMessage?.RequestUri ?? uri)
                : await ReadPayloadAsync(response, uri, maxBytes, timeout.Token).ConfigureAwait(false);
            return new HttpExchangeResult(payload, response.StatusCode, setCookies, hasCf);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("请求超时，请稍后重试。", ex);
        }
    }

    /// <summary>
    /// Submits an application/x-www-form-urlencoded POST request (used for user-entered image CAPTCHA forms).
    /// </summary>
    public async Task<HttpExchangeResult> PostFormAsync(
        string url,
        IEnumerable<KeyValuePair<string, string>> formFields,
        IReadOnlyDictionary<string, string>? headers = null,
        int maxBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default,
        bool followRedirects = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("仅支持有效的 HTTP/HTTPS 地址。", nameof(url));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var content = new FormUrlEncodedContent(formFields);
        try
        {
            using var response = followRedirects
                ? await SendFollowingAsync(HttpMethod.Post, uri, headers, content, false, timeout.Token).ConfigureAwait(false)
                : await SendWithSessionAsync(_client, HttpMethod.Post, uri, headers, content, timeout.Token).ConfigureAwait(false);
            var setCookies = ReadSetCookies(response);
            var hasCf = response.Headers.TryGetValues("cf-mitigated", out var cfValues) &&
                cfValues.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));
            var payload = await ReadPayloadAsync(response, uri, maxBytes, timeout.Token).ConfigureAwait(false);
            return new HttpExchangeResult(payload, response.StatusCode, setCookies, hasCf);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("提交超时，请稍后重试。", ex);
        }
    }

    /// <summary>
    /// Submits an application/json POST request using the shared DNS/timeout/decompression pipeline.
    /// </summary>
    public async Task<HttpExchangeResult> PostJsonAsync(
        string url,
        string jsonBody,
        IReadOnlyDictionary<string, string>? headers = null,
        int maxBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default,
        TimeSpan? requestTimeout = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("仅支持有效的 HTTP/HTTPS 地址。", nameof(url));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout ?? TimeSpan.FromSeconds(20));
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        try
        {
            using var response = await SendFollowingAsync(HttpMethod.Post, uri, headers, content, false, timeout.Token).ConfigureAwait(false);
            var setCookies = ReadSetCookies(response);
            var hasCf = response.Headers.TryGetValues("cf-mitigated", out var cfValues) &&
                cfValues.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));
            var payload = await ReadPayloadAsync(response, uri, maxBytes, timeout.Token).ConfigureAwait(false);
            return new HttpExchangeResult(payload, response.StatusCode, setCookies, hasCf);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("提交超时，请稍后重试。", ex);
        }
    }

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> from the start of a remote media segment (using HTTP Range when supported)
    /// without downloading the full object. Used for fast bounded container/bitstream metadata probing.
    /// </summary>
    // A preview may stop as soon as its frame is decoded. Keep reads on the
    // same loopback proxy and never attach a site session or follow it off-host.
    internal async Task<T> ReadLocalMediaAsync<T>(Uri source, string agent, Func<Stream, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        if (!source.IsLoopback || !MediaRequestHeaders.IsHttpAddress(source)) throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var headers = new Dictionary<string, string> { ["User-Agent"] = agent };
        using var response = await SendFollowingAsync(HttpMethod.Get, source, headers, null, true, timeout.Token,
            allowDestination: target => MediaRequestHeaders.SameOrigin(source, target)).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("本地预览分片不可用。");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await read(stream, timeout.Token).ConfigureAwait(false);
    }

    public async Task<byte[]?> ReadHeadBytesAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? headers = null,
        int maxBytes = 128 * 1024,
        TimeSpan? requestTimeout = null,
        CancellationToken cancellationToken = default) =>
        (await ReadMediaRangeAsync(uri, 0, maxBytes - 1, headers, maxBytes, requestTimeout, cancellationToken)
            .ConfigureAwait(false))?.Content;

    internal async Task<HttpMediaRange?> ReadMediaRangeAsync(
        Uri uri,
        long? from,
        long? to,
        IReadOnlyDictionary<string, string>? headers = null,
        int maxBytes = 128 * 1024,
        TimeSpan? requestTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (uri.Scheme is not ("http" or "https") || maxBytes <= 0 || from < 0 || to < 0 ||
            from is null && to is not > 0 || from > 0 && to < from) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout ?? TimeSpan.FromMilliseconds(1200));
        try
        {
            using var response = await SendFollowingAsync(HttpMethod.Get, uri, headers, null, true, timeout.Token,
                range: new RangeHeaderValue(from, to)).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var contentRange = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.PartialContent &&
                (contentRange?.From is null || from.HasValue && contentRange.From != from ||
                 to.HasValue && contentRange.To > to || from > 0 && to.HasValue && contentRange.To != to)) return null;
            if ((from is null || from > 0) && response.StatusCode != HttpStatusCode.PartialContent) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[maxBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            if (total == 0) return null;
            var length = contentRange?.Length ?? (response.StatusCode == HttpStatusCode.OK ? response.Content.Headers.ContentLength : null);
            return new HttpMediaRange(total == buffer.Length ? buffer : buffer[..total], length, response.RequestMessage?.RequestUri ?? uri);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            return null;
        }
    }

    private static string[] ReadSetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];

    private static async Task<HttpPayload> ReadPayloadAsync(HttpResponseMessage response, Uri fallbackUri, int maxBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("响应内容超过允许大小。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var memory = new MemoryStream(response.Content.Headers.ContentLength is > 0 and <= int.MaxValue
            ? (int)response.Content.Headers.ContentLength.Value
            : 64 * 1024);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > maxBytes) throw new InvalidDataException("响应内容超过允许大小。");
            await memory.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return new HttpPayload(memory.ToArray(), response.Content.Headers.ContentType?.MediaType ?? string.Empty, response.RequestMessage?.RequestUri ?? fallbackUri);
    }

    internal async Task<string?> ProbeMediaTypeAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using (var head = await SendFollowingAsync(HttpMethod.Head, uri, headers, null, true, timeout.Token).ConfigureAwait(false))
            {
                if (head.IsSuccessStatusCode && !IsGenericMediaType(head.Content.Headers.ContentType?.MediaType))
                    return HlsManifest.RecognizeResponse((head.RequestMessage?.RequestUri ?? uri).AbsoluteUri, head.Content.Headers.ContentType?.MediaType);
                if (head.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            }

            // Some signed/CDN URLs only support GET or advertise application/octet-stream.
            const int probeSize = 4096;
            using var response = await SendFollowingAsync(HttpMethod.Get, uri, headers, null, true, timeout.Token,
                range: new RangeHeaderValue(0, probeSize - 1)).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var address = response.RequestMessage?.RequestUri ?? uri;
            var type = response.Content.Headers.ContentType?.MediaType;
            if (HlsManifest.RecognizeResponse(address.AbsoluteUri, type) is { } recognized) return recognized;
            if (!IsGenericMediaType(type) || response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange?.From != 0) return null;

            var prefix = new byte[probeSize];
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var count = await stream.ReadAtLeastAsync(prefix, 64, false, timeout.Token).ConfigureAwait(false);
            var detected = RecognizeMediaPrefix(prefix.AsSpan(0, count));
            if (detected is not null || count < 64 || count == probeSize) return detected;
            count += await stream.ReadAtLeastAsync(prefix.AsMemory(count), probeSize - count, false, timeout.Token).ConfigureAwait(false);
            return RecognizeMediaPrefix(prefix.AsSpan(0, count));
        }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    private static string? RecognizeMediaPrefix(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith("\uFEFF"u8)) prefix = prefix[3..];
        if (prefix.StartsWith("#EXTM3U"u8) && prefix.IndexOf("#EXT-X-"u8) >= 0)
            return "application/vnd.apple.mpegurl";
        return AudioMedia.ProbeSignature(prefix);
    }

    private static bool IsGenericMediaType(string? type) => type is null or "" or "application/octet-stream" or "binary/octet-stream";

    internal async Task<HttpPayload> GetTrustedBytesAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, int maxBytes,
        Func<Uri, bool> allowDestination, CancellationToken token)
    {
        using var response = await SendFollowingAsync(HttpMethod.Get, uri, headers, null, true, token, allowDestination).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await ReadPayloadAsync(response, uri, maxBytes, token).ConfigureAwait(false);
    }

    // Public directory forms have a fixed HTTPS destination. Do not attach
    // a browser verification session or follow redirects with the form body.
    internal async Task<HttpExchangeResult> PostPublicDirectoryAsync(Uri uri, IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> fields, CancellationToken token)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || !IsPublicHttpAddress(uri))
            throw new InvalidDataException("目录地址无效。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var content = new FormUrlEncodedContent(fields);
        using var response = await SendWithSessionAsync(_client, HttpMethod.Post, uri, headers, content, timeout.Token,
            addDefaultReferer: false, allowSession: false).ConfigureAwait(false);
        var payload = await ReadPayloadAsync(response, uri, 2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
        return new HttpExchangeResult(payload, response.StatusCode, [], false);
    }

    internal async Task<HttpExchangeResult> SendTrustedApiAsync(Uri uri, IReadOnlyDictionary<string, string> headers,
        string? jsonBody, int maxBytes, TimeSpan requestTimeout, CancellationToken token, Func<Uri, bool>? allowRedirect = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(requestTimeout);
        using var body = jsonBody is null ? null : new StringContent(jsonBody, Encoding.UTF8, "application/json");
        using var response = await SendFollowingAsync(body is null ? HttpMethod.Get : HttpMethod.Post, uri, headers, body,
            true, timeout.Token, destination => MediaRequestHeaders.SameOrigin(uri, destination) ||
                allowRedirect?.Invoke(destination) == true).ConfigureAwait(false);
        var payload = await ReadPayloadAsync(response, uri, maxBytes, timeout.Token).ConfigureAwait(false);
        return new HttpExchangeResult(payload, response.StatusCode, [], false);
    }

    // Inspect a public embed endpoint without following its redirect, requesting repository
    // credentials or downloading the body. The provider must validate the target before use.
    internal async Task<Uri?> ReadPublicMediaRedirectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || !IsPublicHttpAddress(uri)) throw new InvalidDataException("无效的媒体接口。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        using var response = await SendWithSessionAsync(_client, HttpMethod.Get, uri, headers, null, deadline.Token,
            addDefaultReferer: false, allowSession: false).ConfigureAwait(false);
        return MediaRequestHeaders.IsRedirect(response.StatusCode) &&
            response.Headers.Location is { IsAbsoluteUri: true } location && IsPublicHttpAddress(location) ? location : null;
    }

    internal static bool IsPublicHttpAddress(Uri uri) =>
        MediaRequestHeaders.IsHttpAddress(uri) && string.IsNullOrEmpty(uri.UserInfo) &&
        (!IPAddress.TryParse(uri.Host, out var literal) || IsPublicAddress(literal));

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.None) || address.Equals(IPAddress.Broadcast) || address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] is not (0 or 10 or 127 or >= 224) &&
                !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && bytes[1] == 168) &&
                !(bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99) &&
                !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) &&
                !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2) &&
                !(bytes[0] == 198 && bytes[1] is 18 or 19) &&
                !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) &&
                !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        // Only native global unicast. Reject scoped, NAT64, Teredo, 6to4 and documentation ranges.
        return address.ScopeId == 0 && (bytes[0] & 0xE0) == 0x20 &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] < 2) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) &&
            !(bytes[0] == 0x3F && bytes[1] == 0xFF && (bytes[2] & 0xF0) == 0);
    }

    internal static ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token) =>
        ConnectPublicCoreAsync(context, 1, HttpClient.DefaultProxy, token);

    internal static readonly HttpRequestOptionsKey<bool> RecheckWidgetDns = new("TV.Widget.RecheckDns");

    internal static bool CanRecheckWidgetDns(string host, IPAddress[] addresses) =>
        addresses.Length > 0 && !IPAddress.TryParse(host, out _) && !DnsResolverService.IsLocalOrLanHost(host) &&
        addresses.All(IsPublicAddress);

    // The host chooses an HTTPS route after pinning public addresses. Widgets
    // never supply a proxy, see its details, or send credentials to CONNECT.
    internal static ValueTask<Stream> ConnectWidgetAsync(SocketsHttpConnectionContext context, CancellationToken token) =>
        ConnectPublicCoreAsync(context, DnsResolverService.WidgetPublicDns,
            context.InitialRequestMessage.RequestUri?.Scheme == "https" ? HttpClient.DefaultProxy : null, token);

    internal static ValueTask<Stream> ConnectWidgetTunnelAsync(SocketsHttpConnectionContext context, CancellationToken token,
        Func<IPEndPoint,CancellationToken,ValueTask<Stream>> tunnel) =>
        ConnectPublicCoreAsync(context, DnsResolverService.WidgetPublicDns, null, token, tunnel);

    private static async ValueTask<Stream> ConnectPublicCoreAsync(SocketsHttpConnectionContext context, int fallbackResolver,
        IWebProxy? systemProxy, CancellationToken token, Func<IPEndPoint,CancellationToken,ValueTask<Stream>>? tunnel = null)
    {
        var host = context.DnsEndPoint.Host;
        var origin = context.InitialRequestMessage.RequestUri;
        if (origin is null || !string.Equals(origin.IdnHost, host, StringComparison.OrdinalIgnoreCase) ||
            origin.Port != context.DnsEndPoint.Port)
            throw new HttpRequestException("连接目标与已验证的请求不一致。");
        if (DnsResolverService.IsLocalOrLanHost(host) && !IPAddress.TryParse(host, out _)) throw new HttpRequestException("禁止访问本地网络地址。");
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        var recheck = fallbackResolver == DnsResolverService.WidgetPublicDns &&
            context.InitialRequestMessage.Options.TryGetValue(RecheckWidgetDns, out var retry) && retry &&
            CanRecheckWidgetDns(host, addresses);
        if (NeedsPublicDnsFallback(host, addresses) || recheck)
            addresses = await ResolvePublicDnsAsync(host, fallbackResolver, token).ConfigureAwait(false);
        var routeOrigin = fallbackResolver == DnsResolverService.WidgetPublicDns
            ? new Uri(origin.GetLeftPart(UriPartial.Authority)) : origin;
        return await PublicHttpRoute.OpenAsync(routeOrigin, addresses, systemProxy, token, tunnel).ConfigureAwait(false);
    }

    private static readonly HttpClient PublicDnsHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Expires, IPAddress[] Addresses)> PublicDnsCache = new(StringComparer.OrdinalIgnoreCase);

    internal static bool NeedsPublicDnsFallback(string host, IPAddress[] addresses) => !IPAddress.TryParse(host, out _) &&
        !DnsResolverService.IsLocalOrLanHost(host) && addresses.Any(IsFakeDnsAddress) && addresses.All(address => IsPublicAddress(address) || IsFakeDnsAddress(address));

    private static bool IsFakeDnsAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 198 && bytes[1] is 18 or 19;
    }

    // A screenful of covers may create several connections to one CDN at
    // once. Share the bounded DNS lookup; cancellation belongs to each waiter.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<IPAddress[]>>> PublicDnsReads =
        new(StringComparer.OrdinalIgnoreCase);

    private static Task<IPAddress[]> ResolvePublicDnsAsync(string host, int provider, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var cacheKey = $"{provider}/{host}";
        if (PublicDnsCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return Task.FromResult(cached.Addresses);
        return SharedRequests.ReadAsync(PublicDnsReads, cacheKey, () => LookupPublicDnsAsync(host, provider, cacheKey), token);
    }

    private static async Task<IPAddress[]> LookupPublicDnsAsync(string host, int provider, string cacheKey)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        // A VPN's synthetic DNS address is never connected to. Resolve the hostname through
        // the fixed HTTPS resolver, validate every result, then pin the actual socket to that IP.
        var addresses = await DnsResolverService.QueryDohAsync(PublicDnsHttp, host, provider, token).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("加密 DNS 未返回可验证的公网地址。");
        if (PublicDnsCache.Count >= 128)
            foreach (var entry in PublicDnsCache.OrderBy(item => item.Value.Expires).Take(32)) PublicDnsCache.TryRemove(entry.Key, out _);
        PublicDnsCache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(1), addresses);
        return addresses;
    }

    private async Task<HttpResponseMessage> SendFollowingAsync(HttpMethod method, Uri origin,
        IReadOnlyDictionary<string, string>? headers, HttpContent? content, bool scopeReferer, CancellationToken token,
        Func<Uri, bool>? allowDestination = null, RangeHeaderValue? range = null)
    {
        if (!MediaRequestHeaders.IsHttpAddress(origin)) throw new HttpRequestException("请求地址无效。");
        var target = origin;
        for (var count = 0; ; count++)
        {
            if (_publicOnly && !IsPublicHttpAddress(target)) throw new HttpRequestException("目标地址未通过公网安全校验。");
            if (allowDestination is not null && !allowDestination(target))
                throw new HttpRequestException("HTTP 请求跳转到了未受信任的地址。");
            var sameOrigin = MediaRequestHeaders.SameOrigin(origin, target);
            var scoped = headers is null ? null : MediaRequestHeaders.ForTarget(headers, origin, target);
            var response = await SendWithSessionAsync(_client, method, target, scoped, content, token,
                addDefaultReferer: !scopeReferer || sameOrigin, allowSession: allowDestination is null, range: range).ConfigureAwait(false);
            if (!MediaRequestHeaders.IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                return response;
            using (response)
            {
                if (count >= 7) throw new HttpRequestException("HTTP 重定向次数过多。");
                var next = MediaRequestHeaders.RedirectTarget(target, location);
                var nextMethod = MediaRequestHeaders.RedirectMethod(method, response.StatusCode);
                if (nextMethod != method) content = null;
                if (content is not null && !MediaRequestHeaders.SameOrigin(target, next))
                    throw new HttpRequestException("HTTP 请求正文不能跨域重定向。");
                method = nextMethod;
                target = next;
            }
        }
    }

    private async Task<HttpResponseMessage> SendWithSessionAsync(HttpClient client, HttpMethod method, Uri uri,
        IReadOnlyDictionary<string, string>? headers, HttpContent? content, CancellationToken token,
        bool addDefaultReferer = true, bool allowSession = true, RangeHeaderValue? range = null)
    {
        var effectiveHeaders = headers;
        if (allowSession && _sessions is not null)
        {
            var session = await _sessions.GetAsync(uri, token).ConfigureAwait(false);
            if (session is not null)
            {
                var merged = headers is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
                merged.TryGetValue("Cookie", out var existingCookie);
                merged["Cookie"] = string.IsNullOrWhiteSpace(existingCookie)
                    ? session.CookieHeader
                    : SiteSessionStore.MergeCookies(existingCookie, session.CookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (!string.IsNullOrWhiteSpace(session.UserAgent))
                    merged["User-Agent"] = session.UserAgent;
                effectiveHeaders = merged;
            }
        }
        return await SendAsync(client, method, uri, effectiveHeaders, content, token, addDefaultReferer, range).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, Uri uri,
        IReadOnlyDictionary<string, string>? headers, HttpContent? content, CancellationToken token, bool addDefaultReferer = true,
        RangeHeaderValue? range = null)
    {
        uri = AsWireUri(uri);
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (addDefaultReferer) request.Headers.Referrer = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                request.Headers.Remove(key);
                if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(value, UriKind.Absolute, out var referer) && MediaRequestHeaders.IsHttpAddress(referer))
                {
                    request.Headers.Referrer = AsWireUri(referer);
                    continue;
                }
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }
        if (range is not null) request.Headers.Range = range;

        try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
        finally { request.Content = null; }
    }

    private static Uri AsWireUri(Uri uri) => uri.HostNameType == UriHostNameType.Dns &&
        !uri.Host.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase)
        ? new UriBuilder(uri) { Host = uri.IdnHost }.Uri
        : uri;

    public async Task<string> GetStringAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        var payload = await GetBytesAsync(url, headers, cancellationToken: cancellationToken).ConfigureAwait(false);
        return DecodeText(payload.Content);
    }

    internal static string DecodeText(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        if (_ownsDns) _dns.Dispose();
    }
}
