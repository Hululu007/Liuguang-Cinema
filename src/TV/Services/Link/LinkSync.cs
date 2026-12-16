using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Configuration;
using TV.Services.Persistence;

namespace TV.Services.Link;

internal sealed class LinkSync(DatabaseService database, Func<SourceConfigService> config)
{
    internal event Action<bool>? Applied;
    private const string Seen = "link.received.v1";
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static Dictionary<string,SourceSite> Unambiguous(IReadOnlyList<ImportedRepository> repos) =>
        repos.SelectMany(repo => repo.Document.Sites)
            .GroupBy(site => site.Key, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(site => LinkIdentity.Digest(site).Length != 0)
            .ToDictionary(site => site.Key, StringComparer.Ordinal);

    internal async Task<List<SyncItem>> SnapshotAsync(LinkScope scopes, CancellationToken token)
    {
        var rows = new List<SyncItem>();
        var now = Now;
        void Add(SyncItem row) { if (LinkSyncPolicy.Valid(row, scopes, now)) rows.Add(row); }
        if (scopes.HasFlag(LinkScope.Preferences))
        {
            foreach (var (key, setting) in LinkSyncPolicy.Preferences)
            {
                var pair = await database.GetSettingPairAsync(setting, LinkSyncPolicy.ClockKey(setting), token).ConfigureAwait(false);
                if (pair.First != null && LinkSyncPolicy.Preference(key, pair.First, false) is { } value)
                    Add(new((int)LinkScope.Preferences, key, long.TryParse(pair.Second, out var clock) ? clock : 1, Value: value));
            }
        }
        if ((scopes & ~LinkScope.Preferences) == 0) return rows;
        var repos = await config().GetImportsAsync(token).ConfigureAwait(false);
        if (scopes.HasFlag(LinkScope.Repositories))
        {
            foreach (var repo in repos.Where(e => LinkSyncPolicy.PublicRepository(e.Url)).Take(LinkSyncPolicy.MaxRepositories))
                Add(new((int)LinkScope.Repositories, repo.Url, 1, Title: repo.Name));
        }
        var sites = Unambiguous(repos);
        if (scopes.HasFlag(LinkScope.History))
        {
            foreach (var row in await database.GetHistoryAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "Vod" || row.ReadRequest() is not { } play || !sites.TryGetValue(play.SiteKey, out var site)) continue;
                var digest = LinkIdentity.Digest(site);
                if (play.LinkedSiteDigest != null && digest != play.LinkedSiteDigest) continue;
                var line = play.Lines.ElementAtOrDefault(play.LineIndex);
                var episode = line?.Episodes.ElementAtOrDefault(play.EpisodeIndex);
                Add(new((int)LinkScope.History, play.VodId, row.UpdatedAt.ToUnixTimeMilliseconds(), digest,
                    row.Title, line?.Name ?? "", episode?.Name ?? "", row.PositionMs, row.DurationMs));
            }
        }
        if (scopes.HasFlag(LinkScope.Favorites))
        {
            foreach (var row in await database.GetFavoritesAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "Vod") continue;
                try
                {
                    var vod = JsonSerializer.Deserialize<VodItem>(row.DataJson, JsonUtil.Options);
                    if (vod != null && sites.TryGetValue(vod.SiteKey, out var site))
                        Add(new((int)LinkScope.Favorites, vod.Id, row.AddedAt.ToUnixTimeMilliseconds(),
                            LinkIdentity.Digest(site), row.Title));
                }
                catch (JsonException) { /* Isolate a corrupt local bookmark from the rest of the device. */ }
            }
        }
        return rows;
    }

    // Remember the last common revision by digest only. Missing entries are not deletion commands.
    // Removing a record locally suppresses re-import until a newer viewing or bookmark.
    internal async Task<(int Applied, int Deferred)> MergeAsync(LinkScope scopes, List<SyncItem> sent,
        JsonElement reply, CancellationToken token, string binding = "")
    {
        var rows = LinkSyncPolicy.Decode(reply, scopes, Now);
        var local = sent.ToDictionary(row => row.Key,StringComparer.Ordinal);
        var old = await database.GetSettingAsync(Seen, token).ConfigureAwait(false);
        var seen = old == null ? new Dictionary<string,long>() : JsonSerializer.Deserialize<Dictionary<string,long>>(old) ?? [];
        var deferred = 0;
        var applied = 0;
        // The local certificate rotates on unpair. Deletions from the previous pairing
        // must not suppress first imports from a different phone.
        var marker = "@" + binding;
        var changed = !seen.ContainsKey(marker);
        if (changed) seen.Clear();
        void Remember(SyncItem row)
        {
            if (row.Scope == (int)LinkScope.Preferences || seen.GetValueOrDefault(row.Identity) >= row.At) return;
            seen.Remove(row.Identity);
            seen[row.Identity] = row.At;
            changed = true;
        }
        foreach (var row in sent) Remember(row);
        var additions = rows.Where(row => !local.TryGetValue(row.Key, out var here)
            ? row.At > seen.GetValueOrDefault(row.Identity)
            : row.At > here.At && row.Scope is (int)LinkScope.History or (int)LinkScope.Preferences).ToArray();
        foreach (var row in additions.Where(r => r.Scope == (int)LinkScope.Repositories).Take(3))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                if (await config().AddLinkedRepositoryAsync(row.Id, row.Title, timeout.Token).ConfigureAwait(false))
                {
                    applied++;
                    Remember(row);
                }
                else deferred++;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or IOException or HttpRequestException
                 or InvalidDataException or JsonException) { deferred++; }
        }
        deferred += Math.Max(0, additions.Count(row => row.Scope == (int)LinkScope.Repositories) - 3);
        var records = additions.Where(r => r.Scope != (int)LinkScope.Repositories).ToArray();
        var sites = records.Any(r => r.Site.Length != 0)
            ? Unambiguous(await config().GetImportsAsync(token).ConfigureAwait(false)).Values.ToDictionary(LinkIdentity.Digest)
            : new Dictionary<string,SourceSite>();
        var valid = records.Where(r => r.Scope == (int)LinkScope.Preferences || sites.ContainsKey(r.Site)).ToList();
        deferred += records.Length - valid.Count;
        var result = await database.ApplyLinkedAsync(valid, sites, token).ConfigureAwait(false);
        foreach (var row in valid) Remember(row);
        if (changed)
        {
            if (seen.Count > 1600) seen = seen.TakeLast(1400).ToDictionary();
            seen[marker] = 1;
            await database.SetSettingAsync(Seen, JsonSerializer.Serialize(seen), token).ConfigureAwait(false);
        }
        applied += result.Count;
        if (applied > 0) Applied?.Invoke(result.Preferences);
        return (applied, deferred);
    }

    internal static async Task ResolveResumeAsync(AppServices services, PlaybackRequest request, CancellationToken token)
    {
        if (request.LinkedSiteDigest is not { } digest) return;
        var site = services.Config.FindSite(request.SiteKey);
        if (site == null || digest != LinkIdentity.Digest(site))
            throw new InvalidDataException("联动记录对应的仓库已变化，请在片源管理中切回原仓库。");
        var detail = await services.Vod.GetDetailAsync(site, request.VodId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (detail.Id != request.VodId || services.Config.FindSite(request.SiteKey) != site)
            throw new InvalidDataException("作品信息发生变化，请重新选择。");
        var lines = PlaybackParsing.ParseLines(detail);
        var line = request.Lines.FirstOrDefault();
        var episode = line?.Episodes.FirstOrDefault()?.Name ?? "";
        var matches = lines.SelectMany((l, i) => l.Episodes.Select((e, j) => (l, i, e, j)))
            .Where(x => x.e.Name == episode || (episode.Length == 0 && x.l.Episodes.Count == 1))
            .OrderByDescending(x => x.l.Name == line?.Name).ToArray();
        if (matches.Length == 0 || matches.Count(m => m.l == matches[0].l) != 1)
            throw new InvalidDataException("原分集已变化，请从详情页选择正确的集数。");
        var pick = matches[0];
        request.Item = detail;
        request.Lines = lines;
        request.LineIndex = pick.i;
        request.EpisodeIndex = pick.j;
        request.Url = pick.e.Url;
        request.Picture = detail.BestPicture;
        request.Headers = LinkCatalog.MediaHeaders(site, detail.FromLinkedDevice);
        request.Subtitle = $"{site.Name} · {pick.l.Name} · {pick.e.Name}";
        request.LinkedSiteDigest = null;
    }
}
