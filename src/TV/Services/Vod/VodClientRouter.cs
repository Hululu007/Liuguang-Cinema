using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Link;
using TV.Services.Packs;
using TV.Services.Playback;
using TV.Services.Spider;
using TV.Services.Vod.Native;

namespace TV.Services.Vod;

/// <summary>
/// Strict priority routing hierarchy:
///   1. Native C# Providers + Universal Protocols (`_native`: Native > AppYs/AList/360Kan/CloudCatalog)
///   2. Universal Script Runners (`_js`, `_py`)
///   3. RepoPack Explicit Override Rules (`_repoPack` when `overrideUniversal == true`, e.g. custom DOM like m.ting15.com)
///   4. Universal Auto-HTML / MacCMS Fallback (`_autoHtml` for any csp_* with plaintext HTTP URLs)
///   5. RepoPack Dedicated Rules (`_repoPack` for repo-specific dedicated adaptation)
///   6. Java CatVod Engine / External JAR (`_spider`) or Standard CMS (`_cms`)
/// </summary>
public sealed class VodClientRouter : IDisposable
{
    private readonly CmsClient _cms;
    private readonly SpiderVodClient _spider;
    private readonly NativeVodProviderRouter _native;
    private readonly JsSpiderClient? _js;
    private readonly PySpiderClient? _py;
    private readonly UniversalAutoHtmlVodProvider? _autoHtml;
    private readonly RepoPackVodProvider? _repoPack;
    private sealed record ProviderFallback(INativeVodProvider Provider, DateTimeOffset Expires);
    private sealed class CacheGeneration { internal int Value; }
    private readonly ConditionalWeakTable<SourceSite, ProviderFallback> _packFallbacks = new();
    private readonly ConditionalWeakTable<SourceSite, CacheGeneration> _cacheGenerations = new();
    private readonly INativeVodProvider _java;
    private readonly ConditionalWeakTable<SourceSite, ConcurrentDictionary<string, (DateTimeOffset Expires, CmsResponse Result)>> _catalogs = new();
    private readonly ConditionalWeakTable<SourceSite, ConcurrentDictionary<string, (DateTimeOffset Expires, CmsResponse Result)>> _searches = new();
    private readonly ConditionalWeakTable<SourceSite, ConcurrentDictionary<string, (DateTimeOffset Expires, VodItem Result)>> _details = new();
    private readonly ConditionalWeakTable<SourceSite, ConcurrentDictionary<string, Lazy<Task<CmsResponse>>>> _catalogReads = new();
    private readonly ConditionalWeakTable<SourceSite, ConcurrentDictionary<string, Lazy<Task<CmsResponse>>>> _searchReads = new();
    private readonly ConditionalWeakTable<SourceSite, ConcurrentDictionary<string, Lazy<Task<VodItem>>>> _detailReads = new();
    private static readonly TimeSpan DetailCacheLifetime = TimeSpan.FromMinutes(4);
    // Closed-source FishGuard ARM .so sites whose ext is an encrypted Base64 blob, not a fetchable address.
    private static readonly HashSet<string> FishGuardArmApis = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_NiuLai", "csp_AppUn", "csp_App88", "csp_KaiFan", "csp_XieHui", "csp_ShangTou", "csp_FaDai",
        "csp_HuangYou", "csp_SuiYuan", "csp_TangPing", "csp_LaiChuang", "csp_BanDeng", "csp_DengFeng",
        "csp_AppGhg", "csp_DaDun", "csp_FanShu", "csp_XingHui", "csp_FishHxq", "csp_AppGet"
    };
    private static bool IsFishGuardSite(SourceSite site) => site.Type == 3 &&
        FishGuardArmApis.Contains(site.Api) && IsEncryptedFishGuardExtension(site.Ext);

    private enum JarArmorKind { None, ArmSoProtected, RemoteDexLoader }
    private static readonly ConcurrentDictionary<string, (long LastWriteUtcTicks, long Length, JarArmorKind Kind)> JarArmorCache = new(StringComparer.OrdinalIgnoreCase);

    public VodClientRouter(
        CmsClient cms,
        SpiderVodClient spider,
        NativeVodProviderRouter native,
        JsSpiderClient? js = null,
        PySpiderClient? py = null,
        UniversalAutoHtmlVodProvider? autoHtml = null,
        RepoPackVodProvider? repoPack = null)
    {
        _cms = cms;
        _spider = spider;
        _native = native;
        _js = js;
        _py = py;
        _autoHtml = autoHtml;
        _repoPack = repoPack;
        _java = new JavaProvider(spider);
    }

    public void Dispose()
    {
        _js?.Dispose();
        _py?.Dispose();
    }

    // Only an actual C# rule may replace a missing AMNS implementation.
    // An info row, a similarly named site or a Java-only route is not a mapping.
    private INativePlaybackProvider? AmnsAlternative(SourceSite site, INativeVodProvider native)
    {
        if (native is not AmnsVodProvider && !(native is PublicIndexProvider && site.Api == "csp_HxqAmns")) return null;
        if (!AmnsVodProvider.CanUseCatalogRule(site)) return null;
        var incomplete = AmnsVodProvider.NeedsCatalogMapping(site);
        if (_repoPack?.CanResolvePlayNatively(site) == true &&
            (incomplete || _repoPack.CanOverrideUniversal(site))) return _repoPack;
        return incomplete && _autoHtml?.CanHandle(site) == true ? _autoHtml : null;
    }

    // Resolve the same route as the UI, without making a network request.
    // Never turn a runtime error or an unfinished protocol into a permanent exclusion.
    internal Func<bool>? ExternalCatalogsEnabled { get; init; }
    internal SiteLink? Phone { get; init; }
    internal Func<SourceHttpClient>? LinkedHttp { get; init; }
    private readonly ConditionalWeakTable<SourceSite, SiteUnavailableException> _runtimeLimits = new();

    internal bool UsePhone(SourceSite site, bool search = false)
    {
        if (Phone?.Supports(site, search) != true) return false;
        try
        {
            var route = DesktopCatalog(site, out var notice);
            return LinkIdentity.Eligible(notice) || notice is null && route == "Java CatVod" && _runtimeLimits.TryGetValue(site, out _);
        }
        catch (SiteUnavailableException ex) { return LinkIdentity.Eligible(ex); }
    }

    public string DescribeCatalog(SourceSite site) => DescribeCatalog(site, out _);

    // Browsing, picker badges and every search entry must see the same
    // capability. Resolve without invoking an adapter or fetching a page.
    public SiteUnavailableException? CatalogNotice(SourceSite site)
    {
        try
        {
            DescribeCatalog(site, out var notice);
            return notice;
        }
        catch (SiteUnavailableException ex) { return ex; }
    }

    private string DescribeCatalog(SourceSite site, out SiteUnavailableException? notice)
    {
        if (UsePhone(site)) { notice = null; return "AndroidLink"; }
        return DesktopCatalog(site, out notice);
    }

    private string DesktopCatalog(SourceSite site, out SiteUnavailableException? notice)
    {
        notice = null;
        if (site.Tool != SourceTool.None) return "Tool";
        try
        {
            if (TryResolveProvider(site, out var provider))
            {
                if (ReferenceEquals(provider, _repoPack) && _repoPack!.Notice(site) is { } info)
                {
                    notice = info;
                    return "InfoOnly";
                }
                if (provider is AmnsVodProvider && AmnsVodProvider.NeedsCatalogMapping(site))
                {
                    notice = AmnsVodProvider.Boundary(site);
                    return "AmnsPending";
                }
                return provider.GetType().Name;
            }
        }
        catch (SiteUnavailableException ex)
        {
            notice = ex;
            // A confirmed desktop boundary is a route label for the UI, not a transient error.
            // Re-check the deterministic signals so a pack-supplied custom reason still maps
            // here, while an ordinary "no desktop adaptation yet" notice keeps propagating.
            if (TryGetConfirmedUnadaptable(site, out _)) return "Unadaptable";
            throw;
        }
        if (_js is not null && JsSpiderClient.Supports(site)) return nameof(JsSpiderClient);
        var python = _py is not null && PySpiderClient.Supports(site);
        if ((python || site.Type == 3 && !SpiderCatalog.IsBuiltIn(site.Api, site.Ext)) &&
            ExternalCatalogsEnabled?.Invoke() == false)
            notice = new SiteUnavailableException("可在「设置 → 片源」查看外部适配器选项。", "external-code-disabled");
        if (python) return nameof(PySpiderClient);
        return site.Type == 3 ? "Java CatVod" : "CMS";
    }

    public bool CanBrowse(SourceSite site) => PickerAccess(site) == CatalogAccess.Ready;

    internal CatalogAccess PickerAccess(SourceSite site)
    {
        try
        {
            var route = DescribeCatalog(site, out var notice);
            return route switch
            {
                "InfoOnly" => CatalogAccess.Information,
                "AmnsPending" => CatalogAccess.Pending,
                _ => notice == null ? CatalogAccess.Ready : CatalogAccess.Restricted
            };
        }
        catch (SiteUnavailableException) { return CatalogAccess.Restricted; }
    }

    public bool CanSearch(SourceSite site)
    {
        if (site.Searchable == 0 || site.Tool != SourceTool.None || PushVodProvider.Supports(site)) return false;
        // Delegate to DescribeCatalog so working Priority 1-5 adapters always win, confirmed
        // unadaptable boundaries ("Unadaptable") are excluded even when a JAR is declared, and
        // ordinary info+JAR sites still resolve as "Java CatVod" and remain searchable.
        try
        {
            var route = DescribeCatalog(site, out var notice);
            if (notice != null) return false;
            if (route == "AndroidLink") return Phone?.Supports(site, search: true) == true;
            // A public structured index does not imply a working search or a playable stream.
            if (route == nameof(DiyVodProvider))
                return _native.TryGet(site, out var configured) && configured is DiyVodProvider diy && diy.Endpoint(site) != null;
            if (route == nameof(PanSooVodProvider)) return _native.TryGet(site, out var provider) && provider is PanSooVodProvider { Configured: true };
            if (route == nameof(PublicIndexProvider)) return PublicIndexProvider.CanSearch(site);
            if (route == nameof(PublishedMacCmsProvider)) return PublishedMacCmsProvider.CanSearch(site);
            return route is not (nameof(RenderedFeedProvider) or nameof(GuaziScheduleProvider) or nameof(SportsRoomProvider) or nameof(KanqiuVodProvider)
                or nameof(DjMusicProvider) or nameof(ShortDramaCatalogProvider) or "InfoOnly" or "Unadaptable" or "AmnsPending" or nameof(XifanCatalogProvider) or nameof(MusicChartCatalogProvider));
        }
        catch (SiteUnavailableException) { return false; }
    }

    // Evaluate a confirmed boundary only after every C#/JS/Py/executable-pack route above has
    // had a chance to match, so a working adapter is never downgraded to a notice page.
    private bool TryGetConfirmedUnadaptable(SourceSite site, out SiteUnavailableException unavailable)
    {
        if (string.IsNullOrWhiteSpace(site.Api))
        {
            unavailable = new SiteUnavailableException("请更新仓库，或让仓库作者补充站点接口。", "missing-site-api");
            return true;
        }
        if (_repoPack is not null && _repoPack.IsConfirmedUnadaptable(site, out unavailable)) return true;
        unavailable = null!;
        if (IsFishGuardSite(site))
        {
            unavailable = new SiteUnavailableException(
                "请更新仓库或适配包，或选择同仓内提供公开接口的站点。",
                "encrypted-native-ext");
            return true;
        }
        if (site.Type == 3 && site.EffectiveJar.Length > 0 && !SpiderCatalog.IsBuiltIn(site.Api, site.Ext))
        {
            var armor = InspectLocalArmoredJar(site.EffectiveJar);
            if (armor == JarArmorKind.ArmSoProtected)
            {
                unavailable = new SiteUnavailableException(
                    $"{site.Name} 所在仓库包含 Android ARM 加固组件。当前没有匹配的 Windows 规则，请更新适配包或切换站点。",
                    "arm-so-protected");
                return true;
            }
            if (armor == JarArmorKind.RemoteDexLoader)
            {
                unavailable = new SiteUnavailableException(
                    $"{site.Name} 所在仓库的外部适配包仅包含远端动态加载壳（DexClassLoader），无本地可执行协议且当前站点无 C# 映射，桌面端安全策略不允许加载。",
                    "remote-dex-loader");
                return true;
            }
        }
        return false;
    }

    private static JarArmorKind InspectLocalArmoredJar(string effectiveJar)
    {
        var raw = effectiveJar.Split(';', 2)[0].Trim();
        if (!raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            return JarArmorKind.None;
        var path = uri.LocalPath;
        if (!File.Exists(path)) return JarArmorKind.None;
        try
        {
            var info = new FileInfo(path);
            if (JarArmorCache.TryGetValue(path, out var cached) &&
                cached.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks && cached.Length == info.Length)
                return cached.Kind;
            var kind = ClassifyJarArchive(path);
            if (JarArmorCache.Count > 128) JarArmorCache.Clear();
            JarArmorCache[path] = (info.LastWriteTimeUtc.Ticks, info.Length, kind);
            return kind;
        }
        catch (Exception) { return JarArmorKind.None; }
    }

    private static JarArmorKind ClassifyJarArchive(string path)
    {
        using var file = File.OpenRead(path);
        var probeLen = (int)Math.Min(file.Length, 64 * 1024);
        var head = new byte[probeLen];
        file.ReadExactly(head);
        var zipOffset = -1;
        for (var i = 0; i <= probeLen - 4; i++)
        {
            if (head[i] == (byte)'P' && head[i + 1] == (byte)'K' && head[i + 2] == 3 && head[i + 3] == 4)
            {
                zipOffset = i;
                break;
            }
        }
        if (zipOffset < 0) return JarArmorKind.None;
        Stream archiveStream = file;
        MemoryStream? sliced = null;
        try
        {
            if (zipOffset > 0)
            {
                if (file.Length - zipOffset > 32 * 1024 * 1024) return JarArmorKind.None;
                file.Position = zipOffset;
                sliced = new MemoryStream((int)(file.Length - zipOffset));
                file.CopyTo(sliced);
                sliced.Position = 0;
                archiveStream = sliced;
            }
            else file.Position = 0;
            using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.Equals("assets/hban.fuck", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("assets/wexshinidie.guard", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("assets/ftyshinidie.guard", StringComparison.OrdinalIgnoreCase))
                    return JarArmorKind.ArmSoProtected;
                if (name.Equals("assets/woshinidie.bin", StringComparison.OrdinalIgnoreCase))
                    return JarArmorKind.RemoteDexLoader;
            }
            return JarArmorKind.None;
        }
        finally { sliced?.Dispose(); }
    }

    private static bool IsEncryptedFishGuardExtension(JsonElement ext)
    {
        if (ext.ValueKind != JsonValueKind.String) return false;
        var value = ext.GetString()?.Trim();
        // Only the observed binary envelope is a signal. Plain identifiers, malformed
        // Base64 and encoded JSON are insufficient evidence to exclude a searchable site.
        if (value is null || value.Length is < 88 or > 8192 || value.Length % 4 != 0 || value[0] != 'A') return false;
        Span<byte> decoded = stackalloc byte[value.Length / 4 * 3];
        return Convert.TryFromBase64String(value, decoded, out var written) && written >= 65 &&
            decoded[0] == 1 && (written - 1) % 16 == 0;
    }

    private bool TryResolveProvider(SourceSite site, out INativeVodProvider provider)
    {
        if (_packFallbacks.TryGetValue(site, out var cachedFallback) && cachedFallback.Expires > DateTimeOffset.UtcNow &&
            cachedFallback.Provider is { } previousFallback && previousFallback.CanHandle(site))
        {
            provider = ReferenceEquals(previousFallback, _java) && _repoPack?.CanHandle(site) == true && !_repoPack.IsInfoOnly(site)
                ? _repoPack : previousFallback;
            return true;
        }
        // Priority 1: Native C# & Universal Protocol Providers (except when a RepoPack explicitly overrides a dead endpoint)
        if (_native.TryGet(site, out var native))
        {
            if (AmnsAlternative(site, native) is { } alternative)
            {
                provider = alternative;
                return true;
            }
            if (native is UniversalProtocolVodProvider && _repoPack is not null && _repoPack.CanOverrideUniversal(site))
            {
                provider = _repoPack;
                return true;
            }
            provider = native;
            return true;
        }
        // Priority 2: Script runners are handled directly in dispatch methods before autoHtml/repoPack
        if ((_js is not null && JsSpiderClient.Supports(site)) || (_py is not null && PySpiderClient.Supports(site)))
        {
            provider = null!;
            return false;
        }
        // Priority 3: RepoPack explicit override for non-standard DOM sites
        if (_repoPack is not null && _repoPack.CanOverrideUniversal(site) && !_repoPack.IsInfoOnly(site))
        {
            provider = _repoPack;
            return true;
        }
        // Priority 4: Universal Auto-HTML / MacCMS adapter (works across all repos without any pack)
        if (_autoHtml is not null && _autoHtml.CanHandle(site))
        {
            provider = _autoHtml;
            return true;
        }
        // Priority 5: RepoPack executable dedicated adaptation rules (must run before armored-JAR boundaries)
        if (_repoPack is not null && _repoPack.CanHandle(site) && !_repoPack.IsInfoOnly(site))
        {
            provider = _repoPack;
            return true;
        }
        // Priority 5.5: confirmed missing API / explicit pack boundary / encrypted ARM .so ext / armored local JAR.
        if (TryGetConfirmedUnadaptable(site, out var unavailable)) throw unavailable;
        // Priority 6: RepoPack regular info-only notice (does not shadow a real non-armored external JAR)
        if (_repoPack is not null && _repoPack.CanHandle(site) &&
            !(_repoPack.IsInfoOnly(site) && site.Type == 3 && site.EffectiveJar.Length > 0))
        {
            provider = _repoPack;
            return true;
        }
        if (site.Type is 0 or 1 or 4 && !CmsClient.HasEndpoint(site))
            throw new SiteUnavailableException("请检查仓库中的站点地址，或更新对应适配包。", "invalid-cms-api");
        if (!site.IsSupported || site.Type == 3 && !SpiderCatalog.IsAvailable(site.Api, site.Ext, site.EffectiveJar, includePacks: false))
            throw new SiteUnavailableException("此站点尚无可用的桌面适配。请更新仓库与对应适配包，或切换其他站点。");
        provider = null!;
        return false;
    }

    private async Task<T> DispatchAsync<T>(SourceSite site, INativeVodProvider provider,
        Func<INativeVodProvider, Task<T>> operation, CancellationToken token)
    {
        var generation = _cacheGenerations.GetOrCreateValue(site);
        var startedGeneration = Volatile.Read(ref generation.Value);
        try { return await operation(provider).ConfigureAwait(false); }
        catch (SiteAdapterMismatchException) when (!token.IsCancellationRequested &&
            (ReferenceEquals(provider, _autoHtml) || provider is UniversalProtocolVodProvider or AndroidAppVodProvider) &&
            (_repoPack?.CanHandle(site) == true || site.Type == 3 && site.EffectiveJar.Length > 0))
        {
            var fallback = _repoPack is not null && _repoPack.CanHandle(site) &&
                !(_repoPack.IsInfoOnly(site) && site.Type == 3 && site.EffectiveJar.Length > 0) ? (INativeVodProvider)_repoPack : _java;
            var result = await operation(fallback).ConfigureAwait(false);
            if (startedGeneration == Volatile.Read(ref generation.Value))
                _packFallbacks.AddOrUpdate(site, new ProviderFallback(fallback, DateTimeOffset.UtcNow.AddMinutes(2)));
            return result;
        }
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        if (UsePhone(site))
            return await Phone!.ReadAsync(site, "home", "", 1, null, cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadCatalogAsync(site, "home", token => TryResolveProvider(site, out var native)
            ? DispatchAsync(site, native, p => p.GetHomeAsync(site, token), token)
            : _js is not null && JsSpiderClient.Supports(site) ? _js.GetHomeAsync(site, token)
            : _py is not null && PySpiderClient.Supports(site) ? _py.GetHomeAsync(site, token)
            : site.Type == 3 ? _spider.GetHomeAsync(site, token)
            : _cms.GetHomeAsync(site, token), cancellationToken).ConfigureAwait(false);
        }
        catch (SiteUnavailableException ex) when (LinkIdentity.Eligible(ex) && !cancellationToken.IsCancellationRequested)
        {
            _runtimeLimits.AddOrUpdate(site, ex);
            if (!UsePhone(site)) throw;
            return await Phone!.ReadAsync(site, "home", "", 1, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, categoryId, page, null, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page,
        IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken)
    {
        if (UsePhone(site)) return Phone!.ReadAsync(site, "category", categoryId, page, filters, cancellationToken);
        Task<CmsResponse> ReadAsync(CancellationToken token) => TryResolveProvider(site, out var native)
            ? DispatchAsync(site, native, p => p is ICategoryFilterVodProvider filtered
                ? filtered.GetCategoryAsync(site, categoryId, page, filters, token)
                : p.GetCategoryAsync(site, categoryId, page, token), token)
            : _js is not null && JsSpiderClient.Supports(site) ? _js.GetCategoryAsync(site, categoryId, page, filters, token)
            : _py is not null && PySpiderClient.Supports(site) ? _py.GetCategoryAsync(site, categoryId, page, filters, token)
            : site.Type == 3 ? _spider.GetCategoryAsync(site, categoryId, page, filters, token)
            : _cms.GetCategoryAsync(site, categoryId, page, token);
        if (page is < 1 or > 3) return ReadAsync(cancellationToken);
        var key = JsonSerializer.Serialize(new { categoryId, page, Filters = filters?.OrderBy(pair => pair.Key, StringComparer.Ordinal) });
        return ReadCatalogAsync(site, key, ReadAsync, cancellationToken);
    }

    private static CmsResponse CloneResponse(CmsResponse response) => new()
    {
        Categories = response.Categories.Select(category => new VodCategory { Id = category.Id, Name = category.Name }).ToList(),
        List = response.List.Select(item => item.Copy()).ToList(),
        HomeCategoryName = response.HomeCategoryName,
        HomeCategoryId = response.HomeCategoryId,
        Page = response.Page,
        PageCount = response.PageCount,
        Total = response.Total,
        Limit = response.Limit,
        Filters = response.Filters.ValueKind == JsonValueKind.Undefined ? default : response.Filters.Clone()
    };

    private async Task<CmsResponse> ReadCatalogAsync(SourceSite site, string key, Func<CancellationToken, Task<CmsResponse>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (site.Tool != SourceTool.None || NativeVodProviderRouter.DynamicCatalog(site)) return await read(token).ConfigureAwait(false);
        var entries = _catalogs.GetOrCreateValue(site);
        var now = DateTimeOffset.UtcNow;
        if (entries.TryGetValue(key, out var cached) && cached.Expires > now) return CloneResponse(cached.Result);
        var pendingReads = _catalogReads.GetOrCreateValue(site);
        var result = await SharedRequests.ReadAsync(pendingReads, key, () => ReadSharedAsync(site, read), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.List.Count is > 0 and <= 240 && !SpiderVodClient.IsLoadingPlaceholderOnly(result))
        {
            if (entries.Count >= 24)
                foreach (var item in entries.OrderBy(entry => entry.Value.Expires).Take(6)) entries.TryRemove(item.Key, out _);
            entries[key] = (DateTimeOffset.UtcNow.AddSeconds(60), CloneResponse(result));
        }
        return CloneResponse(result);
    }

    internal bool CanFilterCategory(SourceSite site)
    {
        if (UsePhone(site)) return site.Filterable != 0;
        try
        {
            return TryResolveProvider(site, out var native)
                ? native is ICategoryFilterVodProvider : site.Type == 3;
        }
        catch (SiteUnavailableException) { return false; }
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page = 1, CancellationToken cancellationToken = default) =>
        ReadSearchAsync(site, keyword, page, token => TryResolveProvider(site, out var native)
            ? DispatchAsync(site, native, p => p.SearchAsync(site, keyword, page, token), token)
            : _js is not null && JsSpiderClient.Supports(site) ? _js.SearchAsync(site, keyword, page, token)
            : _py is not null && PySpiderClient.Supports(site) ? _py.SearchAsync(site, keyword, page, token)
            : site.Type == 3 ? _spider.SearchAsync(site, keyword, page, token)
            : _cms.SearchAsync(site, keyword, page, token), cancellationToken);

    private static async Task<T> ReadSharedAsync<T>(SourceSite site, Func<CancellationToken, Task<T>> read)
    {
        var timeoutSeconds = site.Timeout > 0 ? Math.Clamp(site.Timeout, 8, 30) : 20;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        return await read(timeout.Token).ConfigureAwait(false);
    }

    private async Task<CmsResponse> ReadSearchAsync(SourceSite site, string keyword, int page, Func<CancellationToken, Task<CmsResponse>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Recheck on dequeue and before looking in the result cache. Site
        // settings and available rules can change while a search is queued.
        if (!CanSearch(site))
        {
            if (CatalogNotice(site) is { } notice) throw notice;
            return new CmsResponse { Page = page, PageCount = 0 };
        }
        if (UsePhone(site, search: true))
            return await Phone!.ReadAsync(site, "search", keyword, page, null, token).ConfigureAwait(false);
        if (DiyVodProvider.Supports(site) || PanSooVodProvider.Supports(site)) return await read(token).ConfigureAwait(false);
        var key = $"{page}|{keyword}";
        var entries = _searches.GetOrCreateValue(site);
        if (entries.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow) return CloneResponse(cached.Result);
        var pendingReads = _searchReads.GetOrCreateValue(site);
        var result = await SharedRequests.ReadAsync(pendingReads, key, () => ReadSharedAsync(site, read), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!CanSearch(site))
        {
            if (CatalogNotice(site) is { } notice) throw notice;
            return new CmsResponse { Page = page, PageCount = 0 };
        }
        if (result.List.Count > 0 && !SpiderVodClient.IsLoadingPlaceholderOnly(result))
        {
            if (entries.Count >= 32)
                foreach (var item in entries.OrderBy(entry => entry.Value.Expires).Take(8)) entries.TryRemove(item.Key, out _);
            entries[key] = (DateTimeOffset.UtcNow.AddSeconds(45), CloneResponse(result));
        }
        return CloneResponse(result);
    }

    public void InvalidateSiteCache(SourceSite? site)
    {
        if (site is null) return;
        Interlocked.Increment(ref _cacheGenerations.GetOrCreateValue(site).Value);
        // Detach in-flight work too: it may finish, but new authenticated reads cannot
        // join it or receive its old cache entries after verification/refresh.
        _catalogs.Remove(site);
        _searches.Remove(site);
        _details.Remove(site);
        _catalogReads.Remove(site);
        _searchReads.Remove(site);
        _detailReads.Remove(site);
        _packFallbacks.Remove(site);
        _runtimeLimits.Remove(site);
        _spider.InvalidateSiteCache(site);
    }

    internal int CatalogRevision(SourceSite site) => Volatile.Read(ref _cacheGenerations.GetOrCreateValue(site).Value);

    // Reuse a complete, delimited CMS episode list only from this site revision.
    // Linked search entries belong to one authenticated connection, never to a saved bookmark.
    internal bool HasSearchPlayback(SourceSite site, VodItem item, int revision) =>
        item.SiteKey == site.Key && revision == CatalogRevision(site) &&
        (item.FromLinkedDevice
            ? Phone?.CurrentSearch(site,item) == true && UsePhone(site,search: true)
            : site.Type is 0 or 1 && !UsePhone(site) && !NativeVodProviderRouter.DynamicCatalog(site)) &&
        !string.IsNullOrWhiteSpace(item.PlayFrom) && !string.IsNullOrWhiteSpace(item.PlayUrl) &&
        item.PlayUrl.Contains('#') && item.PlayUrl.Contains('$') &&
        !item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase);

    public void SeedDetailCache(SourceSite site, VodItem detail)
    {
        if (site is null || UsePhone(site) || string.IsNullOrWhiteSpace(detail.Id) || string.IsNullOrWhiteSpace(detail.PlayUrl) ||
            NativeVodProviderRouter.DynamicCatalog(site)) return;
        var entries = _details.GetOrCreateValue(site);
        if (entries.Count >= 64)
            foreach (var item in entries.OrderBy(entry => entry.Value.Expires).Take(16)) entries.TryRemove(item.Key, out _);
        entries[detail.Id] = (DateTimeOffset.UtcNow + DetailCacheLifetime, detail.Copy());
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (UsePhone(site))
            return (await Phone!.ReadAsync(site, "detail", id, 1, null, cancellationToken).ConfigureAwait(false)).List.Single();
        var generation = _cacheGenerations.GetOrCreateValue(site);
        var startedGeneration = Volatile.Read(ref generation.Value);
        var entries = _details.GetOrCreateValue(site);
        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrEmpty(id) && entries.TryGetValue(id, out var cached) && cached.Expires > now)
            return cached.Result.Copy();

        Task<VodItem> FetchAsync(CancellationToken token) => TryResolveProvider(site, out var native)
            ? DispatchAsync(site, native, p => p.GetDetailAsync(site, id, token), token)
            : _js is not null && JsSpiderClient.Supports(site) ? _js.GetDetailAsync(site, id, token)
            : _py is not null && PySpiderClient.Supports(site) ? _py.GetDetailAsync(site, id, token)
            : site.Type == 3 ? _spider.GetDetailAsync(site, id, token)
            : _cms.GetDetailAsync(site, id, token);

        var pending = _detailReads.GetOrCreateValue(site);
        var raw = string.IsNullOrEmpty(id)
            ? await FetchAsync(cancellationToken).ConfigureAwait(false)
            : await SharedRequests.ReadAsync(pending, id, () => ReadSharedAsync(site, FetchAsync), cancellationToken).ConfigureAwait(false);
        var detail = CompleteDetail(site, id, raw, null);
        cancellationToken.ThrowIfCancellationRequested();
        // Reuse only fresh cards already read from this exact source instance. No extra
        // network requests or long-lived metadata cache are needed to complete a partial response.
        now = DateTimeOffset.UtcNow;
        foreach (var cache in new[] { _searches, _catalogs })
        {
            if (!cache.TryGetValue(site, out var listEntries)) continue;
            foreach (var entry in listEntries.Values.Where(entry => entry.Expires > now).OrderByDescending(entry => entry.Expires))
                foreach (var card in entry.Result.List.Where(card => string.Equals(card.Id, id, StringComparison.Ordinal)))
                    detail = CompleteDetail(site, id, detail, card);
        }
        if (!string.IsNullOrEmpty(id) && !string.IsNullOrWhiteSpace(detail.PlayUrl) &&
            startedGeneration == Volatile.Read(ref generation.Value))
            SeedDetailCache(site, detail);
        return detail;
    }

    internal static VodItem CompleteDetail(SourceSite site, string id, VodItem response, VodItem? card)
    {
        var detail = response.Copy();
        if (string.IsNullOrWhiteSpace(detail.Id)) detail.Id = id;
        if (string.IsNullOrWhiteSpace(detail.SiteKey)) detail.SiteKey = site.Key;
        if (detail.SiteKey == site.Key && string.IsNullOrWhiteSpace(detail.SiteName)) detail.SiteName = site.Name;
        if (string.IsNullOrWhiteSpace(id) || card is null || detail.Id != id || card.Id != id || detail.SiteKey != site.Key || card.SiteKey != site.Key) return detail;
        if (string.IsNullOrWhiteSpace(detail.Name)) detail.Name = card.Name;
        if (string.IsNullOrWhiteSpace(detail.Picture)) detail.Picture = card.Picture;
        if (string.IsNullOrWhiteSpace(detail.Remarks)) detail.Remarks = card.Remarks;
        if (string.IsNullOrWhiteSpace(detail.Year)) detail.Year = card.Year;
        if (string.IsNullOrWhiteSpace(detail.Area)) detail.Area = card.Area;
        if (string.IsNullOrWhiteSpace(detail.SiteRating)) detail.SiteRating = card.SiteRating;
        if (string.IsNullOrWhiteSpace(detail.TypeId)) detail.TypeId = card.TypeId;
        if (string.IsNullOrWhiteSpace(detail.TypeName)) detail.TypeName = card.TypeName;
        return detail;
    }

    // Playback deliberately has its own route. A catalog's Java fallback must not leak into it.
    private bool TryResolvePlaybackProvider(SourceSite site, out INativePlaybackProvider provider)
    {
        var hasPack = _repoPack?.CanResolvePlayNatively(site) == true;
        if (_native.TryGet(site, out var native) && native is INativePlaybackProvider playback)
        {
            if (AmnsAlternative(site, native) is { } alternative)
            {
                provider = alternative;
                return true;
            }
            provider = native is UniversalProtocolVodProvider && hasPack && _repoPack!.CanOverrideUniversal(site) ? _repoPack! : playback;
            return true;
        }
        if (hasPack && _repoPack!.CanOverrideUniversal(site)) { provider = _repoPack; return true; }
        if (_autoHtml?.CanHandle(site) == true) { provider = _autoHtml; return true; }
        if (hasPack) { provider = _repoPack!; return true; }
        provider = null!;
        return false;
    }

    internal static SpiderPlayResult NativeDirectPlay(SourceSite site, string id)
    {
        if (AndroidHostMedia.TryGetHlsTarget(id, out var target))
            return new SpiderPlayResult(target.AbsoluteUri, MediaRequestHeaders.ForTarget(site.GetHeaders(), new Uri(id), target),
                0, 0, ReplaceHeaders: true) { UseHttpProxy = true };
        if (Uri.TryCreate(id, UriKind.Absolute, out var uri) && MediaRequestHeaders.IsHttpAddress(uri) &&
            !uri.IsLoopback && PlayUrlResolver.IsDirectMediaUrl(id))
            return new SpiderPlayResult(uri.AbsoluteUri, site.GetHeaders(), 0, 0);
        throw new SiteUnavailableException("该站点尚无可用的 C# 播放映射，请更新仓库或适配包，或更换线路。", "csharp-playback-unavailable");
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, string? cloudProvider = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (UsePhone(site))
            return await LinkEpisode.ResolveCurrentAsync(Phone?.CurrentSession, site, flag, id, LinkedHttp?.Invoke(), cancellationToken).ConfigureAwait(false);
        if (!TryResolvePlaybackProvider(site, out var native)) return NativeDirectPlay(site, id);
        try { return await native.ResolvePlayAsync(site, flag, id, cancellationToken).ConfigureAwait(false); }
        catch (SiteAdapterMismatchException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!ReferenceEquals(native, _repoPack) && _repoPack?.CanResolvePlayNatively(site) == true)
                return await _repoPack.ResolvePlayAsync(site, flag, id, cancellationToken).ConfigureAwait(false);
            return NativeDirectPlay(site, id);
        }
    }

    internal Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, QualityOption quality,
        string? cloudProvider, bool forDownload, bool? hdrOutput, bool colorRestoration, CancellationToken cancellationToken) =>
        TryResolvePlaybackProvider(site, out var native) ? native switch
        {
            BilibiliVodProvider bilibili => bilibili.ResolvePlayAsync(site, flag, id, quality, forDownload, hdrOutput, colorRestoration, cancellationToken),
            IQualityVodProvider selectable => selectable.ResolvePlayAsync(site, flag, id, quality, forDownload, cancellationToken),
            _ => ResolvePlayAsync(site, flag, id, cloudProvider, cancellationToken)
        } : ResolvePlayAsync(site, flag, id, cloudProvider, cancellationToken);

    private sealed class JavaProvider(SpiderVodClient spider) : INativeVodProvider, ICategoryFilterVodProvider
    {
        public bool CanHandle(SourceSite site) => site.Type == 3;
        public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) => spider.GetHomeAsync(site, cancellationToken);
        public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) => spider.GetCategoryAsync(site, categoryId, page, null, cancellationToken);
        public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken) => spider.GetCategoryAsync(site, categoryId, page, filters, cancellationToken);
        public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) => spider.SearchAsync(site, keyword, page, cancellationToken);
        public Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) => spider.GetDetailAsync(site, id, cancellationToken);
    }
}
