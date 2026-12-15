using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.UI.ViewManagement;

namespace TV.Views;

public enum PageTransitionKind
{
    TopLevel,
    DrillIn,
    DrillOut,
    Immersive
}

/// <summary>
/// Compositor-thread, physics-driven, fully interruptible motion engine ("Fluid Kinetic Grammar").
/// Every transition animates WinUI Composition Visual properties (Translation / Scale / Opacity),
/// natively preserving momentum and smoothly retargeting if interrupted mid-flight.
/// Strictly respects user preference (MotionService.Enabled) and Windows accessibility settings.
/// </summary>
public static class MotionService
{
    private sealed class MotionState
    {
        public int Token;
        public bool TranslationEnabled;
        public byte PivotMode; // 0 = none, 1 = center, 2 = top-center
        public bool TactileWired;
        public bool IsHovered;
        public bool IsPressed;
        public double LastIndicatorPos = double.NaN;
        public bool BeaconActive;
        public bool RadarActive;
    }

    /// <summary>
    /// Per-Compositor cache of immutable easing curves and GPU CenterPoint expression templates.
    /// Eliminates repeated WinRT COM allocations on every hover/press/transition and removes UI-thread SizeChanged churn.
    /// </summary>
    private sealed class CompositorCache
    {
        public CubicBezierEasingFunction EaseOutExpo { get; }
        public CubicBezierEasingFunction EaseOutQuint { get; }
        public CubicBezierEasingFunction EaseInOutSine { get; }
        public CubicBezierEasingFunction EaseInCubic { get; }
        public ExpressionAnimation CenterPivotExpr { get; }
        public ExpressionAnimation TopCenterPivotExpr { get; }

        public CompositorCache(Compositor c)
        {
            EaseOutExpo = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
            EaseOutQuint = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
            EaseInOutSine = c.CreateCubicBezierEasingFunction(new Vector2(0.37f, 0.0f), new Vector2(0.63f, 1.0f));
            EaseInCubic = c.CreateCubicBezierEasingFunction(new Vector2(0.32f, 0.0f), new Vector2(0.67f, 0.0f));
            CenterPivotExpr = c.CreateExpressionAnimation("Vector3(this.Target.Size.X * 0.5, this.Target.Size.Y * 0.5, 0.0)");
            TopCenterPivotExpr = c.CreateExpressionAnimation("Vector3(this.Target.Size.X * 0.5, 0.0, 0.0)");
        }
    }

    private static readonly UISettings UiSettings = new();
    private static readonly ConditionalWeakTable<UIElement, MotionState> States = new();
    private static readonly ConditionalWeakTable<Compositor, CompositorCache> CompositorCaches = new();
    private static bool _enabled = true;
    private static bool _windowMinimized;

