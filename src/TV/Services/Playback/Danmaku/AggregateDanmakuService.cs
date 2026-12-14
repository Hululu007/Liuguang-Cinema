using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Playback;

/// <summary>聚合弹幕源的匹配结果（标题、分集与弹幕内容）。</summary>
public sealed record AggregateDanmakuResult(string SourceName, string Title, string EpisodeTitle, DanmakuEntry[] Comments);

public sealed record AggregateSourceHealth(
    string SourceId,
    string DisplayName,
    bool Enabled,
    int ConsecutiveFailures,
    DateTimeOffset? CooldownUntil,
    string LastStatus,
    double LastLatencyMs,
    DateTimeOffset? LastCheckedAt)
{
    public bool IsIsolated => CooldownUntil is { } until && until > DateTimeOffset.UtcNow;
}

internal sealed record AggregateSeries(string Id, string Title, int? Season, string? Year);

internal sealed record AggregateEpisode(string Id, string Title, int? Number);

/// <summary>
/// 「其他聚合」类弹幕源契约：按节目标题搜索 → 选择分集 → 拉取弹幕。
/// </summary>
internal interface IAggregateDanmakuSource
{
    string Id { get; }
    string DisplayName { get; }
    Task<AggregateDanmakuResult> MatchAndLoadAsync(MediaIdentity identity, string episodeName, int episodeIndex, CancellationToken token);
}

/// <summary>聚合弹幕源编排器：支持源开关持久化、健康监控与连续故障隔离、优先级保序并发匹配。</summary>
public sealed class AggregateDanmakuService : IDisposable
{
    public const string DisabledSourcesSettingKey = "playback.danmaku.disabledSources";
    private const int FailureIsolationThreshold = 3;
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PerSourceBudget = TimeSpan.FromSeconds(8);

    private sealed class HealthState
    {
        public int ConsecutiveFailures;
        public DateTimeOffset? CooldownUntil;
        public string LastStatus = "未检测";
        public double LastLatencyMs;
        public DateTimeOffset? LastCheckedAt;
    }

    private readonly IAggregateDanmakuSource[] _sources;
    private readonly DatabaseService? _database;
    private readonly ConcurrentDictionary<string, HealthState> _health = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _sourceToggleGate = new(1, 1);
    private volatile HashSet<string> _disabledIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _disabledLoaded;

    public AggregateDanmakuService(SourceHttpClient http, DatabaseService? database = null)
        : this(
            [
                new TencentDanmakuSource(http),
                new IqiyiDanmakuSource(http),
                new AiyifanDanmakuSource(http),
                new RenrenDanmakuSource(http)
            ],
            database)
    {
    }

    internal AggregateDanmakuService(IAggregateDanmakuSource[] sources, DatabaseService? database = null)
    {
        _sources = sources;
        _database = database;
        foreach (var source in _sources)
            _health[source.Id] = new HealthState();
    }

    public void Dispose()
    {
        foreach (var source in _sources)
            (source as IDisposable)?.Dispose();
        _sourceToggleGate.Dispose();
    }

    public IReadOnlyList<string> SourceNames => _sources.Select(source => source.DisplayName).ToArray();
    public IReadOnlyList<(string Id, string DisplayName)> SourceDescriptors =>
        _sources.Select(source => (source.Id, source.DisplayName)).ToArray();

    public async Task<IReadOnlySet<string>> GetDisabledSourcesAsync(CancellationToken token = default)
    {
        if (_disabledLoaded || _database is null) return _disabledIds;
        var raw = await _database.GetSettingAsync(DisabledSourcesSettingKey, token).ConfigureAwait(false);
        _disabledIds = ParseDisabledIds(raw);
        _disabledLoaded = true;
        return _disabledIds;
    }

