using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Link;

namespace TV.Services.Persistence;

public sealed partial class DatabaseService
{
    internal event Action? LinkChanged;

    // All comparisons are repeated while holding the same write lock as local playback and preferences.
    // An older reply must not roll back a seek or overwrite a setting changed during the exchange.
    internal async Task<(int Count, bool Preferences, List<SyncItem> Accepted, int Deferred)> ApplyLinkedAsync(IReadOnlyList<SyncItem> rows,
        IReadOnlyDictionary<string, SourceSite> sites, CancellationToken token, IReadOnlySet<string>? unambiguousKeys = null)
    {
        if (rows.Count == 0) return (0, false, [], 0);
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            var updates = new Dictionary<string,string>();
            var count = 0;
            var accepted = new List<SyncItem>();
            var deferred = 0;
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.Scope == (int)LinkScope.Preferences)
                {
                    if (!LinkSyncPolicy.Preferences.TryGetValue(row.Id, out var setting) ||
                        LinkSyncPolicy.Preference(row.Id, row.Value, true, _settings.GetValueOrDefault(setting)) is not { } value) continue;
                    var clock = LinkSyncPolicy.ClockKey(setting);
                    var local = long.TryParse(_settings.GetValueOrDefault(clock), out var stamp) ? stamp : _settings.ContainsKey(setting) ? 1L : 0L;
                    if (local >= row.At) continue;
                    updates[setting] = value;
                    updates[clock] = row.At.ToString(CultureInfo.InvariantCulture);
                    count++;
                    continue;
                }
                if (!sites.TryGetValue(row.Site, out var site) || LinkIdentity.Digest(site) != row.Site)
                { deferred++; continue; }
                // Legacy primary keys omit repository identity. Never overwrite another digest,
                // or an unbound legacy row when the same key exists in multiple repositories.
                await using (var existing = connection.CreateCommand())
                {
                    existing.Transaction = transaction;
                    existing.CommandText = row.Scope == (int)LinkScope.History
                        ? "SELECT kind,request FROM history WHERE id=$id"
                        : "SELECT kind,data FROM favorites WHERE id=$id";
                    existing.Parameters.AddWithValue("$id", GetVodId(site.Key, row.Id));
                    await using var reader = await existing.ExecuteReaderAsync(token).ConfigureAwait(false);
                    if (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        string? digest = null;
                        var matches = reader.GetString(0) == "Vod";
                        try
                        {
                            if (row.Scope == (int)LinkScope.History)
                            {
                                var request = JsonSerializer.Deserialize<PlaybackRequest>(reader.GetString(1), JsonUtil.Options);
                                matches &= request?.SiteKey == site.Key && request.VodId == row.Id;
                                digest = request?.LinkedSiteDigest ?? request?.Item?.LinkedSiteDigest;
                            }
                            else
                            {
                                var item = JsonSerializer.Deserialize<VodItem>(reader.GetString(1), JsonUtil.Options);
                                matches &= item?.SiteKey == site.Key && item.Id == row.Id;
                                digest = item?.LinkedSiteDigest;
                            }
                        }
                        catch (JsonException) { matches = false; }
                        if (!matches || (digest != null ? digest != row.Site : unambiguousKeys?.Contains(site.Key) != true))
                        { deferred++; continue; }
                    }
                }
                var vod = new VodItem { Id = row.Id, Name = row.Title, SiteKey = site.Key, SiteName = site.Name,
                    LinkedSiteDigest = row.Site };
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$id", GetVodId(site.Key, row.Id));
                command.Parameters.AddWithValue("$title", row.Title);
                command.Parameters.AddWithValue("$at", row.At);
                if (row.Scope == (int)LinkScope.Favorites)
                {
                    command.CommandText = """
                        INSERT OR IGNORE INTO favorites(id,title,picture,kind,subtitle,added,data)
                        VALUES($id,$title,'','Vod',$subtitle,$at,$data)
                        """;
                    command.Parameters.AddWithValue("$subtitle", site.Name);
                    command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(vod, JsonUtil.Options));
                }
                else if (row.Scope == (int)LinkScope.History)
                {
                    var request = new PlaybackRequest
                    {
                        Kind = PlaybackKind.Vod, SiteKey = site.Key, VodId = row.Id, Title = row.Title, Item = vod,
                        Subtitle = string.Join(" · ", new[] { site.Name, row.Line, row.Episode }.Where(s => s.Length != 0)),
                        LinkedSiteDigest = row.Site,
                        Lines = [new PlaybackLine { Name = row.Line, Episodes = [new Episode { Name = row.Episode }] }]
                    };
                    command.CommandText = """
                        INSERT INTO history(id,title,picture,kind,subtitle,position,duration,updated,request)
                        VALUES($id,$title,'','Vod',$subtitle,$position,$duration,$at,$data)
                        ON CONFLICT(id) DO UPDATE SET title=excluded.title,subtitle=excluded.subtitle,position=excluded.position,
                            duration=excluded.duration,updated=excluded.updated,request=excluded.request
                        WHERE excluded.updated > history.updated AND history.kind='Vod'
                        """;
                    command.Parameters.AddWithValue("$position", row.Position);
                    command.Parameters.AddWithValue("$duration", row.Duration);
                    command.Parameters.AddWithValue("$subtitle", request.Subtitle);
                    command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(request, JsonUtil.Options));
                }
                else continue;
                var written = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                count += written;
                if (written != 0) accepted.Add(row);
            }
            foreach (var (key, value) in updates)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$value", value);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);
            foreach (var (key, value) in updates) _settings[key] = value;
            return (count, updates.Count != 0, accepted, deferred);
        }
        finally { _writeLock.Release(); }
    }
}
