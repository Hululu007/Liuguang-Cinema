using System.Globalization;

namespace TV.Services.Playback;

internal sealed record HlsCleanupReport(int Breaks, int RemovedSegments, double RemovedSeconds);

internal readonly record struct HlsCleanupResult(string Playlist, HlsCleanupReport? Report = null);

internal static class HlsPlaylistCleaner
{
    internal const string SettingKey = "playback.cleanHls";
    private const string DateRangeTag = "#EXT-X-DATERANGE:";
    private const string ProgramDateTag = "#EXT-X-PROGRAM-DATE-TIME:";
    private const string SequenceTag = "#EXT-X-MEDIA-SEQUENCE:";
    private const string DiscontinuitySequenceTag = "#EXT-X-DISCONTINUITY-SEQUENCE:";
    private const string MapTag = "#EXT-X-MAP:";
    private const string DiscontinuityTag = "#EXT-X-DISCONTINUITY";
    private const long BoundaryTolerance = TimeSpan.TicksPerMillisecond * 80;

    private sealed record Segment(int DurationLine, int UrlLine, double Duration, long? Date, int MapLine,
        int DateLine, int Discontinuities, int[] ScopedLines)
    {
        public long DurationTicks => (long)Math.Round(Duration * TimeSpan.TicksPerSecond);
    }

    private sealed class DateRange
    {
        public List<int> Lines { get; } = [];
        public long? Start;
        public long? End;
        public bool SpliceOut;
        public bool SpliceIn;
        public bool External;
        public bool Conflicting;
    }

