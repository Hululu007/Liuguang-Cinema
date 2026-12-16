using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Packs;

/// <summary>
/// Manages downloadable Repository Resource Packs hosted on an independent GitHub repository
/// (`binchen6/Liuguang-RepoPacks`), reusing China GitHub mirror acceleration and strict SHA-256 verification.
/// Supports both automatic pack download upon importing a matching source repository and manual management in Settings.
/// </summary>
public sealed class RepoPackService : IDisposable
{
    private static readonly HashSet<string> Capabilities = new(StringComparer.Ordinal)
        { "pack-extensions-v1", "android-app-v1", "ext-merge-v1", "headers-v1", "repository-fingerprint-v1", "http-json-v1", "rule-reuse-v1" };
    private static readonly JsonSerializerOptions IdentityJsonOptions = new()
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Exact protocol inputs, independent of display key/name and repository. Never publishes ext contents.</summary>
    public static string ComputeSiteIdentity(SourceSite site)
    {
        static object? Canonical(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            JsonValueKind.Object => value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => Canonical(p.Value)),
            JsonValueKind.Array => value.EnumerateArray().Select(Canonical).ToArray(),
            JsonValueKind.String => value.GetString(),
            _ => value.Clone()
        };
        var canonical = JsonSerializer.Serialize(new object?[] { site.Api.Trim().ToLowerInvariant(), site.Type, Canonical(site.Ext), Canonical(site.Header) }, IdentityJsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static int VerificationRank(RepoPackSiteRule rule) => rule.Verification switch
        { "playback" => 4, "resolved" => 3, "catalog" => 2, "protocol" => 1, _ => 0 };

    public static IReadOnlyList<string> ComputeRepositorySignature(ConfigDocument document) => document.Sites
        .Select(s => s.Key.Trim().ToLowerInvariant() + "\t" + (s.Api.StartsWith("csp_", StringComparison.OrdinalIgnoreCase)
            ? s.Api.Trim().ToLowerInvariant() : "script-or-http"))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    internal static bool MatchesRepositorySignature(IReadOnlyCollection<string> expected, IReadOnlyCollection<string> actual)
    {
        if (expected.Count < 3 || actual.Count < 3) return false;
        var shared = expected.Intersect(actual, StringComparer.Ordinal).Count();
        return shared >= 3 && shared >= Math.Ceiling(expected.Count * .6) && shared >= Math.Ceiling(actual.Count * .5);
    }

    public static string ComputeRepositoryFingerprint(ConfigDocument document)
    {
        static string Api(string raw) => raw.StartsWith("csp_", StringComparison.OrdinalIgnoreCase) ? raw.ToLowerInvariant() :
            Uri.TryCreate(raw, UriKind.Absolute, out var uri) ? Uri.UnescapeDataString(uri.AbsolutePath.Split('/').Last()).ToLowerInvariant() :
            raw.Replace('\\', '/').Split('/').Last().ToLowerInvariant();
        var value = string.Join('\n', document.Sites.Select(s => $"{s.Key.ToLowerInvariant()}\t{s.Type}\t{Api(s.Api)}").Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    internal static IEnumerable<RepoPackSiteRule> EffectiveRules(RepoPackDefinition definition)
    {
        var extended = definition.Extensions is { SchemaVersion: 1, Sites: not null } ext
            ? ext.Sites.Where(r => r is not null && r.Requires is not null && r.Requires.Count > 0 && r.Requires.All(Capabilities.Contains)).ToArray() : [];
        return extended.Concat(definition.Sites.Where(r => !extended.Any(e => e.Key.Equals(r.Key, StringComparison.OrdinalIgnoreCase) &&
            e.Api.Equals(r.Api, StringComparison.OrdinalIgnoreCase)))).OrderByDescending(r => r.Priority);
    }
    public const string DefaultRepository = "binchen6/Liuguang-RepoPacks";
    public const string DefaultManifestUrl = $"https://raw.githubusercontent.com/{DefaultRepository}/main/manifest.json";
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const long MaxPackZipBytes = 32 * 1024 * 1024;
    private static readonly Lazy<RepoPackManifest> DefaultCatalog = new(() =>
    {
        using var stream = typeof(RepoPackService).Assembly.GetManifestResourceStream("TV.RepoPacks.Manifest")
            ?? throw new InvalidDataException("随包资源清单缺失。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return ParseManifest(reader.ReadToEnd());
    });

    private readonly SourceHttpClient _http;
    private readonly HttpClient _downloads;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private readonly string _packsRoot;
    private readonly string _manifestUrl;
    private readonly string _manifestCachePath;
    private readonly bool _useBundledCatalog;
    private readonly SourceHttpClient? _systemCatalogHttp;

    private volatile RepoPackCatalog? _catalog;
    private volatile IReadOnlyDictionary<string, InstalledRepoPack> _installed =
        new Dictionary<string, InstalledRepoPack>(StringComparer.OrdinalIgnoreCase);

    public RepoPackService(
        SourceHttpClient http,
        DnsResolverService dns,
        string? packsRoot = null,
        string? manifestUrl = null,
        HttpMessageHandler? downloadHandler = null)
    {
        _http = http;
        _packsRoot = string.IsNullOrWhiteSpace(packsRoot) ? AppPaths.RepoPacks : packsRoot;
        _manifestUrl = !string.IsNullOrWhiteSpace(manifestUrl)
            ? manifestUrl
            : (Environment.GetEnvironmentVariable("TV_REPOPACK_MANIFEST_URL") is { Length: > 0 } envUrl ? envUrl : DefaultManifestUrl);
        _manifestUrl = _manifestUrl.Trim();
        _useBundledCatalog = string.Equals(_manifestUrl, DefaultManifestUrl, StringComparison.Ordinal);
        var cacheName = _useBundledCatalog ? "manifest-origin-cache.json" :
            "manifest-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_manifestUrl)))[..24] + ".json";
        _manifestCachePath = Path.Combine(_packsRoot, cacheName);

        HttpMessageHandler handler = downloadHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
            UseProxy = false, // PublicHttpRoute selects the system proxy after validation.
            ConnectCallback = SourceHttpClient.ConnectPublicAsync
        };
        _downloads = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        ReloadInstalledPacks();
    }

    internal RepoPackService(SourceHttpClient http, DnsResolverService dns, SourceHttpClient systemCatalogHttp)
        : this(http, dns) => _systemCatalogHttp = systemCatalogHttp;

    public event EventHandler? Changed;

    public IReadOnlyCollection<InstalledRepoPack> InstalledPacks => _installed.Values.ToArray();

    public bool TryGetInstalled(string packId, out InstalledRepoPack pack) =>
        _installed.TryGetValue(packId, out pack!);

    public bool IsLocalImport(RepoPackManifestEntry entry, RepoPackManifest? manifest = null)
    {
        if (_installed.TryGetValue(entry.Id, out var installed) && installed.Origin == RepoPackInstallOrigin.Local) return true;
        return manifest?.Aliases.Any(alias => alias.Value.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) &&
            _installed.TryGetValue(alias.Key, out var legacy) && legacy.Origin == RepoPackInstallOrigin.Local) == true;
    }

    public InstalledRepoPack? FindInstalledForCatalog(RepoPackManifestEntry entry, RepoPackManifest manifest)
    {
        var candidates = new List<InstalledRepoPack>();
        if (_installed.TryGetValue(entry.Id, out var exact)) candidates.Add(exact);
        foreach (var alias in manifest.Aliases.Where(a => a.Value.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)))
            if (_installed.TryGetValue(alias.Key, out var legacy)) candidates.Add(legacy);
        // A local family member always remains outside catalog version comparison,
        // even if an online copy with the new identifier also exists.
        if (candidates.FirstOrDefault(p => p.Origin == RepoPackInstallOrigin.Local) is { } local) return local;
        InstalledRepoPack? newest = null;
        foreach (var candidate in candidates.Where(p => p.ManifestUrl == _manifestUrl))
            if (newest is null || IsNewerVersion(candidate.Definition.Version, newest.Definition.Version)) newest = candidate;
        return newest ?? exact;
    }

    private bool IsEligibleUpdate(RepoPackManifestEntry entry, RepoPackManifest manifest) =>
        FindInstalledForCatalog(entry, manifest) is { Origin: RepoPackInstallOrigin.Online } installed &&
        installed.ManifestUrl == _manifestUrl &&
        (IsNewerVersion(entry.Version, installed.Definition.Version) ||
         (!installed.Definition.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) &&
          !IsNewerVersion(installed.Definition.Version, entry.Version)));

