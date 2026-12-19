using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TV.Services.Playback;

namespace TV.Controls;

public sealed partial class DanmakuOverlay
{
    private int _specialCount;

    private void ApplyEdge(DanmakuNode node)
    {
        var negative=(TranslateTransform)node.Rim.RenderTransform;
        var positive=(TranslateTransform)node.Shadow.RenderTransform;
        var edge=_prefs.TextOutline ? _prefs.Stroke*.85 : 0;
        negative.X=negative.Y=-edge;
        positive.X=edge;
        positive.Y=edge+(_prefs.Shadow ? 1.15 : 0);
        node.Rim.Visibility=_prefs.TextOutline ? Visibility.Visible : Visibility.Collapsed;
        node.Shadow.Visibility=_prefs.TextOutline || _prefs.Shadow ? Visibility.Visible : Visibility.Collapsed;
        node.Rim.Text=_prefs.TextOutline ? node.Entry.Text : "";
        node.Shadow.Text=_prefs.TextOutline || _prefs.Shadow ? node.Entry.Text : "";
    }

    private bool SpawnSpecial(DanmakuEntry entry)
    {
        if (_specialCount>=Math.Min(6,_displayRows) || entry.Position is not { Valid:true } position) return false;
        var since=entry.Seconds-_prefs.TimeOffsetSeconds;
        if (_clock.Time-since>=position.DurationMs/1000d) return false;
        var node=PrepareNode(entry);
        node.Row=-1;
        node.Started=since;
        node.Duration=position.DurationMs/1000d;
        if (node.Root.Parent==null) Children.Add(node.Root);
        _active.Add(node);
        _specialCount++;
        node.Root.Opacity=1;
        Place(node);
        return true;
    }

    // Animate the two properties on the compositor. Rebase only on pause,
    // playback-rate changes, or a new viewport. No per-frame layout work.
    private void PositionSpecial(DanmakuNode node,bool playing)
    {
        if (node.Entry.Position is not { } data || node.Visual is not { } visual) return;
        var elapsed=Math.Clamp(_clock.Time-node.Started,0,node.Duration);
        var area=Math.Max(1,_displayRows*_rowStride);
        var start=data.Placement(node.Width,node.Root.Height,_width,area,elapsed);
        var current=new Vector3(start.X,(float)_rowTop+start.Y,0);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Opacity");
        visual.CenterPoint=new((float)node.Width/2,(float)node.Root.Height/2,0);
        visual.Scale=new(start.Scale,start.Scale,1);
        visual.RotationAngleInDegrees=data.Rotation;
        visual.Opacity=data.Opacity(elapsed);
        visual.Properties.InsertVector3("Translation",current);
        var remaining=node.Duration-elapsed;
        if (!playing || remaining<.005 || _clock.Rate<=0) return;
        var compositor=visual.Compositor;
        _linearEasing??=compositor.CreateLinearEasingFunction();
        var duration=TimeSpan.FromSeconds(remaining/_clock.Rate);
        if (data.Alpha!=data.EndAlpha)
        {
            using var alpha=compositor.CreateScalarKeyFrameAnimation();
            alpha.Duration=duration;
            alpha.InsertKeyFrame(0,data.Opacity(elapsed),_linearEasing);
            alpha.InsertKeyFrame(1,data.EndAlpha,_linearEasing);
            visual.StartAnimation("Opacity",alpha);
        }
        var end=data.Placement(node.Width,node.Root.Height,_width,area,node.Duration);
        if (start.X==end.X && start.Y==end.Y) return;
        var target=new Vector3(end.X,(float)_rowTop+end.Y,0);
        using var path=compositor.CreateVector3KeyFrameAnimation();
        path.Duration=duration;
        var begin=(float)((data.DelayMs/1000d-elapsed)/remaining);
        var finish=(float)(((data.DelayMs+data.TravelMs)/1000d-elapsed)/remaining);
        path.InsertKeyFrame(0,current,_linearEasing);
        if (begin is >0 and <1) path.InsertKeyFrame(begin,current,_linearEasing);
        if (finish is >0 and <1) path.InsertKeyFrame(finish,target,_linearEasing);
        path.InsertKeyFrame(1,target,_linearEasing);
        visual.StartAnimation("Translation",path);
    }

    private static void ResetSpecial(DanmakuNode node)
    {
        if (node.Visual is not { } visual) return;
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.CenterPoint=Vector3.Zero;
        visual.Scale=Vector3.One;
        visual.RotationAngleInDegrees=0;
        visual.Opacity=1;
    }
}