    public async Task SetSourceEnabledAsync(string sourceId, bool enabled, CancellationToken token = default)
    {
        // The read-modify-write is not atomic on its own: concurrent rapid toggles of
        // different sources can each read the same old set and overwrite the other.
        await _sourceToggleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = new HashSet<string>(await GetDisabledSourcesAsync(token).ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
            if (enabled) current.Remove(sourceId);
            else current.Add(sourceId);
            _disabledIds = current;
            _disabledLoaded = true;
            if (_database is not null)
                await _database.SetSettingAsync(DisabledSourcesSettingKey, string.Join(',', current.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase)), token)
                    .ConfigureAwait(false);
        }
        finally
        {
            _sourceToggleGate.Release();
        }
    }

    public IReadOnlyList<AggregateSourceHealth> GetHealthSnapshot()
    {
        var result = new List<AggregateSourceHealth>(_sources.Length);
        foreach (var source in _sources)
        {
            var state = _health.GetOrAdd(source.Id, _ => new HealthState());
            lock (state)
            {
                result.Add(new AggregateSourceHealth(
                    source.Id,
                    source.DisplayName,
                    !_disabledIds.Contains(source.Id),
                    state.ConsecutiveFailures,
                    state.CooldownUntil,
                    state.LastStatus,
                    state.LastLatencyMs,
                    state.LastCheckedAt));
            }
        }
        return result;
    }

    public void ResetHealth()
    {
        foreach (var state in _health.Values)
        {
            lock (state)
            {
                state.ConsecutiveFailures = 0;
                state.CooldownUntil = null;
                state.LastStatus = "已重置";
            }
        }
    }

    public Task<AggregateDanmakuResult> MatchAsync(string title, string episodeName, int episodeIndex,
        string? year = null, string? typeName = null, CancellationToken token = default) =>
        MatchAsync(title, episodeName, episodeIndex, year, typeName, bypassHealthCooldown: false, token);

    public async Task<AggregateDanmakuResult> MatchAsync(string title, string episodeName, int episodeIndex,
        string? year, string? typeName, bool bypassHealthCooldown, CancellationToken token = default)
    {
        var identity = MediaMatching.Parse(title, episodeName, episodeIndex, year, typeName);
        var disabled = await GetDisabledSourcesAsync(token).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        var candidates = new List<IAggregateDanmakuSource>(_sources.Length);
        var skipped = new List<string>();
        foreach (var source in _sources)
        {
            if (disabled.Contains(source.Id))
                continue;
            if (!bypassHealthCooldown && IsInCooldown(source.Id, now))
            {
                skipped.Add($"{source.DisplayName}：异常冷却中");
                continue;
            }
            candidates.Add(source);
        }

        if (candidates.Count == 0)
        {
            if (skipped.Count > 0)
                throw new DanmakuSourceUnavailableException("聚合弹幕源均处于故障隔离期，稍后将自动重试。 " + string.Join("；", skipped));
            throw new DanmakuNotMatchedException("所有聚合弹幕源均已在设置中关闭。");
        }

        // Launch all enabled healthy aggregate sources in parallel with a bounded per-source deadline,
        // then evaluate outcomes in configured priority order so the highest-priority valid hit wins
        // without waiting serially for failing sources.
        var groupCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var tasks = candidates.Select(source => RunSourceAsync(source, identity, episodeName, episodeIndex, groupCts.Token)).ToArray();

        try
        {
            var failures = new List<string>(skipped);
            var hadTransientError = skipped.Count > 0;
            for (var i = 0; i < tasks.Length; i++)
            {
                var outcome = await tasks[i].ConfigureAwait(false);
                if (outcome.Result is { } hit)
                {
                    await groupCts.CancelAsync().ConfigureAwait(false);
                    return hit;
                }
                if (outcome.TransientError) hadTransientError = true;
                if (!string.IsNullOrEmpty(outcome.FailureReason)) failures.Add(outcome.FailureReason);
            }

            token.ThrowIfCancellationRequested();
            var summary = string.Join("；", failures);
            if (hadTransientError) throw new DanmakuSourceUnavailableException("部分聚合弹幕源暂不可用。 " + summary);
            throw new DanmakuNotMatchedException("未在聚合弹幕源中找到匹配节目。 " + summary);
        }
        finally
        {
            await groupCts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (Exception ex) { Diagnostics.Log("聚合弹幕源收尾失败: " + ex.GetType().Name); }
            groupCts.Dispose();
        }
    }

    private sealed record SourceOutcome(AggregateDanmakuResult? Result, string FailureReason, bool TransientError);

    private async Task<SourceOutcome> RunSourceAsync(
        IAggregateDanmakuSource source,
        MediaIdentity identity,
        string episodeName,
        int episodeIndex,
        CancellationToken groupToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(groupToken);
        budget.CancelAfter(PerSourceBudget);
        try
        {
            var result = await source.MatchAndLoadAsync(identity, episodeName, episodeIndex, budget.Token).ConfigureAwait(false);
            RecordHealthy(source.Id, $"命中（{result.Comments.Length} 条）", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return new SourceOutcome(result, string.Empty, false);
        }
        catch (OperationCanceledException) when (groupToken.IsCancellationRequested)
        {
            return new SourceOutcome(null, string.Empty, false);
        }
        catch (OperationCanceledException)
        {
            var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            RecordFailure(source.Id, "请求超时", ms);
            Diagnostics.Log($"聚合弹幕源 {source.Id} 超时 ({ms:F0}ms)");
            return new SourceOutcome(null, $"{source.DisplayName}：响应超时", true);
        }
        catch (DanmakuNotMatchedException ex)
        {
            RecordHealthy(source.Id, "无匹配分集", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return new SourceOutcome(null, $"{source.DisplayName}：{ex.Message}", false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Xml.XmlException or InvalidDataException or JsonException or TimeoutException or InvalidOperationException)
        {
            var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            RecordFailure(source.Id, ex.GetType().Name, ms);
            Diagnostics.Log($"聚合弹幕源 {source.Id} 失败: {ex.GetType().Name} {ex.Message}");
            return new SourceOutcome(null, $"{source.DisplayName}：服务暂不可用（{ex.GetType().Name}）", true);
        }
    }

    private bool IsInCooldown(string sourceId, DateTimeOffset now)
    {
        if (!_health.TryGetValue(sourceId, out var state)) return false;
        lock (state) return state.CooldownUntil is { } until && until > now;
    }

    private void RecordHealthy(string sourceId, string status, double latencyMs)
    {
        var state = _health.GetOrAdd(sourceId, _ => new HealthState());
        lock (state)
        {
            state.ConsecutiveFailures = 0;
            state.CooldownUntil = null;
            state.LastStatus = status;
            state.LastLatencyMs = latencyMs;
            state.LastCheckedAt = DateTimeOffset.UtcNow;
        }
    }

    private void RecordFailure(string sourceId, string reason, double latencyMs)
    {
        var state = _health.GetOrAdd(sourceId, _ => new HealthState());
        lock (state)
        {
            state.ConsecutiveFailures++;
            state.LastStatus = $"异常 ({reason})";
            state.LastLatencyMs = latencyMs;
            state.LastCheckedAt = DateTimeOffset.UtcNow;
            if (state.ConsecutiveFailures >= FailureIsolationThreshold)
                state.CooldownUntil = DateTimeOffset.UtcNow + FailureCooldown;
        }
    }

    private static HashSet<string> ParseDisabledIds(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(part);
        return set;
    }
}

/// <summary>聚合源共用的标题评分与分集挑选逻辑（与 B 站、弹弹play 匹配同源）。</summary>
internal static class AggregateDanmakuMatching
{
    public const double MinTitleRelevanceScore = 420;
    public const double MinAcceptedScore = 420;
    public const double StrongMatchScore = 1100;

    public static double ScoreSeries(MediaIdentity identity, string candidateTitle, out int? candidateSeason,
        string? candidateYear = null, string? candidateType = null)
    {
        var wantedSeason = identity.SeasonNumber ?? 1;
        var titleScore = DanDanPlayService.ComputeTitleRelevance(identity, candidateTitle, out candidateSeason);
        if (titleScore < MinTitleRelevanceScore) return 0;

        var score = titleScore + ((candidateSeason ?? 1) == wantedSeason ? 300 : -400);

        if (identity.Year.HasValue && !string.IsNullOrWhiteSpace(candidateYear) &&
            int.TryParse(candidateYear.Trim()[..Math.Min(4, candidateYear.Trim().Length)],
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedYear) &&
            parsedYear is >= 1920 and <= 2099)
        {
            var diff = Math.Abs(parsedYear - identity.Year.Value);
            if (diff == 0) score += 120;
            else if (diff >= 3) score -= 140;
        }

        if (!string.IsNullOrWhiteSpace(candidateType))
        {
            var isCandMovie = candidateType.Contains("电影", StringComparison.OrdinalIgnoreCase) ||
                              candidateType.Contains("剧场", StringComparison.OrdinalIgnoreCase);
            if (identity.IsMovie && isCandMovie) score += 120;
            else if (!identity.IsMovie && isCandMovie && identity.EpisodeNumber is >= 2) score -= 160;
        }

        return score >= MinAcceptedScore ? score : 0;
    }

    /// <summary>按集号/标题挑选分集；特殊集（PV/OVA/预告等）在不匹配特殊标签时被排除。</summary>
    public static AggregateEpisode? SelectEpisode(IReadOnlyList<AggregateEpisode> episodes, MediaIdentity identity,
        string episodeName, int episodeIndex)
    {
        if (episodes.Count == 0) return null;
        var normal = episodes.Where(ep => !MediaMatching.IsSpecialEpisodeTitle(ep.Title)).ToArray();
        var pool = identity.SpecialTag is null && normal.Length > 0 ? normal : episodes;
        if (identity.IsMovie && !identity.EpisodeNumber.HasValue) return pool[0];
        var wanted = identity.EpisodeNumber ?? MediaMatching.EpisodeNumber(episodeName) ?? (episodeIndex >= 0 ? episodeIndex + 1 : 1);
        foreach (var episode in pool)
            if ((episode.Number.HasValue && episode.Number.Value == wanted) || MediaMatching.EpisodeNumber(episode.Title) == wanted)
                return episode;
        var ordered = pool.Where(ep => ep.Number.HasValue).OrderBy(ep => ep.Number!.Value).ToArray();
        if (ordered.Length > 0)
        {
            if (wanted >= 1 && wanted <= ordered.Length) return ordered[wanted - 1];
            return episodeIndex >= 0 && episodeIndex < ordered.Length ? ordered[episodeIndex] : ordered[0];
        }
        return episodeIndex >= 0 && episodeIndex < pool.Count ? pool[episodeIndex] : pool[0];
    }

    public static bool TryParseColor(string? raw, out uint rgb)
    {
        rgb = 0xFFFFFF;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var value = raw.Trim().TrimStart('#');
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        if (value.Length is 6 && value.All(char.IsAsciiHexDigit) && uint.TryParse(value, NumberStyles.HexNumber, null, out rgb))
            return true;
        rgb = 0xFFFFFF;
        return false;
    }

    public static DanmakuMode ModeOf(int? raw) => raw switch
    {
        4 => DanmakuMode.Bottom,
        5 => DanmakuMode.Top,
        6 => DanmakuMode.Reverse,
        _ => DanmakuMode.Scroll
    };
}
