using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TV.Services.Playback;

/// <summary>Data-only subset of positioned Bilibili comments. Never interpret
/// a font, script, shape, command, or external resource from the payload.</summary>
public sealed record PositionedComment(float X,float Y,float EndX,float EndY,float Alpha,float EndAlpha,
    float Rotation,int DurationMs,int DelayMs,int TravelMs)
{
    [JsonIgnore]
    internal bool Valid => X is >=0 and <=1 && Y is >=0 and <=1 && EndX is >=0 and <=1 && EndY is >=0 and <=1 &&
        Alpha is >=0 and <=1 && EndAlpha is >=0 and <=1 && Rotation is >=-360 and <=360 &&
        DurationMs is >=200 and <=15000 && DelayMs>=0 && DelayMs<=DurationMs && TravelMs>=1 && TravelMs<=DurationMs;

    internal static PositionedComment? Parse(JsonElement a)
    {
        if (a.ValueKind!=JsonValueKind.Array || a.GetArrayLength()<7) return null;
        static float Number(string s) =>
            float.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) && float.IsFinite(n) ? n : float.NaN;
        float Value(int i,float fallback=float.NaN) =>
            i>=a.GetArrayLength() || a[i].ValueKind==JsonValueKind.Null ? fallback : Number(a[i].ToString());
        static float Ratio(float value,int dimension) => value>1 ? value/dimension : value;
        var seconds=Value(3);
        if (seconds is not (>=.2f and <=15)) return null;
        var duration=(int)Math.Round(seconds*1000,MidpointRounding.AwayFromZero);
        var x=Ratio(Value(0),682);
        var y=Ratio(Value(1),438);
        var opacity=a[2].ToString().Split('-',2);
        var from=Number(opacity[0]);
        var to=opacity.Length==1 ? from : Number(opacity[1]);
        var delay=(int)Math.Clamp(Value(10,0),0,duration);
        var travel=(int)Math.Clamp(Value(9,duration-delay),1,duration);
        var result=new PositionedComment(x,y,Ratio(Value(7,x),682),Ratio(Value(8,y),438),from,to,Value(5,0),duration,delay,travel);
        return result.Valid ? result : null;
    }

    internal float Progress(double elapsed) => (float)Math.Clamp((elapsed*1000-DelayMs)/TravelMs,0,1);
    internal float Opacity(double elapsed) => Alpha+(EndAlpha-Alpha)*(float)Math.Clamp(elapsed*1000/DurationMs,0,1);

    // Reserve the entire rotated text box within the user's display area.
    internal (float X,float Y,float Scale) Placement(double width,double height,double areaWidth,double areaHeight,double elapsed)
    {
        var angle=Rotation*Math.PI/180;
        var c=Math.Abs(Math.Cos(angle));
        var s=Math.Abs(Math.Sin(angle));
        var w=width*c+height*s;
        var h=height*c+width*s;
        var scale=Math.Clamp(Math.Min(areaWidth/Math.Max(1,w),areaHeight/Math.Max(1,h)),0,1);
        var t=Progress(elapsed);
        var x=(X+t*(EndX-X))*Math.Max(0,areaWidth-w*scale)+(w*scale-width)*.5;
        var y=(Y+t*(EndY-Y))*Math.Max(0,areaHeight-h*scale)+(h*scale-height)*.5;
        return ((float)x,(float)y,(float)scale);
    }
}
