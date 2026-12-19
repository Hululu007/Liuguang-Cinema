using System.Globalization;
using TV.Services.Persistence;

namespace TV.Services.Playback;

internal sealed record SubtitleStyle(double Size=19, double Alpha=1, double Background=.66, double Bottom=.08,
    int Tone=0, bool Bold=false, bool Plain=false, bool Auto=true)
{
    internal static SubtitleStyle Read(DatabaseService db)
    {
        double Value(string key,double fallback,double min,double max) =>
            double.TryParse(db.TryGetCachedSetting(key),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)
            && double.IsFinite(value) ? Math.Clamp(value,min,max) : fallback;
        return new(Value("subSize",19,14,30),Value("subAlpha",1,.25,1),Value("subBackground",.66,0,1),
            Value("subPosition",.08,0,.4),(int)Value("subTone",0,0,3),
            db.TryGetCachedSetting("subBold")=="true",db.TryGetCachedSetting("subtitlePlain")=="true",
            db.TryGetCachedSetting("subtitleAuto")!="false");
    }

    private Dictionary<string,string> Fields()
    {
        static string Number(double value) => value.ToString("0.########",CultureInfo.InvariantCulture);
        return new()
        {
            ["subSize"]=Number(Size),["subAlpha"]=Number(Alpha),["subBackground"]=Number(Background),
            ["subPosition"]=Number(Bottom),["subTone"]=Number(Tone),["subBold"]=Bold ? "true" : "false",
            ["subtitlePlain"]=Plain ? "true" : "false",["subtitleAuto"]=Auto ? "true" : "false"
        };
    }

    internal async Task SaveAsync(DatabaseService db,SubtitleStyle before)
    {
        var old=before.Fields();
        var edited=Fields().Where(p=>old[p.Key]!=p.Value).Select(p=>(p.Key,p.Value)).ToList();
        if (edited.Count>0) await db.SetSettingsAsync(edited,CancellationToken.None).ConfigureAwait(false);
    }
}
