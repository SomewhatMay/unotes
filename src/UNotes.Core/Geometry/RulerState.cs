namespace UNotes.Core.Geometry;

/// <summary>
/// World-space state and math for the On-Screen Ruler &amp; Protractor tool.
/// Supports 45-degree magnetic angle snapping, body/handle hit-testing, and pen edge projection.
/// </summary>
public sealed class RulerState
{
    public const double DefaultSnapToleranceDegrees = 2.5;
    public const double DefaultEdgeSnapRadius = 14.0;

    public bool IsVisible { get; set; }
    public double CenterX { get; set; } = 400.0;
    public double CenterY { get; set; } = 320.0;
    public double AngleDegrees { get; set; } = 0.0;
    public double Length { get; set; } = 520.0;
    public double Width { get; set; } = 64.0;
    public bool HasBeenPositioned { get; set; }

    public static double NormalizeAngle(double deg)
    {
        double a = deg % 360.0;
        if (a > 180.0) a -= 360.0;
        if (a <= -180.0) a += 360.0;
        return a;
    }

    /// <summary>
    /// Snaps angle within ±tolerance of 0, ±45, ±90, ±135, ±180 degrees.
    /// </summary>
    public static double SnapAngle(double deg, double toleranceDegrees = DefaultSnapToleranceDegrees)
    {
        double norm = NormalizeAngle(deg);
        double nearest45 = Math.Round(norm / 45.0) * 45.0;
        if (Math.Abs(norm - nearest45) <= toleranceDegrees)
        {
            if (Math.Abs(nearest45 + 180.0) < 1e-6) return 180.0;
            return Math.Abs(nearest45) < 1e-6 ? 0.0 : nearest45;
        }
        return norm;
    }

    public static bool IsSnappedAngle(double deg)
    {
        double norm = NormalizeAngle(deg);
        double nearest45 = Math.Round(norm / 45.0) * 45.0;
        return Math.Abs(norm - nearest45) < 0.05;
    }

    public (double LocalX, double LocalY) WorldToLocal(double wx, double wy)
    {
        double rad = AngleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double dx = wx - CenterX;
        double dy = wy - CenterY;
        return (dx * cos + dy * sin, -dx * sin + dy * cos);
    }

    public (double WorldX, double WorldY) LocalToWorld(double lx, double ly)
    {
        double rad = AngleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        return (CenterX + lx * cos - ly * sin, CenterY + lx * sin + ly * cos);
    }

    public bool HitTestBody(double wx, double wy, double margin = 0.0)
    {
        var (lx, ly) = WorldToLocal(wx, wy);
        double halfL = Length * 0.5 + margin;
        double halfW = Width * 0.5 + margin;
        return Math.Abs(lx) <= halfL && Math.Abs(ly) <= halfW;
    }

    public bool HitTestRotateHandle(double wx, double wy, double handleRadius = 18.0)
    {
        var (lx, ly) = WorldToLocal(wx, wy);
        double handleX = Math.Max(0.0, Length * 0.5 - 24.0);
        double r2 = handleRadius * handleRadius;

        double dx1 = lx - handleX;
        double dy1 = ly;
        if (dx1 * dx1 + dy1 * dy1 <= r2) return true;

        double dx2 = lx + handleX;
        double dy2 = ly;
        return dx2 * dx2 + dy2 * dy2 <= r2;
    }

    /// <summary>
    /// If (wx, wy) is within snapRadius of either long edge of the ruler, projects it cleanly onto that edge.
    /// </summary>
    public bool TrySnapPointToEdge(double wx, double wy, double snapRadius, out double sx, out double sy)
    {
        var (lx, ly) = WorldToLocal(wx, wy);
        double halfL = Length * 0.5;
        double halfW = Width * 0.5;

        if (Math.Abs(lx) > halfL + snapRadius)
        {
            sx = wx;
            sy = wy;
            return false;
        }

        double distTop = Math.Abs(ly - (-halfW));
        double distBottom = Math.Abs(ly - halfW);
        double minDist = Math.Min(distTop, distBottom);

        if (minDist <= snapRadius)
        {
            double clampedLx = Math.Clamp(lx, -halfL, halfL);
            double edgeLy = distTop <= distBottom ? -halfW : halfW;
            (sx, sy) = LocalToWorld(clampedLx, edgeLy);
            return true;
        }

        sx = wx;
        sy = wy;
        return false;
    }

    /// <summary>
    /// Pixlr-style global angle-guide projection: projects (wx, wy) onto the infinite line
    /// passing through (anchorX, anchorY) at angle (cos(AngleDegrees), sin(AngleDegrees)).
    /// </summary>
    public void ProjectOntoAngleRay(double anchorX, double anchorY, double wx, double wy, out double sx, out double sy)
    {
        double rad = AngleDegrees * Math.PI / 180.0;
        double ux = Math.Cos(rad);
        double uy = Math.Sin(rad);
        double t = (wx - anchorX) * ux + (wy - anchorY) * uy;
        sx = anchorX + t * ux;
        sy = anchorY + t * uy;
    }

    public RulerState Clone() => new()
    {
        IsVisible = IsVisible,
        CenterX = CenterX,
        CenterY = CenterY,
        AngleDegrees = AngleDegrees,
        Length = Length,
        Width = Width,
        HasBeenPositioned = HasBeenPositioned
    };
}
