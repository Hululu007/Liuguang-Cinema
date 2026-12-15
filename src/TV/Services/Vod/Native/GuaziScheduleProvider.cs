using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using TV.Models;

namespace TV.Services.Vod.Native;

// The sports web page publishes fixtures and scores. A click opens an app
// install prompt. Use only the displayed schedule, never the VOD API.
internal sealed class GuaziScheduleProvider(
    Func<Uri, string, CancellationToken, Task<string?>>? render) : INativeVodProvider
{
    private static readonly Uri Schedule = new("https://gz360.tv/sport");
    private static readonly (string Id, string Name)[] Sections =
        [("all", "赛程"), ("live", "直播中"), ("soon", "未开赛"), ("over", "已完赛")];
    private sealed class State
    {
        internal int Generation;
        internal long Loaded;
        internal IReadOnlyList<VodItem>? Rows;
    }
    private readonly ConditionalWeakTable<SourceSite, State> _states = new();

    internal static bool Supports(SourceSite site)
    {
        if (site.Type != 3 || site.Header.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return false;
        return (site.Key, site.Api, site.Name) switch
        {
            ("GuaziLive", "csp_GuaziLiveAmns", "🏆┃瓜子┃体育") =>
                site.Ext.ValueKind == JsonValueKind.String && site.Ext.GetString() == "GuaziLive",
            ("SportAiGuaZi", "csp_SportAiGuaZiGuard", "🌐瓜子┃体育🌐") =>
                site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined,
            ("guazi", "csp_HBSportAiCAT", "瓜子|体育") => site.Ext.ValueKind == JsonValueKind.String &&
                site.Ext.GetString() is { Length: 32 } selector &&
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(selector))) ==
                "5423605be64fdbb2347a31c69d03ff0efd0cd69566f2b0ece65720f7a87d6eb1",
            _ => false
        };
    }

    public bool CanHandle(SourceSite site) => Supports(site);
    internal static Uri? TitlePage(SourceSite site, string id) =>
        Supports(site) && id is { Length: 24 } && id.All(char.IsAsciiHexDigit) ? Schedule : null;

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var rows = await ReadAsync(site, true, cancellationToken).ConfigureAwait(false);
        var home = Page(rows, "all");
        home.HomeCategoryId = "all";
        home.HomeCategoryName = Sections[0].Name;
        home.Categories = Sections.Where(section => section.Id == "all" || rows.Any(row => row.TypeId == section.Id))
            .Select(section => new VodCategory { Id = section.Id, Name = section.Name }).ToList();
        return home;
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        if (!Supports(site) || !Sections.Any(s => s.Id == categoryId) || page < 1)
            throw new InvalidDataException("赛程分类无效。");
        if (page > 1) return new CmsResponse { Page = page, PageCount = 1 };
        return Page(await ReadAsync(site, false, cancellationToken).ConfigureAwait(false), categoryId);
    }

    private static CmsResponse Page(IReadOnlyList<VodItem> rows, string category)
    {
        var cards = rows.Where(r => category == "all" || category == r.TypeId).Select(r => r.Copy()).ToList();
        return new CmsResponse { Page = 1, PageCount = 1, Limit = cards.Count, Total = cards.Count, List = cards };
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("赛事不参与影视搜索。");

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (TitlePage(site, id) == null) throw new InvalidDataException("赛程编号无效。");
        var rows = await ReadAsync(site, false, cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault(row => row.Id == id)?.Copy() ??
            throw new InvalidDataException("原站已更新赛程，请刷新。");
    }

    private async Task<IReadOnlyList<VodItem>> ReadAsync(SourceSite site, bool refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Supports(site) || render == null) throw new InvalidDataException("请在主窗口查看瓜子赛程。");
        var state = _states.GetOrCreateValue(site);
        int generation;
        lock (state)
        {
            if (!refresh && state.Rows != null && Environment.TickCount64 - state.Loaded < 30_000) return state.Rows;
            generation = ++state.Generation;
        }
        var body = await render(Schedule, ".match-list .match-item .team", token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(body)) throw new InvalidDataException("原站未加载赛程。");
        using var doc = await PublicCatalog.ParseVisibleAsync(body, token).ConfigureAwait(false);
        var rows = doc.QuerySelectorAll(".match-list .match-item").Take(250)
            .Select(node => ParseEvent(site, node)).OfType<VodItem>().DistinctBy(r => r.Id).ToArray();
        token.ThrowIfCancellationRequested();
        if (rows.Length == 0) throw new InvalidDataException("原站未返回可识别的赛事。");
        lock (state)
        {
            if (generation == state.Generation)
            {
                state.Rows = rows;
                state.Loaded = Environment.TickCount64;
            }
        }
        return rows;
    }

    private static VodItem? ParseEvent(SourceSite site, IElement node)
    {
        var teams = node.QuerySelectorAll(".team").Select(t => t.TextContent.Trim()).ToArray();
        if (teams.Length != 2 || teams.Any(name => name.Length is 0 or > 80 || name.Any(char.IsControl))) return null;
        var time = node.QuerySelector(".match-info span, .match-details .time")?.TextContent.Trim();
        var league = node.QuerySelector(".match-info span:nth-of-type(2), .match-details .league")?.TextContent.Trim();
        var status = Sections.Skip(1).FirstOrDefault(section => node.TextContent.Contains(section.Name, StringComparison.Ordinal));
        if (string.IsNullOrEmpty(status.Id) || time is not { Length: >= 4 and <= 24 } ||
            time.Any(c => !char.IsAsciiDigit(c) && c is not (':' or '-' or ' ' or '/')) ||
            league is not { Length: > 0 and <= 80 } || league.Any(char.IsControl)) return null;
        var score = node.QuerySelector(".score")?.TextContent.Trim();
        if (score is not { Length: > 0 and <= 18 } || score.Any(c => !char.IsAsciiDigit(c) && c is not (':' or '-' or ' '))) score = "";
        var name = string.Join(" vs ", teams);
        // A changing score must not invalidate the selected fixture.
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{time}\n{league}\n{name}")))[..24];
        return new VodItem
        {
            Id = id, SiteKey = site.Key, SiteName = site.Name, TypeId = status.Id, TypeName = league, Name = name,
            Remarks = $"{time} · {status.Name}", Content = $"{league} · {time}\n{teams[0]}  {score}  {teams[1]}"
        };
    }
}
