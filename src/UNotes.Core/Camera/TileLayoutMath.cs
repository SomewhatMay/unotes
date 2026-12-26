using UNotes.Core.Model;

namespace UNotes.Core.Camera;

public readonly record struct TileDestRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>
/// Pure-math helper for computing physical-pixel-snapped, mathematically contiguous tile destination
/// rectangles so adjacent 512-DIP tiles share bit-identical edges with zero 1px seam gap or overlap
/// across arbitrary zoom levels and DPI scales.
/// </summary>
public static class TileLayoutMath
{
    public static TileDestRect ComputeContiguousTileDestRect(
        RectD tileWorld,
        double cameraWorldX,
        double cameraWorldY,
        double zoom,
        double dpiScale)
    {
        double safeDpi = Math.Max(0.5, dpiScale);
        double leftDip = (tileWorld.MinX - cameraWorldX) * zoom;
        double topDip = (tileWorld.MinY - cameraWorldY) * zoom;
        double rightDip = (tileWorld.MaxX - cameraWorldX) * zoom;
        double bottomDip = (tileWorld.MaxY - cameraWorldY) * zoom;

        double x0 = Math.Round(leftDip * safeDpi) / safeDpi;
        double y0 = Math.Round(topDip * safeDpi) / safeDpi;
        double x1 = Math.Round(rightDip * safeDpi) / safeDpi;
        double y1 = Math.Round(bottomDip * safeDpi) / safeDpi;

        double minStep = 1.0 / safeDpi;
        return new TileDestRect(
            x0,
            y0,
            Math.Max(minStep, x1 - x0),
            Math.Max(minStep, y1 - y0));
    }
}
