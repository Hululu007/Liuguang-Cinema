using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TV.Services.Playback;

internal readonly record struct HlsRepeat(long StartMs, long EndMs);

// Repetition, a different host and a clock reset are NOT proof of an ad.
// Only whole, independently marked, byte-for-byte identical playlist runs
// whose ordered CDN paths and durations have been reviewed may be removed.
internal sealed class HlsRepeatFilter
{
    private readonly record struct Part(Uri Uri, double Duration);
    private readonly record struct Cut(int From, int To);
    private readonly string[] _lines;
    private readonly List<Cut> _cuts;
    private readonly int _partCount;
    private readonly double _removedSeconds;
    internal HlsRepeat[] Repeats { get; }
    internal long OriginalMs { get; }
    internal long CleanMs { get; }
    internal bool Verified { get; }

    private HlsRepeatFilter(string[] lines, List<Cut> cuts, List<HlsRepeat> times, List<Part> pattern, double duration)
    {
        _lines = lines;
        _cuts = cuts;
        _partCount = pattern.Count * cuts.Count;
        _removedSeconds = pattern.Sum(p => p.Duration) * cuts.Count;
        OriginalMs = Milliseconds(duration);
        CleanMs = Milliseconds(duration - _removedSeconds);
        Repeats = [.. times];
        Verified = Known(pattern);
    }

