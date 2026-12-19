using System.Text;
using TV.Services.Http;

namespace TV.Services.Spider;

/// <summary>Recognize the fixed Android host envelope without opening its loopback port.</summary>
internal static class AndroidHostMedia
{
    private const string Loopback = "http://127.0.0.1:9997/m3u8?url=";
    private const string Localhost = "http://localhost:9997/m3u8?url=";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool TryGetHlsTarget(string address, out Uri target)
    {
        target = null!;
        // Match before URI path normalization. Other paths, fields and local
        // proxy instructions belong to the provider and have no generic mapping.
        if (string.IsNullOrEmpty(address) || address.Length > 16384) return false;
        var prefix = address.StartsWith(Loopback, StringComparison.Ordinal) ? Loopback :
            address.StartsWith(Localhost, StringComparison.Ordinal) ? Localhost : null;
        if (prefix is null || address.Length == prefix.Length || address.AsSpan(prefix.Length).ContainsAny('&', '#')) return false;
        var value = address[prefix.Length..];
        try
        {
            // Raw CDN signatures already contain escapes and literal pluses.
            if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                value = Uri.UnescapeDataString(value);
                if (value.StartsWith("aHR0c", StringComparison.Ordinal))
                {
                    if (value.Any(char.IsWhiteSpace)) return false;
                    var base64 = value.Replace('-', '+').Replace('_', '/');
                    value = StrictUtf8.GetString(Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '=')));
                }
            }
            if (value.Any(c => c is '#' or '\\' or '\uFFFD' || char.IsControl(c) || char.IsWhiteSpace(c)) ||
                !Uri.TryCreate(value, UriKind.Absolute, out var media) || !SourceHttpClient.IsPublicHttpAddress(media) ||
                media.IsLoopback || DnsResolverService.IsLocalOrLanHost(media.IdnHost.TrimEnd('.'))) return false;
            target = media;
            return true;
        }
        catch (FormatException) { return false; }
        catch (DecoderFallbackException) { return false; }
    }
}
