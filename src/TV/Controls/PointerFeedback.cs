using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TV.Views;
using Windows.Foundation;

namespace TV.Controls;

/// <summary>
/// A crossing into a popup, native video surface or captured control can miss
/// PointerExited. Keep only the previous hit path, never scan the visual tree.
/// </summary>
internal sealed class PointerFeedback
{
    private static readonly ConditionalWeakTable<FrameworkElement, Action> LeaveActions = new();
    private readonly FrameworkElement _root;
    private List<FrameworkElement> _path = [];
    private List<FrameworkElement> _next = [];
    private DependencyObject? _leaf;

    internal PointerFeedback(FrameworkElement root)
    {
        _root = root;
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMoved), true);
        root.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnMoved), true);
        root.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnExited), true);
        root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnCanceled), true);
        root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnReleased), true);
        root.Unloaded += (_, _) => Clear();
    }

    // Scope the fallback to a concrete visual, so a virtualized card or a cached page
    // is collectible and an inner transition does not count as leaving the group.
    internal static void OnLeave(FrameworkElement element, Action release) =>
        LeaveActions.AddOrUpdate(element, release);

    private void OnMoved(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
            !ReferenceEquals(args.OriginalSource, _leaf) && args.OriginalSource is UIElement hit)
            Observe(hit);
    }

    private void OnExited(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = args.GetCurrentPoint(_root).Position;
        if (ReferenceEquals(args.OriginalSource, _root) || point.X < 0 || point.Y < 0 ||
            point.X >= _root.ActualWidth || point.Y >= _root.ActualHeight) Clear();
    }

    private void OnCanceled(object sender, PointerRoutedEventArgs args) => Clear();

    private void OnReleased(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            CheckPosition(args.GetCurrentPoint(null).Position);
        else Clear();
    }

    internal void Observe(UIElement hit)
    {
        if (ReferenceEquals(hit, _leaf)) return;
        _next.Clear();
        for (DependencyObject? node = hit; node != null && !ReferenceEquals(node, _root); node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement element && (element is ButtonBase or Slider or Thumb or ComboBox or ToggleSwitch or
                SelectorItem or MenuFlyoutItemBase or LibraryPoster ||
                GlassOpticsEngine.TracksPointer(element) || MotionService.HasTactile(element) ||
                LeaveActions.TryGetValue(element, out _)))
                _next.Add(element);
        }
        foreach (var element in _path)
            if (!_next.Contains(element)) Release(element);
        (_path, _next) = (_next, _path);
        _next.Clear();
        _leaf = hit;
    }

    // The player already samples the owned cursor for its preview. Reuse the
    // sample to catch exits through the swap chain, including stationary hides.
    internal void CheckPosition(Point? clientDip)
    {
        if (!clientDip.HasValue) { Clear(); return; }
        for (var i = _path.Count - 1; i >= 0; i--)
        {
            var element = _path[i];
            if (element.IsLoaded && element.Visibility == Visibility.Visible && element.IsHitTestVisible &&
                element.ActualWidth > 0 && element.ActualHeight > 0 &&
                ReferenceEquals(element.XamlRoot, _root.XamlRoot))
            {
                var bounds = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                if (bounds.Contains(clientDip.Value)) continue;
            }
            _path.RemoveAt(i);
            _leaf = null;
            Release(element);
        }
    }

    internal void Clear()
    {
        _leaf = null;
        foreach (var element in _path) Release(element);
        _path.Clear();
    }

    private static void Release(FrameworkElement element)
    {
        if (LeaveActions.TryGetValue(element, out var action)) action();
        MotionService.ReleaseTactile(element);
        GlassOpticsEngine.ReleaseHost(element);
        if (element is LibraryPoster poster) poster.ClearHover();
        if (element is not Control { IsLoaded: true, IsEnabled: true } control ||
            control is ButtonBase { IsPressed: true } or Thumb { IsDragging: true } ||
            VisualTreeHelper.GetChildrenCount(control) == 0 ||
            VisualTreeHelper.GetChild(control, 0) is not FrameworkElement template) return;
        // Focus, selection, checked and disabled groups belong to the control.
        // Only repair a stranded pointer transition. Never set selection in code.
        foreach (var group in VisualStateManager.GetVisualStateGroups(template))
        {
            if (group.Name != "CommonStates") continue;
            var target = RestingState(group.CurrentState?.Name);
            if (target != null && group.States.Any(state => state.Name == target))
                VisualStateManager.GoToState(control, target, false);
            break;
        }
    }

    internal static string? RestingState(string? state) => state switch
    {
        "PointerOver" or "Pressed" => "Normal",
        "CheckedPointerOver" or "CheckedPressed" => "Checked",
        "UncheckedPointerOver" or "UncheckedPressed" => "Unchecked",
        "IndeterminatePointerOver" or "IndeterminatePressed" => "Indeterminate",
        "PointerOverSelected" or "PressedSelected" or "SelectedPointerOver" or "SelectedPressed" => "Selected",
        _ => null
    };
}
