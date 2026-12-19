using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TV.Models;

/// <summary>One identifier for episode pinning, same-episode fallback and comments.
/// Literal labels are deliberately distinct from season and episode numbers.</summary>
internal static partial class EpisodeNames
{
    [GeneratedRegex(@"[\[【(]\s*\d+(?:\.\d+)?\s*[KMGT]I?B\s*[\]】)]", RegexOptions.CultureInvariant, 100)]
    private static partial Regex SizeTag();
    [GeneratedRegex(@"\.(?:MP4|MKV|TS|M2TS|WEBM|MOV|AVI|FLV|WMV|RMVB|M4V|M3U8|MPG|MPEG)$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Extension();
    [GeneratedRegex(@"预告|預告|花絮|彩蛋|幕后|番外|特典|特别篇|特别版|先导|解说|删减片段|完整版合集|剧场版|上集|下集|上篇|下篇|(?:^|[ ._\[(【-])(?:SP\d*|OVA|TRAILER|PART\s*\d+|上|中|下)(?:$|[ ._\])】-])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Extra();
    [GeneratedRegex(@"(?<![A-Z0-9])S([0-9]{1,3})[ ._-]*E(?:P(?:ISODE)?)?[ ._-]*([0-9]{1,5})(?![0-9])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex SeasonEpisode();
    [GeneratedRegex(@"(?<![A-Z0-9])E(?:P(?:ISODE)?)?[ ._-]*([0-9]{1,5})(?![0-9])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex ExplicitEpisode();
    [GeneratedRegex(@"第\s*([0-9零〇一二三四五六七八九十百千两]{1,8})\s*[集话話回期]", RegexOptions.CultureInvariant, 100)]
    private static partial Regex LocalEpisode();
    [GeneratedRegex(@"第\s*([0-9零〇一二三四五六七八九十百千两]{1,6})\s*季", RegexOptions.CultureInvariant, 100)]
    private static partial Regex LocalSeason();
    [GeneratedRegex(@"(?<![A-Z0-9])([0-9]{1,2})X([0-9]{2,3})(?![A-Z0-9])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex CrossEpisode();
    [GeneratedRegex(@"(?:[0-9]{1,5}\s*(?:[-~至&+]|和)\s*(?:第|E|EP)?\s*[0-9]{1,5})(?=$|[ ._集话])|(?:合辑|合集|连播|联播)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Ranges();
    [GeneratedRegex(@"(?:^|[ _.\[(【-])([0-9]{1,3})(?=$|[ _.\])】\-])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex FileEpisode();
    [GeneratedRegex(@"^(?:第\s*)?([0-9]{1,5})(?:\s*[集话話回期])?$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PlainNumber();
    [GeneratedRegex(@"(?:蓝光|原画|正片|正篇|[高标超]清|中字|国语|粤语|双语|中英|完整版|UHD|FHD|HD|BD|4K|8K|DVD|WEB[ ._-]?DL|(?:480|720|1080|2160)P|HDR10?|\d{2}FPS|[HX]\.?26[45]|HEVC|AVC)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Quality();
    [GeneratedRegex(@"[\s_.\[\]()【】\-·]+", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Decorations();

    internal static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string WorkTitle(string title)
    {
        var value=Edition().Replace(title.Normalize(NormalizationForm.FormKC).Trim(),"").ToLowerInvariant();
        return Separator().Replace(value,"");
    }
    [GeneratedRegex(@"[\[【（(](?:4K|8K|HD|BD|UHD|FHD|1080P|720P|高清|超清|蓝光|完整版)[\]】）)]$",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]
    private static partial Regex Edition();
    [GeneratedRegex(@"[\s\p{P}\p{S}]",RegexOptions.CultureInvariant)]
    private static partial Regex Separator();

    private static int? Number(string raw)
    {
        if (int.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var number)) return number;
        var total=0;
        var digit=0;
        var previous=10000;
        foreach (var ch in raw)
        {
            var unit=ch switch { '十'=>10, '百'=>100, '千'=>1000, _=>0 };
            if (unit!=0)
            {
                if (unit>=previous || digit>9) return null;
                total+=(digit==0 ? 1 : digit)*unit;
                digit=0;
                previous=unit;
            }
            else
            {
                var n=ch switch { '〇'=>0, '两'=>2, _=>"零一二三四五六七八九".IndexOf(ch) };
                if (n<0) return null;
                digit=digit*10+n;
                if (digit>99999) return null;
            }
        }
        return total+digit;
    }

    internal static string Key(string title)
    {
        if (title.Length>4096) return "name:"+title;
        try { return Parse(title); }
        catch (ArgumentException) { return "name:"+title; }
        catch (RegexMatchTimeoutException) { return "name:"+title; }
    }

    internal static (int Season,int Number)? Part(string key)
    {
        if (!key.StartsWith("episode:",StringComparison.Ordinal)) return null;
        var parts=key.Split(':');
        return parts.Length==3 && int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var season) &&
            int.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out var number) ? (season,number) : null;
    }

    private static string Parse(string title)
    {
        static int Read(Match item,int i)=>int.Parse(item.Groups[i].Value,CultureInfo.InvariantCulture);
        static string Code(int season,int episode)=>FormattableString.Invariant($"episode:{season}:{episode}");
        var raw=title.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        var text=Extension().Replace(SizeTag().Replace(raw," ").Trim(),"").Trim();
        var literal="name:"+text;
        if (text.Length==0 || Extra().IsMatch(text)) return literal;
        if (PlainNumber().Match(text) is { Success:true } simple)
        {
            var n=Read(simple,1);
            return text.All(char.IsDigit) && n is >=1900 and <=2099 or 1080 or 1440 or 2160 or 4320 ? literal : Code(1,n);
        }
        var seasons=LocalSeason().Matches(text);
        int? declared=null;
        if (seasons.Count>1) return literal;
        if (seasons.Count==1 && (declared=Number(seasons[0].Groups[1].Value))==null) return literal;
        var markers=new HashSet<(int Season,int Number)>();
        foreach (Match m in SeasonEpisode().Matches(text)) markers.Add((Read(m,1),Read(m,2)));
        var rest=SeasonEpisode().Replace(text," ");
        foreach (Match m in LocalEpisode().Matches(rest))
        {
            if (Number(m.Groups[1].Value) is not { } n) return literal;
            markers.Add((declared ?? 1,n));
        }
        foreach (Match m in ExplicitEpisode().Matches(rest)) markers.Add((declared ?? 1,Read(m,1)));
        if (markers.Count==0)
            foreach (Match m in CrossEpisode().Matches(text)) markers.Add((Read(m,1),Read(m,2)));
        if (markers.Count==0 && !Ranges().IsMatch(text))
        {
            var file=Extension().IsMatch(title.Trim().ToUpperInvariant());
            foreach (Match m in FileEpisode().Matches(text))
            {
                var n=Read(m,1);
                if (n is 240 or 360 or 480 or 540 or 576 or 720) continue;
                var tail=text[(m.Index+m.Length)..];
                var head=text[..m.Index];
                if ((!file && !Quality().IsMatch(tail) && !Quality().IsMatch(head)) ||
                    (string.IsNullOrWhiteSpace(tail) && string.IsNullOrWhiteSpace(head)) ||
                    Decorations().Replace(Quality().Replace(tail,""),"").Length!=0 ||
                    head.EndsWith("PART",StringComparison.Ordinal) || head.EndsWith("CD",StringComparison.Ordinal) ||
                    head.EndsWith("DISC",StringComparison.Ordinal)) continue;
                if (markers.Count!=0) return literal;
                markers.Add((declared ?? 1,n));
            }
        }
        if (markers.Count!=1) return literal;
        var part=markers.First();
        return declared.HasValue && declared.Value!=part.Season ? literal : Code(part.Season,part.Number);
    }
}

/// <summary>Presentation only. Every playback, download and history operation
/// keeps references to the original line and original episode index.</summary>
internal sealed class EpisodeOrder
{
    private sealed class Index(PlaybackLine line)
    {
        internal readonly string[] Keys=line.Episodes.Select(ep=>EpisodeNames.Key(ep.Name)).ToArray();
        private string[]? _tokens;
        private int[]? _natural;
        internal int[] Natural => _natural ??= Keys.Select((key,index)=>(Part:EpisodeNames.Part(key),index))
            .OrderBy(x=>x.Part?.Season ?? int.MaxValue).ThenBy(x=>x.Part?.Number ?? int.MaxValue)
            .Select(x=>x.index).ToArray();
        internal string[] Tokens => _tokens ??= MakeTokens();
        private string[] MakeTokens()
        {
            var counts=Keys.CountBy(k=>k,StringComparer.Ordinal).ToDictionary();
            var seen=new Dictionary<string,int>(StringComparer.Ordinal);
            return Keys.Select((key,index)=>
            {
                var label=counts[key]==1 ? key : key+"\0"+line.Episodes[index].Name.Trim();
                var serial=seen.GetValueOrDefault(label);
                seen[label]=serial+1;
                return EpisodeNames.Digest(label+"\0"+serial.ToString(CultureInfo.InvariantCulture));
            }).ToArray();
        }
    }
    private static readonly ConditionalWeakTable<PlaybackLine,Index> Indexes=new();
    private readonly PlaybackLine _line;
    private readonly int[]? _indices;
    private readonly int[]? _positions;
    internal bool Enabled => _indices!=null;
    internal IReadOnlyList<int> Pinned { get; }=[];
    internal IReadOnlyList<Episode> Rows { get; }
    internal int Position(int original)=>_positions!=null && (uint)original<(uint)_positions.Length ? _positions[original] : original;
    internal int Original(int position)=>_indices!=null && (uint)position<(uint)_indices.Length ? _indices[position] : position;
    internal int Neighbor(int original,int delta)
    {
        if ((uint)original>=(uint)Rows.Count) return -1;
        var pos=Position(original)+delta;
        return (uint)pos<(uint)Rows.Count ? Original(pos) : -1;
    }
    internal EpisodeOrder(PlaybackLine line,string? code)
    {
        _line=line;
        if (code==null || line.Episodes.Count<2) { Rows=line.Episodes; return; }
        var index=Indexes.GetValue(line,l=>new(l));
        if (code.Length>0)
        {
            var tokens=index.Tokens.Select((key,i)=>(key,i)).ToDictionary(x=>x.key,x=>x.i,StringComparer.Ordinal);
            Pinned=code.Split(',').Select(key=>tokens.GetValueOrDefault(key,-1)).Where(i=>i>=0).Distinct().ToArray();
        }
        var leading=Pinned.ToHashSet();
        _indices=Pinned.Count==0 ? index.Natural : Pinned.Concat(index.Natural.Where(i=>!leading.Contains(i))).ToArray();
        _positions=new int[_indices.Length];
        for (var i=0;i<_indices.Length;i++) _positions[_indices[i]]=i;
        Rows=_indices.Select(i=>line.Episodes[i]).ToArray();
    }

    internal string Encode(IEnumerable<int> requested)
    {
        var tokens=Indexes.GetValue(_line,line=>new(line)).Tokens;
        return string.Join(',',requested.Distinct().Where(i=>(uint)i<(uint)tokens.Length).Select(i=>tokens[i]));
    }
}
