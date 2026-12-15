using Microsoft.UI.Xaml;

namespace TV.Views;

internal static class DesktopSpacing
{
    // Logical pixels. Keep the two sides of a shelf aligned while resizing across monitors.
    internal static double Edge(double width) => Math.Round(Math.Clamp((width - 440) / 25, 16, 44));
    internal static Thickness Body(double width, double height)
    {
        var edge = Edge(width);
        return new Thickness(edge, height < 570 ? 6 : 12, edge, height < 570 ? 12 : 22);
    }
}
