using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Http;
using TV.Services.Vod;
using TV.Services.Vod.Native;

namespace TV.Services.Playback;

internal sealed record ResolvedPageMedia(string Url, string? ContentType, IReadOnlyDictionary<string, string> Headers);

/// <summary>Bounded HTTP/HTML parsing of known player data. Never executes page scripts.</summary>
internal static class CSharpPagePlayback
{
    internal static async Task<ResolvedPageMedia?> ResolveAsync(SourceHttpClient http, string pageUrl,
        IReadOnlyDictionary<string, string> headers, string siteKey, string siteName,
        Func<Uri, bool>? allowMedia, bool audioOnly, CancellationToken token)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var start) || !Public(start)) return null;
        using var publicHttp = http.HasCustomHandler ? null : new SourceHttpClient(null, null, false, publicOnly: true);
        var transport = publicHttp ?? http;
        var pending = new Queue<(Uri Page, IReadOnlyDictionary<string, string> Headers)>();
        pending.Enqueue((start, headers));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0 && visited.Count < 3)
        {
            token.ThrowIfCancellationRequested();
            var (page, scopedHeaders) = pending.Dequeue();
            if (!visited.Add(page.AbsoluteUri)) continue;
            var requestHeaders = new Dictionary<string, string>(scopedHeaders, StringComparer.OrdinalIgnoreCase);
            if (publicHttp is not null && http.Sessions is { } sessions && await sessions.GetAsync(page, token).ConfigureAwait(false) is { } verified)
            {
                requestHeaders.TryAdd("Cookie", verified.CookieHeader);
                requestHeaders.TryAdd("User-Agent", verified.UserAgent);
            }
            HttpExchangeResult exchange;
            try
            {
                exchange = await transport.GetExchangeAsync(page.AbsoluteUri, requestHeaders, 2 * 1024 * 1024, token,
                    scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromSeconds(6),
                    skipBodyForContentType: type => HlsManifest.RecognizeResponse(page.AbsoluteUri, type) is not null).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or TimeoutException) { continue; }
            var actual = exchange.Payload.FinalUri;
            if (!Public(actual)) continue;
            var responseHeaders = MediaRequestHeaders.ForTarget(requestHeaders, page, actual);
            var text = SourceHttpClient.DecodeText(exchange.Payload.Content);
            if (NativeSiteToolkit.IsBrowserChallenge(exchange, text))
                throw new SiteVerificationRequiredException(siteKey, siteName, actual, SiteVerificationKind.BrowserChallenge, "站点需要完成浏览器验证，验证后由 C# 重新读取播放数据。");
            if ((int)exchange.StatusCode is < 200 or >= 300) continue;
            if (HlsManifest.RecognizeResponse(actual.AbsoluteUri, exchange.Payload.ContentType) is { } directType &&
                (allowMedia is null || allowMedia(actual))) return Result(actual, actual, responseHeaders, directType);
            var html = await new HtmlParser().ParseDocumentAsync(text, token).ConfigureAwait(false);
            var media = HtmlPageMedia.ReadVideoElement(html, actual) ?? HtmlPageMedia.ReadBase64Player(html, actual);
            if (media is null && NativeSiteToolkit.TryParsePlayerAaaa(text, out var player) &&
                Uri.TryCreate(actual, player.DecodedUrl, out var decoded) && PlayUrlResolver.IsDirectMediaUrl(decoded.AbsoluteUri)) media = decoded;
            if (media is null && audioOnly)
                foreach (var audio in html.QuerySelectorAll("audio[src], audio source[src]"))
                    if (Uri.TryCreate(actual, audio.GetAttribute("src"), out var address) && AudioMedia.IsAudio(address.AbsoluteUri)) { media = address; break; }
            if (media is not null && Public(media) && !(actual.Scheme == "https" && media.Scheme == "http") &&
                (allowMedia is null || allowMedia(media)))
                return Result(media, actual, responseHeaders, HlsManifest.RecognizeResponse(media.AbsoluteUri, null) ?? AudioMedia.ContentTypeForPath(media.AbsoluteUri));
            foreach (var iframe in html.QuerySelectorAll("iframe[src]").Take(2))
                if (pending.Count < 2 && Uri.TryCreate(actual, iframe.GetAttribute("src"), out var frame) && Public(frame) &&
                    !(actual.Scheme == "https" && frame.Scheme == "http"))
                    pending.Enqueue((frame, MediaRequestHeaders.ForTarget(responseHeaders, actual, frame)));
        }
        return null;
    }
    private static bool Public(Uri uri) => SourceHttpClient.IsPublicHttpAddress(uri) && !DnsResolverService.IsLocalOrLanHost(uri.Host);
    private static ResolvedPageMedia Result(Uri media, Uri page, IReadOnlyDictionary<string, string> headers, string? type)
    {
        var scoped = new Dictionary<string, string>(MediaRequestHeaders.ForTarget(headers, page, media), StringComparer.OrdinalIgnoreCase);
        scoped.TryAdd("Referer", MediaRequestHeaders.SameOrigin(page, media) ? page.AbsoluteUri : page.GetLeftPart(UriPartial.Authority) + "/");
        return new(media.AbsoluteUri, type, scoped);
    }
}
