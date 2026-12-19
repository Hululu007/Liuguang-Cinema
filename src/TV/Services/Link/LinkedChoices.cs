using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TV.Services.Playback;
using TV.Services.Vod.Native;

namespace TV.Services.Link;

/// <summary>Preference v2 uses the same keys, units and ranges on both devices.
/// Values are invariant text. Database/UI aliases never appear on the wire.</summary>
internal static class LinkedChoices
{
    internal const string Prefix = "pref.v2.";
    internal const string Reset = "~";
    internal const string Orders = "order.";
    internal const string Timings = "timing.show.";
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
    {
        "motion", "next", "resume", "awake", "adaptive", "player.inline",
        "playback.cleanHls", "playback.skipEnabled", "preload", "clarity", "restoreColor", "weak",
        "danmaku", "filter", "dm.outline", "dm.bold", "dm.scroll", "dm.top",
        "dm.bottom", "dm.colorful", "dm.reverse", "dm.special", "dm.cache", "dm.shadow",
        "dm.provider.tencent", "dm.provider.iqiyi", "dm.provider.aiyifan", "dm.provider.renren", "subtitlePlain", "subtitleAuto",
        "subBold", "douban.enabled", "cloud.accel", "ai.dual", "aac", "tilt",
        "gestureBoost", "gestureLight", "faceDown", "tunnel", "mix", "tablet.sideFirst",
        "pc.hardware", "pc.nativeAdvancedColor", "pc.tray", "updates.autoCheck", "pc.autoSwitchLine"
    };
    private static readonly Dictionary<string,string[]> Options = new(StringComparer.Ordinal)
    {
        ["theme"] = ["system", "classicDark", "classicLight", "summerLight", "summerNight"],
        ["theme.light"] = ["classicLight", "summerLight"],
        ["theme.dark"] = ["classicDark", "summerNight"],
        ["dm.source"] = ["auto", "bilibili", "aggregate", "dandanplay", "origin"],
        ["bili.quality"] = BilibiliPlayback.Qualities,
        ["bili.audio"] = BilibiliPlayback.Audio,
        ["ai.asr"] = ["qwen3-asr-flash-filetrans","paraformer-v2"],
        ["ai.mt"] = ["qwen-mt-flash","qwen-mt-plus"],
        ["ai.target"] = ["Chinese","Traditional Chinese", "English", "Japanese", "Korean", "French", "German", "Spanish", "Russian"],
        ["ai.source"] = ["auto", "zh", "en", "ja", "ko"],
        ["routes"] = ["auto", "retry", "manual"],
        ["musicOrder"] = ["Sequence", "All", "One", "Shuffle"],
        ["color"] = ["auto", "hdr"],
        ["seek"] = ["5", "10", "15", "30"],
        ["size"] = ["小", "中", "大"],
        ["optics"] = ["auto", "rest", "off"],
        ["engine"] = ["exo", "ijk"],
        ["decoder"] = ["hardware", "soft", "auto"],
        ["render"] = ["surface", "texture"],
        ["backgroundMode"] = ["pause", "pip", "audio"]
    };
    private static readonly Dictionary<string,(int Min,int Max)> Integers = new(StringComparer.Ordinal)
    {
        ["dm.density"] = (0, 3),
        ["dm.color"] = (0, 4),
        ["dm.tint"] = (0, 16777215),
        ["subTone"] = (0, 3),
        ["search.concurrency"] = (1, 36),
        ["ui.bilibili.favoriteOrder"] = (0, 2),
        ["ui.bilibili.followStatus"] = (0, 3),
        ["vod.recommendations"] = (0, 1),
        ["cloud.threads"] = (1, 6),
        ["cloud.chunkMb"] = (1, 8),
        ["aspect"] = (0, 3),
        ["buffer"] = (1, 4),
        ["downloadHeight"] = (0, 8640),
        ["pc.networkCache"] = (800, 12000),
        ["pc.liveCache"] = (500, 8000),
        ["pc.quality"] = (0, 4),
        ["pc.audioOutput"] = (0,1),
        ["pc.volume"] = (0,100),
        ["pc.closeBehavior"] = (0, 2),
        ["dm.advanceMs"] = (-15000, 15000)
    };
    private static readonly Dictionary<string,(decimal Min,decimal Max)> Numbers = new(StringComparer.Ordinal)
    {
        ["scale"] = (0.9m, 1.25m),
        ["dm.speed"] = (0.5m, 2m),
        ["dm.stroke"] = (0.35m, 2.5m),
        ["dm.spacing"] = (0.9m, 1.8m),
        ["subSize"] = (14m, 30m),
        ["subAlpha"] = (0.25m, 1m),
        ["subBackground"] = (0m, 1m),
        ["subPosition"] = (0m, 0.4m),
        ["tablet.side"] = (0.24m,0.49m),
        ["speed"] = (0.5m, 3m),
        ["dm.size"] = (14m, 36m),
        ["dm.opacity"] = (0.15m, 1m),
        ["dm.coverage"] = (0.1m, 1m)
    };
    private static readonly Dictionary<string,string[]> Permutations = new(StringComparer.Ordinal)
    {
        ["dm.order"] = ["bilibili", "aggregate", "dandanplay"],
        ["dm.aggregate.order"] = ["tencent", "iqiyi", "aiyifan", "renren"]
    };
    private static readonly Dictionary<string,string> Aliases = new(StringComparer.Ordinal)
    {
        ["theme"] = "ui.theme",
        ["motion"] = "ui.animations",
        ["next"] = "playback.autoNext",
        ["resume"] = "playback.resume",
        ["awake"] = "playback.preventSleep",
        ["adaptive"] = "playback.adaptiveQuality",
        ["scale"] = "ui.typography",
        ["player.inline"] = "playback.separatePage",
        ["preload"] = "playback.smartPrefetch",
        ["clarity"] = "playback.clarityEnhancement",
        ["restoreColor"] = "playback.colorRestoration",
        ["cloud.accel"] = "playback.cloudAcceleration",
        ["cloud.threads"] = "playback.cloudThreads",
        ["cloud.chunkMb"] = "playback.cloudChunkMb",
        ["dm.order"] = "playback.danmakuOrder",
        ["pc.hardware"] = "playback.hardware",
        ["pc.nativeAdvancedColor"] = "playback.nativeAdvancedColor",
        ["pc.autoSwitchLine"] = "playback.autoSwitchLine",
        ["pc.networkCache"] = "playback.networkCache",
        ["pc.liveCache"] = "playback.liveCache",
        ["pc.quality"] = "playback.defaultQuality",
        ["pc.closeBehavior"] = "ui.closeBehavior",
        ["pc.tray"] = "ui.minimizeToTray",
        ["pc.audioOutput"] = "playback.audioOutput",
        ["pc.volume"] = "playback.volume",
        ["ai.asr"] = "ai.asr.model",
        ["ai.mt"] = "ai.mt.model",
        ["ai.target"] = "ai.mt.targetLanguage",
        ["ai.source"] = "ai.asr.sourceLanguage",
        ["ai.dual"] = "ai.mt.bilingual"
    };
    internal static readonly Dictionary<string,string> Settings = Flags.Concat(Options.Keys).Concat(Integers.Keys)
        .Concat(Numbers.Keys).Concat(Permutations.Keys).Concat(["dm.rules","timing.global"])
        .ToDictionary(id => id, id => Aliases.GetValueOrDefault(id,id), StringComparer.Ordinal);
    private static readonly Dictionary<string,string> Reverse = Settings.ToDictionary(p => p.Value,p => p.Key,StringComparer.Ordinal);
    internal static string? Key(string name) => Reverse.GetValueOrDefault(name) ?? (Dynamic(name) ? name : null);
    internal static string? Setting(string id) => Settings.GetValueOrDefault(id) ?? (Dynamic(id) ? id : null);
    internal static bool Dynamic(string id) =>
        id.StartsWith(Orders,StringComparison.Ordinal) && Digest(id[Orders.Length..]) ||
        id.StartsWith(Timings,StringComparison.Ordinal) && Digest(id[Timings.Length..]);
    private static bool Digest(string id) => id.Length==64 && id.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static readonly Regex Sensitive = new(@"(://|(?:token|password|cookie|apikey|authorization)\s*[:=]|[a-z]:\\)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex DecimalValue = new(@"\A(?:0|[1-9][0-9]?)(?:\.[0-9]{1,8})?\z",RegexOptions.CultureInvariant);

    internal static bool Valid(string id, string value)
    {
        if (id.Length > 80 || value.Length is < 1 or > 131072 || Setting(id) is null) return false;
        if (value==Reset) return true;
        if (id is "timing.global" or "dm.rules" || Dynamic(id))
        {
            if (value[0]!='{' || value[^1]!='}' || value.Length > (id=="dm.rules" ? 110000 :
                id.StartsWith(Orders,StringComparison.Ordinal) ? 131072 : 512)) return false;
            try
            {
                using var doc=JsonDocument.Parse(value,new JsonDocumentOptions { MaxDepth=3 });
                var root=doc.RootElement;
                return id=="dm.rules" ? Rules(root) : id.StartsWith(Orders,StringComparison.Ordinal) ? Order(root) : Timing(root);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException) { return false; }
        }
        if (value.Length>64) return false;
        if (Flags.Contains(id)) return value is "true" or "false";
        if (Options.TryGetValue(id,out var variants)) return variants.Contains(value,StringComparer.Ordinal);
        if (Integers.TryGetValue(id,out var i))
            return int.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var n) &&
                n>=i.Min && n<=i.Max && n.ToString(CultureInfo.InvariantCulture)==value;
        if (Numbers.TryGetValue(id,out var d))
            return (id!="scale" || value.Length<=6) && DecimalValue.IsMatch(value) &&
                decimal.TryParse(value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number) &&
                number>=d.Min && number<=d.Max;
        if (!Permutations.TryGetValue(id,out var expected)) return false;
        var keys=value.Split(',');
        return keys.Length==expected.Length && new HashSet<string>(keys,StringComparer.Ordinal).SetEquals(expected);
    }

