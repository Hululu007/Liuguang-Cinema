using System.Net;
using System.Net.Sockets;

namespace TV.Services.Http;

/// <summary>
/// The address checked by the application must be the address connected to,
/// including when Windows selects a local HTTP proxy for a public origin.
/// </summary>
internal static class PublicHttpRoute
{
    private static readonly HttpMessageInvoker Tunnels = new(new SocketsHttpHandler
    {
        // The only peer of this handler is the proxy selected by the OS.
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(6),
        MaxResponseHeadersLength = 16
    });

    internal static Uri? SelectProxy(Uri origin, IWebProxy? systemProxy)
    {
        if (systemProxy is null || systemProxy.IsBypassed(origin)) return null;
        // HttpWindowsProxy defers the actual decision until GetProxy. A null result
        // means DIRECT, even when IsBypassed returned false.
        var proxy = systemProxy.GetProxy(origin);
        if (proxy is null) return null;
        if (proxy is not { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo.Length: 0 } || proxy == origin)
            throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "系统代理不支持安全连接。");
        return proxy;
    }

    internal static async ValueTask<Stream> OpenAsync(Uri origin, IPAddress[] addresses, IWebProxy? systemProxy,
        CancellationToken token, Func<IPEndPoint,CancellationToken,ValueTask<Stream>>? tunnel = null)
    {
        token.ThrowIfCancellationRequested();
        if (!SourceHttpClient.IsPublicHttpAddress(origin) || addresses.Length == 0 ||
            addresses.Any(address => !SourceHttpClient.IsPublicAddress(address)))
            throw new HttpRequestException("目标地址未通过公网安全校验。");

        var proxy = tunnel == null ? SelectProxy(origin, systemProxy) : null;

        Exception? last = null;
        foreach (var address in addresses)
        {
            token.ThrowIfCancellationRequested();
            var endpoint = new IPEndPoint(address, origin.Port);
            try
            {
                if (tunnel != null) return await tunnel(endpoint,token).ConfigureAwait(false);
                if (proxy != null) return await OpenTunnelAsync(proxy, endpoint, token).ConfigureAwait(false);
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(endpoint, token).AsTask().WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is SocketException or TimeoutException or HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError })
            {
                last = ex;
            }
        }
        throw new HttpRequestException("无法连接公网目标。", last);
    }

    internal static async ValueTask<Stream> OpenTunnelAsync(Uri proxy, IPEndPoint endpoint, CancellationToken token, string? auth = null)
    {
        // Only send the validated literal and port. The outer handler still owns
        // the original hostname, certificate verification, headers and payload.
        using var request = new HttpRequestMessage(HttpMethod.Connect, proxy);
        request.Headers.Host = endpoint.ToString();
        if (auth != null) request.Headers.ProxyAuthorization = new("Basic",auth);
        var response = await Tunnels.SendAsync(request, token).ConfigureAwait(false);
        try
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "系统代理未能建立媒体连接。",
                    statusCode: response.StatusCode);
            // A successful CONNECT hands its raw, duplex connection to the outer
            // SocketsHttpHandler. Disposing the response here would close that stream.
            return await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
