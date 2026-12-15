using System.Globalization;
using TV.Services.Vod.Native;

namespace TV.Services.Playback;

/// <summary>
/// Modu VOD interleaves pieces of one TS encode with independently timed
/// pieces. VLC 3 seeks against the EXTINF sum but can retain a previous PCR
/// epoch. Shift the program clock and both PES timestamps by the same amount.
/// The upstream cache, packet payload, segment list and durations do not change.
/// </summary>
internal sealed class HlsTransportClock(HlsTransportClock.Segment segment)
{
    private const int PacketSize = 188;
    private const long ClockMask = (1L << 33) - 1;
    private const long StartPcr = 63_000; // 700 ms lead-in of this encoder, in 90 kHz ticks
    private long? _delta;
    private int _scanned;

    internal sealed class Period
    {
        private long _delta = long.MinValue;

        internal long Bind(long proposed)
        {
            // Ignore encoder rounding at periods already on the presentation timeline.
            if (Math.Abs(proposed) <= 4_500) proposed = 0;
            var existing = Interlocked.CompareExchange(ref _delta, proposed, long.MinValue);
            return existing == long.MinValue ? proposed : existing;
        }
    }

    internal sealed record Segment(Period Period, long Target, bool RebasePcr = true, int Index = -1,
        Sequence? Counters = null, bool Splice = false);

    private readonly record struct Piece(Uri Address, double Duration, int Line, int Marker);
    internal readonly record struct Counter(int Value, int Offset);

    // A Giri TS encoder restarts each PID's continuity counter at zero in
    // otherwise continuous segments. Only borrow a completed adjacent tail.
    // Preserve any gaps *inside* a segment for the decoder to detect.
    internal sealed class Sequence
    {
        private sealed record Tail(int Index, Dictionary<int, Counter> Values);
        private Tail? _last;

        internal Dictionary<int, Counter>? Previous(int index) =>
            Volatile.Read(ref _last) is { } last && last.Index + 1 == index ? last.Values : null;

        internal void Publish(int index, Dictionary<int, Counter> values) => Volatile.Write(ref _last, new Tail(index, values));
    }

    private readonly Dictionary<int, Counter>? _previous = segment.Counters?.Previous(segment.Index);
    private readonly Dictionary<int, int>? _shifts = segment.Counters == null ? null : [];
    private readonly Dictionary<int, Counter>? _tail = segment.Counters == null ? null : [];

    private void ContinueCounters(Span<byte> packet)
    {
        if (_shifts == null || _tail == null) return;
        var id = ((packet[1] & 31) << 8) | packet[2];
        if (id == 0x1fff) return;
        var counter = packet[3] & 15;
        if (!_shifts.TryGetValue(id, out var adjust))
        {
            if (_shifts.Count >= 32) return;
            var start = (packet[1] & 0x40) != 0 && (packet[3] & 0x10) != 0;
            var discontinuity = (packet[3] & 0x20) != 0 && packet[4] > 0 && (packet[5] & 0x80) != 0;
            if (!discontinuity && _previous != null && _previous.TryGetValue(id, out var last))
            {
                // A verified Modu splice starts a different counter sequence. Between
                // splices carry the offset, never conceal an actual missing packet.
                if (start && (segment.Splice || !segment.RebasePcr && counter == 0))
                    adjust = (last.Value + 1 - counter) & 15;
                else if (segment.RebasePcr && !segment.Splice)
                    adjust = last.Offset;
            }
            _shifts[id] = adjust;
        }
        var value = (counter + adjust) & 15;
        packet[3] = (byte)((packet[3] & 240) | value);
        if ((packet[3] & 0x10) != 0) _tail[id] = new Counter(value, adjust);
    }