    // SHA-256 over the full sequence, scoped to an exact TLS host. The two
    // nine-part publications were also checked against each other by TS hash.
    // An unreviewed directory, new edit, reordered part or URL token fails closed.
    private static bool Known(List<Part> parts)
    {
        var host = parts[0].Uri.IdnHost;
        if (parts.Any(p => p.Uri.IdnHost != host)) return false;
        var expected = (host, parts.Count) switch
        {
            ("bf.modujx15.com", 9) => "80d974b513db88e1cbc6ce99672d10cda7d3bbc9b3433181ab8dccea96add5c7",
            ("play.modujx16.com", 9) => "5e17e40cc2c18461c7af533a6ed572e0e35bb39d19bdd245f1d0199ab08ad536",
            ("play.modujx17.com", 6) => "f3a6d5737390170a1ff86d42f2982efc5932d126c63ef02a63dc6155d9af5077",
            _ => null
        };
        if (expected == null) return false;
        var value = string.Join('\n', parts.Select(p => p.Uri.AbsolutePath + " " + p.Duration.ToString("R", CultureInfo.InvariantCulture)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value))) == expected;
    }

    private static long Milliseconds(double seconds) => (long)Math.Round(seconds * 1000);

    internal static HlsRepeatFilter? Inspect(Uri origin, string manifest)
    {
        const string split = "#EXT-X-DISCONTINUITY";
        if (!ClearUri(origin) || manifest.Length > 2_097_152 ||
            !manifest.Contains(split, StringComparison.Ordinal) || !HlsPlaylistCleaner.IsClosedVod(manifest)) return null;
        var lines = manifest.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length > 65_536 || lines[0].Trim() != "#EXTM3U") return null;
        var cuts = new List<Cut>();
        var times = new List<HlsRepeat>();
        var pattern = new List<Part>();
        var run = new List<Part>();
        var marker = -1;
        var duration = 0d;
        var start = 0d;
        var elapsed = 0d;
        var ended = false;
        Uri? main = null;
        var primary = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (ended) return null;
            if (line is split or "#EXT-X-ENDLIST")
            {
                ended = line == "#EXT-X-ENDLIST";
                if (duration != 0 || main == null || !ended && !primary && run.Count == 0) return null;
                if (run.Count > 0)
                {
                    if (cuts.Count >= 64 || elapsed - start is < 1 or > 60) return null;
                    if (pattern.Count == 0) pattern.AddRange(run);
                    else if (!run.SequenceEqual(pattern)) return null;
                    // Drop only the two boundaries introduced by the splice.
                    // Unrelated discontinuities inside the programme stay intact.
                    cuts.Add(new(marker, ended ? i : i + 1));
                    times.Add(new(Milliseconds(start), Milliseconds(elapsed)));
                    run.Clear();
                }
                primary = false;
                marker = i;
                start = elapsed;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line.AsSpan(8);
                var comma = value.IndexOf(',');
                if (duration != 0 || comma <= 0 || !value[(comma + 1)..].Trim().IsEmpty ||
                    !double.TryParse(value[..comma], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out duration) ||
                    duration is not (> 0 and <= 120)) return null;
            }
            else if (line[0] == '#')
            {
                // METHOD=NONE explicitly declares clear segments. Every other key
                // tag (including malformed NONE with a URI) and every range fail closed.
                if (line == "#EXT-X-KEY:METHOD=NONE" && duration == 0) continue;
                if (main == null && duration == 0 &&
                    (line is "#EXT-X-PLAYLIST-TYPE:VOD" or "#EXT-X-INDEPENDENT-SEGMENTS" or "#EXT-X-ALLOW-CACHE:YES" or "#EXT-X-ALLOW-CACHE:NO" ||
                     line.StartsWith("#EXT-X-VERSION:", StringComparison.Ordinal) ||
                     line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal) ||
                     line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))) continue;
                return null;
            }
            else
            {
                if (duration == 0 || line.Length > 2048 || line.Contains('\\') ||
                    !Uri.TryCreate(origin, line, out var uri) || !ClearUri(uri) ||
                    !uri.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) return null;
                var folder = new Uri(uri, ".");
                main ??= folder;
                if (main == folder)
                {
                    if (run.Count > 0) return null;
                    primary = true;
                }
                else
                {
                    if (primary || marker < 0 || run.Count >= 24 ||
                        run.Count == 0 && cuts.Count > 0 && cuts[^1].To == marker + 1 ||
                        run.Count > 0 && folder != new Uri(run[0].Uri, ".")) return null;
                    run.Add(new(uri, duration));
                }
                elapsed += duration;
                duration = 0;
            }
        }
        if (!ended || cuts.Count < 2 || elapsed is < 30 or > 86_400 ||
            pattern.Sum(p => p.Duration) * cuts.Count > elapsed / 4) return null;
        return new(lines, cuts, times, pattern, elapsed);
    }

    private static bool ClearUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Query.Length == 0 && !uri.IsLoopback;

    internal HlsCleanupResult Apply()
    {
        if (!Verified) throw new InvalidOperationException("未确认的重复片段不能自动删除。");
        var keep = new StringBuilder();
        var index = 0;
        foreach (var cut in _cuts)
        {
            for (; index < cut.From; index++) keep.Append(_lines[index]).Append('\n');
            index = cut.To;
        }
        for (; index < _lines.Length; index++)
        {
            if (index > 0 && index == _lines.Length - 1 && _lines[index].Length == 0) break;
            keep.Append(_lines[index]).Append('\n');
        }
        return new(keep.ToString(), new HlsCleanupReport(_cuts.Count, _partCount, _removedSeconds));
    }

    // Rebase only a saved history entry that can be identified by duration.
    // An explicit seek, another cut, and an already converted position stay untouched.
    internal (long Position, long Duration) Resume(long position, long duration, bool clean)
    {
        if (!Verified || position < 0 || position > duration ||
            Math.Abs(duration - (clean ? OriginalMs : CleanMs)) > 500) return (position, duration);
        long removed = 0;
        foreach (var repeat in Repeats)
        {
            if (clean && position <= repeat.StartMs || !clean && position < repeat.StartMs - removed) break;
            removed += (clean ? Math.Min(repeat.EndMs, position) : repeat.EndMs) - repeat.StartMs;
        }
        return clean ? (Math.Clamp(position - removed, 0, CleanMs), CleanMs) :
            (Math.Clamp(position + removed, 0, OriginalMs), OriginalMs);
    }
}
