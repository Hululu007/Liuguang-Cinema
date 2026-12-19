using System.Buffers;
using System.Globalization;
using System.Text.RegularExpressions;
using TV.Models;
using static TV.Services.Vod.TitlePronunciations;

namespace TV.Services.Vod;

/// <summary>Scores and predictions only. Never use a fuzzy hit to merge
/// editions, change the program being watched or match an episode.</summary>
internal sealed partial class SearchRelevance
{
    [GeneratedRegex(@"(?<![0-9])((?:19|20)[0-9]{2})(?![0-9])")]
    private static partial Regex Year();
    [GeneratedRegex(@"(?:电影|电视剧|剧集|动画|动漫|综艺|纪录片)$")]
    private static partial Regex Genre();
    [GeneratedRegex(@"[\[【(（]\s*(?:4k|8k|hd|fhd|bd|uhd|1080p|720p|高清|超清|蓝光|完整版|国语版?|粤语版?|中字|双语)\s*[\]】)）]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Decoration();
    [GeneratedRegex(@"[\s·:：,，._\-–—]+")]
    private static partial Regex Parts();
    [GeneratedRegex(@"第?([零〇一二三四五六七八九十两0-9]{1,3})(季|部|期|卷)")]
    private static partial Regex Season();

    private static readonly SearchValues<char> PrivateMarkers = SearchValues.Create(@"\/@#=?$%&");
    private readonly string _query, _literal, _year, _genre, _stripped, _term;
    private readonly string[] _tokens;

    internal SearchRelevance(string raw)
    {
        _query = Fold(raw,128).Trim();
        _literal = Letters(_query);
        var year = Year().Match(_query);
        _year = year.Success && Letters(_query.Replace(year.Value,"")).Length >= 2 ? year.Value : "";
        var genre = Genre().Match(_query);
        _genre = genre.Length < _query.Length ? genre.Value : "";
        var stripped = _query[..(_query.Length-_genre.Length)];
        if (_year.Length > 0) stripped = stripped.Replace(_year,"");
        stripped = Decoration().Replace(stripped.Trim(),"").Trim(" \t[]【】()（）-._·:".ToCharArray());
        _stripped = Letters(stripped).Length >= 2 ? stripped : _query;
        _term = Normalized(_stripped);
        _tokens = Parts().Split(_stripped).Select(Normalized).Where(s=>s.Length>0).Distinct().Take(6).ToArray();
    }

    private static string Normalized(string text)
    {
        var letters = Letters(text);
        if (!letters.AsSpan().ContainsAny("季部期卷")) return letters;
        return Season().Replace(letters, match =>
        {
            const string digits = "零一二三四五六七八九";
            var raw = match.Groups[1].Value.Replace('两','二').Replace('〇','零');
            if (!int.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var number))
            {
                var tens = raw.IndexOf('十');
                if (tens < 0) number = raw.Length == 1 ? digits.IndexOf(raw[0]) : -1;
                else if (tens <= 1 && raw.Length <= tens+2)
                {
                    var high = tens == 0 ? 1 : digits.IndexOf(raw[0]);
                    var low = raw.Length == tens+1 ? 0 : digits.IndexOf(raw[^1]);
                    number = high > 0 && low >= 0 ? high*10+low : -1;
                }
            }
            return number > 0 ? number.ToString(CultureInfo.InvariantCulture)+match.Groups[2].Value : match.Value;
        });
    }

    internal int Score(VodItem item)
    {
        if (_term.Length == 0) return 0;
        var score = Title(item.Name);
        if (score < 800)
        {
            var credits = Letters(Fold(item.Director,128)+" "+Fold(item.Actor,384));
            if (_term.Length >= 2 && credits.Contains(_term,StringComparison.Ordinal)) score = Math.Max(score,790);
            if (_tokens.Length >= 2)
            {
                var name = Normalized(Fold(item.Name,160));
                if (_tokens.Any(name.Contains) && _tokens.All(t => name.Contains(t) || t.Length >= 2 && credits.Contains(t)))
                    score = Math.Max(score,890);
            }
        }
        if (score == 0) return 0;
        if (_year.Length > 0)
        {
            var year = Year().Match(Fold(item.Year,80));
            if (year.Success) score += year.Value == _year ? 185 : -150;
        }
        if (_genre.Length > 0 && !string.IsNullOrWhiteSpace(item.TypeName))
        {
            var genre = _genre switch { "动画" => "动漫", "剧集" => "电视剧", _ => _genre };
            score += SearchScoring.CanonicalType(item) == genre || item.TypeName.Contains(_genre) ? 90 : -45;
        }
        return score;
    }

    internal int Title(string? name)
    {
        if (_term.Length == 0) return 0;
        var text = Fold(name,160);
        if (text.Trim().Equals(_query,StringComparison.OrdinalIgnoreCase)) return 1500;
        if (Letters(text) == _literal) return 1470;
        var folded = Normalized(Decoration().Replace(text,""));
        if (folded.Length == 0) return 0;
        if (folded == _term) return 1400;
        if (folded.StartsWith(_term,StringComparison.Ordinal)) return 1120-Math.Min(120,(folded.Length-_term.Length)*8);
        var at = folded.IndexOf(_term,StringComparison.Ordinal);
        if (at >= 0) return 920-Math.Min(120,at*12);
        var rank = _term.Length >= 2 && _term.Any(char.IsAsciiLetter) ? Rank(_term,folded) : None;
        if (rank < 10) return 1300-rank;
        if (rank < 40) return 1020-rank*3;
        if (_tokens.Length >= 2 && _tokens.All(folded.Contains)) return 875;
        if (rank < 70) return 855-rank;
        return Similar(_term,folded);
    }

    // Only a shortened version of what the user actually entered may be used
    // in a second request. Never derive a network query from a local filename.
    internal string? Alternate()
    {
        if (_query.Length is < 2 or > 64 || _query.Any(char.IsControl) || _query.AsSpan().ContainsAny(PrivateMarkers) ||
            _term.Length == 0) return null;
        var shorter = _stripped;
        if (shorter == _query)
        {
            if (Season().IsMatch(shorter)) shorter = Season().Replace(shorter,"").Trim();
            else if (_tokens.Length >= 2 && _tokens.Any(t=>t.Length == 1) && _tokens.All(t=>t.All(Han)))
                shorter = Parts().Replace(shorter,"");
            else if (_tokens.Length >= 2 && _tokens[0].Length >= 2) shorter = Parts().Split(shorter)[0];
            else if (shorter.Length is >= 4 and <= 9 && shorter.All(Han)) shorter = shorter[..^1];
        }
        return shorter != _query && shorter.Length is >= 2 and <= 64 && !shorter.All(char.IsDigit) ? shorter : null;
    }

    private static int Similar(string a,string b)
    {
        if (a.Length is 0 or > 64 || b.Length is 0 or > 128) return 0;
        var sameLengthHan = a.Length == b.Length && a.All(Han) && b.All(Han);
        if (sameLengthHan && a.Length >= 2)
        {
            var sameSound = true;
            var exact = false;
            for (var i=0;i<a.Length;i++)
            {
                if (a[i] == b[i]) exact = true;
                else if (!SameSound(a[i],b[i])) { sameSound = false; break; }
            }
            if (sameSound) return a.Length == 2 && !exact ? 520 : 940;
        }
        if (a.Length < 3 || b.Length < 3) return 0;
        if (!a.Where(char.IsDigit).SequenceEqual(b.Where(char.IsDigit))) return 0;
        if (a.Length < b.Length && b.Length <= a.Length*3)
        {
            var i=0;
            foreach (var c in b) if (c == a[i] && ++i == a.Length) return 700-(b.Length-a.Length)*6;
        }
        var limit = a.Length >= 7 ? 2 : 1;
        if (Math.Abs(a.Length-b.Length) > limit) return 0;
        if (a.Length >= 4 && sameLengthHan)
        {
            var i = a.AsSpan().CommonPrefixLength(b);
            if (i+1 < a.Length && (a[i] == b[i+1] || a[i+1] == b[i]) &&
                SameSound(a[i],b[i+1]) && SameSound(a[i+1],b[i]) && a.AsSpan(i+2).SequenceEqual(b.AsSpan(i+2))) return 620;
        }
        if (a.Length == 3 && a[0] != b[0]) return 0;
        var cost = Edits(a,b,limit);
        return cost <= limit ? 665-cost*85 : 0;
    }

    // Banded optimal string alignment also handles adjacent transpositions.
    private static int Edits(string a,string b,int limit)
    {
        Span<int> older = stackalloc int[b.Length+1];
        Span<int> previous = stackalloc int[b.Length+1];
        Span<int> next = stackalloc int[b.Length+1];
        for (var j=0;j<=b.Length;j++) previous[j] = j;
        for (var i=1;i<=a.Length;i++)
        {
            var start = Math.Max(1,i-limit);
            var end = Math.Min(b.Length,i+limit);
            next[start-1] = start == 1 ? i : limit+1;
            if (end < b.Length) next[end+1] = limit+1;
            var best = limit+1;
            for (var j=start;j<=end;j++)
            {
                var sub = previous[j-1]+(a[i-1] == b[j-1] ? 0 : 1);
                var cost = Math.Min(Math.Min(previous[j]+1,next[j-1]+1),sub);
                if (i>1 && j>1 && a[i-2] == b[j-1] && a[i-1] == b[j-2]) cost = Math.Min(cost,older[j-2]+1);
                next[j] = cost;
                best = Math.Min(best,cost);
            }
            if (best > limit) return limit+1;
            var temp=older;
            older=previous;
            previous=next;
            next=temp;
        }
        return previous[^1];
    }
}
