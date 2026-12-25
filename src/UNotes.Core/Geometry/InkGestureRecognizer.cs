using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

/// <summary>
/// Recognizes GoodNotes-style Smart Ink Gestures:
/// - Scribble-to-Erase (2-stage cursive-safe):
///   Stage A (shape): PCA major-axis oscillation, netDisp/pathLen &lt; 0.30, pathLen/majorSpan &gt;= 3.0,
///     &gt;= 4 major reversals &amp;&amp; &gt;= 4 sharp 130-deg smoothed reversals, AND
///     (selfIntersections &gt;= 2 || (meanLegOverlap &gt;= 0.55 &amp;&amp; minorDriftRatio &lt;= 0.35)).
///   Stage B (target): CountDistinctIntersections &gt;= 3 against underlying strokes.
/// - Circle-to-Lasso: closed freehand loop with sufficient enclosed area (non-scribble).
/// </summary>
public static class InkGestureRecognizer
{
    private const double MinStepDist = 6.0;
    private const double ReversalCosThreshold = -0.6427876; // cos(130 deg)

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

    /// <summary>
    /// Counts distinct segment-to-segment intersections / close approaches (within <paramref name="tolerance"/>)
    /// between a scribble polyline and a target stroke polyline, clustering hits within <paramref name="clusterRadius"/>.
    /// </summary>
    public static int CountDistinctIntersections(
        ReadOnlySpan<(double X, double Y)> scribble,
        ReadOnlySpan<(double X, double Y)> target,
        double tolerance,
        double clusterRadius = 4.0)
    {
        if (scribble.Length < 2 || target.Length < 2) return 0;

        double tolSq = tolerance * tolerance;
        double clusterSq = clusterRadius * clusterRadius;
        var clusters = new List<(double X, double Y)>(16);

        for (int i = 0; i < scribble.Length - 1; i++)
        {
            var a0 = scribble[i];
            var a1 = scribble[i + 1];
            double aMinX = Math.Min(a0.X, a1.X) - tolerance;
            double aMaxX = Math.Max(a0.X, a1.X) + tolerance;
            double aMinY = Math.Min(a0.Y, a1.Y) - tolerance;
            double aMaxY = Math.Max(a0.Y, a1.Y) + tolerance;

            for (int j = 0; j < target.Length - 1; j++)
            {
                var b0 = target[j];
                var b1 = target[j + 1];

                // Quick AABB reject
                if (Math.Max(b0.X, b1.X) < aMinX || Math.Min(b0.X, b1.X) > aMaxX ||
                    Math.Max(b0.Y, b1.Y) < aMinY || Math.Min(b0.Y, b1.Y) > aMaxY)
                {
                    continue;
                }

                double distSq = SegmentToSegmentDistanceSq(a0, a1, b0, b1, out double hx, out double hy);
                if (distSq <= tolSq)
                {
                    bool merged = false;
                    for (int c = 0; c < clusters.Count; c++)
                    {
                        double dx = clusters[c].X - hx;
                        double dy = clusters[c].Y - hy;
                        if (dx * dx + dy * dy <= clusterSq)
                        {
                            merged = true;
                            break;
                        }
                    }
                    if (!merged)
                    {
                        clusters.Add((hx, hy));
                    }
                }
            }
        }

        return clusters.Count;
    }

    private static bool IsScribbleCore(ReadOnlySpan<(double X, double Y)> pts)
    {
        var decimated = Decimate(pts, MinStepDist, out double pathLen, out _, out _, out _, out _);
        int n = decimated.Count;
        if (n < 6 || pathLen < 120.0) return false;

        // 2x2 PCA covariance -> major eigenvector u, minor eigenvector v
        double meanX = 0.0, meanY = 0.0;
        for (int i = 0; i < n; i++)
        {
            meanX += decimated[i].X;
            meanY += decimated[i].Y;
        }
        meanX /= n;
        meanY /= n;

        double cxx = 0.0, cxy = 0.0, cyy = 0.0;
        for (int i = 0; i < n; i++)
        {
            double dx = decimated[i].X - meanX;
            double dy = decimated[i].Y - meanY;
            cxx += dx * dx;
            cxy += dx * dy;
            cyy += dy * dy;
        }

        double angle = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);
        double ux = Math.Cos(angle);
        double uy = Math.Sin(angle);
        double vx = -uy;
        double vy = ux;

        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        var uProj = new double[n];
        for (int i = 0; i < n; i++)
        {
            double dx = decimated[i].X - meanX;
            double dy = decimated[i].Y - meanY;
            double u = dx * ux + dy * uy;
            double v = dx * vx + dy * vy;
            uProj[i] = u;
            if (u < uMin) uMin = u;
            if (u > uMax) uMax = u;
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;
        }

