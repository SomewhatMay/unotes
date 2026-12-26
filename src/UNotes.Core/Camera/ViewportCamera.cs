using System.Numerics;
using UNotes.Core.Model;

namespace UNotes.Core.Camera;

/// <summary>
/// Camera managing double-precision world coordinates and camera-relative float32 projection
/// for both FixedPages and InfiniteCanvas modes.
/// </summary>
public sealed class ViewportCamera
{
    public CanvasMode Mode { get; set; } = CanvasMode.FixedPages;
    public double WorldX { get; set; }
    public double WorldY { get; set; }
    public double Zoom { get; private set; } = 1.0;
    public double ViewportWidthDip { get; set; } = 1280.0;
    public double ViewportHeightDip { get; set; } = 800.0;

    public const double MinZoom = 0.25;
    public const double MaxZoom = 8.0;

    public void SetZoom(double zoom, double anchorScreenX, double anchorScreenY)
    {
        double clamped = Math.Clamp(zoom, MinZoom, MaxZoom);
        var (wx, wy) = ScreenToWorld(anchorScreenX, anchorScreenY);
        Zoom = clamped;
        WorldX = wx - anchorScreenX / Zoom;
        WorldY = wy - anchorScreenY / Zoom;
    }

    public void SetZoomDirect(double zoom)
    {
        Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    public void PanByScreenDelta(double dxScreen, double dyScreen)
    {
        WorldX -= dxScreen / Zoom;
        WorldY -= dyScreen / Zoom;
    }

    /// <summary>
    /// Clamps WorldX/WorldY to padded document bounds in FixedPages mode so the user can never
    /// scroll infinitely away from pages. Centers horizontally if the viewport is wider than padded bounds.
    /// </summary>
    public void ClampToBounds(RectD totalBounds, double padX = 80.0, double padTop = 64.0, double padBottom = 110.0)
    {
        if (Mode != CanvasMode.FixedPages || totalBounds.IsEmpty) return;

        double viewW = ViewportWidthDip / Math.Max(MinZoom, Zoom);
        double viewH = ViewportHeightDip / Math.Max(MinZoom, Zoom);

        double paddedW = totalBounds.Width + padX * 2.0;
        if (viewW >= paddedW)
        {
            WorldX = totalBounds.MinX + (totalBounds.Width - viewW) * 0.5;
        }
        else
        {
            double minX = totalBounds.MinX - padX;
            double maxX = totalBounds.MaxX + padX - viewW;
            WorldX = Math.Clamp(WorldX, minX, maxX);
        }

        double paddedH = totalBounds.Height + padTop + padBottom;
        if (viewH >= paddedH)
        {
            WorldY = totalBounds.MinY - padTop;
        }
        else
        {
            double minY = totalBounds.MinY - padTop;
            double maxY = totalBounds.MaxY + padBottom - viewH;
            WorldY = Math.Clamp(WorldY, minY, maxY);
        }
    }

    public (double WorldX, double WorldY) ScreenToWorld(double screenX, double screenY)
    {
        return (WorldX + screenX / Zoom, WorldY + screenY / Zoom);
    }

    /// <summary>
    /// Converts a double-precision world point into camera-relative float32 screen coordinates.
    /// Subtracting WorldX/WorldY in double precision before casting to float eliminates jitter
    /// even at ±50,000+ world coordinates.
    /// </summary>
    public Vector2 WorldToScreen(double worldX, double worldY)
    {
        float sx = (float)((worldX - WorldX) * Zoom);
        float sy = (float)((worldY - WorldY) * Zoom);
        return new Vector2(sx, sy);
    }

    public RectD GetVisibleWorldRect()
    {
        return new RectD(WorldX, WorldY, ViewportWidthDip / Zoom, ViewportHeightDip / Zoom);
    }

    /// <summary>
    /// Discrete zoom LOD bucket (1x, 2x, 4x) to prevent tile thrashing during continuous pinch-zoom,
    /// preferring crisp downsampling over upscaling.
    /// </summary>
    public int GetDiscreteLodBucket()
    {
        if (Zoom > 2.25) return 4;
        if (Zoom > 1.15) return 2;
        return 1;
    }

    public ViewportCamera Clone()
    {
        return new ViewportCamera
        {
            Mode = Mode,
            WorldX = WorldX,
            WorldY = WorldY,
            Zoom = Zoom,
            ViewportWidthDip = ViewportWidthDip,
            ViewportHeightDip = ViewportHeightDip
        };
    }
}
