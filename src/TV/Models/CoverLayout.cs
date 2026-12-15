namespace TV.Models;

internal readonly record struct CoverLayout(int Columns, double CellWidth, double CellHeight)
{
    internal const int ColumnGap = 14;
    // ItemsWrapGrid floors the available size after reserving the scrollbar and at fractional DPI.
    internal static CoverLayout Measure(double available, bool landscape, int scale, double raster = 1)
    {
        var desired = (landscape, scale) switch
        {
            (true, 1) => 235,
            (true, 2) => 366,
            (true, _) => 295,
            (false, 1) => 154,
            (false, 2) => 252,
            _ => 216
        };
        var width = double.IsFinite(available) ? Math.Max(1, available - 8) : 1;
        var columns = Math.Clamp((int)Math.Round(width / (desired + ColumnGap), MidpointRounding.AwayFromZero), 1, 14);
        var dpi = double.IsFinite(raster) && raster > 0 ? raster : 1;
        var cell = Math.Max(1, Math.Floor(width * dpi / columns) / dpi);
        var image = Math.Max(1, cell - ColumnGap);
        return new(columns, cell, Math.Ceiling(image * (landscape ? 9d / 16 : 1.46)) + 78);
    }
}
