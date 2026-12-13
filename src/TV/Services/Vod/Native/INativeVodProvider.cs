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
            new WoggNativeProvider(http, cloud),
            new HtmlVodProvider(http),
            bilibili,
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
            new XbpqVodProvider(http, cloud),
            new AndroidAppVodProvider(http),
            new UniversalProtocolVodProvider(http, cloud)
        ]);

    public static bool IsSearchOnly(SourceSite site) =>
        PanSouVodProvider.Supports(site) || PanTaVodProvider.Supports(site) || PanSearchVodProvider.Supports(site);
    public bool TryGet(SourceSite site, out INativeVodProvider provider)
    {
        provider = _providers.FirstOrDefault(item => item.CanHandle(site))!;
        return provider is not null;
    }
}
