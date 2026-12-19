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
    private string _snapshotCursor = "";
    private (string Binding, LinkScope Scopes) _cursorOwner;
    private string _importCursor = "";
    internal void Bind(string binding, LinkScope scopes)
    {
        if (_cursorOwner == (binding, scopes)) return;
        _snapshotCursor = _importCursor = "";
        _cursorOwner = (binding, scopes);
    }
    internal int PendingBatch { get; private set; }
    internal int Excluded { get; private set; }
    internal void Delivered(List<SyncItem> rows)
    {
        _snapshotCursor = PendingBatch > 0 ? rows[^1].Identity : "";
    }
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static Dictionary<string, SourceSite> ByDigest(IReadOnlyList<ImportedRepository> repos) =>
        repos.SelectMany(repo => repo.Document.Sites).Select(site => (Site: site, Digest: LinkIdentity.Digest(site)))
            .Where(pair => pair.Digest.Length != 0).GroupBy(pair => pair.Digest, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Site, StringComparer.Ordinal);

    internal async Task<List<SyncItem>> SnapshotAsync(LinkScope scopes, CancellationToken token)
    {
        Excluded = 0;
        PendingBatch = 0;
        var rows = await ReadSnapshotAsync(scopes, token, countExcluded: true).ConfigureAwait(false);
        var (batch, remaining) = LinkSyncPolicy.Batch(rows, _snapshotCursor);
        PendingBatch = remaining;
        return batch;
    }

    private async Task<List<SyncItem>> ReadSnapshotAsync(LinkScope scopes, CancellationToken token, bool countExcluded = false)
    {
        var rows = new List<SyncItem>();
        var now = Now;
        void Exclude() { if (countExcluded) Excluded++; }
        void Add(SyncItem row)
        {
            if (LinkSyncPolicy.Valid(row, scopes, now)) rows.Add(row);
            else Exclude();
        }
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
            foreach (var repo in repos.Where(e => LinkSyncPolicy.PublicRepository(e.Url)))
                Add(new((int)LinkScope.Repositories, repo.Url, 1, Title: repo.Name));
        }
        var sites = ByDigest(repos);
        var unique = repos.SelectMany(repo => repo.Document.Sites)
            .GroupBy(site => site.Key, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => LinkIdentity.Digest(group.Single()), StringComparer.Ordinal);
        string? Resolve(string key, string? digest)
        {
            if (digest != null) return sites.TryGetValue(digest, out var site) && site.Key == key ? digest : null;
            return unique.TryGetValue(key, out var single) && single.Length != 0 ? single : null;
        }
        if (scopes.HasFlag(LinkScope.History))
        {
            foreach (var row in await database.GetHistoryAsync(DatabaseService.LinkQueryLimit, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "Vod") continue;
                try
                {
                    var play = row.ReadRequest();
                    var digest = play == null ? null : Resolve(play.SiteKey, play.LinkedSiteDigest ?? play.Item?.LinkedSiteDigest);
                    if (play == null || digest == null) { Exclude(); continue; }
                    var line = play.Lines.ElementAtOrDefault(play.LineIndex);
                    var episode = line?.Episodes.ElementAtOrDefault(play.EpisodeIndex);
                    Add(new((int)LinkScope.History, play.VodId, row.UpdatedAt.ToUnixTimeMilliseconds(), digest,
                        row.Title, line?.Name ?? "", episode?.Name ?? "", row.PositionMs, row.DurationMs));
                }
                catch (JsonException) { Exclude(); }
            }
        }
        if (scopes.HasFlag(LinkScope.Favorites))
        {
            foreach (var row in await database.GetFavoritesAsync(DatabaseService.LinkQueryLimit, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "Vod") continue;
                try
                {
                    var vod = JsonSerializer.Deserialize<VodItem>(row.DataJson, JsonUtil.Options);
                    var digest = vod == null ? null : Resolve(vod.SiteKey, vod.LinkedSiteDigest);
                    if (vod == null || digest == null) { Exclude(); continue; }
                    Add(new((int)LinkScope.Favorites, vod.Id, row.AddedAt.ToUnixTimeMilliseconds(), digest, row.Title));
                }
                catch (JsonException) { Exclude(); }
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
        // 'sent' is one wire batch, not the complete local library. Re-read all bounded
        // local revisions so older replies outside that batch are not treated as additions.
        var local = LinkSyncPolicy.Newest(await ReadSnapshotAsync(scopes, token).ConfigureAwait(false))
            .ToDictionary(row => row.Key, StringComparer.Ordinal);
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
        var knownRepositories = (await config().GetImportsAsync(token).ConfigureAwait(false)).Select(repo => repo.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in additions.Where(r => r.Scope == (int)LinkScope.Repositories && knownRepositories.Contains(r.Id))) Remember(row);
        var repositories = additions.Where(r => r.Scope == (int)LinkScope.Repositories && !knownRepositories.Contains(r.Id)).ToArray();
        var selected = LinkSyncPolicy.Rotate(repositories, _importCursor, 3);
        if (selected.Count > 0) _importCursor = selected[^1].Identity;
        var imports = await Task.WhenAll(selected.Select(async row =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                return (Row: row, Added: await config().AddLinkedRepositoryAsync(row.Id, row.Title, timeout.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or IOException or HttpRequestException
                 or InvalidDataException or JsonException) { return (Row: row, Added: false); }
        })).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var imported in imports)
        {
            if (imported.Added) { applied++; Remember(imported.Row); }
            else deferred++;
        }
        deferred += repositories.Length - selected.Count;
        var records = additions.Where(r => r.Scope != (int)LinkScope.Repositories).ToArray();
        var importsNow = await config().GetImportsAsync(token).ConfigureAwait(false);
        var sites = records.Any(r => r.Site.Length != 0) ? ByDigest(importsNow) : new Dictionary<string,SourceSite>();
        var unambiguousKeys = importsNow.SelectMany(repo => repo.Document.Sites)
            .GroupBy(site => site.Key, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var valid = records.Where(r => r.Scope == (int)LinkScope.Preferences || sites.ContainsKey(r.Site)).ToList();
        deferred += records.Length - valid.Count;
        var result = await database.ApplyLinkedAsync(valid, sites, token, unambiguousKeys).ConfigureAwait(false);
        foreach (var row in result.Accepted) Remember(row);
        deferred += result.Deferred;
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