    public IReadOnlyList<RepoPackManifestEntry> GetAvailableOnlineUpdates(RepoPackManifest manifest) =>
        manifest.Packs.Where(entry => IsEligibleUpdate(entry, manifest)).ToArray();

    /// <summary>
    /// Merges an online/cached manifest with newer bundled entries (only for the default official catalog)
    /// so upgrading the app immediately surfaces newer bundled packs alongside any newer online releases.
    /// </summary>
    internal RepoPackManifest MergeWithBundledNewer(RepoPackManifest manifest)
    {
        if (!_useBundledCatalog) return manifest;
        var bundled = DefaultCatalog.Value;
        var merged = new RepoPackManifest
        {
            SchemaVersion = manifest.SchemaVersion,
            UpdatedAt = string.CompareOrdinal(bundled.UpdatedAt, manifest.UpdatedAt) > 0 ? bundled.UpdatedAt : manifest.UpdatedAt,
            Aliases = new Dictionary<string, string>(bundled.Aliases, StringComparer.OrdinalIgnoreCase),
            Packs = new List<RepoPackManifestEntry>(manifest.Packs.Count)
        };
        foreach (var kv in manifest.Aliases)
            merged.Aliases[kv.Key] = kv.Value;

        var byId = new Dictionary<string, RepoPackManifestEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Packs)
            byId[entry.Id] = entry;
        foreach (var bundledEntry in bundled.Packs)
        {
            if (!byId.TryGetValue(bundledEntry.Id, out var existing) || IsNewerVersion(bundledEntry.Version, existing.Version))
                byId[bundledEntry.Id] = bundledEntry;
        }
        foreach (var entry in byId.Values)
            merged.Packs.Add(entry);
        return merged;
    }

    internal async Task<RepoPackCatalog> GetCatalogForUpdatesAsync(bool forceRefresh = false, bool includeBundledNewer = true, CancellationToken token = default)
    {
        var catalog = await GetCatalogAsync(forceRefresh, token).ConfigureAwait(false);
        return includeBundledNewer
            ? catalog with { Manifest = MergeWithBundledNewer(catalog.Manifest) }
            : catalog;
    }

    public async Task<RepoPackUpgradeSummary> UpgradeInstalledPacksAsync(
        bool forceRefresh = false,
        bool includeBundledNewer = true,
        IProgress<(int Current, int Total, string PackName, GitHubDownloadProgress? Download)>? progress = null,
        CancellationToken token = default)
    {
        RepoPackCatalog catalog;
        try
        {
            catalog = await GetCatalogForUpdatesAsync(forceRefresh, includeBundledNewer, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (includeBundledNewer && _useBundledCatalog)
        {
            catalog = BundledCatalog()!;
        }

        return await UpgradeFromCatalogAsync(catalog, progress, token).ConfigureAwait(false);
    }

    private async Task<RepoPackUpgradeSummary> UpgradeFromCatalogAsync(RepoPackCatalog catalog,
        IProgress<(int Current, int Total, string PackName, GitHubDownloadProgress? Download)>? progress, CancellationToken token)
    {
        var updates = GetAvailableOnlineUpdates(catalog.Manifest);
        var upgraded = new List<string>(updates.Count);
        var failed = new List<string>();
        for (var i = 0; i < updates.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = updates[i];
            var index = i + 1;
            var total = updates.Count;
            progress?.Report((index, total, entry.Name, null));
            IProgress<GitHubDownloadProgress>? dlProgress = progress is null
                ? null
                : new Progress<GitHubDownloadProgress>(p => progress.Report((index, total, entry.Name, p)));
            try
            {
                var route = await InstallOnlineAsync(entry, catalog.Manifest, dlProgress, token).ConfigureAwait(false);
                if (route is null) continue;
                upgraded.Add($"{entry.Name} v{entry.Version}");
                Diagnostics.Log($"[RepoPack] Upgraded '{entry.Id}' to v{entry.Version} via {route}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add(entry.Name);
                Diagnostics.Log($"[RepoPack] Upgrade failed for '{entry.Id}': {ex.Message}");
            }
        }
        return new RepoPackUpgradeSummary(updates.Count, upgraded.Count, failed.Count, upgraded, failed)
            { VerifiedOnline = catalog.Source == RepoPackCatalogSource.Online };
    }

    public async Task<RepoPackUpgradeSummary> AutoUpgradeOnAppUpdateAsync(
        DatabaseService database,
        string currentAppVersion,
        CancellationToken token = default)
    {
        if (!_installed.Values.Any(p => p.Origin == RepoPackInstallOrigin.Online && p.ManifestUrl == _manifestUrl))
            return new RepoPackUpgradeSummary(0, 0, 0, [], []);
        const string settingKey = "packs.lastVerifiedUpgradeVersion";
        var previousVersion = await database.GetSettingAsync(settingKey, token).ConfigureAwait(false);
        var appUpgraded = !string.Equals(previousVersion, currentAppVersion, StringComparison.OrdinalIgnoreCase);
        var hasLegacyPacks = _installed.Values.Any(p =>
            p.Origin == RepoPackInstallOrigin.Online &&
            (p.IsLegacyUnstamped || (_useBundledCatalog && DefaultCatalog.Value.Aliases.ContainsKey(p.Definition.Id))));

        var bundled = BundledCatalog();
        var pendingBundled = bundled is not null && GetAvailableOnlineUpdates(bundled.Manifest).Count > 0;
        if (!appUpgraded && !hasLegacyPacks && !pendingBundled)
            return new RepoPackUpgradeSummary(0, 0, 0, [], []);

        // Install the verified local baseline even when the remote catalog is slow.
        var local = pendingBundled ? await UpgradeFromCatalogAsync(bundled!, null, token).ConfigureAwait(false) : null;
        var catalog = await GetCatalogForUpdatesAsync(forceRefresh: true, token: token).ConfigureAwait(false);
        var summary = await UpgradeFromCatalogAsync(catalog, null, token).ConfigureAwait(false);
        if (summary.FailedCount == 0 && summary.VerifiedOnline &&
            !string.IsNullOrWhiteSpace(currentAppVersion))
        {
            await database.SetSettingAsync(settingKey, currentAppVersion, token).ConfigureAwait(false);
        }
        if (local is { UpgradedCount: > 0 })
            summary = summary with { CheckedCount = summary.CheckedCount + local.UpgradedCount,
                UpgradedCount = summary.UpgradedCount + local.UpgradedCount,
                UpgradedNames = [.. local.UpgradedNames, .. summary.UpgradedNames] };
        return summary;
    }

    public bool TryFindRule(SourceSite site, bool overrideUniversalOnly, out InstalledRepoPack pack, out RepoPackSiteRule rule)
    {
        var matches = new List<(InstalledRepoPack Pack, RepoPackSiteRule Rule, bool Exact, bool Scoped)>();
        string? identity = null;
        foreach (var installed in _installed.Values)
        {
            var scoped = !installed.Definition.RestrictToRepository || MatchesHost(site.RepositoryUrl, installed.Definition.MatchHosts) ||
                MatchesHost(site.RepositoryGroupUrl, installed.Definition.MatchHosts) ||
                MatchesRepositoryUrl(site.RepositoryUrl, installed.Definition.MatchRepositoryUrls) ||
                MatchesRepositoryUrl(site.RepositoryGroupUrl, installed.Definition.MatchRepositoryUrls) ||
                installed.Definition.RepositoryFingerprints.Contains(site.RepositoryFingerprint, StringComparer.OrdinalIgnoreCase) ||
                MatchesRepositorySignature(installed.Definition.RepositorySignature, site.RepositorySignature.ToArray());
            foreach (var candidate in EffectiveRules(installed.Definition))
            {
                if (candidate.MatchExtContains.Length > 0 && (site.Ext.ValueKind == JsonValueKind.Undefined ||
                    !site.Ext.ToString().Contains(candidate.MatchExtContains, StringComparison.OrdinalIgnoreCase))) continue;
                var exact = candidate.Key.Length > 0 && candidate.Key.Equals(site.Key, StringComparison.OrdinalIgnoreCase);
                var apiMatches = candidate.Api.Length > 0 && candidate.Api.Equals(site.Api, StringComparison.OrdinalIgnoreCase);
                var direct = scoped && (exact || candidate.Key.Length == 0 && apiMatches) &&
                    (!(installed.Definition.RestrictToRepository || candidate.Requires.Count > 0) || candidate.Api.Length == 0 || apiMatches);
                var reusable = candidate.Requires.Contains("rule-reuse-v1") && candidate.ReuseIdentities.Count > 0 &&
                    candidate.ReuseIdentities.Contains(identity ??= ComputeSiteIdentity(site), StringComparer.OrdinalIgnoreCase);
                if (direct || reusable) matches.Add((installed, candidate, exact, scoped));
            }
        }
        // Never replace a usable implementation with an explanation card. Verification wins over arbitrary import order.
        var best = matches.OrderByDescending(m => !m.Rule.Kind.Equals("info", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => VerificationRank(m.Rule))
            .ThenByDescending(m => m.Rule.Features.Distinct(StringComparer.Ordinal).Count())
            .ThenByDescending(m => m.Rule.Priority).ThenByDescending(m => m.Exact).ThenByDescending(m => m.Scoped)
            .ThenByDescending(m => Version.TryParse(m.Pack.Definition.Version.TrimStart('v', 'V'), out var version) ? version : new Version(0, 0))
            .ThenBy(m => m.Pack.Definition.Id, StringComparer.Ordinal).FirstOrDefault();
        if (best.Pack is not null && (!overrideUniversalOnly || best.Rule.OverrideUniversal))
        {
            (pack, rule) = (best.Pack, best.Rule);
            return true;
        }
        pack = null!;
        rule = null!;
        return false;
    }

    public IReadOnlyList<LiveSource> GetSupplementalLives() =>
        _installed.Values.SelectMany(p => p.Definition.Lives).ToArray();

    public async Task<RepoPackManifest> GetManifestAsync(bool forceRefresh = false, CancellationToken token = default) =>
        (await GetCatalogAsync(forceRefresh, token).ConfigureAwait(false)).Manifest;

    internal async Task<RepoPackCatalog?> GetLocalCatalogAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (_catalog is { } inMemory) return inMemory;
        return await ReadCatalogCacheAsync(token).ConfigureAwait(false) ?? BundledCatalog();
    }

    internal async Task<RepoPackCatalog> GetCatalogAsync(bool forceRefresh = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var observed = _catalog;
        if (!forceRefresh && IsCurrent(observed)) return observed!;

        await _catalogGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_catalog is { } latest && (!ReferenceEquals(observed, latest) || !forceRefresh && IsCurrent(latest)))
                return latest;

            if (!Uri.TryCreate(_manifestUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
                uri.UserInfo.Length != 0)
                throw new InvalidOperationException("资源包清单地址无效。");

            try
            {
                var (manifest, json) = await FetchManifestAsync(uri, token).ConfigureAwait(false);
                var catalog = new RepoPackCatalog(manifest, RepoPackCatalogSource.Online, DateTimeOffset.UtcNow);
                _catalog = catalog;
                await SaveCatalogCacheAsync(json, token).ConfigureAwait(false);
                Diagnostics.Log($"[RepoPack] Loaded origin manifest ({manifest.Packs.Count} packs)");
                return catalog;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && IsCatalogFailure(ex))
            {
                var fallback = _catalog is { Source: not RepoPackCatalogSource.Bundled } previous
                    ? previous with { Source = RepoPackCatalogSource.Cached }
                    : await ReadCatalogCacheAsync(token).ConfigureAwait(false) ?? BundledCatalog();
                if (fallback is not null)
                {
                    Diagnostics.Log($"[RepoPack] Using {fallback.Source} manifest after {ex.GetType().Name}");
                    return _catalog = fallback with { CheckedAt = DateTimeOffset.UtcNow };
                }
                var reason = ex is OperationCanceledException or TimeoutException
                    ? "连接清单服务器超时。可以稍后刷新或导入本地 ZIP。"
                    : "暂时无法连接或读取清单。可以检查清单地址或导入本地 ZIP。";
                throw new InvalidOperationException(reason, ex);
            }
        }
        finally { _catalogGate.Release(); }
    }

    private static bool IsCurrent(RepoPackCatalog? catalog) => catalog is not null &&
        DateTimeOffset.UtcNow - catalog.CheckedAt < (catalog.Source == RepoPackCatalogSource.Online
            ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(30));

    private RepoPackCatalog? BundledCatalog() => _useBundledCatalog
        ? new RepoPackCatalog(DefaultCatalog.Value, RepoPackCatalogSource.Bundled, DateTimeOffset.MinValue)
        : null;

    private async Task<RepoPackCatalog?> ReadCatalogCacheAsync(CancellationToken token)
    {
        try
        {
            var file = new FileInfo(_manifestCachePath);
            if (!file.Exists || file.Length > MaxManifestBytes) return null;
            var json = await File.ReadAllTextAsync(file.FullName, token).ConfigureAwait(false);
            return new RepoPackCatalog(ParseManifest(json), RepoPackCatalogSource.Cached, file.LastWriteTimeUtc);
        }
        catch (Exception ex) when (IsCatalogFailure(ex) && ex is not OperationCanceledException) { return null; }
    }

    private async Task SaveCatalogCacheAsync(string json, CancellationToken token)
    {
        var temporary = _manifestCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_packsRoot);
            await File.WriteAllTextAsync(temporary, json, Encoding.UTF8, token).ConfigureAwait(false);
            File.Move(temporary, _manifestCachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log($"[RepoPack] Could not save the online catalog: {ex.GetType().Name}");
        }
        finally { TryDeleteFile(temporary); }
    }

    private static bool IsCatalogFailure(Exception error) => error is
        OperationCanceledException or TimeoutException or HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException or FormatException;

    private async Task<(RepoPackManifest Manifest, string Json)> FetchManifestAsync(Uri origin, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var operationToken = stop.Token;
        var candidates = new List<Task<(RepoPackManifest, string)>> { FetchAsync(_http, origin, false, TimeSpan.Zero) };
        if (_useBundledCatalog)
        {
            var api = new Uri("https://api.github.com/repos/" + DefaultRepository + "/contents/manifest.json?ref=main");
            candidates.Add(FetchAsync(_systemCatalogHttp ?? _http, api, true, TimeSpan.FromMilliseconds(350)));
        }

        Exception? lastError = null;
        try
        {
            while (candidates.Count > 0)
            {
                var result = await Task.WhenAny(candidates).WaitAsync(token).ConfigureAwait(false);
                candidates.Remove(result);
                try { return await result.ConfigureAwait(false); }
                catch (Exception ex) when (!token.IsCancellationRequested && IsCatalogFailure(ex)) { lastError = ex; }
            }
            throw lastError ?? new InvalidDataException("未收到有效的资源包清单。");
        }
        finally
        {
            stop.Cancel();
            foreach (var pending in candidates) _ = ObserveCatalogFailureAsync(pending);
        }

        async Task<(RepoPackManifest, string)> FetchAsync(SourceHttpClient client, Uri address, bool api, TimeSpan delay)
        {
            await Task.Delay(delay, operationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = "Liuguang-Cinema/RepoPack",
                ["Accept"] = api ? "application/vnd.github.raw+json" : "application/json"
            };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
            deadline.CancelAfter(_useBundledCatalog ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(15));
            var payload = await client.GetTrustedBytesAsync(address, headers, MaxManifestBytes,
                destination => MediaRequestHeaders.SameOrigin(address, destination), deadline.Token).ConfigureAwait(false);
            var json = SourceHttpClient.DecodeText(payload.Content);
            if (api) json = UnwrapGitHubContents(json);
            operationToken.ThrowIfCancellationRequested();
            return (ParseManifest(json), json);
        }
    }

    private static async Task ObserveCatalogFailureAsync(Task pending)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception ex) when (IsCatalogFailure(ex)) { }
    }

    private static string UnwrapGitHubContents(string json)
    {
        using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("encoding", out var encoding) && encoding.ValueKind == JsonValueKind.String && encoding.ValueEquals("base64") &&
            root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            return SourceHttpClient.DecodeText(Convert.FromBase64String(content.GetString()!));
        return json;
    }

    public async Task<RepoPackManifestEntry?> FindMatchingPackAsync(
        string? repoUrl,
        ConfigDocument? document = null,
        bool forceRefreshManifest = false,
        CancellationToken token = default)
    {
        RepoPackManifest manifest;
        try { manifest = await GetManifestAsync(forceRefreshManifest, token).ConfigureAwait(false); }
        catch (InvalidOperationException) { return null; }
        return MatchManifestEntry(manifest, repoUrl, document);
    }

    internal static bool HasCorrespondingRepository(RepoPackManifestEntry entry, IEnumerable<ImportedRepository> imports)
    {
        // Generic extensions have no repository prerequisite. A saved but unused backup
        // address is not evidence of a match. Only consider URLs the user actually loaded.
        if (entry.MatchHosts.Count + entry.MatchRepositoryUrls.Count + entry.RepositoryFingerprints.Count +
            entry.RepositorySignature.Count + entry.MatchSiteApis.Count + entry.MatchUrlKeywords.Count == 0) return true;
        var manifest = new RepoPackManifest { Packs = [entry] };
        foreach (var repository in imports)
        {
            if (repository.AdapterIdentity.Length > 0 && entry.RepositoryFingerprints.Contains(repository.AdapterIdentity, StringComparer.OrdinalIgnoreCase) ||
                MatchManifestEntry(manifest, repository.Url, repository.Document) is not null ||
                repository.GroupUrl is { Length: > 0 } group && MatchManifestEntry(manifest, group, null) is not null ||
                repository.ResolvedUrl is { Length: > 0 } resolved && MatchManifestEntry(manifest, resolved, null) is not null)
                return true;
        }
        return false;
    }

    public static RepoPackManifestEntry? MatchManifestEntry(RepoPackManifest manifest, string? repoUrl, ConfigDocument? document)
    {
        var matches = MatchManifestEntries(manifest, repoUrl, document);
        return matches.Count > 0 ? matches[0] : null;
    }

    public static IReadOnlyList<RepoPackManifestEntry> MatchManifestEntries(RepoPackManifest manifest, string? repoUrl, ConfigDocument? document)
    {
        var matched = new List<RepoPackManifestEntry>();
        var fingerprint = document is { Sites.Count: > 0 } ? ComputeRepositoryFingerprint(document) : "";
        var signature = document is { Sites.Count: > 0 } ? ComputeRepositorySignature(document) : [];
        foreach (var entry in manifest.Packs)
        {
            if (MatchesHost(repoUrl, entry.MatchHosts) || fingerprint.Length > 0 && entry.RepositoryFingerprints.Contains(fingerprint, StringComparer.OrdinalIgnoreCase) ||
                MatchesRepositoryUrl(repoUrl, entry.MatchRepositoryUrls) || MatchesRepositorySignature(entry.RepositorySignature, signature.ToArray()))
            { matched.Add(entry); continue; }

            if (!string.IsNullOrWhiteSpace(repoUrl) && entry.MatchUrlKeywords.Any(k =>
                !string.IsNullOrWhiteSpace(k) && repoUrl.Contains(k, StringComparison.OrdinalIgnoreCase)))
                matched.Add(entry);
        }

        if (matched.Count > 0) return matched;

        if (document is { Sites.Count: > 0 })
        {
            var apis = document.Sites.Select(s => s.Api).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in manifest.Packs)
            {
                if (entry.MatchSiteApis.Count >= 2 &&
                    entry.MatchSiteApis.Count(a => apis.Contains(a)) >= Math.Min(2, entry.MatchSiteApis.Count))
                    matched.Add(entry);
            }
        }
        return matched;
    }

    private static bool MatchesHost(string? repositoryUrl, IEnumerable<string> hosts)
    {
        if (!Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repository)) return false;
        var host = repository.IdnHost;
        return hosts.Any(value => Uri.TryCreate("https://" + value.Trim(), UriKind.Absolute, out var parsed) &&
            parsed.AbsolutePath == "/" && parsed.UserInfo.Length == 0 &&
            (host.Equals(parsed.IdnHost, StringComparison.OrdinalIgnoreCase) ||
             host.EndsWith("." + parsed.IdnHost, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool MatchesRepositoryUrl(string? repositoryUrl, IEnumerable<string> urls) =>
        Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var actual) && urls.Any(url => Uri.TryCreate(url, UriKind.Absolute, out var expected) && actual.Equals(expected));

    public async Task<RepoPackAutoInstallResult> AutoInstallForRepositoryAsync(
        string repoUrl,
        ConfigDocument? document,
        IProgress<GitHubDownloadProgress>? progress = null,
        CancellationToken token = default)
    {
        RepoPackManifest manifest;
        try
        {
            var local = Uri.TryCreate(repoUrl, UriKind.Absolute, out var repositoryUri) && repositoryUri.IsFile
                ? await GetLocalCatalogAsync(token).ConfigureAwait(false) : null;
            manifest = local?.Manifest ?? await GetManifestAsync(false, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { return new(false, false, null, null, null, string.Empty); }
        var entries = MatchManifestEntries(manifest, repoUrl, document).Where(e => e.AutoInstall && !IsLocalImport(e, manifest)).ToArray();
        if (entries.Length > 1)
        {
            var installedCount = 0; var failures = new List<string>(); var routes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var match in entries)
            {
                token.ThrowIfCancellationRequested();
                if (FindInstalledForCatalog(match, manifest) is { } current && !IsNewerVersion(match.Version, current.Definition.Version)) continue;
                try { routes.Add(await InstallPackAsync(match, progress, token).ConfigureAwait(false)); installedCount++; }
                catch (Exception ex) when (ex is not OperationCanceledException) { failures.Add(match.Name); Diagnostics.Log($"[RepoPack] {match.Id}: {ex.Message}"); }
            }
            return new(true, installedCount > 0, null, null, routes.Count == 1 ? routes.Single() : null,
                $"匹配 {entries.Length} 个适配包，本次安装 {installedCount} 个" + (failures.Count > 0 ? $"；{failures.Count} 个下载失败，可在适配包列表重试。" : "，已启用。"));
        }
        var entry = entries.Length > 0 ? entries[0] : null;
        if (entry is null)
            return new RepoPackAutoInstallResult(false, false, null, null, null, string.Empty);

        if (FindInstalledForCatalog(entry, manifest) is { } existing &&
            !IsNewerVersion(entry.Version, existing.Definition.Version))
        {
            return new RepoPackAutoInstallResult(true, false, entry.Name, existing.Definition.Version, "已安装",
                $"已启用匹配的仓库适配包「{entry.Name}」v{existing.Definition.Version}。");
        }

        try
        {
            var route = await InstallPackAsync(entry, progress, token).ConfigureAwait(false);
            return new RepoPackAutoInstallResult(true, true, entry.Name, entry.Version, route,
                $"已自动下载并启用资源包「{entry.Name}」v{entry.Version}（{route}）。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"[RepoPack] Auto-install for {entry.Id} failed: {ex.Message}");
            return new RepoPackAutoInstallResult(true, false, entry.Name, entry.Version, null,
                $"检测到专属适配包「{entry.Name}」，但自动下载失败（{ex.Message}），可在设置 → 片源 → 仓库适配包中手动下载。");
        }
    }

    internal async Task<bool> InstallMigratedFantaitangPackAsync(string repositoryUrl, CancellationToken token)
    {
        const string id = "fantaitang";
        if (_installed.ContainsKey(id)) return true;
        var manifest = await GetManifestAsync(false, token).ConfigureAwait(false);
        if (!manifest.Packs.Any(pack => pack.Id == id)) manifest = await GetManifestAsync(true, token).ConfigureAwait(false);
        var entry = MatchManifestEntry(new RepoPackManifest { Packs = manifest.Packs.Where(pack => pack.Id == id).ToList() }, repositoryUrl, null);
        if (entry is null) return false;
        await InstallPackAsync(entry, null, token).ConfigureAwait(false);
        return true;
    }

    public async Task<string> InstallPackAsync(
        RepoPackManifestEntry entry,
        IProgress<GitHubDownloadProgress>? progress = null,
        CancellationToken token = default) =>
        await InstallOnlineAsync(entry, null, progress, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("该适配包已变更，请重新检查更新。");

    private async Task<string?> InstallOnlineAsync(RepoPackManifestEntry entry, RepoPackManifest? upgradeManifest,
        IProgress<GitHubDownloadProgress>? progress, CancellationToken token)
    {
        ValidatePackId(entry.Id);
        if (!Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out var dlUri) || dlUri.UserInfo.Length != 0 ||
            dlUri.Scheme is not ("https" or "http") ||
            (dlUri.Scheme == "http" && !dlUri.IsLoopback))
            throw new InvalidDataException("资源包下载地址不受信任。");
        if (!GitHubMirrorService.IsSha256Hex(entry.Sha256))
            throw new InvalidDataException("资源包清单缺少有效的 SHA-256 校验值。");

        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A local import, uninstall or newer install can win the queue while the catalog downloads.
            if (upgradeManifest is not null && !IsEligibleUpdate(entry, upgradeManifest)) return null;
            var manifest = upgradeManifest ?? _catalog?.Manifest ?? BundledCatalog()?.Manifest;
            if (IsLocalImport(entry, manifest) || (_useBundledCatalog && IsLocalImport(entry, DefaultCatalog.Value)))
                throw new InvalidOperationException("本地导入的适配包不会被在线版本覆盖。");
            if (_installed.TryGetValue(entry.Id, out var current) &&
                (current.ManifestUrl != _manifestUrl || IsNewerVersion(current.Definition.Version, entry.Version)))
                throw new InvalidOperationException("适配包来源不同或本机版本更高，已保留当前版本。");
            Directory.CreateDirectory(_packsRoot);
            var tempZip = Path.Combine(_packsRoot, $"{entry.Id}-{Guid.NewGuid():N}.zip");
            try
            {
                var routeLabel = await TryCopyBundledZipAsync(entry, tempZip, token).ConfigureAwait(false)
                    ? "客户端自带资源包"
                    : await GitHubMirrorService.DownloadVerifiedFileAsync(_downloads, entry.DownloadUrl, tempZip, entry.Sha256,
                        MaxPackZipBytes, progress, token).ConfigureAwait(false);
                await InstallArchiveAsync(tempZip, entry, token).ConfigureAwait(false);
                return routeLabel;
            }
            finally { TryDeleteFile(tempZip); }
        }
        finally { _ioGate.Release(); }
    }

    private async Task<bool> TryCopyBundledZipAsync(RepoPackManifestEntry entry, string destination, CancellationToken token)
    {
        if (!_useBundledCatalog ||
            !DefaultCatalog.Value.Packs.Any(pack => pack.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) &&
                pack.Version == entry.Version && pack.Sha256.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))) return false;
        var assembly = typeof(RepoPackService).Assembly;
        await using var source = assembly.GetManifestResourceStream("TV.RepoPacks." + entry.Id);
        if (source is null) return false;
        await using (var output = File.Create(destination))
            await source.CopyToAsync(output, token).ConfigureAwait(false);
        if (string.Equals(await GitHubMirrorService.ComputeFileSha256Async(destination, token).ConfigureAwait(false),
            entry.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
        TryDeleteFile(destination);
        Diagnostics.Log("[RepoPack] Bundled ZIP digest mismatch");
        return false;
    }

    public async Task<RepoPackDefinition> ImportPackAsync(string path, CancellationToken token = default)
    {
        var zip = new FileInfo(path);
        if (!zip.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) || zip.Length > MaxPackZipBytes)
            throw new InvalidDataException("请选择不超过 32 MiB 的 ZIP 资源包。");
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_packsRoot);
            return await InstallArchiveAsync(zip.FullName, null, token).ConfigureAwait(false);
        }
        finally { _ioGate.Release(); }
    }

    private async Task<RepoPackDefinition> InstallArchiveAsync(string archive, RepoPackManifestEntry? entry, CancellationToken token)
    {
        var stagingDir = Path.Combine(_packsRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingDir);
            await Task.Run(() => ExtractZipSafely(archive, stagingDir), token).ConfigureAwait(false);
            var packJsonPath = Path.Combine(stagingDir, "pack.json");
            if (!File.Exists(packJsonPath)) throw new InvalidDataException("资源包缺少根目录的 pack.json 描述文件。");
            var def = ParsePackDefinition(await File.ReadAllTextAsync(packJsonPath, token).ConfigureAwait(false));
            if (string.IsNullOrWhiteSpace(def.Id) && entry is not null) def.Id = entry.Id;
            ValidatePackId(def.Id);
            if (!Version.TryParse(def.Version?.TrimStart('v', 'V'), out _))
                throw new InvalidDataException("资源包需要有效的版本号。");
            if (entry is not null && (!def.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(def.Version, entry.Version, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("资源包标识或版本与清单不一致。");
            ValidatePackRules(def, stagingDir);
            // Installation provenance belongs to the client, never to an imported pack's claims.
            await File.WriteAllTextAsync(Path.Combine(stagingDir, ".installation.json"), JsonSerializer.Serialize(new
                { origin = entry is null ? "local" : "online", manifestUrl = entry is null ? null : _manifestUrl }), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var targetDir = Path.Combine(_packsRoot, def.Id);
            var backupDir = targetDir + ".bak";
            if (!Directory.Exists(targetDir) && Directory.Exists(backupDir))
                Directory.Move(backupDir, targetDir);
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true);
            if (Directory.Exists(targetDir)) Directory.Move(targetDir, backupDir);
            try { Directory.Move(stagingDir, targetDir); }
            catch
            {
                if (Directory.Exists(backupDir)) Directory.Move(backupDir, targetDir);
                throw;
            }
            TryDeleteDirectory(backupDir);
            if (entry is not null)
                CleanupSupersededAliasDirectories(def.Id);
            ReloadInstalledPacks();
            Changed?.Invoke(this, EventArgs.Empty);
            return def;
        }
        finally { TryDeleteDirectory(stagingDir); }
    }

    private static void ValidatePackRules(RepoPackDefinition definition, string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        if (definition.Sites.Any(rule => rule.Kind.Equals("protocol", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("新版协议规则必须放在 extensions.sites，并提供旧版可读取的回退规则。");
        foreach (var rule in definition.Sites.Concat(EffectiveRules(definition)).Distinct())
        {
            if (string.IsNullOrWhiteSpace(rule.Key) && string.IsNullOrWhiteSpace(rule.Api))
                throw new InvalidDataException("资源包规则缺少站点 key 或 api。");
            switch (rule.Kind?.ToLowerInvariant())
            {
                case "protocol":
                    if (!rule.Requires.Contains("http-json-v1") || rule.Protocol.ValueKind != JsonValueKind.Object ||
                        !rule.Protocol.TryGetProperty("requests", out var requests) || requests.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("声明式协议规则缺少能力声明或请求配置。");
                    break;
                case "js":
                    var file = Path.GetFullPath(Path.Combine(root, rule.ScriptFile ?? ""));
                    if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                        !Path.GetExtension(file).Equals(".js", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                        throw new InvalidDataException("资源包规则引用的 JavaScript 文件无效或不存在。");
                    break;
                case "alias":
                    if (string.IsNullOrWhiteSpace(rule.AliasApi)) throw new InvalidDataException("别名规则缺少目标 api。");
                    break;
                case "cms":
                    if (!Uri.TryCreate(rule.Endpoint, UriKind.Absolute, out var endpoint) || !MediaRequestHeaders.IsHttpAddress(endpoint) || endpoint.UserInfo.Length != 0)
                        throw new InvalidDataException("CMS 规则缺少有效的接口地址。");
                    break;
                case "bili-preset":
                case "info":
                    break;
                default:
                    throw new InvalidDataException("资源包包含不支持的规则类型。");
            }
        }
    }

    private void CleanupSupersededAliasDirectories(string canonicalId)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_catalog?.Manifest.Aliases is { Count: > 0 } currentAliases)
        {
            foreach (var kv in currentAliases)
                if (kv.Value.Equals(canonicalId, StringComparison.OrdinalIgnoreCase)) aliases.Add(kv.Key);
        }
        if (_useBundledCatalog)
        {
            foreach (var kv in DefaultCatalog.Value.Aliases)
                if (kv.Value.Equals(canonicalId, StringComparison.OrdinalIgnoreCase)) aliases.Add(kv.Key);
        }
        foreach (var legacyId in aliases)
        {
            if (legacyId.Equals(canonicalId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_installed.TryGetValue(legacyId, out var legacy) || legacy.Origin != RepoPackInstallOrigin.Online) continue;
            var legacyDir = Path.Combine(_packsRoot, legacyId);
            if (Directory.Exists(legacyDir))
            {
                TryDeleteDirectory(legacyDir);
                Diagnostics.Log($"[RepoPack] Removed superseded legacy pack directory '{legacyId}' after upgrading to '{canonicalId}'");
            }
        }
    }

    private bool IsKnownOfficialPackOrAlias(string packId)
    {
        if (!_useBundledCatalog || string.IsNullOrWhiteSpace(packId)) return false;
        var bundled = DefaultCatalog.Value;
        return bundled.Aliases.ContainsKey(packId) ||
               bundled.Packs.Any(p => p.Id.Equals(packId, StringComparison.OrdinalIgnoreCase));
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task RemovePackAsync(string packId, CancellationToken token = default)
    {
        ValidatePackId(packId);
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var targetDir = Path.Combine(_packsRoot, packId);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            ReloadInstalledPacks();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally { _ioGate.Release(); }
    }

    public void ReloadInstalledPacks()
    {
        var loaded = new Dictionary<string, InstalledRepoPack>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_packsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(_packsRoot).Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.') || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                var jsonPath = Path.Combine(dir, "pack.json");
                if (!File.Exists(jsonPath)) continue;
                try
                {
                    var def = ParsePackDefinition(File.ReadAllText(jsonPath, Encoding.UTF8));
                    if (string.IsNullOrWhiteSpace(def.Id)) def.Id = name;
                    ValidatePackRules(def, dir);
                    if (def.Id.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        var origin = RepoPackInstallOrigin.Local;
                        string? manifestUrl = null;
                        var legacyUnstamped = false;
                        var metadataPath = Path.Combine(dir, ".installation.json");
                        if (File.Exists(metadataPath))
                        {
                            if (new FileInfo(metadataPath).Length < 16 * 1024)
                            {
                                try
                                {
                                    using var metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
                                    if (metadata.RootElement.ValueKind == JsonValueKind.Object && metadata.RootElement.TryGetProperty("origin", out var kind) && kind.ValueKind == JsonValueKind.String && kind.ValueEquals("online") &&
                                        metadata.RootElement.TryGetProperty("manifestUrl", out var address) && address.ValueKind == JsonValueKind.String)
                                    { origin = RepoPackInstallOrigin.Online; manifestUrl = address.GetString(); }
                                }
                                catch (JsonException) { /* Unknown provenance stays local; valid rules remain usable. */ }
                            }
                        }
                        else if (IsKnownOfficialPackOrAlias(def.Id))
                        {
                            // Packs installed by pre-2.2.2 releases did not write .installation.json.
                            // Recognize known official pack IDs and legacy aliases (e.g. y456y, fantaitang) as online-updatable.
                            origin = RepoPackInstallOrigin.Online;
                            manifestUrl = _manifestUrl;
                            legacyUnstamped = true;
                        }
                        loaded[def.Id] = new InstalledRepoPack(def, dir, File.GetLastWriteTimeUtc(jsonPath), origin, manifestUrl, legacyUnstamped);
                    }
                }
                catch (Exception ex)
                {
                    Diagnostics.Log($"[RepoPack] Failed to load installed pack '{name}': {ex.Message}");
                }
            }
        }
        _installed = loaded;
        Spider.SpiderCatalog.SetPackApis(loaded.Values.SelectMany(pack => EffectiveRules(pack.Definition).Select(rule => rule.Api)));
    }

    public static bool IsNewerVersion(string remoteVersion, string installedVersion)
    {
        if (Version.TryParse(remoteVersion.TrimStart('v', 'V'), out var r) &&
            Version.TryParse(installedVersion.TrimStart('v', 'V'), out var i))
            return r > i;
        return !string.Equals(remoteVersion.Trim(), installedVersion.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > 1024) throw new InvalidDataException("资源包文件数量超过上限。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalUncompressed = 0;
        foreach (var entry in archive.Entries)
        {
            var entryName = entry.FullName;
            var segments = entryName.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            if (entryName.Contains('\0') || entryName.Contains('\\') || entryName.StartsWith('/') ||
                segments.Any(segment => segment is ".." or "." || segment.EndsWith(' ') || segment.EndsWith('.')) ||
                (unixMode & 0xF000) == 0xA000)
                throw new InvalidDataException("资源包包含非法路径或符号链接。");
            var destPath = Path.GetFullPath(Path.Combine(fullDest, entryName));
            if (!destPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"资源包包含非法路径（已阻止 Zip-Slip）：{entry.FullName}");
            if (entry.FullName.Contains(':') || !seen.Add(Path.TrimEndingDirectorySeparator(destPath)))
                throw new InvalidDataException("资源包包含重复或非法路径。");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }
            if (Path.GetExtension(entry.Name).ToLowerInvariant() is not (".json" or ".js" or ".md" or ".txt") ||
                Path.GetFileNameWithoutExtension(entry.Name).Split('.')[0].ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" ||
                Path.GetFileNameWithoutExtension(entry.Name).Split('.')[0].ToUpperInvariant() is "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" ||
                Path.GetFileNameWithoutExtension(entry.Name).Split('.')[0].ToUpperInvariant() is "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
                throw new InvalidDataException("资源包只允许规则、JavaScript 和说明文本。");
            for (var parent = Path.GetDirectoryName(destPath); parent is not null && parent.Length >= fullDest.TrimEnd(Path.DirectorySeparatorChar).Length; parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("资源包目标目录包含重解析点。");
                if (string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(fullDest), StringComparison.OrdinalIgnoreCase)) break;
            }

            const long maxUncompressedBytes = 64L * 1024 * 1024;
            if (entry.Length > maxUncompressedBytes - totalUncompressed)
                throw new InvalidDataException("资源包解压体积超过安全上限。");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            using var source = entry.Open();
            using var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var copyBuffer = new byte[64 * 1024];
            int read;
            while ((read = source.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
            {
                totalUncompressed += read;
                if (totalUncompressed > maxUncompressedBytes)
                    throw new InvalidDataException("资源包解压体积超过安全上限。");
                output.Write(copyBuffer, 0, read);
            }
        }
    }

    private static RepoPackManifest ParseManifest(string json)
    {
        using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("packs", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("资源包清单缺少 packs 列表。");
        if (!document.RootElement.TryGetProperty("schemaVersion", out var schema) ||
            schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1)
            throw new InvalidDataException("资源包清单版本不受支持。");
        var manifest = document.RootElement.Deserialize<RepoPackManifest>(JsonUtil.Options)
            ?? throw new InvalidDataException("资源包清单为空。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Packs)
        {
            if (entry is null || !IsValidPackId(entry.Id) || !seen.Add(entry.Id) ||
                !Version.TryParse(entry.Version?.TrimStart('v', 'V'), out _) ||
                !GitHubMirrorService.IsSha256Hex(entry.Sha256) ||
                !Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out var url) || !SourceHttpClient.IsPublicHttpAddress(url))
                throw new InvalidDataException("资源包清单包含无效或重复的包。");
            if (string.IsNullOrWhiteSpace(entry.Name)) entry.Name = entry.Id;
            entry.MatchHosts ??= [];
            entry.MatchUrlKeywords ??= [];
            entry.MatchSiteApis ??= [];
            entry.RepositoryFingerprints ??= [];
            entry.MatchRepositoryUrls ??= [];
            entry.RepositorySignature ??= [];
        }
        manifest.Aliases ??= [];
        if (manifest.Aliases.Any(alias => !IsValidPackId(alias.Key) || !seen.Contains(alias.Value) || seen.Contains(alias.Key)))
            throw new InvalidDataException("资源包历史标识映射无效。");
        return manifest;
    }

    private static RepoPackDefinition ParsePackDefinition(string json)
    {
        var def = JsonSerializer.Deserialize<RepoPackDefinition>(json.TrimStart('\uFEFF'), JsonUtil.Options)
            ?? throw new InvalidDataException("资源包 pack.json 为空。");
        def.Sites ??= [];
        def.Sites.RemoveAll(static rule => rule is null);
        def.Lives ??= [];
        def.MatchHosts ??= [];
        def.MatchSiteApis ??= [];
        def.RepositoryFingerprints ??= [];
        def.MatchRepositoryUrls ??= [];
        def.RepositorySignature ??= [];
        if (def.Sites.Count + (def.Extensions?.Sites?.Count ?? 0) > 2048) throw new InvalidDataException("资源包规则过多。");
        foreach (var rule in def.Sites.Concat(def.Extensions?.Sites ?? []))
        {
            if (rule is null) throw new InvalidDataException("资源包规则不能为空。");
            rule.Key ??= ""; rule.Api ??= ""; rule.Kind ??= ""; rule.MatchExtContains ??= "";
            rule.Requires ??= [];
            rule.ReuseIdentities ??= []; rule.Features ??= []; rule.Verification ??= "unverified";
            if (rule.ReuseIdentities.Any(id => !GitHubMirrorService.IsSha256Hex(id)) || rule.Features.Count > 16 ||
                rule.Features.Any(f => f is not ("home" or "category" or "search" or "detail" or "play" or "filters" or "headers" or "subtitles")))
                throw new InvalidDataException("资源包复用标识或能力字段无效。");
        }
        return def;
    }

    private static bool IsValidPackId(string? packId) => !string.IsNullOrWhiteSpace(packId) && packId.Length <= 64 &&
        packId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void ValidatePackId(string packId)
    {
        if (!IsValidPackId(packId))
            throw new ArgumentException("资源包标识无效。", nameof(packId));
    }

    public void Dispose()
    {
        _systemCatalogHttp?.Dispose();
        _downloads.Dispose();
        _ioGate.Dispose();
        _catalogGate.Dispose();
    }
}
