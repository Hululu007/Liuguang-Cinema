using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TV.Models;
using TV.Services.Link;
using TV.Services.Playback;

namespace TV.Services.Persistence;

public sealed partial class DatabaseService
{
    // Same logical key, value and millisecond revision as the encrypted Android
    // vault. Only the in-memory compatibility view uses historic Windows names.
    private sealed record ChoiceRecord(string Value, long At);
    private readonly Dictionary<string,ChoiceRecord> _choices = new(StringComparer.Ordinal);
    private const string FontNames = "ui.localFontNames";
    private static readonly JsonSerializerOptions ChoiceJson = new(JsonSerializerDefaults.Web) { MaxDepth = 4 };
    private static long NextChoiceRevision(long previous)
    {
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return previous>=now && previous<now+60000 ? previous+1 : now;
    }

    private static string? LocalValue(string id, string value)
    {
        var portable=LinkSyncPolicy.Preference(id,value,false);
        if (portable!=null || id!="dm.rules" || value.Length>131072) return portable;
        // A valid desktop expression may exceed the portable regex subset.
        // Keep its original value and revision, but never put it on the link.
        try { return DanmakuBlockList.TryNormalize(DanmakuBlockList.Deserialize(value),out _,out _) ? value : null; }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return null; }
    }

    private void PublishChoice(string id, ChoiceRecord record)
    {
        if (LinkedChoices.Setting(id) is not { } setting) return;
        var value=record.Value;
        if (value==LinkedChoices.Reset && id=="scale" && _settings.ContainsKey(TypePreferences.StorageKey))
            value="1";
        var native=LinkSyncPolicy.Preference(id,value,true,_settings.GetValueOrDefault(setting));
        if (native!=null) _choices[id]=record;
        else if (id=="dm.rules" && LocalValue(id,value)!=null)
        {
            _choices.Remove(id);
            native=value;
        }
        else return;
        if (native==LinkedChoices.Reset) _settings.TryRemove(setting,out _);
        else _settings[setting]=native;
        _settings[LinkSyncPolicy.ClockKey(setting)]=record.At.ToString(CultureInfo.InvariantCulture);
    }

    private async Task ReadChoicesAsync(SqliteConnection db, CancellationToken token)
    {
        var existing=_settings.Keys.Where(k => k.StartsWith(LinkedChoices.Prefix,StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if (_settings.TryRemove(FontNames,out var fontNames) && fontNames!=null)
            _settings[TypePreferences.StorageKey]=fontNames;
        foreach (var storage in existing)
        {
            if (!_settings.TryRemove(storage,out var json) || json is null) continue;
            var id=storage[LinkedChoices.Prefix.Length..];
            try
            {
                if (JsonSerializer.Deserialize<ChoiceRecord>(json,ChoiceJson) is { At: >0, Value: not null } record)
                    PublishChoice(id,record);
            }
            catch (JsonException) { Diagnostics.Log("已跳过格式损坏的偏好记录。"); }
        }
        var changes=new Dictionary<string,string>(StringComparer.Ordinal);
        var remove=new HashSet<string>(StringComparer.Ordinal);
        void Migrate(string setting, string value)
        {
            if (LinkedChoices.Key(setting) is not { } id || existing.Contains(LinkedChoices.Prefix+id) ||
                LocalValue(id,value)==null) return;
            var clock=LinkSyncPolicy.ClockKey(setting);
            changes[setting]=value;
            changes[clock]=long.TryParse(_settings.GetValueOrDefault(clock),out var stamp) && stamp>0
                ? stamp.ToString(CultureInfo.InvariantCulture) : "1";
            remove.Add(setting);
            remove.Add(clock);
        }
        foreach (var (name,raw) in _settings)
            if (!string.IsNullOrEmpty(raw)) Migrate(name,raw);
        if (_settings.GetValueOrDefault("playback.danmaku") is { Length: >0 } legacy)
        {
            try
            {
                if (JsonSerializer.Deserialize<DanmakuPreferences>(legacy) is { } prefs)
                {
                    var fields=DanmakuSettings.Encode(prefs.Normalize());
                    foreach (var field in fields) Migrate(field.Key,field.Value);
                    if (fields.All(f => LinkedChoices.Key(f.Key) is { } id && LocalValue(id,f.Value)!=null))
                        remove.Add("playback.danmaku");
                }
            }
            catch (JsonException) { Diagnostics.Log("已保留无法迁移的旧弹幕设置。"); }
        }
        if (_settings.GetValueOrDefault("playback.danmaku.disabledSources") is { } disabled)
        {
            var ids=disabled.Split(',',StringSplitOptions.TrimEntries);
            foreach (var key in LinkedChoices.Settings.Keys.Where(k=>k.StartsWith("dm.provider.",StringComparison.Ordinal)))
                Migrate(key,ids.Contains(key["dm.provider.".Length..],StringComparer.OrdinalIgnoreCase) ? "false" : "true");
            remove.Add("playback.danmaku.disabledSources");
        }
        if (changes.Count==0 && remove.Count==0) return;
        await using var transaction=db.BeginTransaction();
        await PersistSettingsAsync(db,transaction,changes,token).ConfigureAwait(false);
        await RemoveRowsAsync(db,transaction,remove,token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        foreach (var name in remove) _settings.TryRemove(name,out _);
        PublishSettings(changes);
    }

    private Dictionary<string,string> ChangedSettings(IEnumerable<(string Key,string Value)> entries)
    {
        var changes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var (setting,value) in entries)
        {
            changes[setting]=value;
            if (!LinkSyncPolicy.IsPreference(setting) ||
                !LinkSyncPolicy.Changed(setting,_settings.GetValueOrDefault(setting),value)) continue;
            changes[LinkSyncPolicy.ClockKey(setting)]=NextChoiceRevision(Revision(setting))
                .ToString(CultureInfo.InvariantCulture);
        }
        return changes;
    }

    private long Revision(string setting) =>
        long.TryParse(_settings.GetValueOrDefault(LinkSyncPolicy.ClockKey(setting)),out var stamp) ? stamp : 0;

    private ChoiceRecord? RecordFor(string setting, string value, IReadOnlyDictionary<string,string> changes)
    {
        if (LinkedChoices.Key(setting) is not { } id ||
            LocalValue(id,value) is not { } canonical) return null;
        var clock=LinkSyncPolicy.ClockKey(setting);
        var at=long.TryParse(changes.GetValueOrDefault(clock),out var incoming) ? incoming :
            Math.Max(1,Revision(setting));
        return new(canonical,at);
    }

    private static async Task RemoveRowsAsync(SqliteConnection db,SqliteTransaction transaction,
        IEnumerable<string> keys,CancellationToken token)
    {
        await using var command=db.CreateCommand();
        command.Transaction=transaction;
        command.CommandText="DELETE FROM settings WHERE key=$key";
        var key=command.Parameters.Add("$key",SqliteType.Text);
        foreach (var name in keys)
        {
            key.Value=name;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private async Task PersistSettingsAsync(SqliteConnection db, SqliteTransaction transaction,
        IReadOnlyDictionary<string,string> changes,CancellationToken token)
    {
        await using var command=db.CreateCommand();
        command.Transaction=transaction;
        command.CommandText="INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        var key=command.Parameters.Add("$key",SqliteType.Text);
        var data=command.Parameters.Add("$value",SqliteType.Text);
        async Task Write(string name,string value)
        {
            key.Value=name;
            data.Value=value;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        foreach (var (setting,value) in changes)
        {
            if (setting.StartsWith("link.at.",StringComparison.Ordinal)) continue;
            if (LinkedChoices.Key(setting) is { } id && RecordFor(setting,value,changes) is { } record)
            {
                if (id=="scale" && value!=LinkedChoices.Reset && JsonNode.Parse(value) is JsonObject local)
                {
                    local.Remove("Scale");
                    await Write(FontNames,local.ToJsonString()).ConfigureAwait(false);
                }
                await Write(LinkedChoices.Prefix+id,JsonSerializer.Serialize(record,ChoiceJson)).ConfigureAwait(false);
            }
            else if (!setting.StartsWith(LinkedChoices.Prefix,StringComparison.Ordinal))
                await Write(setting,value).ConfigureAwait(false);
        }
    }

    internal async Task<bool> PromoteTimingAsync(string oldKey,string key,string value,CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_choices.ContainsKey(key) || !_settings.ContainsKey(oldKey)) return false;
            var changes=new Dictionary<string,string>(StringComparer.Ordinal) { [key]=value,[LinkSyncPolicy.ClockKey(key)]="1" };
            await using var db=await OpenAsync(token).ConfigureAwait(false);
            await using var transaction=db.BeginTransaction();
            await PersistSettingsAsync(db,transaction,changes,token).ConfigureAwait(false);
            await RemoveRowsAsync(db,transaction,[oldKey],token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            _settings.TryRemove(oldKey,out _);
            PublishSettings(changes);
            LinkChanged?.Invoke();
            return true;
        }
        finally { _writeLock.Release(); }
    }

    internal event Action<string>? EpisodeOrderChanged;
    // Notification runs under the commit lock. Observers dispatch to the UI
    // queue and read the completed snapshot there, never re-enter the store.
    internal event Action<IReadOnlyList<string>>? PreferencesChanged;

    internal async Task SaveEpisodeOrderAsync(EpisodeOrderTarget target,string? code,CancellationToken token=default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous=_settings.GetValueOrDefault(target.Work);
            var revised=target.Update(previous,code);
            if (previous==revised) return;
            if (revised==null)
            {
                await DeleteStoredAsync([target.Work],token).ConfigureAwait(false);
                if (!LinkSyncPolicy.IsPreference(target.Work)) EpisodeOrderChanged?.Invoke(target.Work);
                return;
            }
            var changes=ChangedSettings([(target.Work,revised)]);
            await using var db=await OpenAsync(token).ConfigureAwait(false);
            await using var transaction=db.BeginTransaction();
            await PersistSettingsAsync(db,transaction,changes,token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            PublishSettings(changes);
            if (LinkSyncPolicy.IsPreference(target.Work)) LinkChanged?.Invoke();
        }
        finally { _writeLock.Release(); }
    }

    private void PublishSettings(IReadOnlyDictionary<string,string> changes)
    {
        List<string>? notified = null;
        foreach (var (setting,value) in changes)
        {
            if (setting.StartsWith("link.at.",StringComparison.Ordinal)) continue;
            if (LinkedChoices.Key(setting) is { } id && RecordFor(setting,value,changes) is { } record)
            {
                if (PreferencesChanged != null && _settings.GetValueOrDefault(setting) != value)
                    (notified ??= []).Add(setting);
                if (id=="scale" && value!=LinkedChoices.Reset) _settings[setting]=value;
                PublishChoice(id,record);
            }
            else _settings[setting]=value;
            if (setting.StartsWith(LinkedChoices.Orders,StringComparison.Ordinal) ||
                setting.StartsWith("local.order.",StringComparison.Ordinal)) EpisodeOrderChanged?.Invoke(setting);
        }
        if (notified != null) PreferencesChanged?.Invoke(notified);
    }

    internal async Task<List<SyncItem>> LinkedPreferencesAsync(CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return _choices.Select(item => new SyncItem((int)LinkScope.Preferences,item.Key,item.Value.At,Value:item.Value.Value)).ToList();
        }
        finally { _writeLock.Release(); }
    }
}