    private static bool Rules(JsonElement root)
    {
        if (root.GetPropertyCount()!=2 || !root.TryGetProperty("version",out var version) || !version.TryGetInt32(out var v) ||
            v!=1 || !root.TryGetProperty("rules",out var list) || list.GetArrayLength()>64) return false;
        var rules=new List<DanmakuBlockRule>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.GetPropertyCount()!=2 || !item.TryGetProperty("text",out var field) || field.GetString() is not { Length: >= 1 and <= 256 } text ||
                text.Any(char.IsControl) || Sensitive.IsMatch(text) || !item.TryGetProperty("isRegex",out var regex)) return false;
            var pattern=regex.GetBoolean();
            if (pattern)
            {
                try { _=new Regex(text,RegexOptions.NonBacktracking | RegexOptions.CultureInvariant); }
                catch (NotSupportedException) { return false; }
            }
            rules.Add(new(text,pattern));
        }
        return DanmakuBlockList.TryNormalize(rules,out _,out _);
    }

    private static bool Order(JsonElement root)
    {
        if (root.GetPropertyCount()>128) return false;
        var lines=new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in root.EnumerateObject())
        {
            if (!Digest(line.Name) || !lines.Add(line.Name) || line.Value.GetString() is not { } code) return false;
            var pins=code.Split(',');
            if (pins.Length>2000 || !pins.All(Digest) || pins.Distinct(StringComparer.Ordinal).Count()!=pins.Length) return false;
        }
        return true;
    }

    private static bool Timing(JsonElement root)
    {
        if (root.GetPropertyCount()!=10) return false;
        var outro=0;
        foreach (var name in new[] { "intro","tail","from","opening","ending" })
        {
            if (!root.TryGetProperty(name,out var field) || !field.TryGetInt64(out var ms) || ms is < 0 or > 86400000) return false;
            if (name is "tail" or "from" && ms>0) outro++;
        }
        foreach (var name in new[] { "introOn","outroOn","keepOpening","keepEnding" })
            if (!root.TryGetProperty(name,out var field) || field.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        return root.TryGetProperty("percent",out var percent) && percent.TryGetDouble(out var p) &&
            p is >= 0 and < 100 && outro+(p>0 ? 1 : 0)<=1;
    }
}
