using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using TV.Services.AI;
using TV.Services.Cloud;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Imaging;
using TV.Services.Live;
using TV.Services.Library;
using TV.Services.Maintenance;
using TV.Services.Metadata;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;
using TV.Services.Updates;

namespace TV.Services;

public sealed class AppServices : IDisposable
{
    private readonly DispatcherQueue? _uiDispatcher;
    private Canvas? _snifferHost;

    private readonly Lazy<PlayerService> _player;
    private readonly Lazy<DnsResolverService> _dns;
    private readonly Lazy<SiteSessionStore> _siteSessions;
    private readonly Lazy<SourceHttpClient> _http;
    private readonly Lazy<SourceHttpClient> _linkedHttp;
    internal SourceHttpClient LinkedHttp => _linkedHttp.Value;
    private readonly Lazy<BilibiliAccountService> _bilibiliAccount;
    private readonly Lazy<BilibiliVodProvider> _bilibili;
    private readonly Lazy<DanmakuService> _danmaku;
    private readonly Lazy<DanDanPlayService> _danDanPlay;
    private readonly Lazy<AggregateDanmakuService> _aggregateDanmaku;
    private readonly Lazy<OnlineMediaService> _onlineMedia;
    private readonly Lazy<BailianSubtitleService> _bailianSubtitle;
    private readonly Lazy<RealtimeSubtitleService> _realtimeSubtitle;
    private readonly Lazy<SeekThumbnailService> _thumbnails;

    // Heavy or secondary subsystems deferred until first actual use to keep startup fast and RAM/thread count lean.
    private readonly Lazy<RepoPackService> _repoPacks;
    private readonly Lazy<SourceConfigService> _config;
    private readonly Lazy<CmsClient> _cms;
    private readonly Lazy<SpiderRuntime> _spiderRuntime;
    private readonly Lazy<CloudDriveService> _cloud;
    private readonly Lazy<CloudLoginCoordinator> _cloudLogin;
    private readonly Lazy<SniffService> _sniffer;
    private readonly Lazy<NativeVodProviderRouter> _nativeVod;
    private readonly Lazy<VodClientRouter> _vod;
    private readonly Lazy<LiveService> _live;
    private readonly Lazy<EpgService> _epg;
    private readonly Lazy<DoubanService> _douban;
    private readonly Lazy<LocalMediaArtwork> _localArtwork;
    private readonly Lazy<ImageCacheService> _images;
    private readonly Lazy<AppUpdateService> _updates;
    private readonly Lazy<PlayUrlResolver> _resolver;
    private readonly Lazy<PlaybackResolver> _playback;
    private readonly Lazy<SourceRecoveryService> _sourceRecovery;
    private readonly Lazy<VideoDownloadService> _downloads;
    private readonly Lazy<LocalMediaService> _localMedia;
    private readonly Lazy<MediaServerService> _mediaServers;
    private readonly Lazy<CleanupService> _cleanup;
    private readonly Lazy<Link.SiteLink> _siteLink;
    internal Link.SiteLink SiteLink => _siteLink.Value;

    private PlayerService CreatePlayer()
    {
#if WINUI_PLAYBACK_QA
        var player = WindowPlaybackAudio.CreatePlayer();
#else
        var player = new PlayerService();
#endif
        player.OnStoppingVod = address =>
        {
            if (_cloud.IsValueCreated) _cloud.Value.CancelVodReads(address);
        };
        player.OnVodSeek = (address, before, target, phase) => _cloud.IsValueCreated
            ? _cloud.Value.NotifyVodSeek(address, before, target, phase) : null;
        return player;
    }

