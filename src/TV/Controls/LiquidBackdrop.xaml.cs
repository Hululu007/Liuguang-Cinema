using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TV.Services;
using TV.Views;
using Windows.UI;

namespace TV.Controls;

public sealed partial class LiquidBackdrop : UserControl
{
    private readonly PointerEventHandler _moved;
    private readonly PointerEventHandler _exited;
    private FrameworkElement? _host;
    private SpriteVisual? _pool;
    private CompositionRadialGradientBrush? _incident;
    private Vector2 _last;
    private bool _tracking;
    private bool _unavailable;

    public LiquidBackdrop()
    {
        _moved = OnPointerMove;
        _exited = OnPointerLeave;
        InitializeComponent();
        ActualThemeChanged += (_, _) => RefreshLighting();
        IncidentLayer.SizeChanged += (_, _) => SizeLight();
        Unloaded += OnUnloaded;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => RefreshLighting());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_host is not null || VisualTreeHelper.GetParent(this) is not FrameworkElement host) return;
        _host = host;
        host.AddHandler(PointerMovedEvent, _moved, true);
        host.AddHandler(PointerEnteredEvent, _moved, true);
        host.AddHandler(PointerExitedEvent, _exited, true);
        MotionService.Changed += OnMotion;
        RefreshLighting();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is not { } host) return;
        host.RemoveHandler(PointerMovedEvent, _moved);
        host.RemoveHandler(PointerEnteredEvent, _moved);
        host.RemoveHandler(PointerExitedEvent, _exited);
        MotionService.Changed -= OnMotion;
        _host = null;
        ReleaseLayer();
    }

    private void OnMotion(object? sender, EventArgs args) => RefreshLighting();

    private void ReleaseLayer()
    {
        if (_pool != null) ElementCompositionPreview.SetElementChildVisual(IncidentLayer, null);
        _pool?.Dispose();
        _incident?.Dispose();
        _pool = null;
        _incident = null;
        _tracking = false;
    }

    private void RefreshLighting()
    {
        if (_host is null) return;
        var contrast = ThemeResources.IsHighContrast;
        AmbientLayer.Visibility = contrast ? Visibility.Collapsed : Visibility.Visible;
        if (_unavailable || contrast || Visibility != Visibility.Visible || !MotionService.CanAnimate)
        {
            ReleaseLayer();
            return;
        }
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(IncidentLayer).Compositor;
            if (_pool == null)
            {
                var brush = _incident = compositor.CreateRadialGradientBrush();
                brush.MappingMode = CompositionMappingMode.Absolute;
                SizeLight();
                _pool = compositor.CreateSpriteVisual();
                _pool.Opacity = 0f;
                _pool.RelativeSizeAdjustment = Vector2.One;
                _pool.Brush = brush;
                ElementCompositionPreview.SetElementChildVisual(IncidentLayer, _pool);
            }

            var light = ActualTheme == ElementTheme.Light;
            var summer = ThemeResources.IsSummer;
            var core = light
                ? (summer ? Color.FromArgb(118, 255, 255, 255) : Color.FromArgb(128, 255, 250, 232))
                : (summer ? Color.FromArgb(36, 139, 190, 255) : Color.FromArgb(32, 165, 200, 255));
            var scatter = light
                ? (summer ? Color.FromArgb(26, 123, 206, 255) : Color.FromArgb(27, 255, 224, 177))
                : (summer ? Color.FromArgb(17, 62, 206, 197) : Color.FromArgb(12, 117, 154, 225));
            var stops = _incident!.ColorStops;
            stops.Clear();
            stops.Add(compositor.CreateColorGradientStop(0f, core));
            stops.Add(compositor.CreateColorGradientStop(.46f, scatter));
            stops.Add(compositor.CreateColorGradientStop(1f, Color.FromArgb(0, scatter.R, scatter.G, scatter.B)));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            _unavailable = true;
            ReleaseLayer();
            Diagnostics.Log($"环境光回退到静态背景 {ex.HResult:X8}");
        }
    }

    private void SizeLight()
    {
        if (_incident is not { } brush) return;
        var size = Math.Min(IncidentLayer.ActualWidth, IncidentLayer.ActualHeight);
        var radius = Math.Clamp((float)size * .52f, 180f, 620f);
        brush.EllipseRadius = new Vector2(radius * 1.12f, radius);
    }

    // Both the event and the composition brush use local DIPs, even across monitors.
    // Track the final sample exactly. Only intensity is eased, never the pointer position.
    private void OnPointerMove(object sender, PointerRoutedEventArgs e)
    {
        if (_incident is null || IncidentLayer.ActualWidth <= 1 || IncidentLayer.ActualHeight <= 1) return;
        var point = e.GetCurrentPoint(IncidentLayer);
        if (point.PointerDeviceType == PointerDeviceType.Touch) return;
        TrackPoint(point.Position);
    }

    private void TrackPoint(Windows.Foundation.Point pos)
    {
        if (_incident == null) return;
        if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y) || pos.X < 0 || pos.Y < 0 ||
            pos.X >= IncidentLayer.ActualWidth || pos.Y >= IncidentLayer.ActualHeight)
        {
            SetTracking(false);
            return;
        }
        var center = new Vector2((float)pos.X, (float)pos.Y);
        if (_tracking && center == _last) return;
        _incident.EllipseCenter = _last = center;
        SetTracking(true);
    }

    private void OnPointerLeave(object sender, PointerRoutedEventArgs e)
    {
        if (!_tracking || e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        var point = e.GetCurrentPoint(IncidentLayer).Position;
        if (!ReferenceEquals(e.OriginalSource, _host) && point.X >= 0 && point.Y >= 0 &&
            point.X < IncidentLayer.ActualWidth && point.Y < IncidentLayer.ActualHeight) return;
        SetTracking(false);
    }

    internal void SuspendPointer() => SetTracking(false);

    private void SetTracking(bool tracking)
    {
        if (_pool is null || _tracking == tracking) return;
        _tracking = tracking;
        using var opacity = _pool.Compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(tracking ? 130 : 220);
        opacity.InsertKeyFrame(1, tracking ? 1 : 0);
        _pool.StartAnimation(nameof(Visual.Opacity), opacity);
    }
}
