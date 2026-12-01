namespace TV.Models;

public sealed record DownloadEntry(string FilePath, string Title, string Episode);

public sealed class HistoryEntry
{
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
    public string WatchedEpisodeLabel
    {
        get
        {
            try
            {
                if (ReadRequest() is not { Kind: PlaybackKind.Vod } request || request.EpisodeIndex < 0) return string.Empty;
                var line = request.Lines.ElementAtOrDefault(request.LineIndex);
                if (line is null || request.EpisodeIndex >= line.Episodes.Count) return string.Empty;
                var name = line.Episodes[request.EpisodeIndex].Name.Trim();
                return name.Length > 0 ? $"看到 {name}" : $"看到第 {request.EpisodeIndex + 1} 集";
            }
            catch (System.Text.Json.JsonException) { return string.Empty; }
        }
    }

    internal PlaybackRequest? ReadRequest() => System.Text.Json.JsonSerializer.Deserialize<PlaybackRequest>(RequestJson, JsonUtil.Options);

    public string? LocalMediaPath
    {
        get
        {
            if (!Id.StartsWith("vod:local:", StringComparison.Ordinal)) return null;
            var path = Id[10..];
            return Path.IsPathFullyQualified(path) && !new Uri(path).IsUnc ? path : null;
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
