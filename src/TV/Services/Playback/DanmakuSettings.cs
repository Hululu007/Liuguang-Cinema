using System.Globalization;
using System.Text.Json;
using TV.Services.Persistence;

namespace TV.Services.Playback;

internal static class DanmakuSettings
{
    private static readonly CultureInfo Culture=CultureInfo.InvariantCulture;

    internal static Dictionary<string,string> Encode(DanmakuPreferences prefs)
    {
        static string Number(double v) => v.ToString("0.########",Culture);
        static string Flag(bool v) => v ? "true" : "false";
        var p=prefs.Normalize();
        return new(StringComparer.Ordinal)
        {
            ["danmaku"]=Flag(p.Enabled), ["filter"]=Flag(p.BasicFilter), ["dm.source"]=p.Source,
            ["dm.size"]=Number(p.Size), ["dm.opacity"]=Number(p.Opacity), ["dm.speed"]=Number(p.Speed),
            ["dm.coverage"]=Number(p.DisplayArea), ["dm.density"]=Number(p.Density), ["dm.color"]=Number(p.Color),
            ["dm.advanceMs"]=Number(Math.Round(p.TimeOffsetSeconds*1000,MidpointRounding.AwayFromZero)),
            ["dm.outline"]=Flag(p.TextOutline), ["dm.bold"]=Flag(p.Bold), ["dm.scroll"]=Flag(p.ShowScroll),
            ["dm.top"]=Flag(p.ShowTop), ["dm.bottom"]=Flag(p.ShowBottom), ["dm.colorful"]=Flag(p.ShowColor),
            ["dm.reverse"]=Flag(p.ShowReverse), ["dm.special"]=Flag(p.ShowSpecial), ["dm.shadow"]=Flag(p.Shadow),
            ["dm.cache"]=Flag(p.Cache), ["dm.stroke"]=Number(p.Stroke), ["dm.spacing"]=Number(p.Spacing),
            ["dm.tint"]=Number(p.CustomColor),
            ["dm.rules"]=JsonSerializer.Serialize(new { version=1, rules=DanmakuBlockList.FromPreferences(p)
                .Select(rule=>new { text=rule.Text, isRegex=rule.IsRegex }) })
        };
    }

    internal static DanmakuPreferences Read(DatabaseService db)
    {
        string? Read(string key) => db.TryGetCachedSetting(key);
        bool Enabled(string key,bool fallback=true) => Read(key) is { } value ? value=="true" : fallback;
        double Number(string key,double fallback) => double.TryParse(Read(key),NumberStyles.Float,Culture,
            out var value) && double.IsFinite(value) ? value : fallback;
        var defaults=new DanmakuPreferences();
        var words="";
        var patterns="";
        try
        {
            if (Read("dm.rules") is { } data)
            {
                var rules=DanmakuBlockList.Deserialize(data);
                words=DanmakuBlockList.Words(rules);
                patterns=DanmakuBlockList.Patterns(rules);
            }
            else if (Read("playback.danmaku") is { } legacy && JsonSerializer.Deserialize<DanmakuPreferences>(legacy) is { } old)
                (words,patterns)=(old.BlockedWords,old.BlockedPatterns);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        { Diagnostics.Log("弹幕屏蔽列表格式异常，本次保留其他设置。"); }
        return (defaults with
        {
            Enabled=Enabled("danmaku",defaults.Enabled), BasicFilter=Enabled("filter"), Source=Read("dm.source") ?? "auto",
            Size=Number("dm.size",22), Opacity=Number("dm.opacity",.85), Speed=Number("dm.speed",1),
            DisplayArea=Number("dm.coverage",.5), Density=(int)Number("dm.density",1), Color=(int)Number("dm.color",0),
            TimeOffsetSeconds=Number("dm.advanceMs",0)/1000d, TextOutline=Enabled("dm.outline"), Bold=Enabled("dm.bold"),
            ShowScroll=Enabled("dm.scroll"), ShowTop=Enabled("dm.top"), ShowBottom=Enabled("dm.bottom"),
            ShowColor=Enabled("dm.colorful"), ShowReverse=Enabled("dm.reverse"), ShowSpecial=Enabled("dm.special"),
            Shadow=Enabled("dm.shadow"), Cache=Enabled("dm.cache"), Stroke=Number("dm.stroke",1),
            Spacing=Number("dm.spacing",1), CustomColor=(int)Number("dm.tint",0xffffff),
            BlockedWords=words, BlockedPatterns=patterns
        }).Normalize();
    }

    // A slider only owns the fields changed from its source snapshot. Do not
    // roll back a source/order change that arrived while the menu was open.
    internal static async Task SaveAsync(DatabaseService db,DanmakuPreferences before,DanmakuPreferences next,
        CancellationToken token=default)
    {
        var old=Encode(before);
        var changes=Encode(next).Where(pair=>old[pair.Key]!=pair.Value).Select(pair=>(pair.Key,pair.Value)).ToList();
        if (changes.Count!=0) await db.SetSettingsAsync(changes,token).ConfigureAwait(false);
    }
}