    public AppServices(bool playerOnly = false)
    {
        PlayerOnly = playerOnly;
        _uiDispatcher = TryGetCurrentDispatcher();
        AppPaths.EnsureCreated();
        Database = new DatabaseService();
        KeepAwake = new PlaybackKeepAwakeService();

        _dns = new Lazy<DnsResolverService>(() => new DnsResolverService(Database));
        _siteSessions = new Lazy<SiteSessionStore>(() => new SiteSessionStore(Database));
        _http = new Lazy<SourceHttpClient>(() => new SourceHttpClient(_dns.Value, _siteSessions.Value));
        _linkedHttp = new(() => new SourceHttpClient(_dns.Value, null, useSystemDns: false, publicOnly: true));
        _thumbnails = new Lazy<SeekThumbnailService>(() => new SeekThumbnailService(_http.Value));
        _bilibiliAccount = new Lazy<BilibiliAccountService>(() => new BilibiliAccountService(Database, _dns.Value));
        _danmaku = new Lazy<DanmakuService>(() => new DanmakuService(_http.Value));
        _danDanPlay = new Lazy<DanDanPlayService>(() => new DanDanPlayService(_http.Value, Database));
        _aggregateDanmaku = new Lazy<AggregateDanmakuService>(() => new AggregateDanmakuService(_http.Value, Database));
        _bailianSubtitle = new Lazy<BailianSubtitleService>(() => new BailianSubtitleService(Database, _dns.Value));
        _realtimeSubtitle = new Lazy<RealtimeSubtitleService>(() => new RealtimeSubtitleService(_bailianSubtitle.Value));
        _player = new Lazy<PlayerService>(CreatePlayer);
        _playback = new Lazy<PlaybackResolver>(() => new PlaybackResolver(this));

        _repoPacks = new Lazy<RepoPackService>(() => new RepoPackService(_http.Value, _dns.Value, new SourceHttpClient(_dns.Value, null, useSystemDns: true)));
        _config = new Lazy<SourceConfigService>(() => new SourceConfigService(_http.Value, Database, (repoUrl, token) => _repoPacks.Value.InstallMigratedFantaitangPackAsync(repoUrl, token)));
        _siteLink = new Lazy<Link.SiteLink>(() => new Link.SiteLink(Database, () => _config.Value));
        _cms = new Lazy<CmsClient>(() => new CmsClient(_http.Value));
        _spiderRuntime = new Lazy<SpiderRuntime>(() => new SpiderRuntime(Database));
        _cloud = new Lazy<CloudDriveService>(() => new CloudDriveService(Database, _dns.Value));
        _cloudLogin = new Lazy<CloudLoginCoordinator>(() => new CloudLoginCoordinator(_cloud.Value, _uiDispatcher ?? DispatcherQueue.GetForCurrentThread()));
        _sniffer = new Lazy<SniffService>(() =>
        {
            var svc = new SniffService(_uiDispatcher ?? TryGetCurrentDispatcher());
            if (_snifferHost is { } host) svc.Attach(host);
            return svc;
        });

        _bilibili = playerOnly
            ? new Lazy<BilibiliVodProvider>(() => new BilibiliVodProvider(_http.Value, null, _bilibiliAccount.Value))
            : new Lazy<BilibiliVodProvider>(() => new BilibiliVodProvider(_http.Value, _cloud.Value, _bilibiliAccount.Value));

        _nativeVod = new Lazy<NativeVodProviderRouter>(() => NativeVodProviderRouter.CreateDefault(_http.Value, _cloud.Value, _bilibili.Value, _sniffer.Value, Database));
        _vod = new Lazy<VodClientRouter>(() =>
        {
            var jsSpider = new JsSpiderClient(_http.Value);
            var pySpider = new PySpiderClient(_http.Value, Database);
            var autoHtml = new UniversalAutoHtmlVodProvider(_http.Value, _cloud.Value);
            var repoPackVod = new RepoPackVodProvider(_repoPacks.Value, _nativeVod.Value, _bilibili.Value, jsSpider, _cms.Value, Http);
            return new VodClientRouter(_cms.Value, new SpiderVodClient(_spiderRuntime.Value, _http.Value), _nativeVod.Value, jsSpider, pySpider, autoHtml, repoPackVod)
            {
                ExternalCatalogsEnabled = () => string.Equals(Database.TryGetCachedSetting(ExternalSpiderPolicy.SettingKey),
                    "true", StringComparison.OrdinalIgnoreCase),
                Phone = playerOnly ? null : SiteLink,
                LinkedHttp = () => LinkedHttp
            };
        });
        _live = new Lazy<LiveService>(() => new LiveService(_http.Value));
        _epg = new Lazy<EpgService>(() => new EpgService(_http.Value));
        _douban = new Lazy<DoubanService>(() => new DoubanService(_http.Value, Database));
        _localArtwork = new Lazy<LocalMediaArtwork>(() => new LocalMediaArtwork(_douban.Value, _thumbnails));
        _images = new Lazy<ImageCacheService>(() => new ImageCacheService(_uiDispatcher, _dns.Value));
        _updates = new Lazy<AppUpdateService>(() => new AppUpdateService(_http.Value, _dns.Value, Database));
        _resolver = new Lazy<PlayUrlResolver>(() => new PlayUrlResolver(_http.Value));
        _sourceRecovery = new Lazy<SourceRecoveryService>(() => new SourceRecoveryService(this));
        _downloads = new Lazy<VideoDownloadService>(() => new VideoDownloadService(_dns.Value));
        _onlineMedia = new Lazy<OnlineMediaService>(() => new OnlineMediaService(_http.Value, _bilibili.Value));
        _localMedia = new Lazy<LocalMediaService>(() => new LocalMediaService(Database));
        _mediaServers = new Lazy<MediaServerService>(() => new MediaServerService(Database, _dns.Value, _cloud.Value));
        _cleanup = new Lazy<CleanupService>(() => new CleanupService(Database)
        {
            ReadVideoMemoryCache = ReadLiveVideoMemoryCache,
            ClearVideoMemoryCache = ClearLiveVideoMemoryCache,
            ClearDanmakuMemoryCache = ClearLiveDanmakuMemoryCache
        });
    }

