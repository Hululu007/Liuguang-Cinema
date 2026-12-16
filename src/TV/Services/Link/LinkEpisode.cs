using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using TV.Services.Vod;

namespace TV.Services.Link;

// The phone can send an opaque directory identifier. Only the matching desktop
// configuration can supply the HTTP endpoint. Never execute a remote parser.
internal static class LinkEpisode
{
    internal const string Marker = "lgc-id:";
    internal static bool ValidId(string id) => id.Length is > 0 and <= 512 && id[0] is not ('.' or '=') &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '~' or '=');

    private static string DirectApi(SourceSite site)
    {
        if (LinkCatalog.PublicUrl(site.Api) is { Length: > 0 } api) return api;
        if (site.Ext.ValueKind == JsonValueKind.String) return LinkCatalog.PublicUrl(site.Ext.GetString()!.Trim());
        if (site.Ext.ValueKind == JsonValueKind.Object)
            foreach (var key in new[] { "url","api","siteUrl","site_url","host","endpoint" })
                if (LinkCatalog.PublicUrl(site.Ext.String(key).Trim()) is { Length: > 0 } value) return value;
        return "";
    }

    internal static Uri? Endpoint(SourceSite site, string flag, string id)
    {
        if (!ValidId(id) || flag.Length > 256 || flag.Any(char.IsControl)) return null;
        string address;
        var prefix = site.PlayUrl?.Trim() ?? "";
        if (prefix.StartsWith("json:",StringComparison.OrdinalIgnoreCase)) prefix = prefix[5..].Trim();
        if (prefix.Length != 0)
        {
            if (prefix.StartsWith('/') || prefix.StartsWith('.'))
            {
                if (prefix.StartsWith("//",StringComparison.Ordinal) || prefix.Contains('\\') ||
                    !Uri.TryCreate(DirectApi(site), UriKind.Absolute, out var api) ||
                    !Uri.TryCreate(api,prefix,out var absolute) || !MediaRequestHeaders.SameOrigin(api,absolute)) return null;
                prefix = absolute.AbsoluteUri.Replace("%7Burl%7D","{url}",StringComparison.OrdinalIgnoreCase);
            }
            var marker = prefix.IndexOf("{url}", StringComparison.Ordinal);
            if (marker < 0 && !prefix.EndsWith('=') && !prefix.EndsWith('/')) return null;
            var schemeEnd = prefix.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return null;
            var pathStart = prefix.AsSpan(schemeEnd + 3).IndexOfAny('/', '?');
            if (pathStart < 0 || marker >= 0 && marker < schemeEnd + 3 + pathStart) return null;
            if (!Uri.TryCreate(prefix.Replace("{url}","item",StringComparison.Ordinal),UriKind.Absolute,out var probe) ||
                LinkCatalog.PublicUrl(probe.AbsoluteUri).Length == 0 || probe.Fragment != "") return null;
            var escaped = Uri.EscapeDataString(id);
            address = marker >= 0 ? prefix.Replace("{url}",escaped,StringComparison.Ordinal) : prefix + escaped;
            if (!Uri.TryCreate(address,UriKind.Absolute,out var final) || !MediaRequestHeaders.SameOrigin(probe,final)) return null;
        }
        else
        {
            if (site.Type != 4 && !(site.Type == 3 && site.Api.ToLowerInvariant() is
                "csp_t4" or "csp_t4guard" or "csp_hbcms10cat" or "csp_cms10" or "csp_maccms10")) return null;
            if (!Uri.TryCreate(DirectApi(site),UriKind.Absolute,out var api) || api.Fragment != "") return null;
            // Keep unrelated query bytes exactly as supplied by the local configuration.
            var parts = new List<string>();
            var extend = site.Type == 4 && site.Ext.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
            foreach (var field in api.Query.TrimStart('?').Split('&',StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Uri.UnescapeDataString(field.Split('=',2)[0]);
                if (name is "play" or "flag" || extend && name == "extend") continue;
                parts.Add(field);
            }
            parts.Add("play=" + Uri.EscapeDataString(id));
            parts.Add("flag=" + Uri.EscapeDataString(flag));
            if (extend)
            {
                var extra = site.Ext.ToString();
                if (extra.Length > 8192) return null;
                parts.Add("extend=" + Uri.EscapeDataString(extra));
            }
            address = api.GetLeftPart(UriPartial.Path) + "?" + string.Join('&',parts);
        }
        var target = address.Length > 16384 ? "" : LinkCatalog.PublicUrl(address);
        return target.Length == 0 ? null : new Uri(target);
    }

    internal static async Task<SpiderPlayResult> ResolveCurrentAsync(LinkSession? session, SourceSite? site,
        string flag, string value, SourceHttpClient? http, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Independent, already selected direct URLs can keep playing without the phone.
        if (!value.StartsWith(Marker, StringComparison.Ordinal))
            return await ResolveAsync(site, flag, value, http, token).ConfigureAwait(false);
        if (site == null || session == null) throw LinkSession.Unavailable();
        var digest = LinkIdentity.Digest(site);
        if (!session.Supports(digest, false)) throw LinkSession.Unavailable();
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, token);
        try
        {
            var result = await ResolveAsync(site, flag, value, http, scope.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!session.Supports(digest, false)) throw LinkSession.Unavailable();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && session.Lifetime.IsCancellationRequested)
        {
            throw LinkSession.Unavailable();
        }
    }

    internal static async Task<SpiderPlayResult> ResolveAsync(SourceSite? site, string flag, string value,
        SourceHttpClient? http, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var headers = LinkCatalog.MediaHeaders(site,true);
        if (value.StartsWith(Marker,StringComparison.Ordinal))
        {
            if (site == null || http == null) throw Unavailable();
            var digest = LinkIdentity.Digest(site);
            var expected = Marker + digest + ":";
            if (digest.Length == 0 || !value.StartsWith(expected,StringComparison.Ordinal) ||
                Endpoint(site,flag,value[expected.Length..]) is not { } endpoint) throw Unavailable();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(site.Timeout,3,18)));
            var payload = await http.GetTrustedBytesAsync(endpoint, headers, 256*1024,
                target => MediaRequestHeaders.SameOrigin(endpoint,target) && LinkCatalog.PublicUrl(target.AbsoluteUri).Length != 0,
                timeout.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (LinkIdentity.Digest(site) != digest) throw Unavailable();
            value = ReadResult(payload, headers);
            token.ThrowIfCancellationRequested();
        }
        var url = LinkCatalog.PublicUrl(value);
        if (url.Length == 0 || !PlayUrlResolver.IsDirectMediaUrl(url) || url.Contains("$$$", StringComparison.Ordinal)) throw Unavailable();
        return new(url,headers,0,0);
    }

    private static bool Direct(JsonElement row)
    {
        foreach (var key in new[] { "parse","jx" })
            if (row.TryGetProperty(key,out var field) && field.ValueKind != JsonValueKind.False &&
                field.ToString() is not ("0" or "false")) return false;
        return true;
    }

    private static string ReadResult(HttpPayload payload, Dictionary<string,string> headers)
    {
        var text = Encoding.UTF8.GetString(payload.Content).Trim().TrimStart('\uFEFF');
        if (text.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(text,new JsonDocumentOptions { MaxDepth = 12 });
                var root = json.RootElement;
                var data = root.TryGetProperty("data",out var body) && body.ValueKind == JsonValueKind.Object ? body : root;
                if (!Direct(root) || !Direct(data)) throw Unavailable();
                text = data.String("url").Trim();
                if (text.Length == 0) text = data.String("play_url").Trim();
                if ((data.TryGetProperty("header",out var fields) || data.TryGetProperty("headers",out fields)) &&
                    fields.ValueKind == JsonValueKind.Object)
                    foreach (var field in fields.EnumerateObject())
                        if (field.Value.ValueKind == JsonValueKind.String)
                            LinkCatalog.AddPublicHeader(headers,field.Name,field.Value.GetString()!);
            }
            catch (JsonException) { throw Unavailable(); }
        }
        if (text.Length > 16384 || text.StartsWith("//", StringComparison.Ordinal) || text.Contains('\\')) throw Unavailable();
        if ((text.StartsWith('/') || text.StartsWith("./",StringComparison.Ordinal) || text.StartsWith("../",StringComparison.Ordinal)) &&
            Uri.TryCreate(payload.FinalUri,text,out var relative)) return relative.AbsoluteUri;
        return text;
    }

    private static SiteUnavailableException Unavailable() =>
        new("该线路未返回公开媒体直链，或仓库配置已更改，请刷新详情或换线。","link-media");
}
