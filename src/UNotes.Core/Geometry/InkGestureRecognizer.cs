using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

/// <summary>
/// Recognizes GoodNotes-style Smart Ink Gestures:
/// - Scribble-to-Erase: rapid zig-zag back-and-forth scribble (>=3 sharp reversals >=125 deg, compact overlap).
/// - Circle-to-Lasso: closed freehand loop with sufficient enclosed area (non-scribble).
/// </summary>
public static class InkGestureRecognizer
{
    private const double MinStepDist = 6.0;
    private const double ReversalCosThreshold = -0.573576436; // cos(125 deg)

    public static bool IsScribbleGesture(ReadOnlySpan<StrokePoint> pts)
    {
        if (pts.Length < 10) return false;
        var xy = new (double X, double Y)[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            xy[i] = (pts[i].X, pts[i].Y);
        }
        return IsScribbleCore(xy);
    }

    public static bool IsScribbleGesture(ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> pts)
    {
        if (pts.Length < 10) return false;
        var xy = new (double X, double Y)[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            xy[i] = (pts[i].X, pts[i].Y);
        }
        return IsScribbleCore(xy);
    }

    public static bool IsClosedLoopGesture(ReadOnlySpan<StrokePoint> pts)
    {
        if (pts.Length < 10) return false;
        var xy = new (double X, double Y)[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            xy[i] = (pts[i].X, pts[i].Y);
        }
        return IsClosedLoopCore(xy);
    }

    public static bool IsClosedLoopGesture(ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> pts)
    {
        if (pts.Length < 10) return false;
        var xy = new (double X, double Y)[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            xy[i] = (pts[i].X, pts[i].Y);
        }
        return IsClosedLoopCore(xy);
    }

    private static bool IsScribbleCore(ReadOnlySpan<(double X, double Y)> pts)
    {
        var decimated = Decimate(pts, MinStepDist, out double pathLen, out double minX, out double minY, out double maxX, out double maxY);
        if (decimated.Count < 6 || pathLen < 120.0) return false;

        double w = maxX - minX;
        double h = maxY - minY;
        double diag = Math.Sqrt(w * w + h * h);
        if (diag < 20.0) return false;

        // Scribble must double back over a compact region (rejects normal left-to-right cursive writing)
        double compactness = pathLen / diag;
        double perimeterRatio = pathLen / Math.Max(1.0, w + h);
        if (compactness < 2.35 || perimeterRatio < 1.65) return false;

        // Count sharp direction reversals (>= 125 degrees) between non-trivial sweep vectors
        int reversals = 0;
        double prevVx = decimated[1].X - decimated[0].X;
        double prevVy = decimated[1].Y - decimated[0].Y;
        double prevLen = Math.Sqrt(prevVx * prevVx + prevVy * prevVy);
        double accumSinceReversal = prevLen;

        for (int i = 2; i < decimated.Count; i++)
        {
            double vx = decimated[i].X - decimated[i - 1].X;
            double vy = decimated[i].Y - decimated[i - 1].Y;
            double len = Math.Sqrt(vx * vx + vy * vy);
            if (len < 1e-4) continue;

            if (prevLen > 1e-4)
            {
                double cos = (prevVx * vx + prevVy * vy) / (prevLen * len);
                if (cos <= ReversalCosThreshold && accumSinceReversal >= 10.0)
                {
                    reversals++;
                    accumSinceReversal = len;
                    prevVx = vx;
                    prevVy = vy;
                    prevLen = len;
                    continue;
                }
            }

            // Smoothly accumulate direction along the same sweep
            accumSinceReversal += len;
            prevVx = vx;
            prevVy = vy;
            prevLen = len;
        }

        return reversals >= 3;
    }

    private static bool IsClosedLoopCore(ReadOnlySpan<(double X, double Y)> pts)
    {
        if (IsScribbleCore(pts)) return false;

        var decimated = Decimate(pts, 4.0, out double pathLen, out double minX, out double minY, out double maxX, out double maxY);
        if (decimated.Count < 8 || pathLen < 90.0) return false;

        double w = maxX - minX;
        double h = maxY - minY;
        double diag = Math.Sqrt(w * w + h * h);
        if (diag < 24.0 || w < 14.0 || h < 14.0) return false;

        var first = decimated[0];
        var last = decimated[decimated.Count - 1];
        double closeDist = Math.Sqrt((last.X - first.X) * (last.X - first.X) + (last.Y - first.Y) * (last.Y - first.Y));

        // Endpoints must be close relative to perimeter and diagonal (rejects open arcs)
        if (closeDist > Math.Max(36.0, pathLen * 0.22)) return false;
        if (closeDist > diag * 0.45) return false;

        // Shoelace enclosed area
        double area2 = 0.0;
        for (int i = 0; i < decimated.Count; i++)
        {
            var a = decimated[i];
            var b = decimated[(i + 1) % decimated.Count];
            area2 += a.X * b.Y - b.X * a.Y;
        }
        double area = Math.Abs(area2) * 0.5;
        if (area < 400.0) return false;

        double fillRatio = area / Math.Max(1.0, w * h);
        return fillRatio >= 0.30;
    }

    private static List<(double X, double Y)> Decimate(
        ReadOnlySpan<(double X, double Y)> pts,
        double minStep,
        out double pathLen,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
    {
        var result = new List<(double X, double Y)>(pts.Length);
        pathLen = 0.0;
        minX = maxX = pts[0].X;
        minY = maxY = pts[0].Y;
        result.Add(pts[0]);

        double minStep2 = minStep * minStep;
        var lastKept = pts[0];
        var prev = pts[0];

        for (int i = 1; i < pts.Length; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;

            double pdx = p.X - prev.X;
            double pdy = p.Y - prev.Y;
            pathLen += Math.Sqrt(pdx * pdx + pdy * pdy);
            prev = p;

            double dx = p.X - lastKept.X;
            double dy = p.Y - lastKept.Y;
            if (dx * dx + dy * dy >= minStep2 || i == pts.Length - 1)
            {
                result.Add(p);
                lastKept = p;
            }
        }

        return result;
    }
}
