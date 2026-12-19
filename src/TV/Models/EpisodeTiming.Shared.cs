using System.Text.Json;
using TV.Services.Link;
namespace TV.Models;

public sealed partial record EpisodeTiming
{
    internal const string GlobalKey="timing.global";
    public long TailMs { get; init; }

    internal static string SharedKey(PlaybackRequest request)
    {
        var title=EpisodeNames.WorkTitle(request.Item?.Name is { Length:>0 } t ? t : request.Title);
        if (title.Length<2 || title is "正片" or "未知" or "视频" or "播放链接" ||
            request.SiteKey is "" or "local" or "direct" || request.SiteKey.StartsWith("server:",StringComparison.Ordinal))
            return BuildTimingKey(request);
        var year=request.Item?.Year.Trim();
        if (year is not { Length:4 } || !year.All(char.IsAsciiDigit)) year="";
        return LinkedChoices.Timings+EpisodeNames.Digest(title+"\0"+year);
    }

    internal string Encode() => JsonSerializer.Serialize(new
    {
        intro=IntroEndMs, tail=OutroStartPercent>0 || OutroStartMs>0 ? 0 : TailMs,
        from=OutroStartPercent>0 ? 0 : OutroStartMs, percent=OutroStartPercent,
        introOn=SkipIntroEnabled,outroOn=SkipOutroEnabled,
        opening=IntroPreserveMs,ending=OutroBonusMs,
        keepOpening=PreserveIntroBonus,keepEnding=PreserveOutroBonus
    });

    internal static EpisodeTiming Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new();
        using var document=JsonDocument.Parse(value);
        var root=document.RootElement;
        if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("intro",out _))
        {
            if (!LinkedChoices.Valid(GlobalKey,value)) throw new InvalidDataException("片头片尾时间格式错误");
            return new EpisodeTiming(root.GetProperty("intro").GetInt64(),root.GetProperty("from").GetInt64())
            {
                TailMs=root.GetProperty("tail").GetInt64(), OutroStartPercent=root.GetProperty("percent").GetDouble(),
                SkipIntroEnabled=root.GetProperty("introOn").GetBoolean(), SkipOutroEnabled=root.GetProperty("outroOn").GetBoolean(),
                IntroPreserveMs=root.GetProperty("opening").GetInt64(), OutroBonusMs=root.GetProperty("ending").GetInt64(),
                PreserveIntroBonus=root.GetProperty("keepOpening").GetBoolean(), PreserveOutroBonus=root.GetProperty("keepEnding").GetBoolean()
            };
        }
        return Normalize(JsonSerializer.Deserialize<EpisodeTiming>(value));
    }
}
