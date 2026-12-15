using System.Globalization;

namespace TV.Services.Playback;

internal sealed record HlsVodTimeline(long DurationMs, long[] DiscontinuitiesMs)
{
    internal HlsRepeat[]? Repeats { get; init; }

    internal HlsVodTimeline ForPlayback(HlsVodTimeline? previous, bool multipleRenditions)
    {
        if (!multipleRenditions) return this;
        // A subtitle or audio playlist without boundaries must not erase the
        // discontinuities that map native video timestamps to the full duration.
        var clock = previous is { DiscontinuitiesMs.Length: > 0 } ? previous : this;
        return clock.Repeats == null ? clock : clock with { Repeats = null };
    }

    // Unknown repeats remain part of the original programme. Only offer an
    // explicit seek within the current occurrence, and never seek past EOF.
    internal long SkipTarget(long positionMs, long durationMs)
    {
        if (Repeats == null || durationMs <= 0 || Math.Abs(durationMs - DurationMs) > 500) return 0;
        foreach (var repeat in Repeats)
        {
            if (positionMs < repeat.StartMs) break;
            if (positionMs < repeat.EndMs - 750 && repeat.EndMs < durationMs - 1500) return repeat.EndMs;
        }
        return 0;
    }

    internal static HlsVodTimeline? Read(string playlist)
    {
        if (!HlsManifest.IsMediaPlaylist(playlist) || !HlsPlaylistCleaner.IsClosedVod(playlist)) return null;
        var discontinuities = new List<long>();
        var seconds = 0d;
        var pendingDuration = 0d;
        var startsNewPeriod = false;
        using var lines = new StringReader(playlist);
        while (lines.ReadLine() is { } line)
        {
            var tag = line.AsSpan().Trim();
            if (tag.Equals("#EXT-X-DISCONTINUITY", StringComparison.Ordinal))
            {
                startsNewPeriod = true;
            }
            else if (tag.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var duration = tag[8..];
                var comma = duration.IndexOf(',');
                if (comma >= 0) duration = duration[..comma];
                if (!double.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration) ||
                    !double.IsFinite(pendingDuration) || pendingDuration <= 0 || pendingDuration > 86_400)
                    return null;
            }
            else if (!tag.IsEmpty && tag[0] != '#' && pendingDuration > 0)
            {
                if (startsNewPeriod && seconds > 0)
                    discontinuities.Add((long)Math.Round(seconds * 1000));
                seconds += pendingDuration;
                pendingDuration = 0;
                startsNewPeriod = false;
            }
        }
        return seconds > 0 ? new HlsVodTimeline((long)Math.Round(seconds * 1000), [.. discontinuities]) : null;
    }
}

internal sealed class HlsVodClock
{
    private long _lastRawMs = -1;
    private long _lastMappedMs = -1;
    private long _periodOffsetMs;
    private long _pendingSeekBoundaryMs;
    private long _pendingSeekTargetMs = -1;

    internal void Reset()
    {
        _lastRawMs = _lastMappedMs = -1;
        _periodOffsetMs = 0;
        _pendingSeekBoundaryMs = 0;
        _pendingSeekTargetMs = -1;
    }

    internal void NotifySeek(HlsVodTimeline? timeline, long targetMs)
    {
        Reset();
        if (timeline is null || timeline.DiscontinuitiesMs.Length == 0 || targetMs <= 0) return;
        long boundary = 0;
        foreach (var candidate in timeline.DiscontinuitiesMs)
        {
            if (candidate <= targetMs + 500) boundary = candidate;
            else break;
        }
        if (boundary > 0)
        {
            _pendingSeekBoundaryMs = boundary;
            _pendingSeekTargetMs = targetMs;
        }
    }

    internal long Observe(HlsVodTimeline timeline, long rawMs)
    {
        if (rawMs < 0 || timeline.DiscontinuitiesMs.Length == 0) return rawMs;
        const long boundaryToleranceMs = 8000;
        if (_lastRawMs < 0 && _pendingSeekBoundaryMs > 0)
        {
            // After seeking across an #EXT-X-DISCONTINUITY boundary, LibVLC may report either
            // absolute playlist time or period-relative time starting from zero at the boundary.
            var expectedRelative = _pendingSeekTargetMs - _pendingSeekBoundaryMs;
            if (rawMs < _pendingSeekBoundaryMs - 1500 &&
                Math.Abs(rawMs - expectedRelative) <= 15_000)
            {
                _periodOffsetMs = _pendingSeekBoundaryMs;
            }
            _pendingSeekBoundaryMs = 0;
            _pendingSeekTargetMs = -1;
        }
        if (_lastRawMs - rawMs >= 750)
        {
            // Some VLC 3 HLS demuxers report time from zero again at a new timestamp period.
            var boundaries = timeline.DiscontinuitiesMs;
            var index = Array.BinarySearch(boundaries, Math.Max(_periodOffsetMs + 1, _lastMappedMs - 1500));
            if (index < 0) index = ~index;
            if (index < boundaries.Length && boundaries[index] > _periodOffsetMs &&
                rawMs <= boundaryToleranceMs && Math.Abs(boundaries[index] + rawMs - _lastMappedMs) <= boundaryToleranceMs)
                _periodOffsetMs = boundaries[index];
            else if (rawMs <= boundaryToleranceMs && _lastMappedMs > rawMs)
                _periodOffsetMs = Math.Max(_periodOffsetMs, _lastMappedMs - rawMs);
        }
        else if (_periodOffsetMs != 0 && rawMs - _lastRawMs > boundaryToleranceMs &&
            rawMs >= _lastMappedMs && rawMs - _lastMappedMs <= boundaryToleranceMs)
        {
            // A demuxer may return to absolute playlist timestamps when the representation changes.
            _periodOffsetMs = 0;
        }
        var mapped = Math.Min(rawMs + _periodOffsetMs, timeline.DurationMs);
        if (_lastMappedMs >= 0 && mapped < _lastMappedMs)
        {
            // Never freeze the reported clock if rawMs is advancing past an unmarked reset.
            if (rawMs > _lastRawMs + 250 && mapped < timeline.DurationMs)
            {
                _periodOffsetMs = Math.Max(0, _lastMappedMs - rawMs);
                mapped = Math.Min(rawMs + _periodOffsetMs, timeline.DurationMs);
            }
            else
            {
                return _lastMappedMs;
            }
        }
        if (_lastRawMs < 0 && rawMs > boundaryToleranceMs && _lastMappedMs >= 0 && mapped < _lastMappedMs)
        {
            _periodOffsetMs = 0;
            mapped = Math.Min(rawMs, timeline.DurationMs);
        }
        _lastRawMs = rawMs;
        return _lastMappedMs = mapped;
    }
}
