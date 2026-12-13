using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;
using TV.Services.Vod.Native;

namespace TV.Services.Packs;

/// <summary>Bounded, declarative HTTP/JSON recipes. All cryptographic material is explicitly supplied by the pack or site.</summary>
internal sealed class RepoPackProtocolProvider(SourceHttpClient http)
{
    private static readonly SourceHttpClient PublicHttp = new(null, null, false, publicOnly: true);

    internal async Task<JsonElement> RequestAsync(SourceSite site, RepoPackSiteRule rule, string action,
        IReadOnlyDictionary<string, string> values, CancellationToken token)
    {
        var client = http.HasCustomHandler ? http : PublicHttp;
        var recipe = rule.Protocol;
        if (!recipe.TryGetProperty("requests", out var requests) || !requests.TryGetProperty(action, out var request))
            throw new NotSupportedException("此适配规则未声明该操作。");
        string Expand(string text, bool escape) => System.Text.RegularExpressions.Regex.Replace(text, @"\{([a-zA-Z0-9_.]+)\}", m =>
        {
            var name = m.Groups[1].Value;
            var value = name.StartsWith("ext.", StringComparison.Ordinal) ? ReadPath(site.Ext, name[4..]).ToString() : values.GetValueOrDefault(name, "");
            return escape ? Uri.EscapeDataString(value) : value;
        }, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100));
        var address = Expand(NativeSiteToolkit.ReadJsonString(request, "url"), true);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !SourceHttpClient.IsPublicHttpAddress(uri))
            throw new InvalidDataException("声明式接口地址无效。");
        var headers = new Dictionary<string, string>(site.GetHeaders(), StringComparer.OrdinalIgnoreCase);
        foreach (var pair in HeaderValueParser.Parse(rule.Headers)) headers[pair.Key] = Expand(pair.Value, false);
        var method = NativeSiteToolkit.ReadJsonString(request, "method").ToUpperInvariant();
        HttpPayload payload;
        if (method is "POST" or "FORM")
        {
            var fields = request.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object
                ? body.EnumerateObject().ToDictionary(p => p.Name, p => Expand(p.Value.ToString(), false)) : [];
            var exchange = method == "FORM"
                ? await client.PostFormAsync(address, fields, headers, cancellationToken: token).ConfigureAwait(false)
                : await client.PostJsonAsync(address, JsonSerializer.Serialize(fields), headers, cancellationToken: token).ConfigureAwait(false);
            if ((int)exchange.StatusCode is < 200 or >= 300 || exchange.HasCloudflareChallenge) throw new HttpRequestException("声明式接口请求失败。");
            payload = exchange.Payload;
        }
        else if (method is "" or "GET") payload = await client.GetBytesAsync(address, headers, 4 * 1024 * 1024, token, scopeRedirectHeaders: true).ConfigureAwait(false);
        else throw new InvalidDataException("不支持的声明式请求方法。");
        var text = SourceHttpClient.DecodeText(payload.Content);
        if (recipe.TryGetProperty("decode", out var steps))
        {
            if (steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() > 8) throw new InvalidDataException("响应解码步骤过多。");
            foreach (var step in steps.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var kind = NativeSiteToolkit.ReadJsonString(step, "kind");
                var key = Expand(NativeSiteToolkit.ReadJsonString(step, "key"), false);
                var iv = Expand(NativeSiteToolkit.ReadJsonString(step, "iv"), false);
                text = Decode(text, kind, key, iv, NativeSiteToolkit.ReadJsonString(step, "path"));
            }
        }
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (request.TryGetProperty("responsePath", out var path)) root = ReadPath(root, path.GetString() ?? "");
        if (request.TryGetProperty("mapping", out var mapping) && mapping.ValueKind == JsonValueKind.Object)
        {
            var mapped = new Dictionary<string, JsonElement>();
            foreach (var property in mapping.EnumerateObject()) mapped[property.Name] = ReadPath(root, property.Value.GetString() ?? "").Clone();
            return JsonSerializer.SerializeToElement(mapped);
        }
        return root.Clone();
    }

    internal static JsonElement ReadPath(JsonElement root, string path)
    {
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(segment, out var value)) root = value;
            else if (root.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) && index >= 0 && index < root.GetArrayLength()) root = root[index];
            else throw new InvalidDataException("接口响应或站点配置缺少所声明的字段。");
        }
        return root;
    }

    internal static string Decode(string text, string kind, string key, string iv, string path)
    {
        if (text.Length > 8 * 1024 * 1024) throw new InvalidDataException("响应解码体积超限。");
        try
        {
            switch (kind)
            {
                case "json-path":
                    using (var document = JsonDocument.Parse(text)) return ReadPath(document.RootElement, path).ToString();
                case "base64": return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(text));
                case "hex": return new UTF8Encoding(false, true).GetString(Convert.FromHexString(text));
                case "aes-cbc": return AndroidAppVodProvider.Decrypt(text, key, iv);
                case "aes-ecb":
                    using (var aes = Aes.Create())
                    {
                        aes.Key = Encoding.UTF8.GetBytes(key);
                        return new UTF8Encoding(false, true).GetString(aes.DecryptEcb(Convert.FromBase64String(text), PaddingMode.PKCS7));
                    }
                case "gzip-base64":
                    using (var input = new MemoryStream(Convert.FromBase64String(text)))
                    using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                    using (var output = new MemoryStream())
                    {
                        var buffer = new byte[16384]; int read;
                        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (output.Length + read > 4 * 1024 * 1024) throw new InvalidDataException("解压响应体积超限。");
                            output.Write(buffer, 0, read);
                        }
                        return new UTF8Encoding(false, true).GetString(output.ToArray());
                    }
                default: throw new InvalidDataException("不支持的响应解码步骤。");
            }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException or DecoderFallbackException)
        { throw new InvalidDataException("接口响应不符合声明的解码格式。", ex); }
    }
}