    // Fail closed for encryption, separate renditions, fMP4, byte ranges,
    // partial segments, open playlists and any change to the known CDN format.
    internal static Segment?[]? Plan(Uri origin, string[] lines)
    {
        if (lines.Length > 65_536) return null;
        var giri = GiriVodProvider.IsMediaOrigin(origin);
        if (!giri && (!ModuAnimeProvider.IsPlaylist(origin) ||
            !Array.Exists(lines, static s => s.Trim() == "#EXT-X-DISCONTINUITY"))) return null;
        var counters = giri ? new Sequence() : null;
        var result = new Segment?[lines.Length];
        var period = new Period();
        var end = false;
        var elapsed = 0d;
        var duration = 0d;
        var count = 0;
        Uri? previous = null;
        var marker = -1;
        var lastBoundary = 0;
        var candidates = new List<int>();
        var pieces = giri ? null : new List<Piece>();
        for (var i = 0; i < lines.Length; ++i)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (end) return null;
            if (line == "#EXT-X-ENDLIST") end = true;
            else if (line == "#EXT-X-DISCONTINUITY")
            {
                if (giri || duration != 0 || marker >= 0) return null;
                marker = i;
                period = new Period();
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                if (duration != 0 || !double.TryParse(line[8..].Split(',', 2)[0], NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out duration) || duration is not (> 0 and <= 120)) return null;
            }
            else if (line[0] == '#')
            {
                if (giri && line is "#EXT-X-ALLOW-CACHE:YES" or "#EXT-X-ALLOW-CACHE:NO") continue;
                if (line is "#EXTM3U" or "#EXT-X-PLAYLIST-TYPE:VOD" or "#EXT-X-KEY:METHOD=NONE" or "#EXT-X-INDEPENDENT-SEGMENTS" ||
                    line.StartsWith("#EXT-X-VERSION:", StringComparison.Ordinal) ||
                    line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal) ||
                    line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)) continue;
                return null;
            }
            else
            {
                if (duration == 0 || elapsed > 86400 || !Uri.TryCreate(origin, line, out var uri)) return null;
                if (giri)
                {
                    if (!GiriVodProvider.IsMediaOrigin(uri) || !uri.AbsolutePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                        return null;
                }
                else if (!ModuAnimeProvider.IsTransportSegment(uri)) return null;
                pieces?.Add(new Piece(uri, duration, i, marker));
                if (marker >= 0)
                {
                    if (previous != null && count - lastBoundary == 20 && previous != uri &&
                        previous.Query.Length == 0 && uri.Query.Length == 0 &&
                        new Uri(previous, ".") == new Uri(uri, ".") &&
                        Path.GetFileNameWithoutExtension(previous.AbsolutePath).Length == 8 &&
                        Path.GetFileNameWithoutExtension(uri.AbsolutePath).Length == 8)
                        candidates.Add(marker);
                    marker = -1;
                    lastBoundary = count;
                }
                previous = uri;
                result[i] = new(period, StartPcr + (long)Math.Round(elapsed * 90_000), !giri, count, counters);
                elapsed += duration;
                duration = 0;
                count++;
            }
        }
        if (!end || duration != 0 || count <= 1) return null;
        if (pieces != null && TryJoinRepeatingPeriods(pieces, lines, result))
        {
            // This packager also closes its final repeated run with a marker,
            // immediately before ENDLIST. There is no subsequent segment.
            if (marker >= 0) lines[marker] = string.Empty;
            return result;
        }
        if (marker >= 0) return null;
        // One Modu packager repeats the marker on a 20-segment cadence in
        // the same encode, even when PMT, SPS, counter and time continue.
        // Draining the decoder at every marker stalls video and rejects seeks.
        // Only collapse a repeated cadence. Preserve every cross-directory
        // boundary and the independent PCR correction for each original period.
        if (candidates.Count >= 3)
            foreach (var index in candidates) lines[index] = string.Empty;
        return result;
    }

    // Two Modu packagers insert the exact same short sequence repeatedly,
    // including at the tail. Keep every URI, duration and independent PCR epoch.
    // Only omit decoder drains if the whole finite pattern is recognized.
    private static bool TryJoinRepeatingPeriods(List<Piece> pieces, string[] lines, Segment?[] segments)
    {
        if (pieces[0].Marker >= 0 || pieces[^1].Marker >= 0) return false;
        var main = new Uri(pieces[0].Address, ".");
        var joins = new HashSet<int>();
        var repeatStart = -1;
        var repeatLength = 0;
        var repeats = 0;
        var mainCount = 0;
        var run = 0;
        var runDuration = 0d;
        for (var i = 0; i <= pieces.Count; i++)
        {
            var atEnd = i == pieces.Count;
            var piece = atEnd ? default : pieces[i];
            var primary = !atEnd && new Uri(piece.Address, ".") == main;
            if (!atEnd && (piece.Address.Query.Length > 0 ||
                Path.GetFileNameWithoutExtension(piece.Address.AbsolutePath).Length != 8)) return false;
            if (atEnd || primary)
            {
                if (run > 0)
                {
                    if (run is not (6 or 9) || runDuration is < 17.5 or > 17.7 ||
                        repeats > 0 && run != repeatLength || !atEnd && piece.Marker < 0) return false;
                    repeatLength = run;
                    repeats++;
                    if (!atEnd) joins.Add(i);
                    run = 0;
                    runDuration = 0;
                }
                else if (atEnd || piece.Marker >= 0 && mainCount % 20 != 0) return false;
                mainCount++;
                continue;
            }

            if (run == 0)
            {
                if (piece.Marker < 0) return false;
                joins.Add(i);
                if (repeatStart < 0) repeatStart = i;
            }
            else if (piece.Marker >= 0 || new Uri(piece.Address, ".") != new Uri(pieces[repeatStart].Address, ".")) return false;
            if (repeats > 0 && (run >= repeatLength || pieces[repeatStart + run].Address != piece.Address ||
                pieces[repeatStart + run].Duration != piece.Duration)) return false;
            runDuration += piece.Duration;
            run++;
        }
        if (repeats < 2) return false;

        var sequence = new Sequence();
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            if (piece.Marker >= 0) lines[piece.Marker] = string.Empty;
            segments[piece.Line] = segments[piece.Line]! with { Counters = sequence, Splice = joins.Contains(i) };
        }
        return true;
    }

    // The caller retains the unconsumed suffix across arbitrary network read
    // boundaries. Before binding, retain at most 64 packets to find the PCR.
    // A new response gets its own cursor; a retry starts at the last full packet.
    internal int Transform(Span<byte> bytes, bool final)
    {
        if (!segment.RebasePcr) _delta = 0;
        if (_delta == 0 && _tail == null) return bytes.Length;
        var complete = bytes.Length - bytes.Length % PacketSize;
        if (_delta == null)
        {
            for (; _scanned < Math.Min(complete, PacketSize * 64); _scanned += PacketSize)
            {
                var packet = bytes.Slice(_scanned, PacketSize);
                if (!Valid(packet)) break;
                if ((packet[3] & 0x20) == 0 || packet[4] < 7 || (packet[5] & 0x10) == 0) continue;
                var pcr = ReadClock(packet[6..]);
                var offset = (segment.Target - pcr) & ClockMask;
                _delta = segment.Period.Bind(offset > ClockMask / 2 ? offset - ClockMask - 1 : offset);
                break;
            }
            if (_delta == null)
            {
                if (!final && _scanned == complete && _scanned < PacketSize * 64) return 0;
                _delta = 0;
            }
            if (_delta == 0 && _tail == null) return bytes.Length;
        }
        for (var i = 0; i < complete; i += PacketSize)
        {
            var packet = bytes.Slice(i, PacketSize);
            if (!Valid(packet)) continue;
            if (_delta != 0) Shift(packet, _delta.Value);
            ContinueCounters(packet);
        }
        if (final && complete == bytes.Length && _tail is { Count: > 0 })
            segment.Counters!.Publish(segment.Index, _tail);
        return final ? bytes.Length : complete;
    }

    internal void RestartRead() => _scanned = 0;

    internal static bool Valid(ReadOnlySpan<byte> packet) =>
        packet.Length == PacketSize && packet[0] == 0x47 && (packet[1] & 0x80) == 0 && (packet[3] & 0xc0) == 0 &&
        (packet[3] & 0x30) != 0 && ((packet[3] & 0x20) == 0 || packet[4] <= 183);

    private static void Shift(Span<byte> packet, long delta)
    {
        var offset = 4;
        if ((packet[3] & 0x20) != 0)
        {
            offset = 5 + packet[4];
            if (packet[4] >= 7)
            {
                var position = 6;
                if ((packet[5] & 0x10) != 0)
                {
                    ShiftClock(packet[position..], delta);
                    position += 6;
                }
                if ((packet[5] & 8) != 0 && position + 6 <= offset) ShiftClock(packet[position..], delta);
            }
        }
        if ((packet[3] & 0x10) == 0 || (packet[1] & 0x40) == 0) return;
        var pes = packet[offset..];
        if (pes.Length < 14 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1 ||
            pes[3] is < 0xc0 or > 0xef || (pes[6] & 0xc0) != 0x80) return;
        var flags = pes[7] >> 6;
        if (flags < 2 || pes[8] < (flags == 3 ? 10 : 5) || !Timestamp(pes[9..], flags) ||
            flags == 3 && (pes.Length < 19 || !Timestamp(pes[14..], 1))) return;
        ShiftTimestamp(pes[9..], delta);
        if (flags == 3) ShiftTimestamp(pes[14..], delta);
    }

    private static long ReadClock(ReadOnlySpan<byte> p) =>
        ((long)p[0] << 25) | ((long)p[1] << 17) | ((long)p[2] << 9) | ((long)p[3] << 1) | (uint)(p[4] >> 7);

    private static void ShiftClock(Span<byte> p, long delta)
    {
        var value = (ReadClock(p) + delta) & ClockMask;
        p[0] = (byte)(value >> 25);
        p[1] = (byte)(value >> 17);
        p[2] = (byte)(value >> 9);
        p[3] = (byte)(value >> 1);
        p[4] = (byte)((p[4] & 127) | ((int)(value & 1) << 7));
    }

    internal static bool Timestamp(ReadOnlySpan<byte> p, int prefix) =>
        p.Length >= 5 && p[0] >> 4 == prefix && (p[0] & p[2] & p[4] & 1) == 1;

    internal static long ReadTimestamp(ReadOnlySpan<byte> p) =>
        ((long)(p[0] & 14) << 29) | ((long)p[1] << 22) | ((long)(p[2] & 254) << 14) |
        ((long)p[3] << 7) | (uint)(p[4] >> 1);

    private static void ShiftTimestamp(Span<byte> p, long delta)
    {
        var value = (ReadTimestamp(p) + delta) & ClockMask;
        p[0] = (byte)((p[0] & 0xf1) | ((int)(value >> 30) << 1));
        p[1] = (byte)(value >> 22);
        p[2] = (byte)((value >> 14) | 1);
        p[3] = (byte)(value >> 7);
        p[4] = (byte)((value << 1) | 1);
    }
}
