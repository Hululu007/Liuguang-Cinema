using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TV.Services;
using TV.Views;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TV.Controls;

public enum GlassOpticsMode
{
    Off = 0,
    Interactive = 1,
    Ambient = 2
}

public enum GlassOpticsProfile
{
    Standard = 0,
    Cinema = 1,
    Rail = 2,
    Card = 3,
    Control = 4
}

public enum OpticsGestureState
{
    Idle = 0,
    HoverGlide = 1,
    PressHold = 2,
    DragFollow = 3
}

/// <summary>
/// Dedicated GPU-composited physical sunlight &amp; optical glass engine (SHIRO · MA · OPTICAL GLASS).
/// Simulates realistic sunlight interaction with beveled optical glass on WinUI 3's DWM Compositor thread:
///   1. Resting global directional sunlight/moonlight field (upper-left key + cool counter-bounce, zero idle loops)
///   2. Dynamic Snell's Law crown-glass (n=1.52) 5-stop volumetric transmission + velocity-coupled caustic lens parallax
///   3. Schlick Fresnel chamfered rim reflection with restrained chromatic dispersion
///   4. Dual top &amp; bottom total-internal-reflection (TIR) caustic ridges tracking pointer glide &amp; wheel scroll
///   5. Full mouse gesture feedback: hover bloom, velocity-aware glide, press-hold optical compression,
///      inertial drag trail, smooth release recovery, and restrained right-click rim shimmer
///   6. Coupled external incident light diffuse wash + directional Fresnel rim catchlight
/// Strictly maintains 0% idle GPU/CPU cost, SwapChainPanel safety (zero ThemeShadow, zero extra AcrylicBrush),
/// Deduplicated local pointer coordinates, no per-frame timers, and HighContrast + MotionService compliance.
/// </summary>
public static partial class GlassOpticsEngine
{
    private sealed class EasingCache(Compositor c)
    {
        public ImplicitAnimationCollection Diffusion { get; } = CreateDiffusion(c);

        private static ImplicitAnimationCollection CreateDiffusion(Compositor compositor)
        {
            var animation = compositor.CreateVector2KeyFrameAnimation();
            animation.Target = nameof(CompositionRadialGradientBrush.EllipseRadius);
            animation.Duration = TimeSpan.FromMilliseconds(116);
            animation.InsertExpressionKeyFrame(1f, "this.FinalValue",
                compositor.CreateCubicBezierEasingFunction(new Vector2(.18f, .8f), new Vector2(.29f, 1)));
            var collection = compositor.CreateImplicitAnimationCollection();
            collection[animation.Target] = animation;
            return collection;
        }

        public CubicBezierEasingFunction EaseOutExpo { get; } = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
        public CubicBezierEasingFunction EaseOutQuint { get; } = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
    }

    private static readonly AccessibilitySettings Accessibility = new();
    private static readonly ConditionalWeakTable<FrameworkElement, OpticsSession> Sessions = new();
    private static readonly ConditionalWeakTable<Compositor, EasingCache> Easings = new();

    private static EasingCache GetEasings(Compositor compositor) =>
        Easings.GetValue(compositor, static c => new EasingCache(c));

    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.RegisterAttached(
            "Mode",
            typeof(GlassOpticsMode),
            typeof(GlassOpticsEngine),
            new PropertyMetadata(GlassOpticsMode.Off, OnOpticsPropertyChanged));

    public static readonly DependencyProperty ProfileProperty =
        DependencyProperty.RegisterAttached(
            "Profile",
            typeof(GlassOpticsProfile),
            typeof(GlassOpticsEngine),
            new PropertyMetadata(GlassOpticsProfile.Standard, OnOpticsPropertyChanged));

    public static readonly DependencyProperty RadiusOverrideProperty =
        DependencyProperty.RegisterAttached(
            "RadiusOverride",
            typeof(double),
            typeof(GlassOpticsEngine),
            new PropertyMetadata(-1.0, OnOpticsPropertyChanged));

    public static GlassOpticsMode GetMode(DependencyObject obj) => (GlassOpticsMode)obj.GetValue(ModeProperty);
    public static void SetMode(DependencyObject obj, GlassOpticsMode value) => obj.SetValue(ModeProperty, value);

    public static GlassOpticsProfile GetProfile(DependencyObject obj) => (GlassOpticsProfile)obj.GetValue(ProfileProperty);
    public static void SetProfile(DependencyObject obj, GlassOpticsProfile value) => obj.SetValue(ProfileProperty, value);

    public static double GetRadiusOverride(DependencyObject obj) => (double)obj.GetValue(RadiusOverrideProperty);
    public static void SetRadiusOverride(DependencyObject obj, double value) => obj.SetValue(RadiusOverrideProperty, value);

