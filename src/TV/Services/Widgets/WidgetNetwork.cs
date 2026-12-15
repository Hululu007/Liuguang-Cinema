using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TV.Services.Http;
using TV.Services.Imaging;
using TV.Services.Playback;

namespace TV.Services.Widgets;

// No application cookies, credentials or implicit redirects.
internal static class WidgetNetwork
{
    // Installation uses the host network policy. Scripts cannot choose a proxy.
    // Runtime scripts and their poster requests stay on an isolated connection pool.
    private static readonly HttpClient Client = CreateClient(install: false);
    private static readonly HttpClient Downloads = CreateClient(install: true);

    // Only assigned in the disposable worker process, before executing the one job.
    internal static WidgetProxy? WorkerProxy { private get; set; }

    private static HttpClient CreateClient(bool install) => new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        ConnectCallback = install
            ? SourceHttpClient.ConnectPublicAsync
            : (context,token) => WorkerProxy is { } proxy
                ? SourceHttpClient.ConnectWidgetTunnelAsync(context,token,proxy.OpenAsync)
                : SourceHttpClient.ConnectWidgetAsync(context,token),
        AutomaticDecompression = DecompressionMethods.All, MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(install ? 6 : 4)
    });

    // Re-resolve once on a failed connection, never after an HTTP response or
    // certificate error. Reuse the original request budget and the same TLS name.
    internal static async Task<HttpResponseMessage> SendRuntimeAsync(HttpClient client, HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && request.Method == HttpMethod.Get &&
            request.RequestUri is { Scheme: "https", HostNameType: UriHostNameType.Dns } &&
            (ex is OperationCanceledException { InnerException: TimeoutException } ||
             ex is HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError } &&
             ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.TimedOut or SocketError.HostUnreachable }))
        {
            using var retry = new HttpRequestMessage(HttpMethod.Get, request.RequestUri);
            foreach (var header in request.Headers) retry.Headers.TryAddWithoutValidation(header.Key, header.Value);
            retry.Options.Set(SourceHttpClient.RecheckWidgetDns, true);
            return await client.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
    }

    internal static bool IsAllowed(string? value, bool httpsOnly = false) =>
        value is { Length: > 0 and <= 4096 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        SourceHttpClient.IsPublicHttpAddress(uri) && uri.IsDefaultPort &&
        (!httpsOnly || uri.Scheme == "https") && !DnsResolverService.IsLocalOrLanHost(uri.IdnHost.TrimEnd('.')) &&
        !uri.IsLoopback && !uri.IsUnc && !uri.IdnHost.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    // Artwork is fetched by the host after the sandbox exits. Give it the same public-only
    // runtime policy, no application credentials or cookies and no legacy site header/URL unwrapping.
    internal static async Task<byte[]> FetchPosterAsync(string address, CancellationToken token)
    {
        if (!IsAllowed(address, true)) throw new InvalidDataException("组件图片须使用公开 HTTPS 地址。");
        const int limit = 4 * 1024 * 1024;
        var current = new Uri(address);
        for (var hop = 0; hop <= 4; hop++)
        {
            if (!IsAllowed(current.AbsoluteUri, true)) throw new InvalidDataException("组件图片重定向被拒绝。");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("Liuguang-Cinema/3.0 (https://github.com/binchen6/Liuguang-Cinema)");
            request.Headers.Accept.ParseAdd("image/jpeg,image/png,image/webp,image/*;q=0.8");
            using var response = await SendRuntimeAsync(Client, request, token).ConfigureAwait(false);
            if (MediaRequestHeaders.IsRedirect(response.StatusCode) && response.Headers.Location is { } destination)
            {
                current = MediaRequestHeaders.RedirectTarget(current, destination);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("组件图片过大。");
            await response.Content.LoadIntoBufferAsync(limit, token).ConfigureAwait(false);
            var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (!ImageCacheService.LooksLikeImage(data)) throw new InvalidDataException("组件图片数据无效。");
            return data;
        }
        throw new InvalidDataException("组件图片重定向次数过多。");
    }

    internal static async Task<string> DownloadAsync(string address, CancellationToken token)
    {
        if (!IsAllowed(address, true) || new Uri(address).Query.Length > 0 || new Uri(address).Fragment.Length > 0)
            throw new InvalidDataException("请填写公开的 HTTPS 地址，不要包含令牌、查询参数或片段。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var (code, body, _) = await SendCoreAsync(Downloads, address, null, default, WidgetWorker.MaxSource, limit.Token).ConfigureAwait(false);
        if (code is < 200 or >= 300) throw new InvalidDataException($"下载失败，服务器返回 HTTP {code}。");
        return body.TrimStart('\uFEFF');
    }

    internal static Task<(int Code, string Body, Dictionary<string, string[]> Headers)> SendAsync(string address, string? body,
        JsonElement headers, int maxBytes, CancellationToken token, bool base64 = false, bool followRedirects = true) =>
        SendCoreAsync(Client, address, body, headers, maxBytes, token, base64, followRedirects);

    private static async Task<(int Code, string Body, Dictionary<string, string[]> Headers)> SendCoreAsync(
        HttpClient transport, string address, string? body,
        JsonElement headers, int maxBytes, CancellationToken token, bool base64 = false, bool followRedirects = true)
    {
        if (!IsAllowed(address) || body?.Length > 65536) throw new InvalidDataException("请求超出组件网络范围。");
        var origin = new Uri(address);
        var current = origin;
        for (var hop = 0; ; hop++)
        {
            if (hop > 4 || !IsAllowed(current.AbsoluteUri, origin.Scheme == "https"))
                throw new InvalidDataException("组件重定向被拒绝。");
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, current);
            request.Headers.UserAgent.ParseAdd("Liuguang-Cinema/3.0 (https://github.com/binchen6/Liuguang-Cinema)");
            var contentType = "application/json";
            if (MediaRequestHeaders.SameOrigin(origin, current) && headers.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in headers.EnumerateObject().Take(16))
                {
                    var value = entry.Value.ToString();
                    if (value.Length > 1024 || value.Any(char.IsControl)) continue;
                    var key = entry.Name.ToLowerInvariant();
                    if (key == "content-type" && MediaTypeHeaderValue.TryParse(value, out var mime) &&
                        mime.MediaType is "application/json" or "text/plain" or "application/x-www-form-urlencoded")
                        contentType = mime.MediaType;
                    if (key is not ("accept" or "accept-language" or "user-agent" or "referer" or "origin")) continue;
                    if (key is "referer" or "origin" && !IsAllowed(value)) continue;
                    request.Headers.Remove(key);
                    request.Headers.TryAddWithoutValidation(key, value);
                }
            }
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
            using var response = ReferenceEquals(transport, Client)
                ? await SendRuntimeAsync(transport, request, token).ConfigureAwait(false)
                : await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (followRedirects && MediaRequestHeaders.IsRedirect(response.StatusCode) && response.Headers.Location is { } destination)
            {
                if (body is not null) throw new InvalidDataException("组件提交不能重定向。");
                current = MediaRequestHeaders.RedirectTarget(current, destination);
                continue;
            }
            if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("响应过大。");
            await response.Content.LoadIntoBufferAsync(maxBytes, token).ConfigureAwait(false);
            var visibleHeaders = response.Headers.Concat(response.Content.Headers)
                .Where(h => h.Key.ToLowerInvariant() is "content-type" or "content-length" or "last-modified" or "date" or "cache-control")
                .GroupBy(h => h.Key.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.SelectMany(h => h.Value).Take(4).ToArray());
            var text = base64 ? Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false))
                : await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return ((int)response.StatusCode, text, visibleHeaders);
        }
    }
}
