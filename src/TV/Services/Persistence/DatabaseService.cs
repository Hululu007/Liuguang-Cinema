using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using TV.Models;
using TV.Services.Link;

namespace TV.Services.Persistence;

public sealed partial class DatabaseService : IDisposable
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = AppPaths.Database, Pooling = true }.ToString();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string?> _settings = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _initialized;
    private int _disposed;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            AppPaths.EnsureCreated();
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA cache_size=-3000;
                PRAGMA temp_store=MEMORY;
                CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS history (
                    id TEXT PRIMARY KEY, title TEXT NOT NULL, picture TEXT NOT NULL, kind TEXT NOT NULL,
                    subtitle TEXT NOT NULL, position INTEGER NOT NULL, duration INTEGER NOT NULL,
                    updated INTEGER NOT NULL, request TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_history_updated ON history(updated DESC);
                CREATE TABLE IF NOT EXISTS episode_history (
                    history_id TEXT NOT NULL REFERENCES history(id) ON DELETE CASCADE,
                    episode_key TEXT NOT NULL, name TEXT NOT NULL, line_index INTEGER NOT NULL, episode_index INTEGER NOT NULL,
                    position INTEGER NOT NULL, duration INTEGER NOT NULL, updated INTEGER NOT NULL,
                    PRIMARY KEY(history_id,episode_key));
                CREATE INDEX IF NOT EXISTS idx_episode_history_recent ON episode_history(history_id,updated DESC);
                CREATE TABLE IF NOT EXISTS favorites (
                    id TEXT PRIMARY KEY, title TEXT NOT NULL, picture TEXT NOT NULL, kind TEXT NOT NULL,
                    subtitle TEXT NOT NULL, added INTEGER NOT NULL, data TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_favorites_added ON favorites(added DESC);
                CREATE TABLE IF NOT EXISTS metadata (
                    key TEXT PRIMARY KEY, json TEXT NOT NULL, expires INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS downloads (
                    path TEXT PRIMARY KEY COLLATE NOCASE, title TEXT NOT NULL, episode TEXT NOT NULL, added INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS local_files (
                    path TEXT PRIMARY KEY COLLATE NOCASE, title TEXT NOT NULL, folder TEXT NOT NULL COLLATE NOCASE,
                    size INTEGER NOT NULL, modified INTEGER NOT NULL, added INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_local_files_folder ON local_files(folder);
                CREATE INDEX IF NOT EXISTS idx_metadata_expires ON metadata(expires);
                CREATE INDEX IF NOT EXISTS idx_downloads_added ON downloads(added DESC);
                CREATE INDEX IF NOT EXISTS idx_local_files_added ON local_files(added DESC);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using var read = connection.CreateCommand();
            read.CommandText = "SELECT key,value FROM settings";
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) _settings[reader.GetString(0)] = reader.GetString(1);
            _initialized = true;
        }
        finally { _initLock.Release(); }
    }

    public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        if (_initialized) return Task.FromResult(_settings.GetValueOrDefault(key));
        return GetSettingSlowAsync(key, cancellationToken);
    }

    public string? TryGetCachedSetting(string key) => _initialized ? _settings.GetValueOrDefault(key) : null;

    private async Task<string?> GetSettingSlowAsync(string key, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return _settings.GetValueOrDefault(key);
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        if (LinkSyncPolicy.IsPreference(key))
        {
            await SetSettingsAsync([(key, value)], cancellationToken).ConfigureAwait(false);
            return;
        }
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _settings[key] = value;
        }
        finally { _writeLock.Release(); }
    }

    internal async Task<(string? First, string? Second)> GetSettingPairAsync(string firstKey, string secondKey, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try { return (_settings.GetValueOrDefault(firstKey), _settings.GetValueOrDefault(secondKey)); }
        finally { _writeLock.Release(); }
    }

    internal Task SetSettingPairAsync((string Key, string Value) first, (string Key, string Value) second, CancellationToken token) =>
        SetSettingsAsync([first, second], token);

    internal async Task SetSettingsAsync(IReadOnlyList<(string Key, string Value)> settings, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            var stamps = settings.Where(pair => LinkSyncPolicy.Changed(pair.Key, _settings.GetValueOrDefault(pair.Key), pair.Value))
                .Select(pair => (Key: LinkSyncPolicy.ClockKey(pair.Key), Value: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
            if (stamps.Count != 0) settings = [..settings, ..stamps];
            var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
            var valueParameter = command.Parameters.Add("$value", SqliteType.Text);
            foreach (var (key, value) in settings)
            {
                keyParameter.Value = key;
                valueParameter.Value = value;
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);
            foreach (var (key, value) in settings) _settings[key] = value;
            if (stamps.Count > 0) LinkChanged?.Invoke();
        }
        finally { _writeLock.Release(); }
    }

    private static readonly string[] RetainedSettingPrefixes = ["cloud.", "site.session.", "source.", "mediaserver."];
    private static readonly string[] PreferenceOverrideSettings =
    [
        "source.autoRefresh",
        "source.allowExternalExecutables"
    ];
    private static readonly string[] RetainedSettings =
    [
        "ai.bailian.apiKey", "danmaku.dandanplay.appId", "danmaku.dandanplay.appSecret",
        "danmaku.dandanplay.relayUrl", "vod.bilibili.session", "local.folders", "search.history"
    ];
    private static readonly string[] SensitiveCredentialPrefixes =
    [
        "cloud.", "site.session.", "mediaserver."
    ];
    private static readonly string[] SensitiveCredentialSettings =
    [
        "ai.bailian.apiKey", "danmaku.dandanplay.appId", "danmaku.dandanplay.appSecret",
        "vod.bilibili.session"
    ];

    internal static bool IsUserDataSetting(string key) =>
        !PreferenceOverrideSettings.Contains(key, StringComparer.OrdinalIgnoreCase) &&
        (RetainedSettings.Contains(key, StringComparer.OrdinalIgnoreCase) ||
         RetainedSettingPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

    internal static bool IsSensitiveCredentialKey(string key) =>
        SensitiveCredentialSettings.Contains(key, StringComparer.OrdinalIgnoreCase) ||
        SensitiveCredentialPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsUnsafeBackupSetting(string key, string value) =>
        key.Equals("source.allowExternalExecutables", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("source.imports", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("downloads.defaultFolder", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("local.folders", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("danmaku.dandanplay.relayUrl", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("source.", StringComparison.OrdinalIgnoreCase) && value.Contains("file://", StringComparison.OrdinalIgnoreCase);

    public async Task ResetCustomSettingsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var keys = _settings.Keys.Where(key => !IsUserDataSetting(key)).ToArray();
            if (keys.Length == 0) return;
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM settings WHERE key=$key";
            var parameter = command.Parameters.Add("$key", SqliteType.Text);
            foreach (var key in keys)
            {
                parameter.Value = key;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var key in keys) _settings.TryRemove(key, out _);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<bool> DeleteSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM settings WHERE key=$key";
            command.Parameters.AddWithValue("$key", key);
            var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _settings.TryRemove(key, out _);
            return affected > 0;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<int> DeleteSettingsByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(prefix)) return 0;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var keys = _settings.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (keys.Length == 0) return 0;
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM settings WHERE key=$key";
            var parameter = command.Parameters.Add("$key", SqliteType.Text);
            var deleted = 0;
            foreach (var key in keys)
            {
                parameter.Value = key;
                deleted += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var key in keys) _settings.TryRemove(key, out _);
            return deleted;
        }
        finally { _writeLock.Release(); }
    }

    internal async Task<List<(string Key, int ValueBytes, DateTimeOffset ExpiresAt)>> GetMetadataSummaryAsync(
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, LENGTH(CAST(json AS BLOB)), expires FROM metadata ORDER BY expires DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        var rows = new List<(string Key, int ValueBytes, DateTimeOffset ExpiresAt)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))));
        }
        return rows;
    }

    internal async Task<List<(string Key, string Value)>> GetSettingsByPrefixAsync(
        string prefix,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (prefix.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
            prefix.Contains("Cookie", StringComparison.OrdinalIgnoreCase) ||
            prefix.Contains("Key", StringComparison.OrdinalIgnoreCase))
            return [];

        return _settings
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                (!IsSensitiveSettingKey(pair.Key) || pair.Key.StartsWith("cloud.saved.", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 1000))
            .Select(pair => (pair.Key, pair.Value ?? string.Empty))
            .ToList();
    }

    private static bool IsSensitiveSettingKey(string key) =>
        SensitiveCredentialPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
        SensitiveCredentialSettings.Contains(key, StringComparer.OrdinalIgnoreCase) ||
        key.Contains("Secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("Cookie", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase);

    public async Task<int> CountSettingsByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(prefix)) return 0;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return _settings.Keys.Count(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    internal async Task<HistoryEntry?> GetLatestResumeAsync(CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,title,picture,kind,subtitle,position,duration,updated,request FROM history
            WHERE position>0 AND duration>position AND length(request)>2 ORDER BY updated DESC LIMIT 12
            """;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var entry = ReadHistoryEntry(reader);
            if (entry.IsCompleted) continue;
            try { if (entry.ReadRequest() != null) return entry; }
            catch (System.Text.Json.JsonException) { Diagnostics.Log("跳过无法还原的播放记录"); }
        }
        return null;
    }

    // UI callers retain their existing window; link snapshots use a bounded, larger query.
    internal const int LinkQueryLimit = 10_000;
    public Task<List<HistoryEntry>> GetHistoryAsync(CancellationToken cancellationToken = default) =>
        GetHistoryAsync(200, cancellationToken);

    internal async Task<List<HistoryEntry>> GetHistoryAsync(int limit, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,title,picture,kind,subtitle,position,duration,updated,request FROM history ORDER BY updated DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, LinkQueryLimit));
        var result = new List<HistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(ReadHistoryEntry(reader));
        return result;
    }

    public async Task<HistoryEntry?> GetHistoryEntryAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,title,picture,kind,subtitle,position,duration,updated,request FROM history WHERE id=$id LIMIT 1";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadHistoryEntry(reader) : null;
    }

    private static HistoryEntry ReadHistoryEntry(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Title = reader.GetString(1),
        Picture = reader.GetString(2),
        Kind = reader.GetString(3),
        Subtitle = reader.GetString(4),
        PositionMs = reader.GetInt64(5),
        DurationMs = reader.GetInt64(6),
        UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
        RequestJson = reader.GetString(8)
    };

    public async Task SaveHistoryAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            var id = GetRequestId(request);
            var updated = DateTimeOffset.UtcNow;
            var episode = WatchedEpisode.Capture(request, positionMs, durationMs, updated);
            if (episode is not null && await ReadLegacyEpisodeAsync(connection, id, transaction, cancellationToken).ConfigureAwait(false) is { } legacy)
                await WriteEpisodeAsync(connection, transaction, id, legacy, recording: false, cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO history(id,title,picture,kind,subtitle,position,duration,updated,request)
                VALUES($id,$title,$picture,$kind,$subtitle,$position,$duration,$updated,$request)
                ON CONFLICT(id) DO UPDATE SET title=excluded.title,subtitle=excluded.subtitle,position=excluded.position,
                    duration=CASE WHEN excluded.duration > 0 THEN excluded.duration WHEN history.subtitle = excluded.subtitle THEN history.duration ELSE excluded.duration END,
                    updated=excluded.updated,request=excluded.request,picture=excluded.picture;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$title", request.Title);
            command.Parameters.AddWithValue("$picture", request.Picture ?? request.Item?.BestPicture ?? string.Empty);
            command.Parameters.AddWithValue("$kind", request.Kind.ToString());
            command.Parameters.AddWithValue("$subtitle", request.Subtitle);
            command.Parameters.AddWithValue("$position", positionMs);
            command.Parameters.AddWithValue("$duration", durationMs);
            command.Parameters.AddWithValue("$updated", updated.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$request", System.Text.Json.JsonSerializer.Serialize(request, JsonUtil.Options));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (episode is not null)
            {
                await WriteEpisodeAsync(connection, transaction, id, episode, recording: true, cancellationToken).ConfigureAwait(false);
                await TrimEpisodeHistoryAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
            }
            await using var trim = connection.CreateCommand();
            trim.Transaction = transaction;
            trim.CommandText = "DELETE FROM history WHERE id NOT IN (SELECT id FROM history ORDER BY updated DESC,rowid DESC LIMIT 200)";
            await trim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            LinkChanged?.Invoke();
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<DownloadEntry>> GetDownloadsAsync(CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT path,title,episode FROM downloads ORDER BY added DESC";
        var result = new List<DownloadEntry>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            result.Add(new DownloadEntry(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    public Task SaveDownloadAsync(DownloadEntry entry, CancellationToken token = default) =>
        WriteDownloadAsync(entry, false, token);

    public Task RemoveDownloadAsync(DownloadEntry entry, CancellationToken token = default) =>
        WriteDownloadAsync(entry, true, token);

    private async Task WriteDownloadAsync(DownloadEntry entry, bool remove, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = remove ? "DELETE FROM downloads WHERE path=$path"
                : "INSERT INTO downloads VALUES($path,$title,$episode,$added) ON CONFLICT(path) DO UPDATE SET title=excluded.title,episode=excluded.episode,added=excluded.added";
            command.Parameters.AddWithValue("$path", entry.FilePath);
            if (!remove)
            {
                command.Parameters.AddWithValue("$title", entry.Title);
                command.Parameters.AddWithValue("$episode", entry.Episode);
                command.Parameters.AddWithValue("$added", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<LocalMediaEntry>> GetLocalFilesAsync(CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT path,title,folder,size,modified FROM local_files ORDER BY added DESC LIMIT 5000";
        var result = new List<LocalMediaEntry>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            result.Add(new LocalMediaEntry(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
        return result;
    }

    public async Task SaveLocalFilesAsync(IReadOnlyList<LocalMediaEntry> files, string? folder, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction();
            if (folder is not null)
            {
                await using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM local_files WHERE folder=$folder";
                delete.Parameters.AddWithValue("$folder", folder);
                await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            if (files.Count > 0)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO local_files(path,title,folder,size,modified,added) VALUES($path,$title,$folder,$size,$modified,$added)
                    ON CONFLICT(path) DO UPDATE SET title=excluded.title,folder=excluded.folder,size=excluded.size,modified=excluded.modified,added=excluded.added;
                    """;
                var pPath = command.Parameters.Add("$path", SqliteType.Text);
                var pTitle = command.Parameters.Add("$title", SqliteType.Text);
                var pFolder = command.Parameters.Add("$folder", SqliteType.Text);
                var pSize = command.Parameters.Add("$size", SqliteType.Integer);
                var pModified = command.Parameters.Add("$modified", SqliteType.Integer);
                var pAdded = command.Parameters.Add("$added", SqliteType.Integer);
                command.Prepare();

                var addedNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var file in files)
                {
                    pPath.Value = file.Path;
                    pTitle.Value = file.Title;
                    pFolder.Value = file.Folder;
                    pSize.Value = file.Size;
                    pModified.Value = file.ModifiedAt.ToUnixTimeMilliseconds();
                    pAdded.Value = addedNow;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
            transaction.Commit();
        }
        finally { _writeLock.Release(); }
    }

    public async Task RemoveLocalFileAsync(string path, string? folder = null, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = folder is null ? "DELETE FROM local_files WHERE path=$path" : "DELETE FROM local_files WHERE folder=$folder";
            command.Parameters.AddWithValue("$path", path);
            if (folder is not null) command.Parameters.AddWithValue("$folder", folder);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public Task DeleteHistoryAsync(string id, CancellationToken cancellationToken = default) =>
        DeleteHistoryAsync([id], cancellationToken);

    public async Task DeleteHistoryAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var keys = ids.Where(key => !string.IsNullOrEmpty(key)).Distinct(StringComparer.Ordinal).Take(200).ToArray();
        if (keys.Length == 0) return;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var parameters = keys.Select((key, index) => command.Parameters.AddWithValue($"$id{index}", key).ParameterName);
            command.CommandText = "DELETE FROM history WHERE id IN (" + string.Join(',', parameters) + ")";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public Task<List<FavoriteEntry>> GetFavoritesAsync(CancellationToken cancellationToken = default) =>
        GetFavoritesAsync(200, cancellationToken);

    internal async Task<List<FavoriteEntry>> GetFavoritesAsync(int limit, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,title,picture,kind,subtitle,added,data FROM favorites ORDER BY added DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, LinkQueryLimit));
        var result = new List<FavoriteEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new FavoriteEntry
            {
                Id = reader.GetString(0), Title = reader.GetString(1), Picture = reader.GetString(2),
                Kind = reader.GetString(3), Subtitle = reader.GetString(4),
                AddedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)), DataJson = reader.GetString(6)
            });
        }
        return result;
    }

    public async Task<bool> IsFavoriteAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM favorites WHERE id=$id)";
        command.Parameters.AddWithValue("$id", id);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public async Task SetFavoriteAsync(string id, string title, string picture, string kind, string subtitle, string dataJson, bool favorite, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = favorite
                ? "INSERT INTO favorites VALUES($id,$title,$picture,$kind,$subtitle,$added,$data) ON CONFLICT(id) DO UPDATE SET title=excluded.title,picture=excluded.picture,kind=excluded.kind,subtitle=excluded.subtitle,data=excluded.data"
                : "DELETE FROM favorites WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$picture", picture);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$subtitle", subtitle);
            command.Parameters.AddWithValue("$added", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$data", dataJson);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            LinkChanged?.Invoke();
        }
        finally { _writeLock.Release(); }
    }

    public async Task<MetadataCacheEntry?> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT json,expires FROM metadata WHERE key=$key";
        command.Parameters.AddWithValue("$key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new MetadataCacheEntry { CacheKey = key, Json = reader.GetString(0), ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)) };
    }

    public async Task<Dictionary<string, MetadataCacheEntry>> GetMetadataAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        var distinct = keys.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).Take(128).ToArray();
        var result = new Dictionary<string, MetadataCacheEntry>(StringComparer.Ordinal);
        if (distinct.Length == 0) return result;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var parameters = distinct.Select((key, index) => command.Parameters.AddWithValue($"$key{index}", key).ParameterName).ToArray();
        command.CommandText = "SELECT key,json,expires FROM metadata WHERE key IN (" + string.Join(',', parameters) + ")";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result[reader.GetString(0)] = new MetadataCacheEntry
            {
                CacheKey = reader.GetString(0), Json = reader.GetString(1), ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))
            };
        return result;
    }

    public async Task SaveMetadataAsync(string key, string json, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO metadata(key,json,expires) VALUES($key,$json,$expires) ON CONFLICT(key) DO UPDATE SET json=excluded.json,expires=excluded.expires";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$json", json);
            command.Parameters.AddWithValue("$expires", expiresAt.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task ClearTableAsync(string table, CancellationToken cancellationToken = default)
    {
        if (table is not ("history" or "favorites" or "metadata" or "downloads" or "local_files"))
            throw new ArgumentOutOfRangeException(nameof(table));
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM {table}";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<int> CountRowsAsync(string table, CancellationToken cancellationToken = default)
    {
        if (table is not ("history" or "favorites" or "metadata" or "downloads" or "local_files"))
            throw new ArgumentOutOfRangeException(nameof(table));
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Runs WAL truncation and VACUUM to reclaim freed SQLite pages back to the OS file system.
    /// </summary>
    public async Task<(long BeforeBytes, long AfterBytes)> CompactDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = MeasureDatabaseDiskBytes();
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            var after = MeasureDatabaseDiskBytes();
            return (before, after);
        }
        finally { _writeLock.Release(); }
    }

    internal static long MeasureDatabaseDiskBytes()
    {
        long total = 0;
        foreach (var path in new[] { AppPaths.Database, AppPaths.Database + "-wal", AppPaths.Database + "-shm" })
        {
            try { if (File.Exists(path)) total += new FileInfo(path).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return total;
    }

    public sealed record UserDataBackupSummary(int SettingsCount, int HistoryCount, int FavoritesCount);

    private static readonly System.Text.Json.JsonSerializerOptions BackupJsonOptions = new(JsonUtil.Options)
    {
        WriteIndented = true
    };

    private sealed class UserDataBackupDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<HistoryEntry> History { get; set; } = [];
        public Dictionary<string, List<WatchedEpisode>> EpisodeHistory { get; set; } = new(StringComparer.Ordinal);
        public List<FavoriteEntry> Favorites { get; set; } = [];
    }

    /// <summary>
    /// Exports a portable user data snapshot (preferences, repositories, history, favorites, skip timings,
    /// search history, local folder list) while strictly excluding all encrypted credentials and session cookies.
    /// </summary>
    public async Task<UserDataBackupSummary> ExportUserDataBackupAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("备份路径不能为空。", nameof(destinationPath));
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var doc = new UserDataBackupDocument
        {
            ExportedAt = DateTimeOffset.UtcNow,
            History = await GetHistoryAsync(cancellationToken).ConfigureAwait(false),
            Favorites = await GetFavoritesAsync(cancellationToken).ConfigureAwait(false)
        };
        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var series in doc.History.Where(entry => entry.Kind == "Vod"))
            {
                var episodes = await ReadEpisodeHistoryAsync(connection, series.Id, cancellationToken).ConfigureAwait(false);
                if (episodes.Count > 0) doc.EpisodeHistory[series.Id] = episodes;
            }
        }
        foreach (var entry in doc.History)
        {
            var originalId = entry.Id;
            entry.Id = StripUrlCredentials(entry.Id);
            if (entry.Id != originalId && doc.EpisodeHistory.Remove(originalId, out var episodes))
                doc.EpisodeHistory[entry.Id] = episodes;
            entry.Picture = StripUrlCredentials(entry.Picture);
            entry.RequestJson = BackupMediaJson(entry.RequestJson);
        }
        foreach (var entry in doc.Favorites)
        {
            entry.Id = StripUrlCredentials(entry.Id);
            entry.Picture = StripUrlCredentials(entry.Picture);
            entry.DataJson = BackupMediaJson(entry.DataJson);
        }
        foreach (var (key, value) in _settings)
        {
            if (value is null || IsSensitiveCredentialKey(key)) continue;
            doc.Settings[key] = value;
        }
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var json = System.Text.Json.JsonSerializer.Serialize(doc, BackupJsonOptions);
        await File.WriteAllTextAsync(destinationPath, json, System.Text.Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return new UserDataBackupSummary(doc.Settings.Count, doc.History.Count, doc.Favorites.Count);
    }

    /// <summary>
    /// Imports a previously exported non-secret user data backup, skipping any sensitive credential keys
    /// so external JSON files can never overwrite local DPAPI secrets.
    /// </summary>
    public async Task<UserDataBackupSummary> ImportUserDataBackupAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("找不到备份文件。", sourcePath);
        if (new FileInfo(sourcePath).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("备份文件超过 16 MB 安全上限。");
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var json = await File.ReadAllTextAsync(sourcePath, System.Text.Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var doc = System.Text.Json.JsonSerializer.Deserialize<UserDataBackupDocument>(json, JsonUtil.Options)
            ?? throw new InvalidDataException("备份文件格式无效。");
        if (doc.SchemaVersion != 1)
            throw new InvalidDataException($"不支持的备份版本（Schema v{doc.SchemaVersion}）。");
        if (doc.Settings.Count > 4096 || doc.History.Count > 10_000 || doc.Favorites.Count > 10_000)
            throw new InvalidDataException("备份条目数量超过安全上限。");

        var settingsCount = 0;
        var historyCount = 0;
        var favoritesCount = 0;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            var appliedSettings = new List<(string Key, string Value)>();

            if (doc.Settings is { Count: > 0 })
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
                var pVal = cmd.Parameters.Add("$value", SqliteType.Text);
                foreach (var (key, value) in doc.Settings)
                {
                    if (string.IsNullOrWhiteSpace(key) || value is null || IsSensitiveCredentialKey(key) || IsUnsafeBackupSetting(key, value)) continue;
                    pKey.Value = key;
                    pVal.Value = value;
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    appliedSettings.Add((key, value));
                    settingsCount++;
                }
            }

            if (doc.History is { Count: > 0 })
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO history(id,title,picture,kind,subtitle,position,duration,updated,request)
                    VALUES($id,$title,$picture,$kind,$subtitle,$position,$duration,$updated,$request)
                    ON CONFLICT(id) DO UPDATE SET title=excluded.title,picture=excluded.picture,kind=excluded.kind,
                        subtitle=excluded.subtitle,position=excluded.position,duration=excluded.duration,
                        updated=excluded.updated,request=excluded.request
                    WHERE excluded.updated > history.updated
                    """;
                var pId = cmd.Parameters.Add("$id", SqliteType.Text);
                var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
                var pPic = cmd.Parameters.Add("$picture", SqliteType.Text);
                var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
                var pSub = cmd.Parameters.Add("$subtitle", SqliteType.Text);
                var pPos = cmd.Parameters.Add("$position", SqliteType.Integer);
                var pDur = cmd.Parameters.Add("$duration", SqliteType.Integer);
                var pUpd = cmd.Parameters.Add("$updated", SqliteType.Integer);
                var pReq = cmd.Parameters.Add("$request", SqliteType.Text);
                foreach (var entry in doc.History.Take(200))
                {
                    if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Title)) continue;
                    var originalId = entry.Id;
                    entry.Id = StripUrlCredentials(entry.Id);
                    entry.RequestJson = BackupMediaJson(entry.RequestJson);
                    if (await ReadLegacyEpisodeAsync(connection, entry.Id, transaction, cancellationToken).ConfigureAwait(false) is { } legacy)
                        await WriteEpisodeAsync(connection, transaction, entry.Id, legacy, recording: false, cancellationToken).ConfigureAwait(false);
                    pId.Value = entry.Id;
                    pTitle.Value = entry.Title;
                    pPic.Value = StripUrlCredentials(entry.Picture);
                    pKind.Value = string.IsNullOrWhiteSpace(entry.Kind) ? "Vod" : entry.Kind;
                    pSub.Value = entry.Subtitle ?? string.Empty;
                    pPos.Value = Math.Max(0, entry.PositionMs);
                    pDur.Value = Math.Max(0, entry.DurationMs);
                    pUpd.Value = entry.UpdatedAt.ToUnixTimeMilliseconds();
                    pReq.Value = BackupMediaJson(entry.RequestJson);
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    historyCount++;
                    if (CaptureLegacyEpisode(entry) is { } imported)
                        await WriteEpisodeAsync(connection, transaction, entry.Id, imported, recording: false, cancellationToken).ConfigureAwait(false);
                    if (doc.EpisodeHistory is { } allEpisodes && allEpisodes.TryGetValue(originalId, out var episodes) && episodes is not null)
                    {
                        foreach (var episode in episodes.Where(episode => episode is { Key.Length: > 0, Name: not null })
                            .OrderByDescending(episode => episode.UpdatedAt).Take(WatchedEpisode.RetentionLimit))
                            await WriteEpisodeAsync(connection, transaction, entry.Id, episode, recording: false, cancellationToken).ConfigureAwait(false);
                    }
                    await TrimEpisodeHistoryAsync(connection, transaction, entry.Id, cancellationToken).ConfigureAwait(false);
                }
            }

            if (doc.Favorites is { Count: > 0 })
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO favorites(id,title,picture,kind,subtitle,added,data)
                    VALUES($id,$title,$picture,$kind,$subtitle,$added,$data)
                    ON CONFLICT(id) DO UPDATE SET title=excluded.title,picture=excluded.picture,
                        kind=excluded.kind,subtitle=excluded.subtitle,data=excluded.data
                    """;
                var pId = cmd.Parameters.Add("$id", SqliteType.Text);
                var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
                var pPic = cmd.Parameters.Add("$picture", SqliteType.Text);
                var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
                var pSub = cmd.Parameters.Add("$subtitle", SqliteType.Text);
                var pAdd = cmd.Parameters.Add("$added", SqliteType.Integer);
                var pData = cmd.Parameters.Add("$data", SqliteType.Text);
                foreach (var entry in doc.Favorites.Take(200))
                {
                    if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Title)) continue;
                    entry.Id = StripUrlCredentials(entry.Id);
                    pId.Value = entry.Id;
                    pTitle.Value = entry.Title;
                    pPic.Value = StripUrlCredentials(entry.Picture);
                    pKind.Value = string.IsNullOrWhiteSpace(entry.Kind) ? "Vod" : entry.Kind;
                    pSub.Value = entry.Subtitle ?? string.Empty;
                    pAdd.Value = entry.AddedAt.ToUnixTimeMilliseconds();
                    pData.Value = BackupMediaJson(entry.DataJson);
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    favoritesCount++;
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (key, value) in appliedSettings)
                _settings[key] = value;
        }
        finally { _writeLock.Release(); }

        return new UserDataBackupSummary(settingsCount, historyCount, favoritesCount);
    }

    internal static string StripUrlCredentials(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        if (url.StartsWith("live:", StringComparison.Ordinal) || url.StartsWith("vod:", StringComparison.Ordinal))
        {
            var address = url.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
            if (address < 0) address = url.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
            if (address > 0) return url[..address] + StripUrlCredentials(url[address..]);
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return url;
        var rawQuery = uri.Query.TrimStart('?');
        var parts = rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        var removed = uri.UserInfo.Length > 0;
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            var key = Uri.UnescapeDataString(eq >= 0 ? part[..eq] : part);
            if (key.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("x-emby-token", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("x-mediabrowser-token", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("access_token", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("token", StringComparison.OrdinalIgnoreCase))
            {
                removed = true;
                continue;
            }
            kept.Add(part);
        }
        if (!removed) return url;
        var builder = new UriBuilder(uri)
        {
            Query = kept.Count > 0 ? string.Join("&", kept) : string.Empty,
            UserName = string.Empty,
            Password = string.Empty
        };
        if (builder.Uri.IsDefaultPort) builder.Port = -1;
        return builder.Uri.AbsoluteUri;
    }

    private static string BackupMediaJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        try
        {
            if (JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is not JsonObject item) return "{}";
            var changed = SanitizeObject(item);
            return changed ? item.ToJsonString() : json;
        }
        catch (JsonException) { return "{}"; }
        catch (ArgumentException) { return "{}"; }

        static bool SanitizeObject(JsonObject obj)
        {
            var changed = RemovePrivateHeaders(obj);
            foreach (var key in obj.Select(pair => pair.Key).ToArray())
            {
                if (obj[key] is JsonValue val && val.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
                {
                    var cleaned = StripUrlCredentials(raw);
                    if (!string.Equals(cleaned, raw, StringComparison.Ordinal))
                    {
                        obj[key] = cleaned;
                        changed = true;
                    }
                }
                else if (obj[key] is JsonObject nested) changed |= SanitizeObject(nested);
                else if (obj[key] is JsonArray array) changed |= SanitizeArray(array);
            }
            return changed;
        }

        static bool SanitizeArray(JsonArray array)
        {
            var changed = false;
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is JsonObject obj) changed |= SanitizeObject(obj);
                else if (array[i] is JsonArray nested) changed |= SanitizeArray(nested);
                else if (array[i] is JsonValue value && value.TryGetValue<string>(out var raw))
                {
                    var cleaned = StripUrlCredentials(raw);
                    if (cleaned != raw) { array[i] = cleaned; changed = true; }
                }
            }
            return changed;
        }

        static bool RemovePrivateHeaders(JsonObject item)
        {
            if (item["headers"] is not JsonObject headers) return false;
            var publicHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "User-Agent", "Accept", "Accept-Language", "Referer", "Referrer", "Origin" };
            var removed = headers.Select(pair => pair.Key).Where(key => !publicHeaders.Contains(key)).ToArray();
            foreach (var key in removed) headers.Remove(key);
            return removed.Length > 0;
        }
    }

    public static string GetVodId(string siteKey, string vodId) => $"vod:{siteKey}:{vodId}";
    public static string GetLiveId(string url) => $"live:{url}";
    public static string GetRequestId(PlaybackRequest request) => request.Kind == PlaybackKind.Vod
        ? GetVodId(request.SiteKey, request.VodId)
        : GetLiveId(request.Url);

    /// <summary>
    /// Removes expired metadata cache rows in the background so tv.db remains compact over long-term usage.
    /// Keeps stale vod.home:* entries for up to 7 days past expiry so offline cold-start fallback stays fast.
    /// </summary>
    public async Task<int> PruneExpiredMetadataAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var homeCutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
            command.CommandText = """
                DELETE FROM metadata
                WHERE (key NOT LIKE 'vod.home:%' AND expires < $now)
                   OR (key LIKE 'vod.home:%' AND expires < $homeCutoff)
                """;
            command.Parameters.AddWithValue("$now", now);
            command.Parameters.AddWithValue("$homeCutoff", homeCutoff);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { CheckpointWalSynchronously(); } catch { }
        try { SqliteConnection.ClearAllPools(); } catch { }
        // Keep _writeLock/_initLock undisposed so any late shutdown background write unwinds cleanly without ODE.
    }

    /// <summary>
    /// Checkpoints WAL pages back into the main database file cleanly on shutdown / crash recovery
    /// so portable folders and abrupt exits never lose recent playback history.
    /// </summary>
    internal void CheckpointWalSynchronously()
    {
        if (!_initialized) return;
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout=1000; PRAGMA wal_checkpoint(PASSIVE);";
            cmd.ExecuteNonQuery();
        }
        catch (Exception) { }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var timeout = connection.CreateCommand();
            timeout.CommandText = "PRAGMA busy_timeout=3000; PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-3000; PRAGMA temp_store=MEMORY;";
            await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
