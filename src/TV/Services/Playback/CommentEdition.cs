using System.Globalization;
using System.Text.RegularExpressions;
using TV.Models;

namespace TV.Services.Playback;

internal enum CommentKind { Unknown, Animation, Series, Movie, Documentary, Variety }

/// <summary>Compare editions before ranking providers. An incomplete catalogue
/// is evidence of a minimum episode count, not necessarily the season total.</summary>
internal readonly partial record struct CommentEdition(CommentKind Kind, int Listed, int Declared, bool Complete, long DurationMs)
{
    [GeneratedRegex(@"动画|动漫|番剧|国创|国漫|日漫|卡通|动画片|anime",RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Animation();
    [GeneratedRegex(@"电视剧|连续剧|剧集|真人剧|真人版|国产剧|大陆剧|内地剧|欧美剧|港剧|美剧|日剧|韩剧|台剧|网剧|短剧")]
    private static partial Regex Series();
    [GeneratedRegex(@"(?:全|共)\s*([0-9]{1,4})\s*[集话期]")]
    private static partial Regex DeclaredCount();
    [GeneratedRegex(@"^((?:19|20)[0-9]{2})(?:$|[-./年 ]|[0-9]{4}$)")]
    private static partial Regex YearLabel();

    internal static int? Year(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var input=raw.Trim();
        if (YearLabel().Match(input) is { Success:true } label)
            return int.Parse(label.Groups[1].Value,CultureInfo.InvariantCulture);
        if (input.Length is not (10 or 13) || !long.TryParse(input,NumberStyles.None,CultureInfo.InvariantCulture,out var time)) return null;
        var year=DateTimeOffset.FromUnixTimeSeconds(input.Length==13 ? time/1000 : time).ToOffset(TimeSpan.FromHours(8)).Year;
        return year is >=1900 and <=2099 ? year : null;
    }

    internal static CommentKind ReadKind(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return CommentKind.Unknown;
        var type=MediaMatching.FoldTraditionalChinese(category);
        if (Animation().IsMatch(type)) return CommentKind.Animation;
        if (type.Contains("纪录片",StringComparison.Ordinal)) return CommentKind.Documentary;
        if (type.Contains("综艺",StringComparison.Ordinal)) return CommentKind.Variety;
        if (Series().IsMatch(type)) return CommentKind.Series;
        return type.Contains("电影",StringComparison.Ordinal) ? CommentKind.Movie : CommentKind.Unknown;
    }

    internal static int Total(string label) =>
        int.TryParse(DeclaredCount().Match(label).Groups[1].Value,CultureInfo.InvariantCulture,out var count) ? count : 0;

    internal static MediaIdentity FromPlayback(PlaybackRequest input, string episode,long durationMs)
    {
        var item=input.Item;
        var identity=MediaMatching.Parse(item?.Name ?? input.Title,episode,input.EpisodeIndex,item?.Year,item?.TypeName);
        var remark=MediaMatching.FoldTraditionalChinese(item?.Remarks ?? "");
        var count=input.Lines.ElementAtOrDefault(input.LineIndex)?.Episodes.Count ?? 0;
        var declared=Total(remark);
        var kind=identity.Edition.Kind;
        if (kind==CommentKind.Unknown) kind=ReadKind(remark+" "+identity.RawTitle);
        return identity with
        {
            Edition=new(kind,count,declared,remark.Contains("完结",StringComparison.Ordinal) || remark.Contains("全集",StringComparison.Ordinal),
                durationMs>0 ? durationMs : input.KnownDurationMs)
        };
    }

    internal string CacheKey => $"v3|{Kind}|{Listed}|{Declared}|{Complete}";

    internal bool CompatibleLength(long otherMs) =>
        DurationMs is <180000 or >43200000 || otherMs is <60000 or >43200000 ||
        Math.Abs(DurationMs-otherMs)<=Math.Max(120000,DurationMs/5);

    internal static bool Accepts(MediaIdentity wanted, int? season, int? year, CommentKind kind, int total=0, bool knownTotal=true)
    {
        var target=wanted.Edition;
        if (kind!=CommentKind.Unknown && target.Kind!=CommentKind.Unknown && kind!=target.Kind) return false;
        if (year!=null && wanted.Year!=null && year!=wanted.Year) return false;
        if ((season ?? 1)!=(wanted.SeasonNumber ?? 1)) return false;
        var count=target.Declared>0 ? target.Declared : target.Listed;
        if (knownTotal && total>0)
        {
            if (target.Declared>0 && target.Declared!=total) return false;
            if (count>=6 && total!=count && (target.Complete || total+1<count && (long)total*5<count*4)) return false;
        }
        // The search card often omits the year and episode list. Delay this
        // check until the complete season is available, especially on Bilibili.
        return !knownTotal || target.Kind!=CommentKind.Unknown || kind!=CommentKind.Animation ||
            count<6 || wanted.Year.HasValue || total==count;
    }
}
