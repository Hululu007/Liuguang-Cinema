using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Persistence;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

// The original DIY row carries no URL. Only the user's public CMS endpoint for
// this repository can supply content. No repository headers, parsers or cookies.
internal sealed class DiyVodProvider : INativePlaybackProvider, IDisposable
{
    private readonly SourceHttpClient _http;
    private readonly CmsClient _cms;
    private readonly DatabaseService? _database;

    internal DiyVodProvider(DatabaseService? database, SourceHttpClient? fixture = null)
    {
        _database = database;
        _http = fixture ?? new SourceHttpClient(null, null, useSystemDns: false, publicOnly: true);
        _cms = new CmsClient(_http) { PublicDirectory = true };
    }

    public void Dispose() => _http.Dispose();

    internal static bool Supports(SourceSite site) =>
        site is { Type: 3, Api: "csp_DiyVodGuard", Key: "DiyVod" } &&
        site.Name.Contains("Vod", StringComparison.OrdinalIgnoreCase) && site.Name.Contains("DIY", StringComparison.OrdinalIgnoreCase) &&
        site.Header.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        string.IsNullOrEmpty(site.PlayUrl) && string.IsNullOrEmpty(site.DesktopApi);

    public bool CanHandle(SourceSite site) => Supports(site);

    private static string Stamp(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 12));
    internal static string Setting(SourceSite site) => "vod.diy." + Stamp(site.RepositoryUrl);

    internal static string? Normalize(string? text) =>
        text is { Length: > 0 and <= 1024 } && !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '?' or '#') &&
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && Public(uri) && uri.AbsolutePath != "/" ? uri.AbsoluteUri : null;

    private static bool Public(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && !uri.IsLoopback &&
        SourceHttpClient.IsPublicHttpAddress(uri) && !DnsResolverService.IsLocalOrLanHost(uri.IdnHost.TrimEnd('.'));

    internal string? Endpoint(SourceSite site) => Supports(site) ? Normalize(_database?.TryGetCachedSetting(Setting(site))) : null;

    private SourceSite Source(SourceSite site) => new()
    {
        Key = site.Key, Name = site.Name, Type = 1,
        Api = Endpoint(site) ?? throw new SiteUnavailableException("请先设置自定义 CMS 接口。", "missing-cms")
    };

    private void CheckSource(SourceSite site, SourceSite source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Endpoint(site) != source.Api) throw new InvalidOperationException("接口已变更，请重新加载。");
    }

    private static string RawId(string value, string stamp)
    {
        if (value.StartsWith(stamp + ":", StringComparison.Ordinal) && PublicCatalog.NumericId(value[(stamp.Length + 1)..]))
            return value[(stamp.Length + 1)..];
        throw new InvalidDataException("条目已失效，请重新选择。");
    }

    private static void Scope(VodItem item, string stamp)
    {
        item.Id = stamp + ":" + item.Id;
        if (!Uri.TryCreate(item.Picture, UriKind.Absolute, out var picture) || !Public(picture)) item.Picture = "";
        item.Lyrics = null;
        item.PlayUrl = item.PlayFrom = "";
    }

    public Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default) =>
        ReadAsync(site, "", null, 1, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        ReadAsync(site, categoryId, null, page, cancellationToken);

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        ReadAsync(site, "", keyword, page, cancellationToken);

    private async Task<CmsResponse> ReadAsync(SourceSite site, string category, string? query, int page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (page is < 1 or > 10000 || query is not null && (string.IsNullOrWhiteSpace(query) || query.Length > 128))
            return new CmsResponse();
        var source = Source(site);
        var stamp = Stamp(source.Api);
        var result = query is not null ? await _cms.SearchAsync(source, query, page, token).ConfigureAwait(false)
            : category.Length == 0 && page == 1 ? await _cms.GetHomeAsync(source, token).ConfigureAwait(false)
            : await _cms.GetCategoryAsync(source, category.Length == 0 ? "" : RawId(category, stamp), page, token).ConfigureAwait(false);
        CheckSource(site, source, token);
        result.Categories = result.Categories.Where(c => c != null && PublicCatalog.NumericId(c.Id) && !string.IsNullOrWhiteSpace(c.Name))
            .DistinctBy(c => c.Id).Take(256).ToList();
        foreach (var categoryRow in result.Categories) categoryRow.Id = stamp + ":" + categoryRow.Id;
        result.List = result.List.Where(i => PublicCatalog.NumericId(i.Id) && !string.IsNullOrWhiteSpace(i.Name))
            .DistinctBy(i => i.Id).Take(500).ToList();
        foreach (var item in result.List) Scope(item, stamp);
        result.HomeCategoryId = result.HomeCategoryName = null;
        result.Filters = default;
        return result;
    }

    // Re-read the current CMS detail on play. A restored episode ID cannot inject
    // a URL, carry a temporary CDN token or silently jump to a renamed episode.
    private async Task<(VodItem Item, string? Media)> DetailAsync(SourceSite site, string id, string? wanted, CancellationToken token)
    {
        var source = Source(site);
        var stamp = Stamp(source.Api);
        var raw = RawId(id, stamp);
        var item = await _cms.GetDetailAsync(source, raw, token).ConfigureAwait(false);
        CheckSource(site, source, token);
        if (item.Id != raw) throw new InvalidDataException("接口返回的影片与所选条目不符。");
        var streams = (item.PlayUrl ?? "").Split("$$$", 33, StringSplitOptions.None);
        var flags = (item.PlayFrom ?? "").Split("$$$", 33, StringSplitOptions.None);
        Scope(item, stamp);
        List<string> lines = [], names = [];
        for (var i = 0; i < Math.Min(32, streams.Length); i++)
        {
            var flag = NativeSiteToolkit.FirstNonEmpty(flags.ElementAtOrDefault(i), "直连");
            var episodes = streams[i].Split('#', 2001, StringSplitOptions.RemoveEmptyEntries);
            List<string> playable = [];
            for (var j = 0; j < Math.Min(2000, episodes.Length); j++)
            {
                var entry = episodes[j];
                var at = entry.IndexOf('$');
                var name = at > 0 ? entry[..at].Trim() : (j + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var address = entry[(at + 1)..].Trim();
                if (!Uri.TryCreate(address, UriKind.Absolute, out var media) || !Public(media) || media.Fragment.Length != 0 ||
                    !PlayUrlResolver.IsDirectMediaUrl(address)) continue;
                var key = FormattableString.Invariant($"diy:{id}:{i}:{j}:{Stamp(flag + "\n" + name)}");
                if (key == wanted) return (item, media.AbsoluteUri);
                playable.Add(name + "$" + key);
            }
            if (playable.Count == 0) continue;
            lines.Add(string.Join('#', playable));
            names.Add(flag);
        }
        item.PlayUrl = string.Join("$$$", lines);
        item.PlayFrom = string.Join("$$$", names);
        return (item, null);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default) =>
        (await DetailAsync(site, id, null, cancellationToken).ConfigureAwait(false)).Item;

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (id.Length > 100 || id.Split(':') is not ["diy", var stamp, var raw, _, _, _])
            throw new InvalidDataException("无效的自定义播放条目。");
        var (_, media) = await DetailAsync(site, stamp + ":" + raw, id, token).ConfigureAwait(false);
        return new SpiderPlayResult(media ?? throw new InvalidDataException("线路已变更，请重新选择剧集。"),
            new Dictionary<string, string>(), 0, 0, ReplaceHeaders: true);
    }
}
