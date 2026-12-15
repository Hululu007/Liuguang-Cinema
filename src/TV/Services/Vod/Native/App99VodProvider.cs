using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>
/// Pure C# native provider for the App99 encrypted JSON protocol (csp_App99 / csp_HBApp99CAT).
/// Uses repository-supplied host/app config and a fresh per-instance random UUID with standard
/// .NET AES-256-CBC, ZLib inflate, and SHA-256 signing. Playback is 100% C#.
/// </summary>
public sealed class App99VodProvider(SourceHttpClient http) : INativePlaybackProvider, ICategoryFilterVodProvider
{
    private static readonly HashSet<string> ApiNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_App99", "csp_HBApp99CAT", "csp_App99Guard", "csp_App99Amns"
    };

    private sealed record Profile(
        string Host,
        string Name,
        string BuildSignature,
        string BuildNumber,
        string VersionName,
        string Package,
        string Version,
        string UserAgent,
        string LoginPath,
        string? ConfiguredUuid);

    private sealed record PlayerInfo(string Name, int Type, string ParseUrl);
    private sealed record ParserInfo(string Id, string Name);

    private sealed class SessionState : IDisposable
    {
        public readonly SemaphoreSlim InitGate = new(1, 1);
        public string Uuid = string.Empty;
        public string UserToken = string.Empty;
        public bool Initialized;
        public DateTimeOffset ExpiresAt;
        public List<VodCategory> Categories = [];
        public Dictionary<string, PlayerInfo> Players = new(StringComparer.OrdinalIgnoreCase);
        public List<ParserInfo> Parsers = [];
        public void Dispose() => InitGate.Dispose();
    }

    private readonly ConditionalWeakTable<SourceSite, SessionState> _sessions = new();

    public static bool Supports(SourceSite site) =>
        site.Type == 3 && ApiNames.Contains(site.Api) && TryProfile(site, out _);

    public bool CanHandle(SourceSite site) => Supports(site);

    private static bool TryProfile(SourceSite site, out Profile profile)
    {
        profile = null!;
        if (site.Ext.ValueKind != JsonValueKind.Object) return false;
        var host = NativeSiteToolkit.ReadJsonStringAny(site.Ext, "host", "url", "siteUrl", "site").Trim().TrimEnd('/');
        var name = NativeSiteToolkit.ReadJsonString(site.Ext, "name").Trim();
        var buildSignature = NativeSiteToolkit.ReadJsonString(site.Ext, "buildSignature").Trim();
        var buildNumber = NativeSiteToolkit.ReadJsonString(site.Ext, "buildNumber").Trim();
        var versionName = NativeSiteToolkit.ReadJsonString(site.Ext, "versionName").Trim();
        var package = NativeSiteToolkit.ReadJsonString(site.Ext, "package").Trim();
        if (host.Length == 0 || name.Length == 0 || buildSignature.Length == 0 ||
            buildNumber.Length == 0 || versionName.Length == 0 || package.Length == 0)
            return false;
        if (!Uri.TryCreate(host, UriKind.Absolute, out var uri) ||
            !MediaRequestHeaders.IsHttpAddress(uri) || uri.UserInfo.Length != 0 ||
            !SourceHttpClient.IsPublicHttpAddress(uri))
            return false;

        var version = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonString(site.Ext, "version"), versionName);
        var ua = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonStringAny(site.Ext, "ua", "userAgent"), NativeSiteToolkit.BrowserUserAgent);
        var loginPath = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonString(site.Ext, "LoginPath"), "/app/userInfo");
        if (!loginPath.StartsWith('/')) loginPath = "/" + loginPath;
        var configuredUuid = NativeSiteToolkit.ReadJsonString(site.Ext, "uuid").Trim();
        if (configuredUuid.Length > 0 && Encoding.UTF8.GetByteCount(configuredUuid.Replace("-", string.Empty)) != 32)
            configuredUuid = string.Empty;

        profile = new Profile(host, name, buildSignature, buildNumber, versionName, package, version, ua, loginPath,
            configuredUuid.Length > 0 ? configuredUuid : null);
        return true;
    }

    internal static string EncryptPayload(string plainJson, string uuid)
    {
        var keyBytes = Encoding.UTF8.GetBytes(uuid.Replace("-", string.Empty));
        if (keyBytes.Length != 32) throw new InvalidOperationException("App99 会话密钥长度无效。");
        var iv = RandomNumberGenerator.GetBytes(16);
        using var aes = Aes.Create();
        aes.Key = keyBytes;
        aes.IV = iv;
        var encrypted = aes.EncryptCbc(Encoding.UTF8.GetBytes(plainJson), iv, PaddingMode.PKCS7);
        var combined = new byte[iv.Length + encrypted.Length];
        Buffer.BlockCopy(iv, 0, combined, 0, iv.Length);
        Buffer.BlockCopy(encrypted, 0, combined, iv.Length, encrypted.Length);
        return Convert.ToBase64String(combined);
    }

    internal static string DecryptPayload(string cipherBase64, string uuid)
    {
        var trimmed = cipherBase64.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('[')) return trimmed;
        if (trimmed.Length > 12 * 1024 * 1024) throw new InvalidDataException("App99 加密响应过大。");
        var keyBytes = Encoding.UTF8.GetBytes(uuid.Replace("-", string.Empty));
        if (keyBytes.Length != 32) throw new InvalidDataException("App99 会话密钥长度无效。");
        try
        {
            var raw = Convert.FromBase64String(trimmed);
            if (raw.Length <= 16) throw new InvalidDataException("App99 加密响应过短。");
            var iv = raw[..16];
            var cipher = raw[16..];
            using var aes = Aes.Create();
            aes.Key = keyBytes;
            aes.IV = iv;
            var plainBytes = aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7);
            if (TryInflateZlib(plainBytes, out var inflated))
                return Encoding.UTF8.GetString(inflated);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("App99 响应解密失败，请核对仓库配置参数。", ex);
        }
    }

    private static bool TryInflateZlib(byte[] input, out byte[] output)
    {
        output = [];
        if (input.Length < 2) return false;
        try
        {
            using var source = new MemoryStream(input);
            using var zlib = new ZLibStream(source, CompressionMode.Decompress);
            using var dest = new MemoryStream();
            var buffer = new byte[16 * 1024];
            var total = 0;
            int read;
            while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > 12 * 1024 * 1024) return false;
                dest.Write(buffer, 0, read);
            }
            output = dest.ToArray();
            return output.Length > 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static string ComputeSign(string cipherBase64, string timestamp, string nonce, string userToken)
    {
        var input = $"{cipherBase64}:{timestamp}:{nonce}:{userToken}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private async Task<JsonElement> PostEncryptedAsync(
        SourceSite site,
        Profile profile,
        SessionState session,
        string path,
        Dictionary<string, object?> body,
        CancellationToken token,
        bool includeToken = true)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var activeToken = includeToken ? session.UserToken : string.Empty;
        body["token"] = activeToken;
        body["timestamp"] = timestamp;
        body["nonce"] = nonce;

        var plainJson = JsonSerializer.Serialize(body);
        var cipher = EncryptPayload(plainJson, session.Uuid);
        var sign = ComputeSign(cipher, timestamp, nonce, activeToken);

        var headers = new Dictionary<string, string>(site.GetHeaders(), StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = profile.UserAgent,
            ["Accept"] = "application/json",
            ["client_type"] = "android",
            ["uuid"] = session.Uuid,
            ["timestamp"] = timestamp,
            ["sign"] = sign,
            ["nonce"] = nonce,
            ["version"] = profile.Version,
            ["api_version"] = "v1"
        };

        var response = await http.PostJsonAsync(profile.Host + path, cipher, headers,
            maxBytes: 8 * 1024 * 1024, cancellationToken: token).ConfigureAwait(false);
        var rawText = SourceHttpClient.DecodeText(response.Payload.Content).Trim();
        if (NativeSiteToolkit.IsBrowserChallenge(response, rawText))
            throw new SiteVerificationRequiredException(site.Key, site.Name, response.Payload.FinalUri,
                SiteVerificationKind.BrowserChallenge, "站点需要完成浏览器验证。");
        if ((int)response.StatusCode is < 200 or >= 300)
            throw new HttpRequestException("App99 接口请求失败。", null, response.StatusCode);
        if (rawText.Length == 0) throw new InvalidDataException("App99 接口返回空响应。");

        var decrypted = DecryptPayload(rawText, session.Uuid);
        using var document = JsonDocument.Parse(decrypted);
        return document.RootElement.Clone();
    }

    private async Task<(Profile Profile, SessionState Session)> EnsureSessionAsync(SourceSite site, CancellationToken token)
    {
        if (!TryProfile(site, out var profile))
            throw new SiteAdapterMismatchException("缺少 App99 站点配置参数。");
        var session = _sessions.GetOrCreateValue(site);
        if (session.Initialized && session.ExpiresAt > DateTimeOffset.UtcNow)
            return (profile, session);

        await session.InitGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (session.Initialized && session.ExpiresAt > DateTimeOffset.UtcNow)
                return (profile, session);
            if (session.Uuid.Length == 0)
                session.Uuid = profile.ConfiguredUuid ?? Guid.NewGuid().ToString("D");

            var initRoot = await PostEncryptedAsync(site, profile, session, "/app/systemInit", new Dictionary<string, object?>
            {
                ["v"] = profile.VersionName,
                ["n"] = profile.Name,
                ["s"] = profile.BuildSignature,
                ["pl"] = "1",
                ["apiVersion"] = "v2"
            }, token, includeToken: false).ConfigureAwait(false);

            ParseSystemInit(initRoot, session);

            try
            {
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var loginRoot = await PostEncryptedAsync(site, profile, session, profile.LoginPath, new Dictionary<string, object?>
                {
                    ["os"] = "android",
                    ["did"] = session.Uuid.Replace("-", string.Empty),
                    ["apiVersion"] = "v2",
                    ["channel"] = "official",
                    ["app"] = new Dictionary<string, object?>
                    {
                        ["version"] = profile.VersionName,
                        ["name"] = profile.Name,
                        ["package"] = profile.Package,
                        ["buildNumber"] = profile.BuildNumber,
                        ["buildSignature"] = profile.BuildSignature,
                        ["install"] = nowMs,
                        ["update"] = nowMs
                    }
                }, token, includeToken: false).ConfigureAwait(false);
                if (loginRoot.ValueKind == JsonValueKind.Object &&
                    loginRoot.TryGetProperty("userInfo", out var userInfo) &&
                    userInfo.ValueKind == JsonValueKind.Object)
                {
                    var tok = NativeSiteToolkit.ReadJsonString(userInfo, "user_token");
                    if (tok.Length > 0) session.UserToken = tok;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or InvalidDataException)
            {
                Diagnostics.Log($"App99 匿名会话初始化跳过 ({site.Key}): {ex.GetType().Name}");
            }

            session.Initialized = true;
            session.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(25);
            return (profile, session);
        }
        finally
        {
            session.InitGate.Release();
        }
    }

    private static void ParseSystemInit(JsonElement root, SessionState session)
    {
        var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested : root;
        if (data.ValueKind != JsonValueKind.Object) return;

        var categories = new List<VodCategory>();
        if (data.TryGetProperty("categorys", out var catObj))
        {
            var catArr = catObj.ValueKind == JsonValueKind.Object && catObj.TryGetProperty("data", out var arr) ? arr : catObj;
            if (catArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in catArr.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var id = NativeSiteToolkit.ReadJsonStringAny(entry, "type_id", "id");
                    var name = NativeSiteToolkit.ReadJsonStringAny(entry, "type_name", "name");
                    if (id.Length > 0 && name.Length > 0)
                        categories.Add(new VodCategory { Id = id, Name = name });
                }
            }
        }
        if (categories.Count > 0) session.Categories = categories;

        var players = new Dictionary<string, PlayerInfo>(StringComparer.OrdinalIgnoreCase);
        if (data.TryGetProperty("player", out var playerObj) && playerObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in playerObj.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var show = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonStringAny(prop.Value, "show", "name"), prop.Name);
                var type = ReadInt(prop.Value, "type");
                var parseUrl = NativeSiteToolkit.ReadJsonStringAny(prop.Value, "parseUrl", "parse_url");
                players[prop.Name] = new PlayerInfo(show, type, parseUrl);
            }
        }
        session.Players = players;

        var parsers = new List<ParserInfo>();
        if (data.TryGetProperty("parser_api", out var parserArr) && parserArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in parserArr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = NativeSiteToolkit.ReadJsonStringAny(entry, "id", "parser_id");
                var name = NativeSiteToolkit.ReadJsonStringAny(entry, "name", "title");
                if (id.Length > 0) parsers.Add(new ParserInfo(id, name));
            }
        }
        session.Parsers = parsers;
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var (profile, session) = await EnsureSessionAsync(site, cancellationToken).ConfigureAwait(false);
        var firstPid = session.Categories.FirstOrDefault()?.Id ?? "1";
        var root = await PostEncryptedAsync(site, profile, session, "/vod/search", new Dictionary<string, object?>
        {
            ["kw"] = string.Empty,
            ["page"] = "1",
            ["limit"] = 21,
            ["pid"] = firstPid,
            ["orderBy"] = "time",
            ["isCategory"] = 1
        }, cancellationToken).ConfigureAwait(false);

        var items = ParseCards(site, root, out var pageCount);
        return new CmsResponse
        {
            HomeCategoryId = firstPid,
            HomeCategoryName = session.Categories.FirstOrDefault()?.Name ?? "推荐",
            Categories = session.Categories.Select(c => new VodCategory { Id = c.Id, Name = c.Name }).ToList(),
            List = items,
            Page = 1,
            PageCount = pageCount,
            Total = items.Count
        };
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, categoryId, page, null, cancellationToken);

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page,
        IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken)
    {
        var (profile, session) = await EnsureSessionAsync(site, cancellationToken).ConfigureAwait(false);
        page = Math.Max(1, page);
        var body = new Dictionary<string, object?>
        {
            ["kw"] = string.Empty,
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["limit"] = 21,
            ["pid"] = string.IsNullOrWhiteSpace(categoryId) ? "1" : categoryId.Trim(),
            ["orderBy"] = "time",
            ["isCategory"] = 1
        };
        if (filters is not null)
        {
            foreach (var pair in filters)
                if (!string.IsNullOrWhiteSpace(pair.Value)) body[pair.Key] = pair.Value;
        }
        var root = await PostEncryptedAsync(site, profile, session, "/vod/search", body, cancellationToken).ConfigureAwait(false);
        var items = ParseCards(site, root, out var pageCount);
        return new CmsResponse { List = items, Page = page, PageCount = Math.Max(page, pageCount), Total = items.Count };
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0) return new CmsResponse { Page = page, PageCount = 1 };
        var (profile, session) = await EnsureSessionAsync(site, cancellationToken).ConfigureAwait(false);
        page = Math.Max(1, page);
        var root = await PostEncryptedAsync(site, profile, session, "/vod/search", new Dictionary<string, object?>
        {
            ["kw"] = keyword,
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["limit"] = 21,
            ["orderBy"] = "vod_hits_month",
            ["sort"] = "desc"
        }, cancellationToken).ConfigureAwait(false);
        var items = ParseCards(site, root, out var pageCount);
        return new CmsResponse { List = items, Page = page, PageCount = Math.Max(page, pageCount), Total = items.Count };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var (profile, session) = await EnsureSessionAsync(site, cancellationToken).ConfigureAwait(false);
        var root = await PostEncryptedAsync(site, profile, session, "/vod/detail", new Dictionary<string, object?>
        {
            ["id"] = id,
            ["eps"] = "1",
            ["v"] = "2.0.0",
            ["pl"] = 1
        }, cancellationToken).ConfigureAwait(false);

        var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested : root;
        if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("App99 详情返回空数据。");

        var rawFrom = NativeSiteToolkit.ReadJsonStringAny(data, "play_from", "vod_play_from");
        var rawUrl = NativeSiteToolkit.ReadJsonStringAny(data, "play_url", "vod_play_url");
        var fromParts = rawFrom.Split("$$$", StringSplitOptions.None);
        var urlParts = rawUrl.Split("$$$", StringSplitOptions.None);
        var mappedFrom = new List<string>(fromParts.Length);
        var mappedUrls = new List<string>(urlParts.Length);
        for (var i = 0; i < Math.Min(fromParts.Length, urlParts.Length); i++)
        {
            var code = fromParts[i].Trim();
            var lineName = session.Players.TryGetValue(code, out var info) && info.Name.Length > 0 ? info.Name : code;
            var episodes = new List<string>();
            foreach (var ep in urlParts[i].Split('#', StringSplitOptions.RemoveEmptyEntries))
            {
                var sep = ep.IndexOf('$');
                if (sep <= 0 || sep + 1 >= ep.Length) continue;
                var epName = ep[..sep].Trim();
                var epUrl = ep[(sep + 1)..].Trim();
                if (epUrl.Length == 0) continue;
                episodes.Add($"{epName}${epUrl}@{code}");
            }
            if (episodes.Count > 0)
            {
                mappedFrom.Add(lineName.Length > 0 ? lineName : $"线路{mappedFrom.Count + 1}");
                mappedUrls.Add(string.Join('#', episodes));
            }
        }

        return new VodItem
        {
            Id = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ReadJsonStringAny(data, "id", "vod_id"), id),
            Name = NativeSiteToolkit.ReadJsonStringAny(data, "name", "vod_name"),
            Picture = NativeSiteToolkit.ReadJsonStringAny(data, "pic", "vod_pic"),
            Remarks = NativeSiteToolkit.ReadJsonStringAny(data, "remarks", "vod_remarks"),
            Year = NativeSiteToolkit.ReadJsonStringAny(data, "year", "vod_year"),
            Area = NativeSiteToolkit.ReadJsonStringAny(data, "area", "vod_area"),
            Actor = NativeSiteToolkit.ReadJsonStringAny(data, "actor", "vod_actor"),
            Director = NativeSiteToolkit.ReadJsonStringAny(data, "director", "vod_director"),
            Content = NativeSiteToolkit.ReadJsonStringAny(data, "content", "vod_content", "blurb"),
            TypeName = NativeSiteToolkit.ReadJsonStringAny(data, "class", "type_name", "vod_class"),
            PlayFrom = string.Join("$$$", mappedFrom),
            PlayUrl = string.Join("$$$", mappedUrls),
            SiteKey = site.Key,
            SiteName = site.Name
        };
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        var (profile, session) = await EnsureSessionAsync(site, token).ConfigureAwait(false);
        var parts = id.Split('@');
        var rawUrl = parts[0].Trim();
        var code = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        var headers = NativeSiteToolkit.CreateBrowserHeaders(null, site.GetHeaders());

        var directAllowed = !session.Players.TryGetValue(code, out var playerInfo) || playerInfo.Type == 0;
        if (directAllowed && Uri.TryCreate(rawUrl, UriKind.Absolute, out var directUri) &&
            MediaRequestHeaders.IsHttpAddress(directUri) && SourceHttpClient.IsPublicHttpAddress(directUri) &&
            PlayUrlResolver.IsDirectMediaUrl(rawUrl))
        {
            return new SpiderPlayResult(directUri.AbsoluteUri, headers, 0, 0);
        }

        var allowedIds = playerInfo is { ParseUrl.Length: > 0 }
            ? playerInfo.ParseUrl.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var parser in session.Parsers)
        {
            if (allowedIds is not null && !allowedIds.Contains(parser.Id)) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                var parsedRoot = await PostEncryptedAsync(site, profile, session, "/app/vodParser", new Dictionary<string, object?>
                {
                    ["id"] = parser.Id,
                    ["url"] = rawUrl
                }, token).ConfigureAwait(false);
                var resolved = NativeSiteToolkit.ReadJsonStringAny(parsedRoot, "data", "url");
                if (resolved.Length == 0 && parsedRoot.ValueKind == JsonValueKind.Object &&
                    parsedRoot.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object)
                    resolved = NativeSiteToolkit.ReadJsonStringAny(nested, "url", "play_url");
                if (Uri.TryCreate(resolved, UriKind.Absolute, out var mediaUri) &&
                    MediaRequestHeaders.IsHttpAddress(mediaUri) && SourceHttpClient.IsPublicHttpAddress(mediaUri))
                {
                    return new SpiderPlayResult(mediaUri.AbsoluteUri, headers, 0, 0);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or InvalidDataException)
            {
                Diagnostics.Log($"App99 解析线路 {parser.Id} 失败 ({site.Key}): {ex.GetType().Name}");
            }
        }

        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var fallbackUri) &&
            MediaRequestHeaders.IsHttpAddress(fallbackUri) && SourceHttpClient.IsPublicHttpAddress(fallbackUri))
            return new SpiderPlayResult(fallbackUri.AbsoluteUri, headers, PlayUrlResolver.IsDirectMediaUrl(rawUrl) ? 0 : 1, 0);

        throw new InvalidDataException("App99 未返回可用播放地址。");
    }

    private static List<VodItem> ParseCards(SourceSite site, JsonElement root, out int pageCount)
    {
        pageCount = 1;
        var items = new List<VodItem>();
        if (root.ValueKind != JsonValueKind.Object) return items;
        var parsedPages = ReadInt(root, "page_count");
        if (parsedPages > 0) pageCount = parsedPages;
        if (!root.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return items;
        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var id = NativeSiteToolkit.ReadJsonStringAny(entry, "id", "vod_id");
            var name = NativeSiteToolkit.ReadJsonStringAny(entry, "name", "vod_name");
            if (id.Length == 0 || name.Length == 0) continue;
            items.Add(new VodItem
            {
                Id = id,
                Name = name,
                Picture = NativeSiteToolkit.ReadJsonStringAny(entry, "pic", "vod_pic"),
                Remarks = NativeSiteToolkit.ReadJsonStringAny(entry, "remarks", "vod_remarks"),
                Year = NativeSiteToolkit.ReadJsonStringAny(entry, "year", "vod_year"),
                Area = NativeSiteToolkit.ReadJsonStringAny(entry, "area", "vod_area"),
                Actor = NativeSiteToolkit.ReadJsonStringAny(entry, "actor", "vod_actor"),
                Director = NativeSiteToolkit.ReadJsonStringAny(entry, "director", "vod_director"),
                Content = NativeSiteToolkit.ReadJsonStringAny(entry, "blurb", "content", "vod_content"),
                TypeName = NativeSiteToolkit.ReadJsonStringAny(entry, "class", "type_name"),
                SiteKey = site.Key,
                SiteName = site.Name
            });
        }
        return items;
    }

    private static int ReadInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : 0;
    }
}
