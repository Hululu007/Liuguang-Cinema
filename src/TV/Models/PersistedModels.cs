using System.Text.RegularExpressions;

namespace TV.Models;

public sealed record DownloadEntry(string FilePath, string Title, string Episode);

public sealed partial class HistoryEntry
{
    private string? _cachedRequestJson;
    private string? _cachedEpisodeLabel;
    private WeakReference<PlaybackRequest>? _preparedRequest;

    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Picture { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string RequestJson { get; set; } = string.Empty;
    public double Progress => DurationMs > 0 ? Math.Clamp(PositionMs * 100d / DurationMs, 0, 100) : 0;
    public bool HasProgress => DurationMs > 0;
    public bool IsCompleted => PositionMs > 0 && DurationMs > 0 &&
        PositionMs >= Math.Max(DurationMs - 3000, DurationMs * 0.95);

    internal PlaybackRequest? CreateResumeRequest()
    {
        if (ReadRequest() is not { } request) return null;
        request.StartPositionMs = ResumePosition(PositionMs, DurationMs);
        request.KnownDurationMs = DurationMs;
        request.PreserveRequestedPosition = true;
        request.RecoverMissingSource = true;
        return request;
    }

    internal static long ResumePosition(long positionMs, long durationMs)
    {
        var maxTimeMs = TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond;
        var position = Math.Clamp(positionMs, 0, maxTimeMs);
        return position >= durationMs && durationMs > 0 ? durationMs - Math.Min(1000, durationMs / 2) : position;
    }

    public string ProgressLabel
    {
        get
        {
            if (!Id.StartsWith("vod:local:", StringComparison.Ordinal)) return WatchedEpisodeLabel;
            if (PositionMs <= 0 || IsCompleted) return "";
            static string Time(long ms)
            {
                var seconds = ms / 1000;
                return seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" :
                    $"{seconds / 60:00}:{seconds % 60:00}";
            }
            return DurationMs > 0 ? $"{Time(PositionMs)} / {Time(DurationMs)}" : Time(PositionMs);
        }
    }

    public string WatchedEpisodeLabel
    {
        get
        {
            if (string.Equals(_cachedRequestJson, RequestJson, StringComparison.Ordinal) && _cachedEpisodeLabel is not null)
                return _cachedEpisodeLabel;
            var computed = ComputeWatchedEpisodeLabel();
            _cachedRequestJson = RequestJson;
            _cachedEpisodeLabel = computed;
            return computed;
        }
    }

    private string ComputeWatchedEpisodeLabel()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(RequestJson)) return string.Empty;
            _preparedRequest = null;
            if (DeserializeRequest() is not { Kind: PlaybackKind.Vod } request || request.EpisodeIndex < 0) return string.Empty;
            // Transfer the parsed graph to the first reader at most once. A
            // history list must not pin every series or share mutable lines.
            _preparedRequest = new(request);
            var line = request.Lines.ElementAtOrDefault(request.LineIndex);
            if (line is not null && request.EpisodeIndex < line.Episodes.Count)
            {
                var name = line.Episodes[request.EpisodeIndex].Name.Trim();
                if (name.Length > 0)
                    return name.StartsWith("看到", StringComparison.Ordinal) ? name : $"看到 {name}";
                return $"看到第 {request.EpisodeIndex + 1} 集";
            }

            // Fallback for single-item series files (Emby/Jellyfin/NAS/local S01E05 / 第05集 / EP05)
            var candidate = !string.IsNullOrWhiteSpace(Subtitle) ? Subtitle : Title;
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                var cn = ChineseEpisodePattern().Match(candidate);
                if (cn.Success) return $"看到 {cn.Value.Trim()}";
                var se = SeasonEpisodePattern().Match(candidate);
                if (se.Success) return $"看到 {se.Value.ToUpperInvariant()}";
                var ep = EpTokenPattern().Match(candidate);
                if (ep.Success) return $"看到 EP{ep.Groups[1].Value}";
            }
            return string.Empty;
        }
        catch (System.Text.Json.JsonException) { return string.Empty; }
    }

    [GeneratedRegex(@"第\s*\d{1,4}\s*[集话話期回]", RegexOptions.Compiled)]
    private static partial Regex ChineseEpisodePattern();

    [GeneratedRegex(@"\bS\d{1,2}E\d{1,3}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SeasonEpisodePattern();

    [GeneratedRegex(@"\b(?:EP|E)(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EpTokenPattern();

    private PlaybackRequest? DeserializeRequest() => System.Text.Json.JsonSerializer.Deserialize<PlaybackRequest>(RequestJson, JsonUtil.Options);

    internal PlaybackRequest? ReadRequest() =>
        Interlocked.Exchange(ref _preparedRequest, null) is { } prepared &&
        string.Equals(_cachedRequestJson, RequestJson, StringComparison.Ordinal) &&
        prepared.TryGetTarget(out var request) ? request : DeserializeRequest();

    public string? LocalMediaPath
    {
        get
        {
            if (!Id.StartsWith("vod:local:", StringComparison.Ordinal)) return null;
            var path = Id[10..];
            return TV.Services.Library.LocalMediaArtwork.IsDiskPath(path) ? path : null;
        }
    }
}

public sealed class FavoriteEntry
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Picture { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; }
    public string DataJson { get; set; } = string.Empty;
}

public sealed class MetadataCacheEntry
{
    public string CacheKey { get; set; } = string.Empty;
    public string Json { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}
