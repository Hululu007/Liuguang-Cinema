using System.Text.Json;
using TV.Models;

namespace TV.Services.Vod.Native;

public sealed partial class BilibiliVodProvider
{
    private const string BevaShelf = "贝瓦儿歌官方 · B站精选";
    private const string BevaAuthor = "628507740";
    private static readonly SemaphoreSlim BevaGate = new(1, 1);
    private JsonElement[]? _bevaShelf;
    private long _bevaExpires;

    // These two adapters name Beva but ship no usable episode directory.
    // Do not claim other HBErGe selectors, or override a new explicit feed.
    internal static bool IsBevaShelf(SourceSite site)
    {
        if (site.Type != 3 || site.Name is not { Length: > 0 } name ||
            !(name.Contains("贝贝", StringComparison.Ordinal) || name.Contains("贝瓦", StringComparison.Ordinal)))
            return false;
        if (site.Api == "csp_ChildrenAiBeiWaGuard" && site.Key == "ChildrenAiBeiWa")
            return site.Ext.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                site.Ext.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(site.Ext.GetString());
        return site.Api == "csp_HBErGeCAT" && site.Key == "erge_beiwa" &&
            site.Ext.ValueKind == JsonValueKind.String && site.Ext.GetString() is { Length: 32 } selector &&
            Convert.TryFromBase64String(selector, stackalloc byte[24], out var length) && length == 24;
    }

    private static bool IsBevaVideo(JsonElement video)
    {
        var owner = Value(video, "owner");
        return Text(owner, "mid") == BevaAuthor && Text(owner, "name") == "贝瓦儿歌官方" &&
            IsBvid(Text(video, "bvid")) && NumericId(Text(video, "aid")) && Text(video, "title").Length > 0 &&
            Text(video, "state") is ("" or "0") && Text(Value(video, "rights"), "pay") is ("" or "0");
    }

    private async Task<CmsResponse> BevaAsync(SourceSite site, string keyword, int page, CancellationToken token)
    {
        if (page > 1) return new() { Page = page, PageCount = 1 };
        // Share only anonymous, publisher-checked metadata. Construct new cards
        // with the *current* repository label and site key for each caller.
        JsonElement[] videos;
        await BevaGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_bevaShelf == null || Environment.TickCount64 >= _bevaExpires)
            {
                var responses = await Task.WhenAll(
                    BevaSelectionAsync(site, "BV1eF411e72y", token),
                    BevaSelectionAsync(site, "BV1Pu411f7d2", token)).ConfigureAwait(false);
                videos = responses.SelectMany(static list => list)
                    .DistinctBy(video => Text(video, "aid")).Take(80).ToArray();
                if (videos.Length == 0) throw new InvalidDataException("贝瓦儿歌官方频道暂时没有可用的公开视频。");
                token.ThrowIfCancellationRequested();
                _bevaShelf = videos;
                _bevaExpires = Environment.TickCount64 + 600_000;
            }
            else videos = _bevaShelf;
        }
        finally { BevaGate.Release(); }

        var query = keyword.Trim();
        var items = videos.Select(video => Item(site, video)).OfType<VodItem>()
            .Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var item in items) LabelBeva(item);
        return new CmsResponse
        {
            HomeCategoryName = BevaShelf, List = items, Page = 1, PageCount = 1,
            Total = items.Count, Limit = videos.Length
        };
    }

    // The two public works link to a rotating selection. There are unrelated
    // recommendations on both pages. Never display them or use them as episodes.
    private async Task<JsonElement[]> BevaSelectionAsync(SourceSite site, string bvid, CancellationToken token)
    {
        JsonElement anchor;
        try { anchor = await BevaViewAsync(site, bvid, token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or InvalidDataException or OperationCanceledException or JsonException)
        {
            Diagnostics.Log($"贝瓦儿歌作品暂不可用 ({ex.GetType().Name})");
            return [];
        }
        try
        {
            var data = await ReadApiQueryAsync(site, "/x/web-interface/archive/related", "bvid=" + bvid, token,
                session: "", allowLoginRetry: false).ConfigureAwait(false);
            if (data.ValueKind == JsonValueKind.Array)
                return [anchor, .. data.EnumerateArray().Where(IsBevaVideo).Take(40).Select(static x => x.Clone())];
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or InvalidDataException or OperationCanceledException or JsonException)
        {
            Diagnostics.Log($"贝瓦儿歌精选列表暂不可用 ({ex.GetType().Name})");
        }
        return [anchor];
    }

    private static void LabelBeva(VodItem item)
    {
        item.TypeName = BevaShelf;
        const string prefix = "B站育儿｜", suffix = "｜贝瓦儿歌";
        var title = item.Name;
        if (title.StartsWith(prefix, StringComparison.Ordinal)) title = title[prefix.Length..];
        if (title.EndsWith(suffix, StringComparison.Ordinal)) title = title[..^suffix.Length];
        if (!string.IsNullOrWhiteSpace(title)) item.Name = title;
    }

    private async Task<JsonElement> BevaViewAsync(SourceSite site, string id, CancellationToken token)
    {
        var keys = id.Split('@', 2);
        var byBv = IsBvid(keys[0]);
        if (!byBv && !NumericId(id)) throw new InvalidDataException("贝瓦儿歌作品编号无效。");
        var field = byBv ? "bvid" : "aid";
        var data = await ReadApiQueryAsync(site, "/x/web-interface/view", field + "=" + keys[0], token,
            session: "", allowLoginRetry: false).ConfigureAwait(false);
        if (!IsBevaVideo(data) || Text(data, field) != keys[0] || keys.Length > 1 && Text(data, "aid") != keys[1])
            throw new InvalidDataException("该作品不在贝瓦儿歌官方频道内。");
        return data;
    }

    private async Task CheckBevaPartAsync(SourceSite site, string[] ids, CancellationToken token)
    {
        var info = await BevaViewAsync(site, ids[0], token).ConfigureAwait(false);
        if (ids.Length != 2 || Text(info, "cid") != ids[1] &&
            !Array(info, "pages").Any(part => Text(part, "cid") == ids[1]))
            throw new InvalidDataException("该分集不属于所选贝瓦儿歌。");
    }
}
