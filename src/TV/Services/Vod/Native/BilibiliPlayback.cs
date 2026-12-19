using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Vod.Native;

internal static class BilibiliPlayback
{
    internal static readonly string[] Qualities = ["auto","127","126","125","120","116","112","80","64","32","16"];
    internal static readonly string[] Audio = ["auto","hires","dolby","192","132","64"];
    internal static string Label(string key) => key switch
    {
        "auto" => "自动最高", "hires" => "Hi-Res 无损", "dolby" => "杜比全景声",
        "192" or "132" or "64" => key+" kbps", _ => "音频 "+key
    };

    internal static QualityOption PreferredVideo(DatabaseService db,QualityOption fallback)
    {
        var key=db.TryGetCachedSetting("bili.quality");
        if (key==null) return fallback;
        if (!Qualities.Contains(key) || !int.TryParse(key,CultureInfo.InvariantCulture,out var id))
            return new QualityOption("自动",0);
        return new QualityOption("自动",0) { PreferredBiliId=id };
    }

    internal static bool PreferDash(string? preference, string[] keys) =>
        keys.Length>0 && (keys[0] is "hires" or "dolby" || preference!=null && keys.Contains(preference));
}

public sealed partial class BilibiliVodProvider
{
    internal static string VideoLabel(string id) =>
        int.TryParse(id,CultureInfo.InvariantCulture,out var qn) && QualityFormats.TryGetValue(qn,out var format) ?
            format.Label : "自动最高";

    private static string AudioKey(JsonElement track,string kind)
    {
        var id=Int(track,"id");
        var codec=Text(track,"codecs");
        if (kind=="hires" || id==30251 || codec.Contains("flac",StringComparison.OrdinalIgnoreCase)) return "hires";
        if (kind=="dolby" || id==30250 || codec.Contains("ec-3",StringComparison.OrdinalIgnoreCase) ||
            AudioMimeType(track).Contains("ec-3",StringComparison.OrdinalIgnoreCase)) return "dolby";
        return id switch { 30280 => "192",30232 => "132",30216 => "64",_ => id.ToString(CultureInfo.InvariantCulture) };
    }

    internal static (string Key,JsonElement Track,Uri Address)[] RankAudio(JsonElement dash,string? selected)
    {
        var tracks=Array(dash,"audio").Select(row=>(Track:row,Kind:""))
            .Concat(Array(Value(dash,"dolby"),"audio").Select(row=>(Track:row,Kind:"dolby")));
        if (Value(Value(dash,"flac"),"audio") is { ValueKind:JsonValueKind.Object } flac)
            tracks=tracks.Append((flac,"hires"));
        return tracks.Select(item=>(Key:AudioKey(item.Track,item.Kind),item.Track,Address:ReadAudioTrackAddress(item.Track)))
            .Where(t=>t.Address!=null)
            .OrderBy(t=>t.Key==selected ? 0 : System.Array.IndexOf(BilibiliPlayback.Audio,t.Key) is >0 and var rank ? rank : 20)
            .ThenByDescending(t=>Int(t.Track,"bandwidth"))
            .DistinctBy(t=>t.Address).DistinctBy(t=>t.Key).Take(12)
            .Select(t=>(t.Key,t.Track,t.Address!)).ToArray();
    }
}