    private void ClearLiveDanmakuMemoryCache()
    {
        if (_danDanPlay.IsValueCreated) _danDanPlay.Value.ClearCache();
        if (_onlineMedia.IsValueCreated) _onlineMedia.Value.ClearCache();
        if (_aggregateDanmaku.IsValueCreated) _aggregateDanmaku.Value.ResetHealth();
    }

    private (long Bytes, int Items, IReadOnlyList<(string Name, string Detail, long Bytes)> Entries) ReadLiveVideoMemoryCache()
    {
        var entries = new List<(string Name, string Detail, long Bytes)>();
        long total = 0;
        if (_cloud.IsValueCreated)
        {
            var (bytes, _, cloudEntries) = _cloud.Value.GetVideoMemoryCacheStats();
            total += bytes;
            entries.AddRange(cloudEntries);
        }
        if (_thumbnails.IsValueCreated)
        {
            var (thumbBytes, thumbCount) = _thumbnails.Value.GetMemoryCacheStats();
            if (thumbBytes > 0)
            {
                total += thumbBytes;
                entries.Add(($"进度条预览缩略图缓存 ({thumbCount} 张)", "实时解码悬浮预览帧内存池", thumbBytes));
            }
        }
        return (total, entries.Count, entries);
    }

    private (long FreedBytes, int ClearedItems) ClearLiveVideoMemoryCache()
    {
        long freed = 0;
        var cleared = 0;
        if (_cloud.IsValueCreated)
        {
            var (bytes, items) = _cloud.Value.ClearVideoMemoryCaches();
            freed += bytes;
            cleared += items;
        }
        if (_thumbnails.IsValueCreated)
        {
            var (thumbBytes, thumbCount) = _thumbnails.Value.ClearCache();
            freed += thumbBytes;
            cleared += thumbCount;
        }
        return (freed, cleared);
    }

    public bool PlayerOnly { get; }
    public SourceHttpClient Http => _http.Value;
    public SiteSessionStore SiteSessions => _siteSessions.Value;
    public DatabaseService Database { get; }
    public DnsResolverService Dns => _dns.Value;
    public SourceConfigService Config => _config.Value;
    public CmsClient Cms => _cms.Value;
    public VodClientRouter Vod => _vod.Value;
    public SpiderRuntime SpiderRuntime => _spiderRuntime.Value;
    public CloudDriveService Cloud => _cloud.Value;
    public BilibiliAccountService BilibiliAccount => _bilibiliAccount.Value;
    public CloudLoginCoordinator CloudLogin => _cloudLogin.Value;
    public NativeVodProviderRouter NativeVod => _nativeVod.Value;
    public RepoPackService RepoPacks => _repoPacks.Value;
    public LiveService Live => _live.Value;
    public EpgService Epg => _epg.Value;
    public DoubanService Douban => _douban.Value;
    public ImageCacheService Images => _images.Value;
    public AppUpdateService Updates => _updates.Value;
    public PlayUrlResolver Resolver => _resolver.Value;
    public SniffService Sniffer => _sniffer.Value;
    public PlaybackResolver Playback => _playback.Value;
    public SourceRecoveryService SourceRecovery => _sourceRecovery.Value;
    public VideoDownloadService Downloads => _downloads.Value;
    public DanmakuService Danmaku => _danmaku.Value;
    public DanDanPlayService DanDanPlay => _danDanPlay.Value;
    public AggregateDanmakuService AggregateDanmaku => _aggregateDanmaku.Value;
    public BailianSubtitleService BailianSubtitle => _bailianSubtitle.Value;
    public RealtimeSubtitleService RealtimeSubtitle => _realtimeSubtitle.Value;
    internal bool HasRealtimeSubtitle => _realtimeSubtitle.IsValueCreated;
    public BilibiliVodProvider Bilibili => _bilibili.Value;
    public OnlineMediaService OnlineMedia => _onlineMedia.Value;
    public LocalMediaService LocalMedia => _localMedia.Value;
    public MediaServerService MediaServers => _mediaServers.Value;
    internal LocalMediaArtwork LocalArtwork => _localArtwork.Value;
    public CleanupService Cleanup => _cleanup.Value;
    public PlayerService Player => _player.Value;
    internal SeekThumbnailService Thumbnails => _thumbnails.Value;
    public PlaybackKeepAwakeService KeepAwake { get; }

