using System.Text.Json;
using Microsoft.Data.Sqlite;
using TV.Models;

namespace TV.Services.Persistence;

public sealed partial class DatabaseService
{
    internal async Task<WatchedEpisode?> GetEpisodeProgressAsync(PlaybackRequest request, CancellationToken token)
    {
        if (WatchedEpisode.GetKey(request) is not { } key) return null;
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        var id = GetRequestId(request);
        // The composite primary key serves a single resume without sorting
        // and materializing the full watched-episode list.
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT name,line_index,episode_index,position,duration,updated
                FROM episode_history WHERE history_id=$id AND episode_key=$key
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$key", key);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await reader.ReadAsync(token).ConfigureAwait(false))
                return new WatchedEpisode(key, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
                    reader.GetInt64(3), reader.GetInt64(4), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)));
        }
        var legacy = await ReadLegacyEpisodeAsync(connection, id, transaction: null, token).ConfigureAwait(false);
        return legacy?.Key == key ? legacy : null;
    }

    internal async Task<IReadOnlyList<WatchedEpisode>> GetWatchedEpisodesAsync(HistoryEntry series, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        var episodes = await ReadEpisodeHistoryAsync(connection, series.Id, token).ConfigureAwait(false);
        if (episodes.Count == 0 && CaptureLegacyEpisode(series) is { } legacy) episodes.Add(legacy);
        return episodes;
    }

    private static async Task<List<WatchedEpisode>> ReadEpisodeHistoryAsync(SqliteConnection connection, string id, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT episode_key,name,line_index,episode_index,position,duration,updated FROM episode_history
            WHERE history_id=$id ORDER BY updated DESC,rowid DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$limit", WatchedEpisode.RetentionLimit);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var entries = new List<WatchedEpisode>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            entries.Add(new WatchedEpisode(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt32(3), reader.GetInt64(4), reader.GetInt64(5), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6))));
        return entries;
    }

    private static async Task<WatchedEpisode?> ReadLegacyEpisodeAsync(SqliteConnection connection, string id,
        SqliteTransaction? transaction, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT position,duration,updated,request FROM history WHERE id=$id
            AND NOT EXISTS (SELECT 1 FROM episode_history WHERE history_id=$id)
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
        return CaptureLegacyEpisode(new HistoryEntry
        {
            PositionMs = reader.GetInt64(0),
            DurationMs = reader.GetInt64(1),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
            RequestJson = reader.GetString(3)
        });
    }

    private static WatchedEpisode? CaptureLegacyEpisode(HistoryEntry entry)
    {
        try
        {
            return entry.ReadRequest() is { } request
                ? WatchedEpisode.Capture(request, entry.PositionMs, entry.DurationMs, entry.UpdatedAt)
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task WriteEpisodeAsync(SqliteConnection connection, SqliteTransaction transaction, string id,
        WatchedEpisode episode, bool recording, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO episode_history(history_id,episode_key,name,line_index,episode_index,position,duration,updated)
            VALUES($id,$key,$name,$line,$index,$position,$duration,
                CASE WHEN $recording THEN MAX($updated, COALESCE(
                    (SELECT MAX(updated)+1 FROM episode_history WHERE history_id=$id), $updated)) ELSE $updated END)
            ON CONFLICT(history_id,episode_key) DO UPDATE SET name=excluded.name,line_index=excluded.line_index,
                episode_index=excluded.episode_index,position=excluded.position,
                duration=CASE WHEN excluded.duration > 0 THEN excluded.duration ELSE episode_history.duration END,
                updated=excluded.updated
            WHERE excluded.updated >= episode_history.updated
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$key", episode.Key);
        command.Parameters.AddWithValue("$name", episode.Name);
        command.Parameters.AddWithValue("$line", episode.LineIndex);
        command.Parameters.AddWithValue("$index", episode.EpisodeIndex);
        command.Parameters.AddWithValue("$position", Math.Max(0, episode.PositionMs));
        command.Parameters.AddWithValue("$duration", Math.Max(0, episode.DurationMs));
        command.Parameters.AddWithValue("$updated", episode.UpdatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$recording", recording);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static async Task TrimEpisodeHistoryAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM episode_history WHERE history_id=$id AND episode_key IN (
                SELECT episode_key FROM episode_history WHERE history_id=$id ORDER BY updated DESC,rowid DESC LIMIT -1 OFFSET $limit)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$limit", WatchedEpisode.RetentionLimit);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
