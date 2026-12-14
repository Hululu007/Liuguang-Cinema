// A test build can drive the same local coordinates used by the routed pointer
// handlers and inspect compositor properties without moving the system mouse.
using System.Numerics;
using Microsoft.UI.Xaml;
using TV.Views;

namespace TV.Controls;

public sealed partial class LiquidBackdrop
{
    internal int TestTracking(FrameworkElement control)
    {
        if (!MotionService.CanAnimate || ThemeResources.IsHighContrast)
        {
            if (_pool != null || _tracking) throw new InvalidOperationException("ambient layer was not suspended");
            return 0;
        }
        if (_incident is null || _pool is null) throw new InvalidOperationException("missing ambient light");
        var count = 0;
        foreach (var fraction in new[] { .05, .81, .22, .97 })
        {
            var pos = control.TransformToVisual(IncidentLayer).TransformPoint(
                new(control.ActualWidth * fraction, control.ActualHeight * (1 - fraction)));
            TrackPoint(pos);
            if (!_tracking || Vector2.Distance(_incident.EllipseCenter, new((float)pos.X, (float)pos.Y)) > .05f)
                throw new InvalidOperationException("ambient light position");
            ++count;
        }
        TrackPoint(new(-1, 1));
        if (_tracking) throw new InvalidOperationException("ambient light outside");
        TrackPoint(new(4, 4));
        SuspendPointer();
        if (_tracking) throw new InvalidOperationException("ambient light deactivation");
        return count;
    }
}

public static partial class GlassOpticsEngine
{
    internal static int CheckControlLight(FrameworkElement control)
    {
        if (!Sessions.TryGetValue(control, out var session))
            throw new InvalidOperationException("missing glass handler");
        var count = session.TestTracking();
        ReleasePointer(control.XamlRoot);
        if (session.HasPointer) throw new InvalidOperationException("control light deactivation");
        return count;
    }

    private sealed partial class OpticsSession
    {
        internal int TestTracking()
        {
            if (!CanAnimatePointer) return 0;
            var count = 0;
            foreach (var fraction in new[] { .01f, .98f, .24f, .83f, .42f })
            {
                var p = new Vector2((float)_visualHost.ActualWidth * fraction,
                    (float)_visualHost.ActualHeight * (1 - fraction));
                TrackPoint(p.X, p.Y, false);
                if (!_isHovering || _transmissionBrush?.EllipseCenter != p || _lensCoreBrush?.EllipseCenter != p ||
                    _rimBrush?.EllipseCenter != p || _lensCoreBrush.GradientOriginOffset != Vector2.Zero)
                    throw new InvalidOperationException("optical centre diverged from control coordinates");
                if (count == 1)
                {
                    TrackPoint(-1, 0, false);
                    if (HasPointer) throw new InvalidOperationException("hover stayed outside");
                }
                ++count;
            }
            return count;
        }
    }
}
