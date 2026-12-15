using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AngleSharp.Dom;
using TV.Models;

namespace TV.Services.Vod.Native;

// These two public pages use the same layout, but issue different opaque IDs.
// The rendered catalogue contains links to titles. It does not grant media access.
internal sealed class RenderedFeedProvider(
    Func<Uri, string, CancellationToken, Task<string?>>? render) : INativeVodProvider
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdef");
    private static readonly Uri Kanju = new("https://kanju30.com/");
    private static readonly Uri Dongpian = new("https://dongpian13.com/");
    private const string PathPrefix = "/player/";
    private const string Ready = ".home-feed-rail article.home-feed-card a.home-feed-card-link .home-feed-card-title";
    internal const string WeeklySelector = ".home-watch-calendar-group .home-watch-calendar-item-link h4";
    private const string Weekly = "本周追剧";

    private sealed class Snapshot
    {
        internal long Generation;
        internal long Loaded;
        internal Uri? Origin;
        internal IReadOnlyList<VodItem>? Items;
    }
    private readonly ConditionalWeakTable<SourceSite, Snapshot> _snapshots = new();

    private static Uri? Origin(SourceSite site)
    {
        if (site.Type != 3 || site.Header.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            site.Ext.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            !string.IsNullOrWhiteSpace(site.DesktopApi) || !string.IsNullOrWhiteSpace(site.PlayUrl) ||
            !string.IsNullOrWhiteSpace(site.Click)) return null;
        return (site.Key, site.Api, site.Name) switch
        {
            ("kanju", "csp_HBKanJuAICAT", "看剧|软件") => Kanju,
            ("dongpian", "csp_HBDongPianCAT", "懂片|软件") => Dongpian,
            _ => null
        };
    }

    internal static bool Supports(SourceSite site) => Origin(site) != null;
    public bool CanHandle(SourceSite site) => Supports(site);

    private static bool Token(string value) => value.Length == 82 && value.StartsWith("av_", StringComparison.Ordinal) &&
        value.All(c => c is '-' or '_' || char.IsAsciiLetterOrDigit(c));

    internal static Uri? TitlePage(SourceSite site, string id)
    {
        if (Origin(site) is not { } origin || !id.StartsWith(site.Key + ":", StringComparison.Ordinal)) return null;
        var token = id[(site.Key.Length + 1)..];
        return Token(token) ? new Uri(origin, PathPrefix + token) : null;
    }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var items = await ReadAsync(site, true, cancellationToken).ConfigureAwait(false);
        var home = Page(items, items[0].TypeId);
        home.HomeCategoryName = home.HomeCategoryId = items[0].TypeId;
        home.Categories = items.Select(row => row.TypeId).Distinct(StringComparer.Ordinal)
            .Select(title => new VodCategory { Id = title, Name = title }).ToList();
        return home;
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Supports(site) || !Label(categoryId, 24) || page < 1) throw new InvalidDataException("片单无效。");
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        return Page(await ReadAsync(site, false, cancellationToken).ConfigureAwait(false), categoryId);
    }

    private static CmsResponse Page(IReadOnlyList<VodItem> rows, string category)
    {
        var cards = rows.Where(row => row.TypeId == category).Select(row => row.Copy()).ToList();
        return new CmsResponse { Page = 1, PageCount = 1, Limit = cards.Count, Total = cards.Count, List = cards };
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("这个站点仅提供公开片单。");

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (TitlePage(site, id) == null) throw new InvalidDataException("作品编号无效。");
        var items = await ReadAsync(site, false, cancellationToken).ConfigureAwait(false);
        return items.FirstOrDefault(row => row.Id == id)?.Copy() ?? throw new InvalidDataException("原站片单已更新，请刷新。");
    }

    private async Task<IReadOnlyList<VodItem>> ReadAsync(SourceSite site, bool refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Origin(site) is not { } origin || render == null) throw new InvalidDataException("请在主窗口查看片单。");
        var state = _snapshots.GetOrCreateValue(site);
        long generation;
        lock (state)
        {
            if (!refresh && state.Origin == origin && state.Items != null && Environment.TickCount64 - state.Loaded < 60_000)
                return state.Items;
            generation = ++state.Generation;
        }

        var body = await render(origin, Ready, token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(body)) throw new InvalidDataException("原站暂未加载片单。");
        using var document = await PublicCatalog.ParseVisibleAsync(body, token).ConfigureAwait(false);
        var items = document.QuerySelectorAll(".home-feed-rail article.home-feed-card > a.home-feed-card-link")
            .Take(120).Select(link => Card(site, link, false))
            .Concat(document.QuerySelectorAll(".home-watch-calendar-group .home-watch-calendar-item-link")
                .Take(60).Select(link => Card(site, link, true)))
            .OfType<VodItem>().DistinctBy(row => (row.TypeId, row.Id)).ToArray();
        token.ThrowIfCancellationRequested();
        if (Origin(site) != origin) throw new InvalidDataException("站点已更新，请刷新。");
        if (items.Length == 0) throw new InvalidDataException("原站未返回可识别的作品。");
        foreach (var row in items.Where(row => row.Picture.Length == 0))
            if (items.FirstOrDefault(found => found.Id == row.Id && found.Picture.Length != 0) is { } other)
                row.Picture = other.Picture;
        lock (state)
        {
            if (generation == state.Generation)
            {
                state.Origin = origin;
                state.Loaded = Environment.TickCount64;
                state.Items = items;
            }
        }
        return items;
    }

    private static bool Label(string? text, int max) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Any(char.IsControl);

    private static string Poster(IElement link)
    {
        // Only keep the site's exact, fixed CDN path and hexadecimal artwork key.
        // Never pass through a query string, alternate target or user-specified host.
        const string prefix = "https://gimg0.baidu.com/gimg/app=2001&n=0&g=0n&fmt=webp&src=img.baipiaozhe.com/assets/images/";
        var address = link.QuerySelector("img")?.GetAttribute("src");
        if (address == null || address.Length != prefix.Length + 72 ||
            !address.StartsWith(prefix, StringComparison.Ordinal) || !address.EndsWith(".webp", StringComparison.Ordinal)) return "";
        var key = address.AsSpan(prefix.Length, 67);
        return key[2] == '/' && key[..2].IndexOfAnyExcept(HexDigits) == -1 &&
            key[3..].IndexOfAnyExcept(HexDigits) == -1 ? address : "";
    }

    private static VodItem? Card(SourceSite site, IElement link, bool calendar)
    {
        var path = link.GetAttribute("href");
        if (path == null || !path.StartsWith(PathPrefix, StringComparison.Ordinal)) return null;
        var token = path[PathPrefix.Length..];
        if (!Token(token)) return null;
        var category = calendar ? Weekly : link.Closest("section")?.QuerySelector("h2.home-section-title")?.TextContent.Trim();
        var title = link.QuerySelector(calendar ? "h4" : ".home-feed-card-title")?.TextContent.Trim();
        if (!Label(title, 128) || !Label(category, 24)) return null;
        var status = link.QuerySelector(calendar ? "p" : ".home-feed-card-status")?.TextContent.Trim();
        var meta = link.QuerySelector(".home-feed-card-meta")?.TextContent.Trim();
        var (year, genre) = ("", "");
        if (Label(meta, 100))
        {
            var parts = meta!.Split('·', 2, StringSplitOptions.TrimEntries);
            if (parts[0].Length == 4 && parts[0].All(char.IsAsciiDigit))
            {
                year = parts[0];
                if (parts.Length > 1) genre = parts[1];
            }
            else genre = meta;
        }
        if (calendar) genre = link.Closest("section")?.QuerySelector(".home-watch-calendar-group-header h3")?.TextContent.Trim() ?? "";
        return new VodItem
        {
            SiteKey = site.Key, SiteName = site.Name, Name = title!, Id = site.Key + ":" + token, Picture = Poster(link),
            TypeId = category!, TypeName = Label(genre, 96) ? genre : "", Year = year, Remarks = Label(status, 64) ? status! : ""
        };
    }
}