    internal bool HasCloud => _cloud.IsValueCreated;
    internal bool HasImages => _images.IsValueCreated;
    internal bool HasPlayer => _player.IsValueCreated;
    internal bool HasConfig => _config.IsValueCreated;
    internal bool HasRepoPacks => _repoPacks.IsValueCreated;

    public Task StopPlayerAsync() => _player.IsValueCreated ? _player.Value.StopAsync() : Task.CompletedTask;

    public void AttachSnifferHost(Canvas host)
    {
        _snifferHost = host;
        if (_sniffer.IsValueCreated) _sniffer.Value.Attach(host);
    }

    public void DetachSnifferHost()
    {
        _snifferHost = null;
        if (_sniffer.IsValueCreated) _sniffer.Value.Detach();
    }

    public void TrimIdleMemory(int keepDecodedImages = 32)
    {
        if (_images.IsValueCreated) _images.Value.TrimMemory(keepDecodedImages);
    }

    /// <summary>Service being disposed right now; lets the shutdown watchdog name the one that hangs.</summary>
    private static volatile string? _disposalStep;
    private int _disposed;
    internal static string? DisposalStep { get => _disposalStep; private set => _disposalStep = value; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DisposeStep("KeepAwake", KeepAwake.Dispose);
        if (_siteLink.IsValueCreated) DisposeStep("站点联动", SiteLink.Dispose);
        if (_realtimeSubtitle.IsValueCreated) DisposeStep("realtimeSubtitle", _realtimeSubtitle.Value.Dispose);
        if (_bailianSubtitle.IsValueCreated) DisposeStep("bailianSubtitle", _bailianSubtitle.Value.Dispose);
        if (_player.IsValueCreated) DisposeStep("player", _player.Value.Dispose);
        if (_thumbnails.IsValueCreated) DisposeStep("thumbnails", _thumbnails.Value.Dispose);
        if (_aggregateDanmaku.IsValueCreated) DisposeStep("aggregateDanmaku", () => (_aggregateDanmaku.Value as IDisposable)?.Dispose());
        if (_images.IsValueCreated) DisposeStep("images", _images.Value.Dispose);
        if (_updates.IsValueCreated) DisposeStep("updates", _updates.Value.Dispose);
        if (_downloads.IsValueCreated) DisposeStep("downloads", _downloads.Value.Dispose);
        if (_localMedia.IsValueCreated) DisposeStep("localMedia", _localMedia.Value.Dispose);
        if (_mediaServers.IsValueCreated) DisposeStep("mediaServers", _mediaServers.Value.Dispose);
        if (_cloudLogin.IsValueCreated) DisposeStep("cloudLogin", _cloudLogin.Value.Dispose);
        if (_cloud.IsValueCreated) DisposeStep("cloud", _cloud.Value.Dispose);
        if (_config.IsValueCreated) DisposeStep("config", _config.Value.Dispose);
        if (_repoPacks.IsValueCreated) DisposeStep("repoPacks", _repoPacks.Value.Dispose);
        if (_nativeVod.IsValueCreated) DisposeStep("nativeVod", _nativeVod.Value.Dispose);
        if (_vod.IsValueCreated) DisposeStep("vod", _vod.Value.Dispose);
        if (_spiderRuntime.IsValueCreated) DisposeStep("spiderRuntime", _spiderRuntime.Value.Dispose);
        if (_epg.IsValueCreated) DisposeStep("epg", _epg.Value.Dispose);
        if (_douban.IsValueCreated) DisposeStep("douban", _douban.Value.Dispose);
        if (_sniffer.IsValueCreated) DisposeStep("sniffer", _sniffer.Value.Dispose);
        if (_bilibiliAccount.IsValueCreated) DisposeStep("bilibiliAccount", _bilibiliAccount.Value.Dispose);
        if (_linkedHttp.IsValueCreated) DisposeStep("linked-http", _linkedHttp.Value.Dispose);
        if (_http.IsValueCreated) DisposeStep("http", _http.Value.Dispose);
        if (_dns.IsValueCreated) DisposeStep("dns", _dns.Value.Dispose);
        DisposeStep("Database", Database.Dispose);
        DisposalStep = null;
    }

    // One failing or slow service must neither hide the culprit nor keep the remaining ones alive.
    private static void DisposeStep(string name, Action dispose)
    {
        DisposalStep = name;
        var started = Stopwatch.GetTimestamp();
        try { dispose(); }
        catch (Exception ex) { Diagnostics.Log($"释放 {name} 失败: {ex.GetType().Name} {ex.Message}"); }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed >= TimeSpan.FromMilliseconds(500)) Diagnostics.Log($"释放 {name} 耗时 {elapsed.TotalMilliseconds:0}ms");
        }
    }

    private static DispatcherQueue? TryGetCurrentDispatcher()
    {
        try { return DispatcherQueue.GetForCurrentThread(); }
        catch { return null; }
    }
}
