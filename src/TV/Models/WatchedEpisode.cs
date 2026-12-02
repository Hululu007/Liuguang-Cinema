using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TV.Models;

internal sealed partial record WatchedEpisode(
    string Key, string Name, int LineIndex, int EpisodeIndex, long PositionMs, long DurationMs, DateTimeOffset UpdatedAt)
{
    internal const int RetentionLimit = 30;

    internal static string? GetKey(PlaybackRequest request)
    {
        // Local files and media-server episodes already have distinct history IDs.
        if (request.Kind != PlaybackKind.Vod || request.SiteKey == "local" ||
            !request.Lines.Any(line => line.Episodes.Count > 1) ||
            request.Lines.ElementAtOrDefault(request.LineIndex) is not { } selected ||
            request.EpisodeIndex < 0 || request.EpisodeIndex >= selected.Episodes.Count)
            return null;
        return KeyFor(selected, request.EpisodeIndex);
    }

    internal static WatchedEpisode? Capture(PlaybackRequest request, long positionMs, long durationMs, DateTimeOffset updatedAt) =>
        GetKey(request) is { } key
            ? new(key, request.Lines[request.LineIndex].Episodes[request.EpisodeIndex].Name, request.LineIndex,
                request.EpisodeIndex, Math.Max(0, positionMs), Math.Max(0, durationMs), updatedAt)
            : null;

    internal PlaybackRequest? CreateResumeRequest(PlaybackRequest series)
    {
        for (var offset = 0; offset <= series.Lines.Count; offset++)
        {
            var lineIndex = offset == 0 ? LineIndex : offset - 1;
            if (offset > 0 && lineIndex == LineIndex) continue;
            if (series.Lines.ElementAtOrDefault(lineIndex) is not { } line) continue;
            var episodeIndex = FindEpisode(line, Key);
            if (episodeIndex < 0) continue;
            var episode = line.Episodes[episodeIndex];
            var request = series.Copy();
            request.LineIndex = lineIndex;
            request.EpisodeIndex = episodeIndex;
            request.Subtitle = string.Join(" · ", new[] { request.Item?.SiteName, line.Name, episode.Name }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            if (!string.Equals(request.Url, episode.Url, StringComparison.Ordinal))
            {
                request.Url = episode.Url;
                request.Subtitles.Clear();
                request.AudioTracks.Clear();
                request.Danmaku = null;
            }
            request.StartPositionMs = HistoryEntry.ResumePosition(PositionMs, DurationMs);
            request.PreserveRequestedPosition = true;
            request.RecoverMissingSource = true;
            return request;
        }
        return null;
    }

    internal static int FindEpisode(PlaybackLine line, string? key)
    {
        if (key is null) return -1;
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < line.Episodes.Count; index++)
        {
            var name = NameKey(line.Episodes[index].Name);
            var previous = occurrences.GetValueOrDefault(name);
            if (string.Equals(WithOccurrence(name, previous), key, StringComparison.Ordinal)) return index;
            occurrences[name] = previous + 1;
        }
        return -1;
    }

    private static string KeyFor(PlaybackLine line, int index)
    {
        var name = NameKey(line.Episodes[index].Name);
        var duplicatesBefore = 0;
        for (var i = 0; i < index; i++)
            if (string.Equals(NameKey(line.Episodes[i].Name), name, StringComparison.Ordinal)) duplicatesBefore++;
        return WithOccurrence(name, duplicatesBefore);
    }

    private static string WithOccurrence(string name, int occurrence) => occurrence == 0
        ? name : string.Create(CultureInfo.InvariantCulture, $"duplicate:{occurrence}:{name}");

    private static string NameKey(string name)
    {
        var normalized = name.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
        var match = PlainEpisodeNumber().Match(normalized);
        if (!match.Success)
        {
            if (PlainChineseEpisodeNumber().IsMatch(normalized) &&
                TV.Services.Playback.MediaMatching.EpisodeNumber(normalized) is { } chineseNumber)
                return string.Create(CultureInfo.InvariantCulture, $"episode:1:{chineseNumber}");
            return "name:" + normalized;
        }
        var season = match.Groups["season"].Success ? int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture) : 1;
        var number = int.Parse(match.Groups["episode"].Value, CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"episode:{season}:{number}");
    }

    [GeneratedRegex(@"^(?:第\s*|(?:S(?<season>[0-9]{1,3})[ ._-]*)?(?:E(?:P(?:ISODE)?)?\s*)?)(?<episode>[0-9]{1,5})(?:\s*[集话話回期])?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainEpisodeNumber();
    [GeneratedRegex(@"^第\s*[零〇一二三四五六七八九十百千两]+\s*[集话話回期]$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainChineseEpisodeNumber();
}