    private static void OnOpticsPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        var mode = GetMode(element);
        if (mode == GlassOpticsMode.Off)
        {
            Detach(element);
            return;
        }
        AttachOrUpdate(element, element, mode, GetProfile(element), GetRadiusOverride(element));
    }

    /// <summary>
    /// Attaches optical glass rendering where pointer events are observed on <paramref name="pointerHost"/>
    /// and GPU Composition visuals are hosted inside <paramref name="visualHost"/> (such as GlassSurface's OpticsHost).
    /// </summary>
    public static void AttachOrUpdate(
        FrameworkElement pointerHost,
        FrameworkElement visualHost,
        GlassOpticsMode mode,
        GlassOpticsProfile profile = GlassOpticsProfile.Standard,
        double radiusOverride = -1.0)
    {
        if (mode == GlassOpticsMode.Off)
        {
            Detach(pointerHost);
            return;
        }

        if (Sessions.TryGetValue(pointerHost, out var session))
            session.UpdateConfig(visualHost, mode, profile, radiusOverride);
        else
            Sessions.Add(pointerHost, new OpticsSession(pointerHost, visualHost, mode, profile, radiusOverride));
    }

    public static void NotifyGeometryChanged(FrameworkElement pointerHost)
    {
        if (Sessions.TryGetValue(pointerHost, out var session))
            session.SyncGeometry();
    }

    internal static bool TracksPointer(FrameworkElement element) => Sessions.TryGetValue(element, out _);

    internal static void ReleaseHost(FrameworkElement element)
    {
        if (Sessions.TryGetValue(element, out var session) && session.HasPointer) session.ReleasePointer();
    }

    internal static void ReleasePointer(XamlRoot? root)
    {
        if (root is null) return;
        foreach (var (host, session) in Sessions)
            if (session.HasPointer && host.DispatcherQueue.HasThreadAccess && ReferenceEquals(host.XamlRoot, root))
                session.ReleasePointer();
    }

    internal static bool IsClickEffectHost(Type type) =>
        typeof(ButtonBase).IsAssignableFrom(type) || type == typeof(AnchoredChoice) || type == typeof(ToggleSwitch);

    internal static bool SupportsPressEffect(Type type, GlassOpticsProfile profile) =>
        IsClickEffectHost(type) || profile == GlassOpticsProfile.Card;

    internal static OpticsGestureState ResolveGestureState(bool isHovering, bool isPressed, bool isDragging) =>
        isDragging ? OpticsGestureState.DragFollow
        : isPressed ? OpticsGestureState.PressHold
        : isHovering ? OpticsGestureState.HoverGlide
        : OpticsGestureState.Idle;

    internal static void SetIncidentLight(FrameworkElement host, Vector2 direction, float illuminance, float warmth = 0.65f)
    {
        if (Sessions.TryGetValue(host, out var session))
            session.SetIncidentLight(direction, illuminance, warmth);
    }

    public static void Detach(FrameworkElement pointerHost)
    {
        if (Sessions.TryGetValue(pointerHost, out var session))
        {
            session.Detach();
            Sessions.Remove(pointerHost);
        }
    }

    /// <summary>Schlick Fresnel approximation for optical crown glass (n ≈ 1.52, F0 ≈ 0.042).</summary>
    private static float Fresnel(float cosine)
    {
        const float f0 = 0.042f;
        var oneMinus = 1f - Math.Clamp(cosine, 0f, 1f);
        var sq = oneMinus * oneMinus;
        return f0 + (1f - f0) * (sq * sq * oneMinus);
    }

    private sealed partial class OpticsSession
    {
        private readonly FrameworkElement _pointerHost;
        private FrameworkElement _visualHost;
        private GlassOpticsMode _mode;
        private GlassOpticsProfile _profile;
        private double _radiusOverride;

        private Compositor? _compositor;
        private ContainerVisual? _rootVisual;
        private ContainerVisual? _hoverVisualGroup;

        // Resting global sunlight layer (zero idle animation cost — static GPU gradient calibrated to upper-left sun)
        private ShapeVisual? _solarAmbientVisual;
        private CompositionLinearGradientBrush? _solarFillBrush;
        private ShapeVisual? _solarBevelVisual;
        private CompositionLinearGradientBrush? _solarBevelBrush;

        // Dynamic hover optical layers
        private ShapeVisual? _transmissionVisual;
        private CompositionRoundedRectangleGeometry? _transmissionGeometry;
        private CompositionRadialGradientBrush? _transmissionBrush;

        private ShapeVisual? _lensCoreVisual;
        private CompositionRadialGradientBrush? _lensCoreBrush;

        private ShapeVisual? _fresnelRimVisual;
        private CompositionRoundedRectangleGeometry? _rimGeometry;
        private CompositionRadialGradientBrush? _rimBrush;

        private ShapeVisual? _causticRidgeVisual;
        private CompositionRectangleGeometry? _causticGeometry;
        private CompositionRadialGradientBrush? _causticBrush;

        private ShapeVisual? _bottomBounceVisual;
        private CompositionRectangleGeometry? _bottomBounceGeometry;
        private CompositionRadialGradientBrush? _bottomBounceBrush;

        // Click caustic refraction shockwave
        private ShapeVisual? _rippleVisual;
        private CompositionRoundedRectangleGeometry? _rippleGeometry;
        private CompositionRadialGradientBrush? _rippleBrush;

        // Coupled external incident light (diffuse wash + directional Fresnel rim catchlight)
        private ContainerVisual? _incidentGroup;
        private ShapeVisual? _incidentDiffuseVisual;
        private CompositionRadialGradientBrush? _incidentDiffuseBrush;
        private ShapeVisual? _incidentRimVisual;
        private CompositionRadialGradientBrush? _incidentRimBrush;
        private Vector2KeyFrameAnimation? _incidentCenterAnim;
        private Vector2KeyFrameAnimation? _incidentRimCenterAnim;
        private ScalarKeyFrameAnimation? _incidentOpacityAnim;

        private CubicBezierEasingFunction? _easeOutExpo;
        private CubicBezierEasingFunction? _easeOutQuint;

        private readonly PointerEventHandler _movedHandler;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private readonly PointerEventHandler _captureLostHandler;
        private readonly PointerEventHandler _canceledHandler;
        private readonly PointerEventHandler _pressedHandler;
        private readonly PointerEventHandler _releasedHandler;
        private readonly PointerEventHandler _wheelHandler;

        private bool _wired;
        private bool _watchingMotion;
        private bool _visualsReady;
        private bool _visualsUnavailable;
        private bool _isHovering;
        private bool _pressed;
        private bool _dragging;
        private float _lastX = -1000f;
        private float _lastY = -1000f;
        private Vector2 _baseTransRadius;
        private Vector2 _baseLensRadius;
        private float _width;
        private float _height;

        public OpticsSession(
            FrameworkElement pointerHost,
            FrameworkElement visualHost,
            GlassOpticsMode mode,
            GlassOpticsProfile profile,
            double radiusOverride)
        {
            _pointerHost = pointerHost;
            _visualHost = visualHost;
            _mode = mode;
            _profile = profile;
            _radiusOverride = radiusOverride;

            _movedHandler = OnPointerMoved;
            _enteredHandler = OnPointerEntered;
            _exitedHandler = OnPointerExited;
            _captureLostHandler = OnCaptureLost;
            _canceledHandler = (_, _) => ReleasePointer();
            _pressedHandler = OnPointerPressed;
            _releasedHandler = OnPointerReleased;
            _wheelHandler = OnPointerWheelChanged;

            Wire();
        }

        public void UpdateConfig(FrameworkElement visualHost, GlassOpticsMode mode, GlassOpticsProfile profile, double radiusOverride)
        {
            var hostChanged = !ReferenceEquals(_visualHost, visualHost);
            if (hostChanged)
            {
                ClearChildVisual();
                _visualHost.Loaded -= OnVisualLoaded;
                _visualHost.SizeChanged -= OnVisualSizeChanged;
                _visualHost = visualHost;
                _visualHost.Loaded += OnVisualLoaded;
                _visualHost.SizeChanged += OnVisualSizeChanged;
                _visualsUnavailable = false;
            }
            _mode = mode;
            _profile = profile;
            _radiusOverride = radiusOverride;
            if (_visualsReady)
            {
                ApplyPalette();
                SyncGeometry();
                OnMotionChanged(this, EventArgs.Empty);
            }
            else if (ShouldEagerlyAttachSolarLayer && _visualHost.IsLoaded)
            {
                TryEnsureVisuals();
            }
        }

        /// <summary>
        /// Materialize static light layer on load for architectural glass panels (GlassSurface, Ambient, Rail),
        /// while keeping transparent buttons, virtualized Cards, and small Controls clean until pointer hover or incident light.
        /// </summary>
        private bool ShouldEagerlyAttachSolarLayer =>
            !Accessibility.HighContrast &&
            (_mode == GlassOpticsMode.Ambient ||
             _pointerHost is GlassSurface ||
             _profile == GlassOpticsProfile.Rail);

        private void SyncRestingLight()
        {
            if (_rootVisual is not null) _rootVisual.IsVisible = CanRenderAny;
            var opacity = ShouldEagerlyAttachSolarLayer ? 1f : 0f;
            if (_solarAmbientVisual is not null) _solarAmbientVisual.Opacity = opacity;
            if (_solarBevelVisual is not null) _solarBevelVisual.Opacity = opacity;
        }

        private void Wire()
        {
            if (_wired) return;
            _wired = true;
            _pointerHost.Loaded += OnPointerHostLoaded;
            _pointerHost.Unloaded += OnUnloaded;
            _pointerHost.ActualThemeChanged += OnThemeChanged;
            _visualHost.Loaded += OnVisualLoaded;
            _visualHost.SizeChanged += OnVisualSizeChanged;

            _pointerHost.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerMovedEvent, _movedHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerCanceledEvent, _canceledHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerCaptureLostEvent, _captureLostHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, handledEventsToo: true);
            _pointerHost.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: true);

            if (ShouldEagerlyAttachSolarLayer && _visualHost.IsLoaded)
                TryEnsureVisuals();
        }

        public void Detach()
        {
            if (!_wired) return;
            _wired = false;
            _pointerHost.Loaded -= OnPointerHostLoaded;
            _pointerHost.Unloaded -= OnUnloaded;
            _pointerHost.ActualThemeChanged -= OnThemeChanged;
            _visualHost.Loaded -= OnVisualLoaded;
            _visualHost.SizeChanged -= OnVisualSizeChanged;

            _pointerHost.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _pointerHost.RemoveHandler(UIElement.PointerMovedEvent, _movedHandler);
            _pointerHost.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _pointerHost.RemoveHandler(UIElement.PointerCanceledEvent, _canceledHandler);
            _pointerHost.RemoveHandler(UIElement.PointerCaptureLostEvent, _captureLostHandler);
            _pointerHost.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            _pointerHost.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
            _pointerHost.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
            StopWatchingMotion();
            ClearChildVisual();
        }

        private void OnPointerHostLoaded(object sender, RoutedEventArgs e)
        {
            _visualsUnavailable = false;
            if (ShouldEagerlyAttachSolarLayer) TryEnsureVisuals();
        }

        private void OnVisualLoaded(object sender, RoutedEventArgs e)
        {
            if (ShouldEagerlyAttachSolarLayer)
                TryEnsureVisuals();
        }

        private void WatchMotion()
        {
            if (_watchingMotion) return;
            MotionService.Changed += OnMotionChanged;
            _watchingMotion = true;
        }

        private void StopWatchingMotion()
        {
            if (!_watchingMotion) return;
            MotionService.Changed -= OnMotionChanged;
            _watchingMotion = false;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopWatchingMotion();
            ClearChildVisual();
        }

        private void OnThemeChanged(FrameworkElement sender, object args)
        {
            ApplyPalette();
            SyncGeometry();
            SyncRestingLight();
        }

        private void OnMotionChanged(object? sender, EventArgs e)
        {
            if (!CanAnimatePointer && _hoverVisualGroup is not null)
            {
                _pressed = _dragging = _isHovering = false;

                _hoverVisualGroup.StopAnimation(nameof(Visual.Opacity));
                _hoverVisualGroup.Opacity = 0f;
                if (_rippleVisual is not null)
                {
                    _rippleVisual.StopAnimation(nameof(Visual.Opacity));
                    _rippleVisual.Opacity = 0f;
                }
            }
            if (!CanReflectIncident && _incidentGroup is not null)
            {
                _incidentGroup.StopAnimation(nameof(Visual.Opacity));
                _incidentGroup.Opacity = 0f;
            }
            SyncRestingLight();
        }

        internal void SetIncidentLight(Vector2 direction, float illuminance, float warmth)
        {
            if ((illuminance <= 0.001f && _incidentGroup is null) || !CanReflectIncident ||
                !TryEnsureVisuals() || _width <= 1f || _height <= 1f)
            {
                if (illuminance <= 0.001f && _incidentGroup is not null)
                {
                    _incidentGroup.StopAnimation(nameof(Visual.Opacity));
                    _incidentGroup.Opacity = 0f;
                }
                return;
            }

            var compositor = _compositor!;
            if (_incidentGroup is null)
            {
                _incidentGroup = compositor.CreateContainerVisual();
                _incidentGroup.Opacity = 0f;

                _incidentDiffuseBrush = compositor.CreateRadialGradientBrush();
                _incidentDiffuseBrush.MappingMode = CompositionMappingMode.Absolute;
                var diffuseShape = compositor.CreateSpriteShape(_transmissionGeometry);
                diffuseShape.FillBrush = _incidentDiffuseBrush;
                _incidentDiffuseVisual = compositor.CreateShapeVisual();
                _incidentDiffuseVisual.Shapes.Add(diffuseShape);

                _incidentRimBrush = compositor.CreateRadialGradientBrush();
                _incidentRimBrush.MappingMode = CompositionMappingMode.Absolute;
                var rimShape = compositor.CreateSpriteShape(_rimGeometry);
                rimShape.StrokeBrush = _incidentRimBrush;
                rimShape.StrokeThickness = _profile == GlassOpticsProfile.Cinema ? 1.35f : 1.15f;
                _incidentRimVisual = compositor.CreateShapeVisual();
                _incidentRimVisual.Shapes.Add(rimShape);

                _incidentGroup.Children.InsertAtTop(_incidentDiffuseVisual);
                _incidentGroup.Children.InsertAtTop(_incidentRimVisual);
                _rootVisual!.Children.InsertAbove(_incidentGroup, _solarBevelVisual);

                _incidentCenterAnim = compositor.CreateVector2KeyFrameAnimation();
                _incidentCenterAnim.Duration = TimeSpan.FromMilliseconds(240);
                _incidentRimCenterAnim = compositor.CreateVector2KeyFrameAnimation();
                _incidentRimCenterAnim.Duration = TimeSpan.FromMilliseconds(240);
                _incidentOpacityAnim = compositor.CreateScalarKeyFrameAnimation();
                _incidentOpacityAnim.Duration = TimeSpan.FromMilliseconds(240);
                ApplyIncidentPalette(warmth);
            }

            var size = new Vector2(_width, _height);
            _incidentGroup.Size = size;
            _incidentDiffuseVisual!.Size = size;
            _incidentRimVisual!.Size = size;

            var clampedDir = new Vector2(Math.Clamp(direction.X, -1.6f, 1.6f), Math.Clamp(direction.Y, -1.6f, 1.6f));
            var rx = Math.Clamp(_width * 0.52f, 92f, 420f);
            var ry = Math.Clamp(_height * 1.18f, 68f, 260f);
            _incidentDiffuseBrush!.EllipseRadius = new Vector2(rx, ry);

            var rimR = Math.Clamp(MathF.Max(_width, _height) * 0.58f, 90f, 360f);
            _incidentRimBrush!.EllipseRadius = new Vector2(rimR, rimR * 0.84f);

            var incidenceCos = 0.62f / MathF.Sqrt(0.3844f + clampedDir.LengthSquared());
            var fresnelGain = 0.58f + 1.55f * Fresnel(incidenceCos);
            var targetOpacity = Math.Clamp(illuminance * fresnelGain, 0f, 0.96f);

            // Diffuse wash enters from the sunward side; Fresnel rim focuses right along the sunward beveled edge
            var diffuseCenter = new Vector2(
                (0.5f + clampedDir.X * 0.38f) * _width,
                (0.24f + clampedDir.Y * 0.30f) * _height);
            var rimCenter = new Vector2(
                (0.5f + clampedDir.X * 0.48f) * _width,
                (0.16f + clampedDir.Y * 0.36f) * _height);

            _incidentDiffuseBrush.GradientOriginOffset = -clampedDir * 14f;
            _incidentCenterAnim!.InsertKeyFrame(1f, diffuseCenter, _easeOutQuint!);
            _incidentDiffuseBrush.StartAnimation(nameof(CompositionRadialGradientBrush.EllipseCenter), _incidentCenterAnim);

            _incidentRimCenterAnim!.InsertKeyFrame(1f, rimCenter, _easeOutQuint!);
            _incidentRimBrush.StartAnimation(nameof(CompositionRadialGradientBrush.EllipseCenter), _incidentRimCenterAnim);

            _incidentOpacityAnim!.InsertKeyFrame(1f, targetOpacity, _easeOutQuint!);
            _incidentGroup.StartAnimation(nameof(Visual.Opacity), _incidentOpacityAnim);
        }

        private void ApplyIncidentPalette(float warmth)
        {
            if (_compositor is null || _incidentDiffuseBrush is null || _incidentRimBrush is null) return;
            var w = Math.Clamp(warmth, 0f, 1f);
            var coreR = (byte)Math.Clamp((int)MathF.Round(244 + 11 * w), 0, 255);
            var coreG = (byte)Math.Clamp((int)MathF.Round(232 + 12 * w), 0, 255);
            var coreB = (byte)Math.Clamp((int)MathF.Round(228 - 28 * w), 0, 255);

            _incidentDiffuseBrush.ColorStops.Clear();
            _incidentDiffuseBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(62, coreR, coreG, coreB)));
            _incidentDiffuseBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.32f, Color.FromArgb(30, 232, 224, 240)));
            _incidentDiffuseBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, Color.FromArgb(12, 184, 214, 252)));
            _incidentDiffuseBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 184, 214, 252)));

            _incidentRimBrush.ColorStops.Clear();
            _incidentRimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(196, 255, 248, 232)));
            _incidentRimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.36f, Color.FromArgb(98, 255, 226, 188)));
            _incidentRimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.70f, Color.FromArgb(46, 186, 218, 255)));
            _incidentRimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 186, 218, 255)));
        }

        private void OnVisualSizeChanged(object sender, SizeChangedEventArgs e) => SyncGeometry();

        private bool CanRenderAny => !Accessibility.HighContrast && _mode != GlassOpticsMode.Off;

        private (float Hover, float Bend, float Ripple, int EnterMs, int ExitMs) Behavior => _profile switch
        {
            GlassOpticsProfile.Cinema => (0.74f, 0.62f, 0.74f, 220, 260),
            GlassOpticsProfile.Control => (0.84f, 0.82f, 0.64f, 150, 180),
            GlassOpticsProfile.Card => (0.80f, 0.82f, 0.76f, 180, 210),
            GlassOpticsProfile.Rail => (0.58f, 0.55f, 0.50f, 260, 280),
            _ => (0.88f, 1.0f, 0.86f, 180, 220)
        };

        private bool CanAnimatePointer =>
            _mode == GlassOpticsMode.Interactive &&
            !Accessibility.HighContrast &&
            MotionService.CanAnimate;

        private bool CanReflectIncident =>
            CanRenderAny &&
            MotionService.CanAnimate &&
            MotionService.CanRunAmbientLoops;

        private bool TryEnsureVisuals()
        {
            if (_visualsUnavailable || !CanRenderAny || !_visualHost.IsLoaded) return false;
            if (_visualsReady) return true;
            try
            {
                CreateVisuals();
                return true;
            }
            catch (Exception ex) when (ex is COMException or NotSupportedException)
            {
                _visualsUnavailable = true;
                ClearChildVisual();
                Diagnostics.Log($"玻璃光效不可用，保留基础样式: {ex.HResult:X8}");
                return false;
            }
        }

        private void CreateVisuals()
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(_visualHost);
            var c = hostVisual.Compositor;
            _compositor = c;
            var easings = GetEasings(c);
            _easeOutExpo = easings.EaseOutExpo;
            _easeOutQuint = easings.EaseOutQuint;

            _rootVisual = c.CreateContainerVisual();
            _rootVisual.Clip = c.CreateInsetClip();

            // Shared rounded geometries
            _transmissionGeometry = c.CreateRoundedRectangleGeometry();
            _rimGeometry = c.CreateRoundedRectangleGeometry();
            _causticGeometry = c.CreateRectangleGeometry();
            _bottomBounceGeometry = c.CreateRectangleGeometry();
            _rippleGeometry = c.CreateRoundedRectangleGeometry();

            // Layer 0a: Resting global directional sunlight wash (upper-left warm solar key -> cool sky tail)
            _solarFillBrush = c.CreateLinearGradientBrush();
            _solarFillBrush.MappingMode = CompositionMappingMode.Relative;
            _solarFillBrush.StartPoint = new Vector2(0.06f, 0.0f);
            _solarFillBrush.EndPoint = new Vector2(0.94f, 1.0f);
            var solarFillShape = c.CreateSpriteShape(_transmissionGeometry);
            solarFillShape.FillBrush = _solarFillBrush;
            _solarAmbientVisual = c.CreateShapeVisual();
            _solarAmbientVisual.Shapes.Add(solarFillShape);

            // Layer 0b: Resting directional sunlight bevel rim (catches upper-left daylight along chamfer)
            _solarBevelBrush = c.CreateLinearGradientBrush();
            _solarBevelBrush.MappingMode = CompositionMappingMode.Relative;
            _solarBevelBrush.StartPoint = new Vector2(0.08f, 0.0f);
            _solarBevelBrush.EndPoint = new Vector2(0.92f, 1.0f);
            var solarBevelShape = c.CreateSpriteShape(_rimGeometry);
            solarBevelShape.StrokeBrush = _solarBevelBrush;
            solarBevelShape.StrokeThickness = 1.0f;
            _solarBevelVisual = c.CreateShapeVisual();
            _solarBevelVisual.Shapes.Add(solarBevelShape);

            _rootVisual.Children.InsertAtTop(_solarAmbientVisual);
            _rootVisual.Children.InsertAtTop(_solarBevelVisual);

            // Hover optical group
            _hoverVisualGroup = c.CreateContainerVisual();
            _hoverVisualGroup.Opacity = 0f;

            // Layer 1: Volumetric specular transmission + Snell lateral refraction
            _transmissionBrush = c.CreateRadialGradientBrush();
            _transmissionBrush.MappingMode = CompositionMappingMode.Absolute;
            var transShape = c.CreateSpriteShape(_transmissionGeometry);
            transShape.FillBrush = _transmissionBrush;
            _transmissionVisual = c.CreateShapeVisual();
            _transmissionVisual.Shapes.Add(transShape);

            // Layer 1b: Focused convex optical lens caustic core
            _lensCoreBrush = c.CreateRadialGradientBrush();
            _lensCoreBrush.MappingMode = CompositionMappingMode.Absolute;
            var lensCoreShape = c.CreateSpriteShape(_transmissionGeometry);
            lensCoreShape.FillBrush = _lensCoreBrush;
            _lensCoreVisual = c.CreateShapeVisual();
            _lensCoreVisual.Shapes.Add(lensCoreShape);

            // Layer 2: Schlick Fresnel chamfered edge refraction + chromatic dispersion
            _rimBrush = c.CreateRadialGradientBrush();
            _rimBrush.MappingMode = CompositionMappingMode.Absolute;
            var rimShape = c.CreateSpriteShape(_rimGeometry);
            rimShape.StrokeBrush = _rimBrush;
            rimShape.StrokeThickness = _profile == GlassOpticsProfile.Cinema ? 1.45f : 1.3f;
            _fresnelRimVisual = c.CreateShapeVisual();
            _fresnelRimVisual.Shapes.Add(rimShape);

            // Layer 3a: Top-bevel total-internal-reflection caustic ridge
            _causticBrush = c.CreateRadialGradientBrush();
            _causticBrush.MappingMode = CompositionMappingMode.Absolute;
            var causticShape = c.CreateSpriteShape(_causticGeometry);
            causticShape.FillBrush = _causticBrush;
            _causticRidgeVisual = c.CreateShapeVisual();
            _causticRidgeVisual.Shapes.Add(causticShape);

            // Layer 3b: Bottom inner-lip counter-refracted sunlight bounce
            _bottomBounceBrush = c.CreateRadialGradientBrush();
            _bottomBounceBrush.MappingMode = CompositionMappingMode.Absolute;
            var bottomShape = c.CreateSpriteShape(_bottomBounceGeometry);
            bottomShape.FillBrush = _bottomBounceBrush;
            _bottomBounceVisual = c.CreateShapeVisual();
            _bottomBounceVisual.Shapes.Add(bottomShape);

            // All optical centres follow the pointer on the same frame. Only the
            // footprint changes gradually as pressure changes. This also prevents
            // a streak from the previous hover when entering from another edge.
            _transmissionBrush.ImplicitAnimations = easings.Diffusion;
            _hoverVisualGroup.Children.InsertAtTop(_transmissionVisual);
            _hoverVisualGroup.Children.InsertAtTop(_lensCoreVisual);
            _hoverVisualGroup.Children.InsertAtTop(_fresnelRimVisual);
            _hoverVisualGroup.Children.InsertAtTop(_causticRidgeVisual);
            _hoverVisualGroup.Children.InsertAtTop(_bottomBounceVisual);

            // Layer 4: Expanding click caustic refraction shockwave
            _rippleBrush = c.CreateRadialGradientBrush();
            _rippleBrush.MappingMode = CompositionMappingMode.Absolute;
            _rippleBrush.EllipseRadius = new Vector2(10f, 10f);
            var rippleShape = c.CreateSpriteShape(_rippleGeometry);
            rippleShape.FillBrush = _rippleBrush;
            _rippleVisual = c.CreateShapeVisual();
            _rippleVisual.Opacity = 0f;
            _rippleVisual.Shapes.Add(rippleShape);

            _rootVisual.Children.InsertAtTop(_hoverVisualGroup);
            _rootVisual.Children.InsertAtTop(_rippleVisual);

            ElementCompositionPreview.SetElementChildVisual(_visualHost, _rootVisual);
            _visualsReady = true;
            SyncRestingLight();
            WatchMotion();
            ApplyPalette();
            SyncGeometry();
        }

        private void ClearChildVisual()
        {
            StopWatchingMotion();
            if (_visualsReady)
            {
                try { ElementCompositionPreview.SetElementChildVisual(_visualHost, null); } catch { }
            }
            _visualsReady = false;
            _isHovering = false;
            _pressed = _dragging = false;
            _lastX = _lastY = -1000f;

            _width = _height = 0f;
            _compositor = null;
            _easeOutExpo = _easeOutQuint = null;
            _solarFillBrush?.Dispose(); _solarFillBrush = null;
            _solarAmbientVisual?.Dispose(); _solarAmbientVisual = null;
            _solarBevelBrush?.Dispose(); _solarBevelBrush = null;
            _solarBevelVisual?.Dispose(); _solarBevelVisual = null;
            _transmissionBrush?.Dispose(); _transmissionBrush = null;
            _transmissionGeometry?.Dispose(); _transmissionGeometry = null;
            _transmissionVisual?.Dispose(); _transmissionVisual = null;
            _lensCoreBrush?.Dispose(); _lensCoreBrush = null;
            _lensCoreVisual?.Dispose(); _lensCoreVisual = null;
            _rimBrush?.Dispose(); _rimBrush = null;
            _rimGeometry?.Dispose(); _rimGeometry = null;
            _fresnelRimVisual?.Dispose(); _fresnelRimVisual = null;
            _causticBrush?.Dispose(); _causticBrush = null;
            _causticGeometry?.Dispose(); _causticGeometry = null;
            _causticRidgeVisual?.Dispose(); _causticRidgeVisual = null;
            _bottomBounceBrush?.Dispose(); _bottomBounceBrush = null;
            _bottomBounceGeometry?.Dispose(); _bottomBounceGeometry = null;
            _bottomBounceVisual?.Dispose(); _bottomBounceVisual = null;
            _rippleBrush?.Dispose(); _rippleBrush = null;
            _rippleGeometry?.Dispose(); _rippleGeometry = null;
            _rippleVisual?.Dispose(); _rippleVisual = null;
            _hoverVisualGroup?.Dispose(); _hoverVisualGroup = null;
            _incidentDiffuseBrush?.Dispose(); _incidentDiffuseBrush = null;
            _incidentDiffuseVisual?.Dispose(); _incidentDiffuseVisual = null;
            _incidentRimBrush?.Dispose(); _incidentRimBrush = null;
            _incidentRimVisual?.Dispose(); _incidentRimVisual = null;
            _incidentGroup?.Dispose(); _incidentGroup = null;
            _rootVisual?.Dispose(); _rootVisual = null;
            _incidentCenterAnim?.Dispose();
            _incidentRimCenterAnim?.Dispose();
            _incidentOpacityAnim?.Dispose();
            _incidentCenterAnim = null;
            _incidentRimCenterAnim = null;
            _incidentOpacityAnim = null;
        }

        public void SyncGeometry()
        {
            if (!_visualsReady || _rootVisual is null) return;
            var w = (float)_visualHost.ActualWidth;
            var h = (float)_visualHost.ActualHeight;
            if (w <= 1f || h <= 1f) return;
            _width = w;
            _height = h;

            var size = new Vector2(w, h);
            _rootVisual.Size = size;
            _solarAmbientVisual!.Size = size;
            _solarBevelVisual!.Size = size;
            _hoverVisualGroup!.Size = size;
            _transmissionVisual!.Size = size;
            _lensCoreVisual!.Size = size;
            _fresnelRimVisual!.Size = size;
            _causticRidgeVisual!.Size = size;
            _bottomBounceVisual!.Size = size;
            _rippleVisual!.Size = size;
            if (_incidentGroup is not null)
            {
                _incidentGroup.Size = size;
                _incidentDiffuseVisual!.Size = size;
                _incidentRimVisual!.Size = size;
            }

            var r = ResolveCornerRadius(w, h);
            var corner = new Vector2(r, r);

            _transmissionGeometry!.Offset = Vector2.Zero;
            _transmissionGeometry.Size = size;
            _transmissionGeometry.CornerRadius = corner;

            var inset = 0.75f;
            var rimSize = new Vector2(Math.Max(1f, w - inset * 2f), Math.Max(1f, h - inset * 2f));
            var rimCorner = Math.Max(0f, r - inset);
            _rimGeometry!.Offset = new Vector2(inset, inset);
            _rimGeometry.Size = rimSize;
            _rimGeometry.CornerRadius = new Vector2(rimCorner, rimCorner);

            var causticInset = Math.Clamp(r * 0.62f, 4f, Math.Max(4f, w * 0.25f));
            var causticWidth = Math.Max(2f, w - causticInset * 2f);
            _causticGeometry!.Offset = new Vector2(causticInset, 0.5f);
            _causticGeometry.Size = new Vector2(causticWidth, 1.25f);

            _bottomBounceGeometry!.Offset = new Vector2(causticInset, Math.Max(1f, h - 1.5f));
            _bottomBounceGeometry.Size = new Vector2(causticWidth, 1.0f);

            _rippleGeometry!.Offset = Vector2.Zero;
            _rippleGeometry.Size = size;
            _rippleGeometry.CornerRadius = corner;

            // Calibrate optical radii to glass material:
            // Light (sunlight + frosted glass) diffuses wider and softer;
            // Dark (moonlight + clear glass) focuses crisper and tighter;
            // Cinema stays fixed and theme-independent.
            var isFrostedLight = _pointerHost.ActualTheme == ElementTheme.Light && _profile != GlassOpticsProfile.Cinema;
            var transFactor = isFrostedLight ? 0.64f : 0.50f;
            var transRadius = Math.Clamp(MathF.Max(w, h) * transFactor, 100f, isFrostedLight ? 400f : 340f);
            _baseTransRadius = new Vector2(transRadius, transRadius * (isFrostedLight ? 0.94f : 0.86f));
            _transmissionBrush!.EllipseRadius = _baseTransRadius;

            var lensFactor = isFrostedLight ? 0.78f : 0.54f;
            var lensRadius = Math.Clamp(MathF.Min(w, h) * lensFactor, 30f, isFrostedLight ? 148f : 100f);
            _baseLensRadius = new Vector2(lensRadius * 1.12f, lensRadius * 0.88f);
            _lensCoreBrush!.EllipseRadius = _baseLensRadius;

            var rimRadius = Math.Clamp(MathF.Min(w, h) * (isFrostedLight ? 1.04f : 0.90f), 74f, 240f);
            _rimBrush!.EllipseRadius = new Vector2(rimRadius, rimRadius);

            var causticSpan = Math.Clamp(w * (isFrostedLight ? 0.42f : 0.31f), 40f, 185f);
            _causticBrush!.EllipseRadius = new Vector2(causticSpan, isFrostedLight ? 22f : 15f);
            _bottomBounceBrush!.EllipseRadius = new Vector2(causticSpan * 0.80f, isFrostedLight ? 18f : 13f);

            if (_lastX < 0 || _lastY < 0)
                UpdateLightOrigin(w * 0.38f, h * 0.28f);
        }

        private float ResolveCornerRadius(float w, float h)
        {
            double raw = _radiusOverride >= 0 ? _radiusOverride : -1;
            if (raw < 0)
            {
                if (_pointerHost is GlassSurface gs)
                    raw = Math.Max(0, gs.CornerRadius.TopLeft - 1);
                else if (_pointerHost is Control ctrl)
                    raw = ctrl.CornerRadius.TopLeft;
                else if (_pointerHost is Border border)
                    raw = border.CornerRadius.TopLeft;
                else if (_visualHost is Border vBorder)
                    raw = vBorder.CornerRadius.TopLeft;
                else
                    raw = 10;
            }
            return Math.Clamp((float)raw, 0f, MathF.Min(w, h) * 0.5f);
        }

        private void ApplyPalette()
        {
            if (!_visualsReady || _compositor is null) return;
            var isCinema = _profile == GlassOpticsProfile.Cinema;
            var isLight = !isCinema && _pointerHost.ActualTheme == ElementTheme.Light;

            var scale = _profile switch
            {
                GlassOpticsProfile.Cinema => 1.04f,
                GlassOpticsProfile.Control => 1.06f,
                GlassOpticsProfile.Card => 0.96f,
                GlassOpticsProfile.Rail => 0.86f,
                _ => 1.0f
            };
            byte ScaleA(byte a) => (byte)Math.Clamp((int)MathF.Round(a * scale), 0, 255);

            // 0. Resting directional light field:
            //    - Light: warm sunlit frosted glass (broad warm-cream diffuse + soft morning bevel)
            //    - Dark:  cool moonlit clear transmissive glass (crisp lunar silver-ice bevel + deep clarity)
            //    - Cinema: fixed theme-independent neutral optical glass (only on GlassSurface hosts, never outline transparent buttons)
            var ambientScale = _profile switch
            {
                GlassOpticsProfile.Cinema => _pointerHost is GlassSurface ? 0.95f : 0f,
                GlassOpticsProfile.Rail => 0.74f,
                GlassOpticsProfile.Card => 0.88f,
                GlassOpticsProfile.Control => 0.92f,
                _ => 1.0f
            };
            byte AmbA(byte a) => (byte)Math.Clamp((int)MathF.Round(a * ambientScale), 0, 255);

            _solarFillBrush!.ColorStops.Clear();
            _solarBevelBrush!.ColorStops.Clear();
            if (isLight)
            {
                // Sunlight + Frosted Glass: broad warm sunlit milky scatter -> soft sky shadow edge
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(AmbA(64), 255, 250, 236)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.32f, Color.FromArgb(AmbA(26), 255, 244, 222)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, Color.FromArgb(0, 255, 255, 255)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(AmbA(20), 178, 206, 236)));

                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(AmbA(165), 255, 252, 242)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.34f, Color.FromArgb(AmbA(58), 255, 242, 218)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.74f, Color.FromArgb(AmbA(16), 174, 202, 232)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(AmbA(42), 180, 204, 232)));
            }
            else if (isCinema)
            {
                // Cinema player controls: theme-invariant clear optical glass
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(AmbA(22), 255, 248, 238)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.28f, Color.FromArgb(AmbA(8), 226, 238, 255)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, Color.FromArgb(0, 255, 255, 255)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(AmbA(10), 156, 188, 240)));

                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(AmbA(60), 255, 250, 242)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.30f, Color.FromArgb(AmbA(22), 220, 236, 255)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.76f, Color.FromArgb(AmbA(6), 172, 204, 246)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(AmbA(24), 178, 208, 248)));
            }
            else
            {
                // Moonlight + Clear Transmissive Glass: cool lunar silver-blue transmission & razor-sharp crystal edge
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(AmbA(24), 228, 240, 255)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.24f, Color.FromArgb(AmbA(10), 182, 214, 255)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.64f, Color.FromArgb(0, 180, 210, 255)));
                _solarFillBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(AmbA(12), 146, 180, 242)));

                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(AmbA(82), 238, 247, 255)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.28f, Color.FromArgb(AmbA(30), 184, 218, 255)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.74f, Color.FromArgb(AmbA(8), 148, 188, 246)));
                _solarBevelBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(AmbA(34), 174, 208, 252)));
            }

            // 1. Volumetric Specular Transmission + 5-stop optical dispersion (eliminates 8-bit gradient banding)
            _transmissionBrush!.ColorStops.Clear();
            if (isLight)
            {
                // Warm diffused sunlight through frosted silica glass -> gentle sky-tint dispersion tail
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(62), 255, 251, 240)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.24f, Color.FromArgb(ScaleA(40), 255, 245, 224)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.52f, Color.FromArgb(ScaleA(20), 236, 240, 246)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.78f, Color.FromArgb(ScaleA(8), 206, 228, 250)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else if (isCinema)
            {
                // Restrained neutral cinema optics (never distracts from video canvas)
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(30), 255, 251, 244)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.26f, Color.FromArgb(ScaleA(18), 220, 236, 255)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.56f, Color.FromArgb(ScaleA(9), 192, 222, 252)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.80f, Color.FromArgb(ScaleA(4), 240, 214, 194)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else
            {
                // Cool silver moonlight refracting smoothly through clear crown glass
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(38), 238, 247, 255)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.24f, Color.FromArgb(ScaleA(24), 192, 224, 255)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.52f, Color.FromArgb(ScaleA(12), 182, 206, 252)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.78f, Color.FromArgb(ScaleA(5), 200, 206, 250)));
                _transmissionBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 220, 238, 255)));
            }

            // 1b. Focused Convex Lens Specular Core (soft 4-stop refractive focus)
            _lensCoreBrush!.ColorStops.Clear();
            if (isLight)
            {
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(38), 255, 252, 242)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.32f, Color.FromArgb(ScaleA(20), 255, 245, 224)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, Color.FromArgb(ScaleA(6), 238, 242, 248)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else if (isCinema)
            {
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(22), 255, 253, 248)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.34f, Color.FromArgb(ScaleA(10), 224, 238, 255)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, Color.FromArgb(ScaleA(3), 210, 228, 252)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else
            {
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(32), 244, 250, 255)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.32f, Color.FromArgb(ScaleA(16), 192, 224, 255)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.68f, Color.FromArgb(ScaleA(5), 188, 212, 250)));
                _lensCoreBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 200, 228, 255)));
            }

            // 2. Schlick Fresnel Chamfer Rim + 5-stop Prismatic Grazing Dispersion
            _rimBrush!.ColorStops.Clear();
            if (isLight)
            {
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(220), 255, 252, 242)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.24f, Color.FromArgb(ScaleA(142), 255, 238, 210)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.52f, Color.FromArgb(ScaleA(76), 212, 228, 248)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.78f, Color.FromArgb(ScaleA(26), 184, 214, 248)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else if (isCinema)
            {
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(148), 255, 251, 244)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.26f, Color.FromArgb(ScaleA(86), 192, 224, 255)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.56f, Color.FromArgb(ScaleA(42), 232, 188, 168)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.80f, Color.FromArgb(ScaleA(14), 196, 218, 248)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else
            {
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(188), 244, 250, 255)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.24f, Color.FromArgb(ScaleA(118), 182, 220, 255)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.52f, Color.FromArgb(ScaleA(60), 192, 206, 252)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.78f, Color.FromArgb(ScaleA(20), 212, 210, 252)));
                _rimBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 220, 238, 255)));
            }

            // 3a. Top-bevel traveling caustic catchlight
            _causticBrush!.ColorStops.Clear();
            if (isLight)
            {
                _causticBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(228), 255, 252, 240)));
                _causticBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.45f, Color.FromArgb(ScaleA(96), 255, 236, 206)));
                _causticBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else
            {
                _causticBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(194), 242, 249, 255)));
                _causticBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.45f, Color.FromArgb(ScaleA(82), 186, 222, 255)));
                _causticBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 220, 238, 255)));
            }

            // 3b. Bottom inner-lip counter-refracted bounce
            _bottomBounceBrush!.ColorStops.Clear();
            if (isLight)
            {
                _bottomBounceBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(86), 255, 240, 214)));
                _bottomBounceBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.50f, Color.FromArgb(ScaleA(42), 198, 224, 252)));
                _bottomBounceBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));
            }
            else
            {
                _bottomBounceBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(ScaleA(82), 194, 226, 255)));
                _bottomBounceBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.50f, Color.FromArgb(ScaleA(36), 210, 220, 255)));
                _bottomBounceBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 210, 232, 255)));
            }

            // 4. Click caustic refraction ring
            _rippleBrush!.ColorStops.Clear();
            _rippleBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.00f, Color.FromArgb(0, 255, 255, 255)));
            _rippleBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.46f, Color.FromArgb(isLight ? (byte)18 : (byte)12, isLight ? (byte)255 : (byte)188, isLight ? (byte)242 : (byte)224, isLight ? (byte)214 : (byte)255)));
            _rippleBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.76f, Color.FromArgb(isLight ? ScaleA(112) : ScaleA(78), isLight ? (byte)255 : (byte)240, isLight ? (byte)250 : (byte)248, isLight ? (byte)238 : (byte)255)));
            _rippleBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0.89f, Color.FromArgb(isLight ? ScaleA(44) : ScaleA(32), isLight ? (byte)240 : (byte)176, isLight ? (byte)158 : (byte)212, isLight ? (byte)122 : (byte)255)));
            _rippleBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1.00f, Color.FromArgb(0, 255, 255, 255)));

            // Use the same sky, mint and coral light sources as the canvas. Keep the controls'
            // opacity profiles and leave video overlays neutral regardless of the selected theme.
            if (ThemeResources.IsSummer && !isCinema)
            {
                static void Tint(CompositionGradientBrush brush, int rgb, float mix)
                {
                    foreach (var stop in brush.ColorStops)
                    {
                        var previous = stop.Color;
                        byte Blend(byte from, int to) => (byte)MathF.Round(from + ((to & 255) - from) * mix);
                        stop.Color = Color.FromArgb(previous.A, Blend(previous.R, rgb >> 16), Blend(previous.G, rgb >> 8), Blend(previous.B, rgb));
                    }
                }
                Tint(_solarFillBrush, isLight ? 0xD4EBFF : 0x96BFFF, .65f);
                Tint(_solarBevelBrush, 0xD7F6FF, .55f);
                Tint(_transmissionBrush, isLight ? 0x91C8FF : 0x73ACFF, .52f);
                Tint(_lensCoreBrush, 0xF5FFFF, .63f);
                Tint(_causticBrush, 0x96DBFF, .48f);
                Tint(_bottomBounceBrush, 0x60EAC5, .74f);
                Tint(_rippleBrush, 0xFF7E94, .36f);
            }
        }

        private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            OnPointerMoved(sender, e);
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!CanAnimatePointer) return;
            var point = e.GetCurrentPoint(_visualHost);
            if (point.PointerDeviceType == PointerDeviceType.Touch) return;
            TrackPoint((float)point.Position.X, (float)point.Position.Y, point.Properties.IsLeftButtonPressed || point.IsInContact);
        }

        private void TrackPoint(float x, float y, bool contact)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || y < 0 ||
                x >= _visualHost.ActualWidth || y >= _visualHost.ActualHeight)
            {
                if (HasPointer) ReleasePointer();
                return;
            }
            var wasDragging = _dragging;
            _dragging = _pressed && contact;
            if (!TryEnsureVisuals()) return;
            if (_width <= 1f || _height <= 1f) SyncGeometry();

            if (_isHovering && x == _lastX && y == _lastY && _dragging == wasDragging) return;

            if (!_isHovering)
            {
                _isHovering = true;
                AnimateHoverOpacity(_dragging ? Behavior.Hover * 0.86f : Behavior.Hover, Behavior.EnterMs, _easeOutQuint!);
            }
            else if (_dragging != wasDragging)
            {
                AnimateHoverOpacity(_dragging ? Behavior.Hover * 0.90f : Behavior.Hover, 140, _easeOutQuint!);
            }
            UpdateLightOrigin(x, y);
        }

        private void OnPointerExited(object sender, PointerRoutedEventArgs e)
        {
            // Leaving an icon or text run inside a glass control is not a
            // pointer exit from the surface. Do not restart its highlight.
            if (!ReferenceEquals(e.OriginalSource, _pointerHost) && CanAnimatePointer &&
                _visualHost.IsLoaded && e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            {
                var pointer = e.GetCurrentPoint(_visualHost).Position;
                if (pointer.X >= 0 && pointer.Y >= 0 && pointer.X < _visualHost.ActualWidth && pointer.Y < _visualHost.ActualHeight)
                {
                    OnPointerMoved(sender, e);
                    return;
                }
            }
            ReleasePointer();
        }

        public bool HasPointer => _isHovering || _pressed || _dragging;

        public void ReleasePointer()
        {
            _pressed = _dragging = false;

            RestoreLensFocus(180);
            EndHover();
        }

        private void OnCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (!CanAnimatePointer || !_visualHost.IsLoaded || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            {
                ReleasePointer();
                return;
            }
            OnPointerReleased(sender, e);
            // Capture can be lost to a popup after the exit. Stale coordinates
            // from the captured element must not re-light it.
            if (_isHovering) OnPointerMoved(sender, e);
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            var wasPressed = _pressed || _dragging;
            _pressed = _dragging = false;
            if (!wasPressed) return;
            RestoreLensFocus(170);
            if (_isHovering)
            {
                UpdateLightOrigin(_lastX, _lastY);
                AnimateHoverOpacity(Behavior.Hover, Behavior.EnterMs, _easeOutQuint!);
            }
        }

        private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (!CanAnimatePointer || !_visualsReady || !_isHovering || _width <= 1f || _height <= 1f) return;
            var props = e.GetCurrentPoint(_visualHost).Properties;
            var delta = props.MouseWheelDelta;
            if (delta == 0) return;
            // Restrained bevel caustic shift responding to scroll direction
            var up = delta > 0;
            void Pulse(Visual? visual, float peak)
            {
                if (visual is null || _compositor is null) return;
                using var pulse = _compositor.CreateScalarKeyFrameAnimation();
                pulse.InsertKeyFrame(.25f, peak, _easeOutQuint!);
                pulse.InsertKeyFrame(1f, visual.Opacity, _easeOutExpo!);
                pulse.Duration = TimeSpan.FromMilliseconds(185);
                visual.StartAnimation(nameof(Visual.Opacity), pulse);
            }
            Pulse(_causticRidgeVisual, up ? 0.88f : 0.42f);
            Pulse(_bottomBounceVisual, up ? 0.32f : 0.78f);
        }

        private void EndHover()
        {
            if (!_visualsReady || !_isHovering) return;
            _isHovering = false;

            AnimateHoverOpacity(0f, Behavior.ExitMs, _easeOutExpo!);
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!CanAnimatePointer) return;
            var point = e.GetCurrentPoint(_visualHost);
            var isPrimary = point.Properties.IsLeftButtonPressed || (point.PointerDeviceType != PointerDeviceType.Mouse && point.IsInContact);
            var isSecondary = point.Properties.IsRightButtonPressed;
            if (!isPrimary && !isSecondary) return;
            for (var element = e.OriginalSource as DependencyObject; element is not null && element != _pointerHost;
                element = VisualTreeHelper.GetParent(element))
            {
                if (element is FrameworkElement child && Sessions.TryGetValue(child, out var session) && session.CanAnimatePointer)
                    return;
            }
            if (!TryEnsureVisuals()) return;
            if (_width <= 1f || _height <= 1f) SyncGeometry();
            var pt = point.Position;
            var x = (float)pt.X;
            var y = (float)pt.Y;
            if (isPrimary && !isSecondary && SupportsPressEffect(_pointerHost.GetType(), _profile))
            {
                _pressed = true;
                _dragging = false;
            }
            UpdateLightOrigin(x, y);

            if (isSecondary)
            {
                // Right-click / context menu: restrained Fresnel rim cue without primary shockwave
                TriggerContextRimPulse();
                return;
            }

            if (!_pressed) return;
            if (_isHovering) AnimateHoverOpacity(Math.Min(Behavior.Hover, 0.76f), 110, _easeOutQuint!);
            CompressLensFocus();
            TriggerCausticRipple(x, y);
        }

        private void CompressLensFocus()
        {
            if (_compositor is null || _lensCoreBrush is null || _baseLensRadius == Vector2.Zero) return;
            using var anim = _compositor.CreateVector2KeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, _baseLensRadius * 0.82f, _easeOutQuint!);
            anim.Duration = TimeSpan.FromMilliseconds(110);
            _lensCoreBrush.StartAnimation(nameof(CompositionRadialGradientBrush.EllipseRadius), anim);
        }

        private void RestoreLensFocus(int durationMs)
        {
            if (_compositor is null || _lensCoreBrush is null || _baseLensRadius == Vector2.Zero) return;
            using var anim = _compositor.CreateVector2KeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, _baseLensRadius, _easeOutExpo!);
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            _lensCoreBrush.StartAnimation(nameof(CompositionRadialGradientBrush.EllipseRadius), anim);
        }

        private void TriggerContextRimPulse()
        {
            if (_compositor is null || _fresnelRimVisual is null) return;
            using var anim = _compositor.CreateScalarKeyFrameAnimation();
            var rest = _fresnelRimVisual.Opacity;
            anim.InsertKeyFrame(0.0f, rest);
            anim.InsertKeyFrame(0.28f, Math.Clamp(rest + 0.26f, 0.5f, 1.0f), _easeOutQuint!);
            anim.InsertKeyFrame(1.0f, rest, _easeOutExpo!);
            anim.Duration = TimeSpan.FromMilliseconds(300);
            _fresnelRimVisual.StartAnimation(nameof(Visual.Opacity), anim);
        }

        private void UpdateLightOrigin(float x, float y)
        {
            var pos = new Vector2(x, y);
            _lastX = x;
            _lastY = y;
            if (!_visualsReady) return;

            var gesture = ResolveGestureState(_isHovering, _pressed, _dragging);
            // Keep the centre on the last event. Smooth the radius and opacity independently.
            _transmissionBrush!.EllipseCenter = pos;
            _rimBrush!.EllipseCenter = pos;

            // Hold a consistent radius at rest, tighten on press and expand while dragging.
            if (_baseTransRadius != Vector2.Zero)
            {
                var radius = _baseTransRadius * (gesture switch
                {
                    OpticsGestureState.DragFollow => 1.08f,
                    OpticsGestureState.PressHold => .92f,
                    _ => 1f
                });
                if (_transmissionBrush.EllipseRadius != radius) _transmissionBrush.EllipseRadius = radius;
            }

            // Snell's Law crown glass (n = 1.52, n^2 = 2.3104) slab refraction & convex lens shift
            if (_width > 1f && _height > 1f)
            {
                var lateral = new Vector2(x * 2f / _width - 1f, y * 2f / _height - 1f);
                var cosThetaI = 0.65f / MathF.Sqrt(0.4225f + lateral.LengthSquared());
                var sinSqThetaI = Math.Max(0f, 1f - cosThetaI * cosThetaI);
                var cosThetaT = MathF.Sqrt(Math.Max(0.01f, 1f - sinSqThetaI / 2.3104f));
                var gestureScale = gesture switch
                {
                    OpticsGestureState.DragFollow => 0.72f,
                    OpticsGestureState.PressHold => 0.86f,
                    _ => 1f
                };
                var bend = (1f - cosThetaI / cosThetaT) * 34f * Behavior.Bend * gestureScale;

                _transmissionBrush.GradientOriginOffset = -lateral * MathF.Min(10f, bend);
                _lensCoreBrush!.EllipseCenter = pos;
                _lensCoreBrush.GradientOriginOffset = Vector2.Zero;
                _rimBrush.GradientOriginOffset = lateral * (1f + 7f * Fresnel(cosThetaI));

                var pressRimBoost = gesture == OpticsGestureState.PressHold ? 0.12f : 0f;
                _fresnelRimVisual!.Opacity = Math.Clamp(0.56f + 2.95f * Fresnel(cosThetaI) + pressRimBoost, 0f, 1f);
                var normalizedY = Math.Clamp(y / _height, 0f, 1f);
                _causticRidgeVisual!.Opacity = Math.Clamp(0.28f + (1f - normalizedY) * 0.68f, 0f, 1f);
                _bottomBounceVisual!.Opacity = Math.Clamp(0.22f + normalizedY * 0.56f, 0f, 0.82f);
            }

            // Traveling top-bevel caustic tracks pointer X; bottom refracted bounce shifts slightly counter-angle
            _causticBrush!.EllipseCenter = new Vector2(x, 0.5f);
            _bottomBounceBrush!.EllipseCenter = new Vector2(_width - (_width - x) * 0.88f, Math.Max(1f, _height - 1f));
        }

        private void AnimateHoverOpacity(float target, int durationMs, CompositionEasingFunction easing)
        {
            if (_compositor is null || _hoverVisualGroup is null) return;
            using var anim = _compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, target, easing);
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            _hoverVisualGroup.StartAnimation(nameof(Visual.Opacity), anim);
        }

        private void TriggerCausticRipple(float x, float y)
        {
            if (_compositor is null || _rippleBrush is null || _rippleVisual is null) return;
            var endRadius = Math.Clamp(MathF.Min(_width, _height) * 0.72f * Behavior.Ripple, 48f, 220f);

            _rippleBrush.EllipseCenter = new Vector2(x, y);
            _rippleBrush.GradientOriginOffset = Vector2.Zero;

            using var radiusAnim = _compositor.CreateVector2KeyFrameAnimation();
            radiusAnim.InsertKeyFrame(0.0f, new Vector2(10f, 10f));
            radiusAnim.InsertKeyFrame(1.0f, new Vector2(endRadius, endRadius), _easeOutExpo!);
            radiusAnim.Duration = TimeSpan.FromMilliseconds(400);

            using var opacityAnim = _compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0.0f, 0.0f);
            opacityAnim.InsertKeyFrame(0.14f, 0.64f, _easeOutQuint!);
            opacityAnim.InsertKeyFrame(1.0f, 0.0f, _easeOutExpo!);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(420);

            _rippleBrush.StartAnimation(nameof(CompositionRadialGradientBrush.EllipseRadius), radiusAnim);
            _rippleVisual.StartAnimation(nameof(Visual.Opacity), opacityAnim);
        }
    }
}