        double majorSpan = uMax - uMin;
        double minorSpan = vMax - vMin;
        if (majorSpan < 20.0) return false;

        double netDx = decimated[n - 1].X - decimated[0].X;
        double netDy = decimated[n - 1].Y - decimated[0].Y;
        double netDisp = Math.Sqrt(netDx * netDx + netDy * netDy);
        if (netDisp / pathLen >= 0.30) return false;
        if (pathLen / majorSpan < 3.0) return false;

        // Extract monotone sweep legs along major axis u
        double legMinLen = Math.Max(12.0, 0.25 * majorSpan);
        double hyst = Math.Max(4.0, 0.12 * majorSpan);
        var legs = new List<(double MinU, double MaxU)>(16);

        int dir = 0;
        double legStartU = uProj[0];
        double extU = uProj[0];

        for (int i = 1; i < n; i++)
        {
            double u = uProj[i];
            if (dir == 0)
            {
                double diff = u - legStartU;
                if (Math.Abs(diff) >= hyst)
                {
                    dir = diff > 0 ? 1 : -1;
                    extU = u;
                }
                continue;
            }

            if ((u - extU) * dir >= 0.0)
            {
                extU = u;
            }
            else if ((extU - u) * dir >= hyst)
            {
                double span = Math.Abs(extU - legStartU);
                if (span >= legMinLen)
                {
                    legs.Add((Math.Min(legStartU, extU), Math.Max(legStartU, extU)));
                }
                legStartU = extU;
                extU = u;
                dir = -dir;
            }
        }
        if (dir != 0 && Math.Abs(extU - legStartU) >= legMinLen)
        {
            legs.Add((Math.Min(legStartU, extU), Math.Max(legStartU, extU)));
        }

        int majorReversals = Math.Max(0, legs.Count - 1);
        if (majorReversals < 4) return false;

        // Smoothed 15px-window turn angles: count distinct sharp reversals with cos <= cos(130 deg)
        var cumLen = new double[n];
        for (int i = 1; i < n; i++)
        {
            double dx = decimated[i].X - decimated[i - 1].X;
            double dy = decimated[i].Y - decimated[i - 1].Y;
            cumLen[i] = cumLen[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }

        const double windowPx = 15.0;
        int sharpReversals = 0;
        double lastReversalS = -100.0;

        for (int i = 1; i < n - 1; i++)
        {
            int back = i - 1;
            while (back > 0 && (cumLen[i] - cumLen[back]) < windowPx) back--;

            int fwd = i + 1;
            while (fwd < n - 1 && (cumLen[fwd] - cumLen[i]) < windowPx) fwd++;

            double inX = decimated[i].X - decimated[back].X;
            double inY = decimated[i].Y - decimated[back].Y;
            double outX = decimated[fwd].X - decimated[i].X;
            double outY = decimated[fwd].Y - decimated[i].Y;
            double inL = Math.Sqrt(inX * inX + inY * inY);
            double outL = Math.Sqrt(outX * outX + outY * outY);
            if (inL < 4.0 || outL < 4.0) continue;

            double cos = (inX * outX + inY * outY) / (inL * outL);
            if (cos <= ReversalCosThreshold && (cumLen[i] - lastReversalS) >= 12.0)
            {
                // Pick the sharpest vertex in a small local neighborhood
                bool isLocalSharpest = true;
                if (i + 1 < n - 1)
                {
                    int nb = i;
                    while (nb > 0 && (cumLen[i + 1] - cumLen[nb]) < windowPx) nb--;
                    int nf = i + 2;
                    while (nf < n - 1 && (cumLen[nf] - cumLen[i + 1]) < windowPx) nf++;
                    double nix = decimated[i + 1].X - decimated[nb].X;
                    double niy = decimated[i + 1].Y - decimated[nb].Y;
                    double nox = decimated[nf].X - decimated[i + 1].X;
                    double noy = decimated[nf].Y - decimated[i + 1].Y;
                    double nil = Math.Sqrt(nix * nix + niy * niy);
                    double nol = Math.Sqrt(nox * nox + noy * noy);
                    if (nil >= 4.0 && nol >= 4.0)
                    {
                        double nextCos = (nix * nox + niy * noy) / (nil * nol);
                        if (nextCos < cos) isLocalSharpest = false;
                    }
                }

                if (isLocalSharpest)
                {
                    sharpReversals++;
                    lastReversalS = cumLen[i];
                }
            }
        }

        if (sharpReversals < 4) return false;

        // Self-intersections count among non-adjacent decimated segments
        int selfIntersections = CountSelfIntersections(decimated);

        // Mean overlap ratio between consecutive sweep legs along u
        double overlapSum = 0.0;
        for (int k = 0; k < legs.Count - 1; k++)
        {
            var a = legs[k];
            var b = legs[k + 1];
            double ov = Math.Max(0.0, Math.Min(a.MaxU, b.MaxU) - Math.Max(a.MinU, b.MinU));
            double denom = Math.Max(1e-6, Math.Max(a.MaxU - a.MinU, b.MaxU - b.MinU));
            overlapSum += ov / denom;
        }
        double meanLegOverlap = legs.Count > 1 ? overlapSum / (legs.Count - 1) : 0.0;

        // Minor-axis drift ratio relative to total path length (compact scribble has low minor drift)
        double minorDriftRatio = minorSpan / Math.Max(1.0, pathLen);

        return selfIntersections >= 2 || (meanLegOverlap >= 0.55 && minorDriftRatio <= 0.35);
    }

