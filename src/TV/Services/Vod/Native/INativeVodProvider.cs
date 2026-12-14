using TV.Models;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

public interface INativeVodProvider
{
    bool CanHandle(SourceSite site);
    Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default);
    Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default);
    Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default);
    Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default);
}

public interface INativePlaybackProvider : INativeVodProvider
{
    Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token);
}

public interface ICategoryFilterVodProvider : INativeVodProvider
{
    Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken);
}

public interface IQualityVodProvider : INativePlaybackProvider
{
    Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, QualityOption quality, bool forDownload, CancellationToken token);
}

public sealed class NativeVodProviderRouter : IDisposable
{
    private readonly IReadOnlyList<INativeVodProvider> _providers;
    public NativeVodProviderRouter(IEnumerable<INativeVodProvider> providers) => _providers = providers.ToArray();

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            if (provider is IDisposable disposable)
            {
                try { disposable.Dispose(); }
                catch (Exception ex) { Diagnostics.Log($"释放原生片源提供器 {provider.GetType().Name} 失败: {ex.GetType().Name}"); }
            }
        }
    }

    public static NativeVodProviderRouter CreateDefault(
        Http.SourceHttpClient http,
        Cloud.CloudDriveService cloud,
        BilibiliVodProvider bilibili,
        Playback.SniffService? browser = null) =>
        new([
            new ZhinanVodProvider(http, cloud),
            new WoggNativeProvider(http, cloud),
            new HtmlVodProvider(http),
            new DubokuVodProvider(http),
            bilibili,
            new BilibiliLiveVodProvider(http),
            new QingtingRadioProvider(http),
            new NetEaseMusicProvider(http),
            new MusicChartCatalogProvider(http),
            new TangDouVodProvider(http),
            new WweHighlightsProvider(http),
            new LiveDirectoryVodProvider(http),
            new AcFunVodProvider(http),
            new FirstAidVodProvider(http),
            new XifanCatalogProvider(http),
            new AkiAnimeVodProvider(http),
            new LocalCmsCatalogProvider(),
            new ChangZhangVodProvider(http, browser is null ? null : browser.ReadPageHtmlAsync),
            new DoubanVodProvider(http),
            new YgpVodProvider(http),
            new Xb6vVodProvider(http),
            new LibvioVodProvider(http),
            new JpysVodProvider(http),
            new GuaziVodProvider(http),
            new GimyVodProvider(http),
            new HanjuVodProvider(http),
            new ReboVodProvider(http, cloud),
            new SeedhubVodProvider(http, cloud),
            new ShortDramaVodProvider(http),
            new PanSouVodProvider(http, cloud),
            new PanTaVodProvider(http, cloud),
            new PanSearchVodProvider(http, cloud),
            new KanqiuVodProvider(http),
            new PushVodProvider(cloud),
            new MyDriveVodProvider(cloud),
            new HttpSpiderProvider(http),
            new AmnsVodProvider(http),
            new JianpianVodProvider(http),
            new TuXiaoBeiVodProvider(http),
            new App99VodProvider(http),
            new XbpqVodProvider(http, cloud),
            new AndroidAppVodProvider(http),
            new UniversalProtocolVodProvider(http, cloud)
        ]);

    public static bool IsLiveRoom(SourceSite? site) =>
        site is not null && (BilibiliLiveVodProvider.Supports(site) || LiveDirectoryVodProvider.Supports(site) ||
            QingtingRadioProvider.Supports(site) || AmnsVodProvider.IsFeiqLive(site));

    // A personal library title, radio show, first-aid lesson or creator video
    // is not a movie lookup. An explicit cross-site search remains available.
    internal static bool AllowsAutomaticTitleSearch(string key, SourceSite? site) =>
        key is not ("local" or BilibiliVodProvider.LibraryKey) &&
        (site is null || site.Key != BilibiliVodProvider.LibraryKey && !IsLiveRoom(site) &&
            !FirstAidVodProvider.Supports(site) && !TangDouVodProvider.Supports(site) && !WweHighlightsProvider.Supports(site) &&
            !MusicChartCatalogProvider.Supports(site) && !NetEaseMusicProvider.Supports(site) && !AcFunVodProvider.Supports(site));

    internal static Uri? CatalogPage(SourceSite? site, VodItem? item)
    {
        if (site == null || item == null || site.Key != item.SiteKey || !string.IsNullOrEmpty(item.PlayUrl)) return null;
        // Build from a validated ID and a fixed official origin. Do not launch repository URLs.
        return MusicChartCatalogProvider.SongPage(site, item.Id) ?? XifanCatalogProvider.TitlePage(site, item.Id);
    }

    public static bool IsSearchOnly(SourceSite site) =>
        PanSouVodProvider.Supports(site) || PanTaVodProvider.Supports(site) || PanSearchVodProvider.Supports(site);
    public bool TryGet(SourceSite site, out INativeVodProvider provider)
    {
        provider = _providers.FirstOrDefault(item => item.CanHandle(site))!;
        return provider is not null;
    }
}
