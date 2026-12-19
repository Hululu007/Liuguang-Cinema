using System.Text;

namespace TV.Services.Vod;

// Keep a single immutable Unihan table. A row shares its readings across all
// matching characters, including characters outside the BMP.
internal static class TitlePronunciations
{
    private sealed class Table
    {
        private readonly string[]?[] _bmp = new string[0xA000][];
        private readonly Dictionary<int,string[]> _extra = [];
        public string[]? this[int code] => code < _bmp.Length ? _bmp[code] : _extra.GetValueOrDefault(code);

        public Table()
        {
            using var stream = typeof(TitlePronunciations).Assembly.GetManifestResourceStream("TV.Search.Mandarin")
                ?? throw new InvalidDataException("缺少离线拼音索引。");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } row)
            {
                var split = row.IndexOf('\t');
                if (split < 1) continue;
                var sounds = row[..split].Split(',',StringSplitOptions.RemoveEmptyEntries);
                foreach (var rune in row.AsSpan(split+1).EnumerateRunes())
                {
                    if (rune.Value < _bmp.Length) _bmp[rune.Value] = sounds;
                    else _extra[rune.Value] = sounds;
                }
            }
        }
    }
    private static readonly Lazy<Table> Index = new(() => new Table());
    internal static bool Han(char c) => c is >= '\u3400' and <= '\u9fff';
    internal static bool SameSound(char a, char b)
    {
        if (a == b) return true;
        if (!Han(a) || !Han(b)) return false;
        var table = Index.Value;
        if (table[a] is not { } first || table[b] is not { } second) return false;
        foreach (var word in first)
            if (Array.IndexOf(second,word) >= 0) return true;
        return false;
    }

    // A bounded input can end inside a surrogate pair. Do not let malformed
    // text from a single catalog cancel all results from its site.
    internal static string Fold(string? raw, int limit, NormalizationForm form = NormalizationForm.FormKC)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var text = raw.Length > limit ? raw[..limit] : raw;
        try { return text.Normalize(form); }
        catch (ArgumentException)
        {
            var valid = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes()) if (rune.Value is not (0xffff or 0xfffe)) valid.Append(rune);
            return valid.ToString();
        }
    }

    internal static string Letters(string? value)
    {
        var text = Fold(value,512,NormalizationForm.FormKD).ToLowerInvariant().Replace("u\u0308","v").Replace("u:","v");
        var result = new StringBuilder(text.Length);
        foreach (var c in text.EnumerateRunes())
            if (Rune.IsLetterOrDigit(c) || c.Value is >= 0x20000 and <= 0x3347f)
            {
                if (c.IsBmp) result.Append((char)c.Value);
                else result.Append(c.ToString());
            }
        return result.ToString();
    }

    internal const int None = 100;
    // Match one literal, one initial, or a full syllable per character. Only
    // the last syllable may be partial. Never enumerate polyphonic products.
    internal static int Rank(string term,string name)
    {
        if (term.Length is 0 or > 128 || name.Length > 320) return None;
        if (term == name) return 0;
        if (name.StartsWith(term,StringComparison.Ordinal)) return 10;
        var best = name.Contains(term,StringComparison.Ordinal) ? 32 : None;
        if (!term.Any(char.IsAsciiLetter) || name.All(char.IsAscii)) return best;
        var table = Index.Value;
        Span<int> current = stackalloc int[term.Length+1];
        Span<int> next = stackalloc int[term.Length+1];
        current.Fill(None);
        var start = 0;
        foreach (var c in name.EnumerateRunes())
        {
            var width = c.Utf16SequenceLength;
            var options = c.IsAscii ? null : table[c.Value];
            current[0] = start == 0 ? 1 : 40;
            next.Fill(None);
            for (var pos = 0; pos < term.Length; pos++)
            {
                var score = current[pos];
                if (score == None) continue;
                if (term.AsSpan(pos).StartsWith(name.AsSpan(start,width)))
                    next[pos+width] = Math.Min(next[pos+width],score);
                if (options == null) continue;
                for (var i=0;i<options.Length;i++)
                {
                    var word = options[i];
                    if (term[pos] != word[0]) continue;
                    var weight = score | (i == 0 ? 0 : 2);
                    next[pos+1] = Math.Min(next[pos+1],weight | 4);
                    if (term.AsSpan(pos).StartsWith(word,StringComparison.Ordinal))
                        next[pos+word.Length] = Math.Min(next[pos+word.Length],weight);
                    else if (term.Length-pos > 1 && word.AsSpan().StartsWith(term.AsSpan(pos),StringComparison.Ordinal))
                        best = Math.Min(best,weight+20);
                }
            }
            start += width;
            if (next[^1] != None) best = Math.Min(best,next[^1]+(start == name.Length ? 0 : 10));
            var swap = current;
            current = next;
            next = swap;
        }
        return best;
    }
}