    public static bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; Changed?.Invoke(null, EventArgs.Empty); }
    }

    public static event EventHandler? Changed;
    internal static void RefreshSystemPreferences() => Changed?.Invoke(null, EventArgs.Empty);
    public static bool CanAnimate => Enabled && !_windowMinimized && UiSettings.AnimationsEnabled;
    public static bool CanRunAmbientLoops => CanAnimate;

    /// <summary>
    /// Suspends decorative infinite compositor loops (beacons, radar waves) while the window is minimized to taskbar/tray
    /// and resumes them seamlessly when restored — zero visible loss, zero idle GPU wakeups.
    /// </summary>
    public static void SetWindowMinimized(bool minimized)
    {
        if (_windowMinimized == minimized) return;
        _windowMinimized = minimized;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static MotionState GetState(UIElement element) => States.GetOrCreateValue(element);

    internal static void ReleasePointer(XamlRoot? root)
    {
        if (root is null) return;
        foreach (var (element, state) in States)
        {
            if (!state.TactileWired || !(state.IsPressed || state.IsHovered) ||
                !element.DispatcherQueue.HasThreadAccess || !ReferenceEquals(element.XamlRoot, root)) continue;
            ReleaseTactile(element);
        }
    }

    internal static bool HasTactile(UIElement element) => States.TryGetValue(element, out var state) && state.TactileWired;

    internal static void ReleaseTactile(UIElement element)
    {
        if (!States.TryGetValue(element, out var state) || !state.TactileWired || !(state.IsPressed || state.IsHovered)) return;
        state.IsPressed = state.IsHovered = false;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation(nameof(Visual.Scale));
        visual.StopAnimation("Translation");
        visual.Scale = Vector3.One;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private static CompositorCache GetCache(Compositor compositor) =>
        CompositorCaches.GetValue(compositor, static c => new CompositorCache(c));

    private static Visual PrepareVisual(FrameworkElement element, bool centerPivot = false, bool topCenterPivot = false)
    {
        var state = GetState(element);
        if (!state.TranslationEnabled)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            state.TranslationEnabled = true;
        }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (centerPivot) EnsureCenterPivot(element, visual, state);
        else if (topCenterPivot) EnsureTopCenterPivot(element, visual, state);
        return visual;
    }

    private static void EnsureCenterPivot(FrameworkElement element, Visual visual, MotionState state)
    {
        if (state.PivotMode == 1) return;
        state.PivotMode = 1;
        if (element.ActualWidth > 0 && element.ActualHeight > 0)
            visual.CenterPoint = new Vector3((float)(element.ActualWidth * 0.5), (float)(element.ActualHeight * 0.5), 0f);
        visual.StartAnimation(nameof(Visual.CenterPoint), GetCache(visual.Compositor).CenterPivotExpr);
    }

    private static void EnsureTopCenterPivot(FrameworkElement element, Visual visual, MotionState state)
    {
        if (state.PivotMode == 2) return;
        state.PivotMode = 2;
        if (element.ActualWidth > 0)
            visual.CenterPoint = new Vector3((float)(element.ActualWidth * 0.5), 0f, 0f);
        visual.StartAnimation(nameof(Visual.CenterPoint), GetCache(visual.Compositor).TopCenterPivotExpr);
    }

    // Calibrated Easing Curves (cached per Compositor — zero per-call COM allocation)
    private static CubicBezierEasingFunction EaseOutExpo(Compositor c) => GetCache(c).EaseOutExpo;
    private static CubicBezierEasingFunction EaseOutQuint(Compositor c) => GetCache(c).EaseOutQuint;
    private static CubicBezierEasingFunction EaseInOutSine(Compositor c) => GetCache(c).EaseInOutSine;
    private static CubicBezierEasingFunction EaseInCubic(Compositor c) => GetCache(c).EaseInCubic;

    private static SpringVector3NaturalMotionAnimation CreateSpringVector3(
        Compositor compositor,
        Vector3 finalValue,
        float dampingRatio,
        int periodMs,
        Vector3? initialValue = null,
        int delayMs = 0)
    {
        var spring = compositor.CreateSpringVector3Animation();
        spring.FinalValue = finalValue;
        spring.DampingRatio = dampingRatio;
        spring.Period = TimeSpan.FromMilliseconds(periodMs);
        if (initialValue.HasValue) spring.InitialValue = initialValue.Value;
        if (delayMs > 0)
        {
            spring.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            spring.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        return spring;
    }

    private static ScalarKeyFrameAnimation CreateScalarKeyFrame(
        Compositor compositor,
        float to,
        int durationMs,
        CompositionEasingFunction easing,
        float? from = null,
        int delayMs = 0)
    {
        var anim = compositor.CreateScalarKeyFrameAnimation();
        if (from.HasValue) anim.InsertKeyFrame(0f, from.Value);
        anim.InsertKeyFrame(1f, to, easing);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        return anim;
    }

    private static Vector3KeyFrameAnimation CreateVector3KeyFrame(
        Compositor compositor,
        Vector3 to,
        int durationMs,
        CompositionEasingFunction easing,
        Vector3? from = null)
    {
        var anim = compositor.CreateVector3KeyFrameAnimation();
        if (from.HasValue) anim.InsertKeyFrame(0f, from.Value);
        anim.InsertKeyFrame(1f, to, easing);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        return anim;
    }

    internal static void RevealPlaceholder(FrameworkElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation(nameof(Visual.Opacity));
        visual.Opacity = 1;
        // Keep fast memory/disk cache hits from flashing alternate art.
        if (CanAnimate && element.Visibility == Visibility.Visible)
            visual.StartAnimation(nameof(Visual.Opacity), CreateScalarKeyFrame(visual.Compositor,
                1, 170, EaseOutQuint(visual.Compositor), from: 0, delayMs: 210));
    }

    public static void AnimateFullscreenTransition(FrameworkElement element, bool entering)
    {
        var visual = PrepareVisual(element, centerPivot: true);
        visual.StopAnimation(nameof(Visual.Opacity));
        visual.StopAnimation(nameof(Visual.Scale));
        if (!CanAnimate)
        {
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            return;
        }
        var compositor = visual.Compositor;
        visual.StartAnimation(nameof(Visual.Opacity), CreateScalarKeyFrame(compositor, 1f, 180, EaseOutQuint(compositor), entering ? 0.78f : 0.84f));
        var scale = entering ? 0.992f : 1.008f;
        visual.StartAnimation(nameof(Visual.Scale), CreateVector3KeyFrame(compositor, Vector3.One, 220, EaseOutQuint(compositor), new Vector3(scale, scale, 1f)));
    }

    // A Frame may reattach a cached Page while a hide animation is still
    // unloading its children. Animate only the arriving composition visual.
    public static void EnterPage(FrameworkElement page, PageTransitionKind kind, int direction = 0)
    {
        var visual = PrepareVisual(page);
        visual.StopAnimation(nameof(Visual.Opacity));
        visual.Opacity = 1;
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        if (!CanAnimate || kind == PageTransitionKind.Immersive) return;

        var c = visual.Compositor;
        var distance = kind switch
        {
            PageTransitionKind.DrillIn => 14,
            PageTransitionKind.DrillOut => -11,
            _ => 8 * Math.Sign(direction)
        };
        var reveal = CreateScalarKeyFrame(c, 1, 196, EaseOutQuint(c), .36f);
        reveal.InsertKeyFrame(.42f, .84f, EaseInOutSine(c));
        visual.StartAnimation(nameof(Visual.Opacity), reveal);
        if (distance != 0)
            visual.StartAnimation("Translation", CreateVector3KeyFrame(c, Vector3.Zero, 236,
                EaseOutQuint(c), new Vector3(distance, 0, 0)));
    }

    public static void SlideAcross(FrameworkElement element, double distance)
    {
        var visual = PrepareVisual(element);
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        if (!CanAnimate || distance == 0) return;
        var c = visual.Compositor;
        var from = new Vector3((float)Math.Clamp(distance, -12, 12), 0, 0);
        visual.StartAnimation("Translation", CreateVector3KeyFrame(c, Vector3.Zero, 206, EaseOutQuint(c), from));
    }

    public static void GlideVerticalIndicator(FrameworkElement indicator, double targetY, bool animate) =>
        PlaceIndicator(indicator, targetY, vertical: true, pill: false, animate);

    public static void GlideHorizontalPill(FrameworkElement pill, double targetX, double targetWidth, bool animate)
    {
        if (targetWidth > 0 && (!double.IsFinite(pill.Width) || Math.Abs(pill.Width - targetWidth) > .5))
            pill.Width = targetWidth;
        PlaceIndicator(pill, targetX, vertical: false, pill: true, animate);
    }

    public static void GlideHorizontalBar(FrameworkElement bar, double targetX, bool animate) =>
        PlaceIndicator(bar, targetX, vertical: false, pill: false, animate);

    private static void PlaceIndicator(FrameworkElement indicator, double destination, bool vertical, bool pill, bool animate)
    {
        if (!double.IsFinite(destination)) return;
        var state = GetState(indicator);
        var previous = state.LastIndicatorPos;
        var distance = Math.Abs(previous - destination);
        var wasVisible = indicator.Opacity > 0;
        if (animate && wasVisible && distance < .25 && CanAnimate) return;
        var visual = PrepareVisual(indicator, centerPivot: true);
        state.LastIndicatorPos = destination;
        indicator.Opacity = 1;
        visual.StopAnimation(nameof(Visual.Opacity));
        visual.Opacity = 1;

        // Commit the correct layout position immediately. Composition animates only a temporary
        // offset back to zero, so reattachment, reduced motion and stopped rendering can't leave
        // an old selection on the rail. A rapid second click picks up the in-flight offset.
        if (indicator.RenderTransform is not Microsoft.UI.Xaml.Media.TranslateTransform position)
            indicator.RenderTransform = position = new Microsoft.UI.Xaml.Media.TranslateTransform();
        if (vertical) position.Y = destination;
        else position.X = destination;

        if (!animate || !wasVisible || !CanAnimate || !double.IsFinite(previous) || distance < 1)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Scale = Vector3.One;
            return;
        }

        var c = visual.Compositor;
        var duration = (int)Math.Clamp(145 + Math.Sqrt(distance) * 3.7, 160, 242);
        var axis = vertical ? Vector3.UnitY : Vector3.UnitX;
        using var travel = CreateVector3KeyFrame(c, Vector3.Zero, duration, EaseOutQuint(c));
        travel.SetVector3Parameter("delta", axis * (float)(previous - destination));
        travel.InsertExpressionKeyFrame(0, "this.StartingValue + delta");
        visual.StartAnimation("Translation", travel);
        using var stretch = CreateVector3KeyFrame(c, Vector3.One, duration, EaseOutQuint(c));
        var amount = (float)Math.Min(pill ? .045 : .22, distance / (pill ? 2200 : 650));
        stretch.InsertKeyFrame(.24f, Vector3.One + axis * amount, EaseOutQuint(c));
        visual.StartAnimation(nameof(Visual.Scale), stretch);
    }

    public static void HideNavIndicator(FrameworkElement indicator)
    {
        GetState(indicator).LastIndicatorPos = double.NaN;
        indicator.Opacity = 0;
        var visual = PrepareVisual(indicator, centerPivot: true);
        visual.StopAnimation("Translation");
        visual.StopAnimation(nameof(Visual.Scale));
        visual.StopAnimation(nameof(Visual.Opacity));
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.Scale = Vector3.One;
        visual.Opacity = 0;
    }

    /// <summary>
    /// Interruptible spring-physics hover lift for poster cards and featured gallery tiles.
    /// </summary>
    internal static void ReleaseCardHover(FrameworkElement card, FrameworkElement? overlay,
        FrameworkElement? badge, FrameworkElement? artwork)
    {
        if (!States.TryGetValue(card, out var state) || !(state.IsPressed || state.IsHovered)) return;
        state.IsPressed = false;
        SetCardHover(card, overlay, badge, artwork, hovered: false);
    }

    public static void SetCardHover(FrameworkElement card, FrameworkElement? playOverlay, FrameworkElement? playBadge, bool hovered)
        => SetCardHover(card, playOverlay, playBadge, null, hovered);

    /// <summary>
    /// Dual-layer depth card hover: card lifts smoothly while the inner clipped artwork performs an
    /// independent micro-zoom (1.032x) and the frosted play medallion springs into focus.
    /// </summary>
    public static void SetCardHover(
        FrameworkElement card,
        FrameworkElement? playOverlay,
        FrameworkElement? playBadge,
        FrameworkElement? artworkZoom,
        bool hovered)
    {
        var state = GetState(card);
        state.IsHovered = hovered;
        var visual = PrepareVisual(card, centerPivot: true);

        if (!CanAnimate)
        {
            visual.StopAnimation(nameof(Visual.Scale));
            visual.StopAnimation("Translation");
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            if (artworkZoom is not null)
            {
                var av = PrepareVisual(artworkZoom, centerPivot: true);
                av.StopAnimation(nameof(Visual.Scale));
                av.Scale = Vector3.One;
            }
            if (playOverlay is not null)
            {
                var ov = ElementCompositionPreview.GetElementVisual(playOverlay);
                ov.StopAnimation(nameof(Visual.Opacity));
                ov.Opacity = hovered ? 1f : 0f;
                playOverlay.Opacity = hovered ? 1.0 : 0.0;
            }
            return;
        }

        var c = visual.Compositor;
        var targetScale = state.IsPressed ? new Vector3(0.985f, 0.985f, 1f) : hovered ? new Vector3(1.012f, 1.012f, 1f) : Vector3.One;
        var targetLift = hovered ? new Vector3(0f, -2.5f, 0f) : Vector3.Zero;
        visual.StartAnimation(nameof(Visual.Scale), CreateSpringVector3(c, targetScale, 0.80f, 36));
        visual.StartAnimation("Translation", CreateSpringVector3(c, targetLift, 0.82f, 36));

        if (artworkZoom is not null)
        {
            var av = PrepareVisual(artworkZoom, centerPivot: true);
            var artScale = hovered ? new Vector3(1.032f, 1.032f, 1f) : Vector3.One;
            av.StartAnimation(nameof(Visual.Scale), CreateSpringVector3(c, artScale, 0.86f, 44));
        }

        if (playOverlay is not null)
        {
            playOverlay.Opacity = 1.0;
            var ov = ElementCompositionPreview.GetElementVisual(playOverlay);
            ov.StartAnimation(nameof(Visual.Opacity),
                CreateScalarKeyFrame(c, hovered ? 1f : 0f, hovered ? 155 : 120, hovered ? EaseOutQuint(c) : EaseInCubic(c)));
        }

        if (playBadge is not null)
        {
            var bv = PrepareVisual(playBadge, centerPivot: true);
            var badgeScale = hovered ? Vector3.One : new Vector3(0.76f, 0.76f, 1f);
            bv.StartAnimation(nameof(Visual.Scale), CreateSpringVector3(c, badgeScale, 0.74f, 32));
        }
    }

    /// <summary>
    /// Immediately resets a recycled virtualized card container so hover/press visuals never leak onto newly realized items.
    /// </summary>
    public static void ResetCard(
        FrameworkElement card,
        FrameworkElement? playOverlay = null,
        FrameworkElement? playBadge = null,
        FrameworkElement? artworkZoom = null)
    {
        var state = GetState(card);
        state.IsHovered = false;
        state.IsPressed = false;
        var visual = PrepareVisual(card, centerPivot: true);
        visual.StopAnimation(nameof(Visual.Scale));
        visual.StopAnimation("Translation");
        visual.Scale = Vector3.One;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);

        if (artworkZoom is not null)
        {
            var av = PrepareVisual(artworkZoom, centerPivot: true);
            av.StopAnimation(nameof(Visual.Scale));
            av.Scale = Vector3.One;
        }
        if (playOverlay is not null)
        {
            var ov = ElementCompositionPreview.GetElementVisual(playOverlay);
            ov.StopAnimation(nameof(Visual.Opacity));
            ov.Opacity = 0f;
            playOverlay.Opacity = 0.0;
        }
        if (playBadge is not null)
        {
            var bv = PrepareVisual(playBadge, centerPivot: true);
            bv.StopAnimation(nameof(Visual.Scale));
            bv.Scale = new Vector3(0.76f, 0.76f, 1f);
        }
    }

    /// <summary>
    /// Smoothly cross-fades an element's Composition opacity (e.g. sticky frosted dock backdrop or active plate).
    /// Interruptible mid-flight and respects CanAnimate.
    /// </summary>
    public static void FadeOpacity(FrameworkElement element, float targetOpacity, int durationMs = 180)
    {
        var visual = PrepareVisual(element);
        if (!CanAnimate)
        {
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.Opacity = targetOpacity;
            element.Opacity = targetOpacity;
            return;
        }
        element.Opacity = 1.0;
        var c = visual.Compositor;
        visual.StartAnimation(nameof(Visual.Opacity),
            CreateScalarKeyFrame(c, targetOpacity, durationMs, targetOpacity > 0.5f ? EaseOutQuint(c) : EaseInCubic(c)));
    }

    /// <summary>
    /// Tactile press recoil for cards; smoothly rebounds to hover or rest state on release.
    /// </summary>
    public static void SetCardPressed(FrameworkElement card, bool pressed)
    {
        if (!CanAnimate) return;
        var state = GetState(card);
        state.IsPressed = pressed;
        var visual = PrepareVisual(card, centerPivot: true);
        var c = visual.Compositor;
        var targetScale = pressed
            ? new Vector3(0.985f, 0.985f, 1f)
            : state.IsHovered ? new Vector3(1.012f, 1.012f, 1f) : Vector3.One;
        var targetLift = pressed
            ? new Vector3(0f, -1f, 0f)
            : state.IsHovered ? new Vector3(0f, -2.5f, 0f) : Vector3.Zero;
        visual.StartAnimation(nameof(Visual.Scale), CreateSpringVector3(c, targetScale, 0.84f, 28));
        visual.StartAnimation("Translation", CreateSpringVector3(c, targetLift, 0.86f, 28));
    }

    /// <summary>
    /// Attaches compositor-thread tactile hover/press physics to any key interactive control
    /// (CTAs, FABs, icon medallions, episode tiles) without interfering with XAML visual states.
    /// Safe to call multiple times (idempotent).
    /// </summary>
    public static void AttachTactile(FrameworkElement element, float hoverScale = 1.025f, float pressScale = 0.962f, float hoverLiftY = -1.5f)
    {
        var state = GetState(element);
        if (state.TactileWired) return;
        state.TactileWired = true;

        void UpdatePose()
        {
            var visual = PrepareVisual(element, centerPivot: true);
            var disabled = element is Control ctrl && !ctrl.IsEnabled;
            if (!CanAnimate || disabled)
            {
                visual.StopAnimation(nameof(Visual.Scale));
                visual.StopAnimation("Translation");
                visual.Scale = Vector3.One;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                return;
            }
            var c = visual.Compositor;
            // Short contact response keeps glyphs legible. The light on the surface already
            // signals hover, so wide controls should neither lift nor drift across baselines.
            var glyph = element.ActualWidth <= 84 && element.ActualHeight <= 84 &&
                element.ActualWidth <= element.ActualHeight * 1.35;
            var press = Math.Clamp(pressScale, glyph ? .935f : .975f, 1f);
            var hover = glyph ? Math.Min(hoverScale, 1.025f) : 1f;
            var s = state.IsPressed ? press : state.IsHovered ? hover : 1f;
            var y = glyph && !state.IsPressed && state.IsHovered ? Math.Clamp(hoverLiftY, -.5f, 0) : 0f;
            var duration = state.IsPressed ? 72 : 138;
            visual.StartAnimation(nameof(Visual.Scale), CreateVector3KeyFrame(c, new Vector3(s, s, 1f), duration, EaseOutQuint(c)));
            if (hoverLiftY != 0)
                visual.StartAnimation("Translation", CreateVector3KeyFrame(c, new Vector3(0f, y, 0f), duration, EaseOutQuint(c)));
        }

        element.Unloaded += (_, _) => ReleaseTactile(element);
        if (element is Control button) button.IsEnabledChanged += (_, _) => { if (!button.IsEnabled) ReleaseTactile(element); };
        element.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            if (!state.IsPressed) return;
            state.IsPressed = false;
            UpdatePose();
        }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            if (state.IsHovered) return;
            state.IsHovered = true;
            UpdatePose();
        }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, element))
            {
                var point = args.GetCurrentPoint(element).Position;
                if (point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight) return;
            }
            state.IsHovered = state.IsPressed = false;
            UpdatePose();
        }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { state.IsPressed = true; UpdatePose(); }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { state.IsPressed = false; UpdatePose(); }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => { state.IsPressed = false; state.IsHovered = false; UpdatePose(); }), handledEventsToo: true);
    }

    /// <summary>
    /// Instant kinetic spring pulse for immediate tactile acknowledgment (e.g., Play/Pause toggle, Favorite, OSD re-bump).
    /// </summary>
    public static void PulseElement(FrameworkElement element, float impulseScale = 0.89f)
    {
        if (!CanAnimate) return;
        var visual = PrepareVisual(element, centerPivot: true);
        var c = visual.Compositor;
        visual.StartAnimation(nameof(Visual.Scale),
            CreateSpringVector3(c, Vector3.One, dampingRatio: 0.72f, periodMs: 30,
                initialValue: new Vector3(impulseScale, impulseScale, 1f)));
    }

    /// <summary>
    /// Interruptible show/hide for floating UI elements (BackToTop FAB, CenterPlayButton, BackButton, HUD).
    /// Safe under rapid toggling: stale hide completions never collapse a newly shown element.
    /// </summary>
    public static void SetFloatingVisible(
        FrameworkElement element,
        bool visible,
        double offsetY = 10,
        double offsetX = 0,
        float hiddenScale = 0.92f,
        bool collapseWhenHidden = true)
    {
        var state = GetState(element);
        if (!visible && collapseWhenHidden && element.Visibility == Visibility.Collapsed)
        {
            element.IsHitTestVisible = false;
            return;
        }
        var token = ++state.Token;
        var visual = PrepareVisual(element, centerPivot: true);

        if (visible)
        {
            element.Visibility = Visibility.Visible;
            element.IsHitTestVisible = true;
        }
        else
        {
            element.IsHitTestVisible = false;
        }

        if (!CanAnimate)
        {
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.StopAnimation("Translation");
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Opacity = visible ? 1f : 0f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            if (!visible && collapseWhenHidden) element.Visibility = Visibility.Collapsed;
            return;
        }

        var c = visual.Compositor;
        if (visible)
        {
            var wasHidden = visual.Opacity <= 0.02f;
            visual.StartAnimation(nameof(Visual.Opacity),
                CreateScalarKeyFrame(c, 1f, 175, EaseOutExpo(c), wasHidden ? 0f : null));
            visual.StartAnimation("Translation",
                CreateSpringVector3(c, Vector3.Zero, 0.82f, 34,
                    wasHidden ? new Vector3((float)offsetX, (float)offsetY, 0f) : null));
            visual.StartAnimation(nameof(Visual.Scale),
                CreateSpringVector3(c, Vector3.One, 0.80f, 34,
                    wasHidden ? new Vector3(hiddenScale, hiddenScale, 1f) : null));
        }
        else
        {
            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation(nameof(Visual.Opacity), CreateScalarKeyFrame(c, 0f, 150, EaseInCubic(c)));
            visual.StartAnimation("Translation",
                CreateVector3KeyFrame(c, new Vector3((float)offsetX, (float)offsetY, 0f), 150, EaseInCubic(c)));
            visual.StartAnimation(nameof(Visual.Scale),
                CreateVector3KeyFrame(c, new Vector3(hiddenScale, hiddenScale, 1f), 150, EaseInCubic(c)));
            batch.End();
            if (collapseWhenHidden)
            {
                batch.Completed += (_, _) =>
                {
                    if (state.Token == token)
                        element.Visibility = Visibility.Collapsed;
                    batch.Dispose();
                };
            }
            else
            {
                batch.Completed += (_, _) => batch.Dispose();
            }
        }
    }

    /// <summary>
    /// Top-anchored frosted glass dropdown / suggestion overlay unfurl & fold.
    /// Completely interruptible if user resumes typing mid-dismissal.
    /// </summary>
    public static void SetOverlayVisible(FrameworkElement overlay, bool visible)
    {
        var state = GetState(overlay);
        if (!visible && overlay.Visibility == Visibility.Collapsed)
        {
            overlay.IsHitTestVisible = false;
            return;
        }
        var token = ++state.Token;
        var visual = PrepareVisual(overlay, topCenterPivot: true);

        if (visible)
        {
            overlay.Visibility = Visibility.Visible;
            overlay.IsHitTestVisible = true;
        }
        else
        {
            overlay.IsHitTestVisible = false;
        }

        if (!CanAnimate)
        {
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.StopAnimation("Translation");
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Opacity = visible ? 1f : 0f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            if (!visible) overlay.Visibility = Visibility.Collapsed;
            return;
        }

        var c = visual.Compositor;
        if (visible)
        {
            var wasHidden = visual.Opacity <= 0.04f;
            visual.StartAnimation(nameof(Visual.Opacity),
                CreateScalarKeyFrame(c, 1f, 155, EaseOutQuint(c), wasHidden ? 0f : null));
            visual.StartAnimation("Translation",
                CreateSpringVector3(c, Vector3.Zero, 0.86f, 34, wasHidden ? new Vector3(0f, -8f, 0f) : null));
            visual.StartAnimation(nameof(Visual.Scale),
                CreateSpringVector3(c, Vector3.One, 0.86f, 34, wasHidden ? new Vector3(0.975f, 0.96f, 1f) : null));
        }
        else
        {
            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation(nameof(Visual.Opacity), CreateScalarKeyFrame(c, 0f, 125, EaseInCubic(c)));
            visual.StartAnimation("Translation", CreateVector3KeyFrame(c, new Vector3(0f, -6f, 0f), 125, EaseInCubic(c)));
            visual.StartAnimation(nameof(Visual.Scale), CreateVector3KeyFrame(c, new Vector3(0.98f, 0.97f, 1f), 125, EaseInCubic(c)));
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (state.Token == token)
                    overlay.Visibility = Visibility.Collapsed;
                batch.Dispose();
            };
        }
    }

    /// <summary>
    /// Interruptible OSD toast with live re-trigger micro-breath (so repeated arrow-key seeks feel crisp, never blinking).
    /// </summary>
    public static void ShowOsdToast(FrameworkElement badge)
    {
        var state = GetState(badge);
        state.Token++;
        var visual = PrepareVisual(badge, centerPivot: true);
        var alreadyVisible = badge.Visibility == Visibility.Visible && visual.Opacity > 0.65f;
        badge.Visibility = Visibility.Visible;

        if (!CanAnimate)
        {
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.StopAnimation("Translation");
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            return;
        }

        var c = visual.Compositor;
        if (alreadyVisible)
        {
            visual.StartAnimation(nameof(Visual.Opacity), CreateScalarKeyFrame(c, 1f, 90, EaseOutQuint(c)));
            visual.StartAnimation("Translation", CreateSpringVector3(c, Vector3.Zero, 0.84f, 30));
            visual.StartAnimation(nameof(Visual.Scale),
                CreateSpringVector3(c, Vector3.One, 0.78f, 28, new Vector3(1.045f, 1.045f, 1f)));
        }
        else
        {
            visual.StartAnimation(nameof(Visual.Opacity),
                CreateScalarKeyFrame(c, 1f, 155, EaseOutExpo(c), visual.Opacity <= 0.04f ? 0f : null));
            visual.StartAnimation("Translation",
                CreateSpringVector3(c, Vector3.Zero, 0.82f, 34, visual.Opacity <= 0.04f ? new Vector3(0f, -10f, 0f) : null));
            visual.StartAnimation(nameof(Visual.Scale),
                CreateSpringVector3(c, Vector3.One, 0.80f, 34, visual.Opacity <= 0.04f ? new Vector3(0.92f, 0.92f, 1f) : null));
        }
    }

    public static void HideOsdToast(FrameworkElement badge) =>
        SetFloatingVisible(badge, false, offsetY: -8, hiddenScale: 0.94f, collapseWhenHidden: true);

    /// <summary>
    /// Interruptible cinema player chrome choreography: top frosted dock glides from above,
    /// floating frosted bottom dock glides smoothly up with subtle scale settle.
    /// Collapses the hidden Acrylic tree via token-guarded ScopedBatch after exit so GPU backdrop blur
    /// costs 0% during uninterrupted playback while remaining 100% mid-flight interruptible on wake.
    /// </summary>
    public static void SetPlayerChromeVisible(
        FrameworkElement controlsLayer,
        FrameworkElement? topBar,
        FrameworkElement? bottomBar,
        bool visible)
    {
        var state = GetState(controlsLayer);
        var wasCollapsed = controlsLayer.Visibility == Visibility.Collapsed;
        if (!visible && wasCollapsed)
        {
            controlsLayer.IsHitTestVisible = false;
            return;
        }
        var token = ++state.Token;
        var layerVisual = PrepareVisual(controlsLayer);
        var topVisual = topBar is not null ? PrepareVisual(topBar) : null;
        var bottomVisual = bottomBar is not null ? PrepareVisual(bottomBar, centerPivot: true) : null;

        if (visible)
        {
            controlsLayer.Visibility = Visibility.Visible;
            controlsLayer.IsHitTestVisible = true;
        }
        else
        {
            controlsLayer.IsHitTestVisible = false;
        }

        if (!CanAnimate)
        {
            layerVisual.StopAnimation(nameof(Visual.Opacity));
            layerVisual.Opacity = visible ? 1f : 0f;
            if (topVisual is not null)
            {
                topVisual.StopAnimation("Translation");
                topVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            if (bottomVisual is not null)
            {
                bottomVisual.StopAnimation("Translation");
                bottomVisual.StopAnimation(nameof(Visual.Scale));
                bottomVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                bottomVisual.Scale = Vector3.One;
            }
            if (!visible) controlsLayer.Visibility = Visibility.Collapsed;
            return;
        }

        var c = layerVisual.Compositor;
        // The video stays fixed. Bring the controls into focus in place and allow a
        // reversal from the current composition value, including halfway through a hide.
        if (visible)
        {
            layerVisual.StartAnimation(nameof(Visual.Opacity),
                CreateScalarKeyFrame(c, 1f, 130, EaseOutQuint(c), wasCollapsed ? 0f : null));
            if (bottomVisual is not null)
                bottomVisual.StartAnimation(nameof(Visual.Scale), CreateVector3KeyFrame(c, Vector3.One, 165,
                    EaseOutQuint(c), wasCollapsed ? new Vector3(.996f, .996f, 1f) : null));
            return;
        }

        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            if (state.Token == token) controlsLayer.Visibility = Visibility.Collapsed;
            batch.Dispose();
        };
        layerVisual.StartAnimation(nameof(Visual.Opacity), CreateScalarKeyFrame(c, 0f, 156, EaseInOutSine(c)));
        if (bottomVisual is not null)
            bottomVisual.StartAnimation(nameof(Visual.Scale),
                CreateVector3KeyFrame(c, new Vector3(.996f, .996f, 1f), 154, EaseInOutSine(c)));
        batch.End();
    }

    /// <summary>
    /// Compositor-thread ambient breathing beacon for LIVE ON AIR and Cast status indicators.
    /// Zero UI-thread timers; halts cleanly when inactive, minimized, or when animations are disabled.
    /// </summary>
    public static void SetBeaconPulsing(FrameworkElement beacon, bool active)
    {
        var state = GetState(beacon);
        var visual = PrepareVisual(beacon, centerPivot: true);

        if (!active || !CanRunAmbientLoops)
        {
            state.BeaconActive = false;
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Opacity = active ? 1f : 0.35f;
            visual.Scale = Vector3.One;
            return;
        }

        if (state.BeaconActive) return;
        state.BeaconActive = true;

        var c = visual.Compositor;
        var sine = EaseInOutSine(c);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 1f);
        op.InsertKeyFrame(0.5f, 0.38f, sine);
        op.InsertKeyFrame(1f, 1f, sine);
        op.Duration = TimeSpan.FromMilliseconds(2200);
        op.IterationBehavior = AnimationIterationBehavior.Forever;

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(1.08f, 1.08f, 1f));
        sc.InsertKeyFrame(0.5f, new Vector3(0.88f, 0.88f, 1f), sine);
        sc.InsertKeyFrame(1f, new Vector3(1.08f, 1.08f, 1f), sine);
        sc.Duration = TimeSpan.FromMilliseconds(2200);
        sc.IterationBehavior = AnimationIterationBehavior.Forever;

        visual.StartAnimation(nameof(Visual.Opacity), op);
        visual.StartAnimation(nameof(Visual.Scale), sc);
    }

    /// <summary>
    /// Compositor-thread concentric radar wave pulse for the Cast Receiver waiting stage.
    /// </summary>
    public static void SetRadarRingPulsing(FrameworkElement ring, bool active, int delayMs = 0)
    {
        var state = GetState(ring);
        var visual = PrepareVisual(ring, centerPivot: true);

        if (!active || !CanRunAmbientLoops)
        {
            state.RadarActive = false;
            visual.StopAnimation(nameof(Visual.Opacity));
            visual.StopAnimation(nameof(Visual.Scale));
            visual.Opacity = 0f;
            visual.Scale = Vector3.One;
            return;
        }

        if (state.RadarActive) return;
        state.RadarActive = true;

        var c = visual.Compositor;
        var outQuint = EaseOutQuint(c);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0.42f);
        op.InsertKeyFrame(0.75f, 0.10f, outQuint);
        op.InsertKeyFrame(1f, 0f, outQuint);
        op.Duration = TimeSpan.FromMilliseconds(2800);
        op.IterationBehavior = AnimationIterationBehavior.Forever;
        if (delayMs > 0)
        {
            op.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            op.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }

        var sc = c.CreateVector3KeyFrameAnimation();
        sc.InsertKeyFrame(0f, new Vector3(0.92f, 0.92f, 1f));
        sc.InsertKeyFrame(1f, new Vector3(1.55f, 1.55f, 1f), outQuint);
        sc.Duration = TimeSpan.FromMilliseconds(2800);
        sc.IterationBehavior = AnimationIterationBehavior.Forever;
        if (delayMs > 0)
        {
            sc.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            sc.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }

        visual.StartAnimation(nameof(Visual.Opacity), op);
        visual.StartAnimation(nameof(Visual.Scale), sc);
    }

    /// <summary>
    /// GPU-driven scroll-linked parallax for atmospheric hero backdrops (zero UI-thread overhead).
    /// </summary>
    public static void BindCoverParallax(ScrollViewer scrollViewer, FrameworkElement backdrop, float factor = 0.22f)
    {
        var visual = PrepareVisual(backdrop);
        if (!CanAnimate)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }
        var scrollProps = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(scrollViewer);
        var c = visual.Compositor;
        var expr = c.CreateExpressionAnimation($"Vector3(0.0, Clamp(-Scroll.Translation.Y * {factor.ToString(System.Globalization.CultureInfo.InvariantCulture)}, 0.0, 56.0), 0.0)");
        expr.SetReferenceParameter("Scroll", scrollProps);
        visual.StartAnimation("Translation", expr);
    }

    public static void UnbindCoverParallax(FrameworkElement backdrop)
    {
        var visual = PrepareVisual(backdrop);
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }
}