    private static int CountSelfIntersections(List<(double X, double Y)> pts)
    {
        int count = 0;
        int m = pts.Count - 1;
        for (int i = 0; i < m; i++)
        {
            var a0 = pts[i];
            var a1 = pts[i + 1];
            for (int j = i + 2; j < m; j++)
            {
                if (SegmentsProperlyIntersect(a0, a1, pts[j], pts[j + 1]))
                {
                    count++;
                    if (count >= 2) return count;
                }
            }
        }
        return count;
    }

    private static bool SegmentsProperlyIntersect(
        (double X, double Y) a0, (double X, double Y) a1,
        (double X, double Y) b0, (double X, double Y) b1)
    {
        double d1 = Cross(a0, a1, b0);
        double d2 = Cross(a0, a1, b1);
        double d3 = Cross(b0, b1, a0);
        double d4 = Cross(b0, b1, a1);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
               ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
        (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static double SegmentToSegmentDistanceSq(
        (double X, double Y) p1, (double X, double Y) q1,
        (double X, double Y) p2, (double X, double Y) q2,
        out double hitX, out double hitY)
    {
        double d1x = q1.X - p1.X, d1y = q1.Y - p1.Y;
        double d2x = q2.X - p2.X, d2y = q2.Y - p2.Y;
        double rx = p1.X - p2.X, ry = p1.Y - p2.Y;

        double a = d1x * d1x + d1y * d1y;
        double e = d2x * d2x + d2y * d2y;
        double f = d2x * rx + d2y * ry;

        double s, t;
        const double eps = 1e-9;

        if (a <= eps && e <= eps)
        {
            s = t = 0.0;
        }
        else if (a <= eps)
        {
            s = 0.0;
            t = Math.Clamp(f / e, 0.0, 1.0);
        }
        else
        {
            double c = d1x * rx + d1y * ry;
            if (e <= eps)
            {
                t = 0.0;
                s = Math.Clamp(-c / a, 0.0, 1.0);
            }
            else
            {
                double b = d1x * d2x + d1y * d2y;
                double denom = a * e - b * b;
                s = denom > eps ? Math.Clamp((b * f - c * e) / denom, 0.0, 1.0) : 0.0;
                t = (b * s + f) / e;
                if (t < 0.0)
                {
                    t = 0.0;
                    s = Math.Clamp(-c / a, 0.0, 1.0);
                }
                else if (t > 1.0)
                {
                    t = 1.0;
                    s = Math.Clamp((b - c) / a, 0.0, 1.0);
                }
            }
        }

        double c1x = p1.X + d1x * s;
        double c1y = p1.Y + d1y * s;
        double c2x = p2.X + d2x * t;
        double c2y = p2.Y + d2y * t;

        hitX = 0.5 * (c1x + c2x);
        hitY = 0.5 * (c1y + c2y);

        double dx = c1x - c2x;
        double dy = c1y - c2y;
        return dx * dx + dy * dy;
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
