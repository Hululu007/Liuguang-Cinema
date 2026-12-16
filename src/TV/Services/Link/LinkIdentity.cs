using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Vod;

namespace TV.Services.Link;

/// <summary>Canonical representation shared with Android. No URLs or account material on the wire.</summary>
internal static class LinkIdentity
{
    public static bool Eligible(SiteUnavailableException? notice) => notice?.Reason is
        "android-native-library" or "arm-so-protected" or "encrypted-native-ext" or "remote-dex-loader"
        or "native-crypto-unverified" or "desktop-adapter-unavailable" or "pack-unadaptable" or "pack-info-only"
        or "amns-tsty-signature" or "amns-hxq-signature" or "amns-hema-session" or "android-link-unavailable";

    public static string Digest(SourceSite site)
    {
        if (site.Tool != SourceTool.None || site.Key.Length == 0 || site.Api.Length == 0) return "";
        var source = site.RepositoryUrl.Trim();
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            if (site.LocalLinkIdentity.Length == 0) return "";
            source = site.LocalLinkIdentity;
        }
        return Digest(site, source);
    }

    internal static string Digest(SourceSite site, string source)
    {
        var text = new StringBuilder("LGC1");
        void Field(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        void Append(JsonElement item)
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Object:
                    text.Append('{');
                    foreach (var pair in item.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        Field(pair.Name);
                        Append(pair.Value);
                    }
                    text.Append('}');
                    break;
                case JsonValueKind.Array:
                    text.Append('[');
                    foreach (var entry in item.EnumerateArray()) Append(entry);
                    text.Append(']');
                    break;
                case JsonValueKind.String: text.Append('s'); Field(item.GetString() ?? ""); break;
                case JsonValueKind.True: text.Append('t'); break;
                case JsonValueKind.False: text.Append('f'); break;
                case JsonValueKind.Number: text.Append('n'); Field(item.GetRawText()); break;
                default: text.Append('-'); break;
            }
        }

        Field(source);
        Field(site.Key.Trim());
        Field(site.Type.ToString(CultureInfo.InvariantCulture));
        Field(site.Api.Trim());
        Field(site.EffectiveJar);
        Field(site.PlayUrl?.Trim() ?? "");
        Append(site.Ext);
        Append(site.Header);
        return Hash(text.ToString());
    }

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