    internal static bool IsClosedVod(string manifest) =>
        HlsManifest.IsMediaPlaylist(manifest) && manifest.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);

    internal static bool HasSeparateRenditions(string manifest)
    {
        const string tag = "#EXT-X-MEDIA:";
        if (!manifest.Contains(tag, StringComparison.Ordinal)) return false;
        foreach (var range in manifest.AsSpan().Split('\n'))
        {
            var line = manifest.AsSpan()[range].Trim();
            if (!line.StartsWith(tag, StringComparison.Ordinal)) continue;
            var attributes = HlsManifest.ParseAttributes(line[tag.Length..].ToString());
            if (attributes.GetValueOrDefault("TYPE") is "AUDIO" or "SUBTITLES" or "VIDEO") return true;
        }
        return false;
    }

    internal static string Clean(string manifest) => Analyze(manifest).Playlist;

    internal static HlsCleanupResult Analyze(string manifest)
    {
        if ((!manifest.Contains("#EXT-X-CUE-OUT", StringComparison.Ordinal) && !manifest.Contains(DateRangeTag, StringComparison.Ordinal)) ||
            !IsClosedVod(manifest) || HasSeparateRenditions(manifest))
            return new(manifest);

        var lines = manifest.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var segments = new List<Segment>();
        var cueRanges = new List<(int Start, int End)>();
        var ranges = new Dictionary<string, DateRange>(StringComparer.Ordinal);
        var omit = new bool[lines.Length];
        var scoped = new List<int>();
        var cueStart = -1;
        var durationLine = -1;
        var mapLine = -1;
        var dateLine = -1;
        var scteLine = -1;
        var discontinuities = 0;
        long? wallTime = null;
        var duration = 0d;
        var ended = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (IsProtectedTag(line)) return new(manifest);
            if (line == "#EXT-X-ENDLIST")
            {
                if (ended || cueStart >= 0 || durationLine >= 0) return new(manifest);
                ended = true;
            }
            else if (line == "#EXT-X-CUE-OUT" || line.StartsWith("#EXT-X-CUE-OUT:", StringComparison.Ordinal))
            {
                if (ended || cueStart >= 0 || durationLine >= 0 || cueRanges.Count >= 128) return new(manifest);
                cueStart = segments.Count;
                omit[i] = true;
                if (scteLine >= 0) omit[scteLine] = true;
            }
            else if (line == "#EXT-X-CUE-IN" || line == "#EXT-X-CUE-IN:")
            {
                if (ended || cueStart < 0 || cueStart == segments.Count || durationLine >= 0) return new(manifest);
                cueRanges.Add((cueStart, segments.Count));
                cueStart = -1;
                omit[i] = true;
            }
            else if (line.StartsWith("#EXT-X-CUE-OUT-CONT", StringComparison.Ordinal))
            {
                if (cueStart < 0 || ended) return new(manifest);
                omit[i] = true;
            }
            else if (line.StartsWith(DateRangeTag, StringComparison.Ordinal))
            {
                if (!ReadDateRange(line[DateRangeTag.Length..], ranges, i)) return new(manifest);
            }
            else if (line.StartsWith(MapTag, StringComparison.Ordinal))
            {
                if (line.Contains("BYTERANGE", StringComparison.OrdinalIgnoreCase)) return new(manifest);
                mapLine = i;
            }
            else if (line.StartsWith(ProgramDateTag, StringComparison.Ordinal))
            {
                if (ReadDate(line.AsSpan(ProgramDateTag.Length)) is not { } date) return new(manifest);
                wallTime = date;
                dateLine = i;
            }
            else if (line == DiscontinuityTag)
                discontinuities++;
            else if (line.StartsWith("#EXT-OATCLS-SCTE35:", StringComparison.Ordinal))
            {
                scteLine = i;
                if (cueStart >= 0) omit[i] = true;
            }
            else if (line == "#EXT-X-GAP" || line.StartsWith("#EXT-X-BITRATE:", StringComparison.Ordinal))
                scoped.Add(i);
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                if (durationLine >= 0 || ended) return new(manifest);
                var value = line.AsSpan(8);
                var separator = value.IndexOf(',');
                if (separator >= 0) value = value[..separator];
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out duration) ||
                    !double.IsFinite(duration) || duration is <= 0 or > 86_400) return new(manifest);
                durationLine = i;
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                if (durationLine < 0 || ended) return new(manifest);
                var segment = new Segment(durationLine, i, duration, wallTime, mapLine, dateLine, discontinuities, scoped.ToArray());
                segments.Add(segment);
                if (wallTime is { } time)
                    wallTime = time <= DateTime.MaxValue.Ticks - segment.DurationTicks ? time + segment.DurationTicks : null;
                durationLine = dateLine = scteLine = -1;
                discontinuities = 0;
                scoped.Clear();
            }
        }
        if (!ended || segments.Count == 0) return new(manifest);

        var removed = new bool[segments.Count];
        foreach (var (start, end) in cueRanges) Array.Fill(removed, true, start, end - start);
        var externalBreaks = 0;
        foreach (var range in ranges.Values)
        {
            if (range.Conflicting) continue;
            if (range.External && !range.SpliceOut && !range.SpliceIn)
                externalBreaks++;
            else if (range.SpliceOut && range.SpliceIn && range.Start is { } start && range.End is { } end &&
                end > start && TryFindSplice(segments, start, end, out var from, out var count))
                Array.Fill(removed, true, from, count);
            else continue;
            foreach (var line in range.Lines) omit[line] = true;
        }

        var removedCount = removed.Count(value => value);
        if (removedCount == segments.Count || removedCount == 0 && externalBreaks == 0) return new(manifest);
        var removedSeconds = 0d;
        var breaks = externalBreaks;
        if (removedCount > 0)
        {
            for (var i = 0; i < removed.Length; i++)
            {
                if (!removed[i]) continue;
                var segment = segments[i];
                removedSeconds += segment.Duration;
                omit[segment.DurationLine] = omit[segment.UrlLine] = true;
                foreach (var line in segment.ScopedLines) omit[line] = true;
                if (i == 0 || !removed[i - 1]) breaks++;
            }
        }
        var report = new HlsCleanupReport(breaks, removedCount, removedSeconds);
        return new(removedCount == 0 ? string.Join('\n', lines.Where((_, index) => !omit[index]))
            : Rewrite(lines, segments, removed, omit), report);
    }

    private static bool IsProtectedTag(string line) =>
        line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) ||
        line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal) ||
        line.StartsWith("#EXT-X-PART", StringComparison.Ordinal) ||
        line.StartsWith("#EXT-X-SKIP:", StringComparison.Ordinal) ||
        line.StartsWith("#EXT-X-PRELOAD-HINT:", StringComparison.Ordinal) ||
        line.StartsWith("#EXT-X-SERVER-CONTROL:", StringComparison.Ordinal) || line == "#EXT-X-I-FRAMES-ONLY";

    private static bool ReadDateRange(string text, Dictionary<string, DateRange> ranges, int line)
    {
        var attributes = HlsManifest.ParseAttributes(text);
        if (attributes.GetValueOrDefault("ID") is not { Length: > 0 } id) return true;
        if (!ranges.TryGetValue(id, out var range))
        {
            if (ranges.Count >= 128) return false;
            ranges.Add(id, range = new DateRange());
        }
        range.Lines.Add(line);
        var start = ReadDate(attributes.GetValueOrDefault("START-DATE"));
        var end = ReadDate(attributes.GetValueOrDefault("END-DATE"));
        if (start is { } s && range.Start is { } oldStart && s != oldStart ||
            end is { } e && range.End is { } oldEnd && e != oldEnd)
            range.Conflicting = true;
        range.Start ??= start;
        range.End ??= end;
        range.SpliceOut |= IsScte(attributes.GetValueOrDefault("SCTE35-OUT"));
        range.SpliceIn |= IsScte(attributes.GetValueOrDefault("SCTE35-IN"));
        range.External |= attributes.GetValueOrDefault("CLASS") == "com.apple.hls.interstitial" && start.HasValue &&
            (attributes.GetValueOrDefault("X-ASSET-URI") is { Length: > 0 } || attributes.GetValueOrDefault("X-ASSET-LIST") is { Length: > 0 });
        return true;
    }

    private static bool IsScte(string? text) => text is { Length: > 2 and <= 4096 } && text.Length % 2 == 0 &&
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        text[2..].All(char.IsAsciiHexDigit);

    private static long? ReadDate(ReadOnlySpan<char> text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var date) ? date.UtcTicks : null;

    private static bool TryFindSplice(List<Segment> segments, long start, long end, out int from, out int count)
    {
        from = segments.FindIndex(segment => segment.Date is { } time && Math.Abs(time - start) <= BoundaryTolerance);
        count = 0;
        if (from < 0 || segments.FindIndex(from + 1, segment => segment.Date is { } later && Math.Abs(later - start) <= BoundaryTolerance) >= 0)
            return false;
        var expected = segments[from].Date!.Value;
        for (var index = from; index < segments.Count; index++)
        {
            var segment = segments[index];
            if (segment.Date is not { } date || Math.Abs(date - expected) > BoundaryTolerance) return false;
            expected = date + segment.DurationTicks;
            if (Math.Abs(expected - end) <= BoundaryTolerance)
            {
                // A timestamp rebase at the return boundary is ambiguous.
                if (index + 1 < segments.Count && (segments[index + 1].Date is not { } next ||
                    Math.Abs(next - end) > BoundaryTolerance)) return false;
                count = index - from + 1;
                return true;
            }
            if (expected > end) return false;
        }
        return false;
    }

    private static string Rewrite(string[] lines, List<Segment> segments, bool[] removed, bool[] omit)
    {
        var map = -1;
        var firstKept = Array.IndexOf(removed, false);
        var addSequence = firstKept > 0 && !Array.Exists(lines, line => line.TrimStart().StartsWith(SequenceTag, StringComparison.Ordinal));
        var discontOffset = 0;
        for (var i = 0; i < firstKept; i++) discontOffset += segments[i].Discontinuities;
        var addDiscontSequence = discontOffset > 0 &&
            !Array.Exists(lines, line => line.TrimStart().StartsWith(DiscontinuitySequenceTag, StringComparison.Ordinal));

        var next = 0;
        var written = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line == DiscontinuityTag || line.StartsWith(MapTag, StringComparison.Ordinal) ||
                line.StartsWith(ProgramDateTag, StringComparison.Ordinal))
                continue;
            if (next < segments.Count && i == segments[next].DurationLine)
            {
                var segment = segments[next];
                if (!removed[next])
                {
                    // Segment-specific tags are written next to their kept media segment.
                    if (segment.Discontinuities != 0 || next > firstKept && removed[next - 1]) written.Add(DiscontinuityTag);
                    if (segment.MapLine >= 0 && (map < 0 || lines[map] != lines[segment.MapLine]))
                    {
                        map = segment.MapLine;
                        written.Add(lines[map]);
                    }
                    if (segment.DateLine >= 0) written.Add(lines[segment.DateLine]);
                    else if (next > 0 && removed[next - 1] && segment.Date is { } date)
                        written.Add(ProgramDateTag + new DateTime(date, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture));
                }
                next++;
            }
            if (omit[i]) continue;
            if (line.StartsWith(SequenceTag, StringComparison.Ordinal) && firstKept > 0)
                written.Add(AddToSequence(line, SequenceTag, firstKept));
            else if (line.StartsWith(DiscontinuitySequenceTag, StringComparison.Ordinal) && discontOffset > 0)
                written.Add(AddToSequence(line, DiscontinuitySequenceTag, discontOffset));
            else written.Add(lines[i]);
            if (line != "#EXTM3U") continue;
            if (addSequence) written.Add(SequenceTag + firstKept.ToString(CultureInfo.InvariantCulture));
            if (addDiscontSequence) written.Add(DiscontinuitySequenceTag + discontOffset.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join('\n', written);
    }

    private static string AddToSequence(string line, string tag, int amount) =>
        long.TryParse(line.AsSpan(tag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
        value <= long.MaxValue - amount ? tag + (value + amount).ToString(CultureInfo.InvariantCulture) : line;
}
