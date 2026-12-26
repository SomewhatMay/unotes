namespace UNotes.Core.Geometry;

public enum ShapeKind : byte
{
    None = 0,
    Line = 1,
    Arc = 2,
    Circle = 3,
    Ellipse = 4,
    Triangle = 5,
    Rectangle = 6,
    Polygon = 7
}

public sealed record RecognizedShape(
    ShapeKind Kind,
    bool IsClosed,
    double Confidence,
    (double X, double Y)[] Vertices);

/// <summary>
/// Pure-C# geometric shape recognizer &amp; snapper for Hold-to-Snap and the dedicated Shapes tool.
/// Classifies raw freehand stroke points strictly into regular shapes ONLY:
/// Line, Circle, Ellipse, Triangle, or Rectangle (never emits Arc or Polygon).
/// </summary>
public static class ShapeRecognizer
{
    public static bool TryRecognize(
        ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)> rawPoints,
        out RecognizedShape shape,
        double minConfidence = 0.65)
    {
        if (rawPoints.Length < 2)
        {
            shape = new RecognizedShape(ShapeKind.None, false, 0, Array.Empty<(double, double)>());
            return false;
        }

        var pts = new (double X, double Y)[rawPoints.Length];
        for (int i = 0; i < rawPoints.Length; i++)
        {
            pts[i] = (rawPoints[i].X, rawPoints[i].Y);
        }
        return TryRecognize(pts, out shape, minConfidence);
    }

    public static bool TryRecognize(
        ReadOnlySpan<(double X, double Y)> points,
        out RecognizedShape shape,
        double minConfidence = 0.65)
    {
        shape = new RecognizedShape(ShapeKind.None, false, 0, Array.Empty<(double, double)>());
        if (points.Length < 2) return false;

        double pathLen = ComputePathLength(points);
        if (pathLen < 12.0) return false;

        ComputeBounds(points, out double minX, out double minY, out double maxX, out double maxY);
        double bw = maxX - minX;
        double bh = maxY - minY;
        double diag = Math.Sqrt(bw * bw + bh * bh);
        if (diag < 10.0) return false;

        var p0 = points[0];
        var pEnd = points[^1];
        double chord = Distance(p0, pEnd);

        // 1. Straight Line check
        if (chord > 10.0 && chord / pathLen >= 0.88)
        {
            double maxDev = MaxDistanceToSegment(points, p0, pEnd);
            double normDev = maxDev / chord;
            if (normDev < 0.085)
            {
                double conf = Math.Clamp(1.0 - normDev * 5.0, 0.0, 1.0);
                if (conf >= minConfidence)
                {
                    var (ex, ey) = SnapAxisIfNear(p0.X, p0.Y, pEnd.X, pEnd.Y, angleThresholdDeg: 6.0);
                    var verts = SamplePolyline(new[] { p0, (ex, ey) }, samplesPerSegment: 24);
                    shape = new RecognizedShape(ShapeKind.Line, IsClosed: false, conf, verts);
                    return true;
                }
            }
        }

        // 2. Closed shape check (never emit open Arc)
        double closeDistThreshold = Math.Max(28.0, Math.Max(0.26 * Math.Max(bw, bh), 0.16 * pathLen));
        bool isClosed = chord <= closeDistThreshold && points.Length >= 6 && bw >= 8.0 && bh >= 8.0;
        if (!isClosed) return false;

        // 3. Arc-length resample closed loop to 64 evenly spaced points
        var resampled = ResampleClosedLoop(points, 64);
        double scale = Math.Max(1.0, Math.Max(bw, bh));

        // 4. Robust Circle / Ellipse fit (centroid + radialCV + circularity + PCA semi-axes)
        ComputeCentroid(resampled, out double cx, out double cy);
        ComputePcaAxes(resampled, cx, cy, out double ux, out double uy, out double rx, out double ry);
        double ellipseRms = ComputeOrientedEllipseRms(resampled, cx, cy, ux, uy, rx, ry);
        double ellipseConf = Math.Clamp(1.0 - ellipseRms * 3.8, 0.0, 1.0);
        double radialCV = ComputeRadialCV(resampled, cx, cy);
        double circularity = ComputeCircularity(resampled);

        // 5. Farthest-from-centroid RDP split + iterative corner/short-edge merging + 5->4 divot reduction
        double rdpEps = Math.Max(6.0, 0.055 * Math.Max(bw, bh));
        var poly = SimplifyClosedPolygonRobust(resampled, cx, cy, rdpEps);

        if (poly.Count == 5)
        {
            double rms5 = ComputePolygonNormalizedRms(resampled, poly, scale);
            List<(double X, double Y)>? best4 = null;
            double best4Rms = double.PositiveInfinity;
            for (int drop = 0; drop < 5; drop++)
            {
                var cand = new List<(double X, double Y)>(4);
                for (int k = 0; k < 5; k++)
                {
                    if (k != drop) cand.Add(poly[k]);
                }
                double rms4 = ComputePolygonNormalizedRms(resampled, cand, scale);
                if (rms4 < best4Rms)
                {
                    best4Rms = rms4;
                    best4 = cand;
                }
            }
            if (best4 != null && best4Rms <= 1.35 * rms5 && best4Rms <= 0.09)
            {
                poly = best4;
            }
        }

        double polyRms = poly.Count >= 3 ? ComputePolygonNormalizedRms(resampled, poly, scale) : 1.0;
        double polyConf = poly.Count >= 3 ? Math.Clamp(1.0 - polyRms * 5.2, 0.0, 1.0) : 0.0;

        // 6. Triangle check (angles in [18 deg, 150 deg])
        if (poly.Count == 3 && IsValidTriangle(poly) && polyConf >= minConfidence &&
            (polyRms <= ellipseRms * 1.35 || ellipseRms > 0.10))
        {
            var closed = CloseAndInterpolatePolygon(poly, samplesPerEdge: 16);
            shape = new RecognizedShape(ShapeKind.Triangle, IsClosed: true, polyConf, closed);
            return true;
        }

        // 7. Exact 90-degree Rectangle/Square check
        if (poly.Count == 4 && IsApproximatelyRectangle(poly))
        {
            var exactRect = FitExactRectangle(poly, resampled, minX, minY, maxX, maxY);
            double rectRms = ComputePolygonNormalizedRms(resampled, exactRect, scale);
            double rectConf = Math.Clamp(1.0 - rectRms * 5.0, 0.0, 1.0);
            if (rectConf >= minConfidence && circularity < 0.90 &&
                (rectRms <= ellipseRms * 1.30 || ellipseRms > 0.085))
            {
                var closed = CloseAndInterpolatePolygon(exactRect, samplesPerEdge: 16);
                shape = new RecognizedShape(ShapeKind.Rectangle, IsClosed: true, rectConf, closed);
                return true;
            }
        }

        // 8. Circle / Ellipse check (never emit Polygon!)
        if (ellipseRms < 0.20 && ellipseConf >= minConfidence)
        {
            double aspectDiff = Math.Abs(rx - ry) / Math.Max(1.0, Math.Max(rx, ry));
            if (aspectDiff < 0.18 && radialCV < 0.22)
            {
                double r = (rx + ry) * 0.5;
                var verts = SampleOrientedEllipse(cx, cy, 1.0, 0.0, r, r, segments: 48);
                shape = new RecognizedShape(ShapeKind.Circle, IsClosed: true, ellipseConf, verts);
                return true;
            }
            else
            {
                var verts = SampleOrientedEllipse(cx, cy, ux, uy, rx, ry, segments: 48);
                shape = new RecognizedShape(ShapeKind.Ellipse, IsClosed: true, ellipseConf, verts);
                return true;
            }
        }

        // Fallback: if 4-corner shape fits exact 90-deg rectangle cleanly, emit Rectangle
        if (poly.Count == 4)
        {
            var exactRect = FitExactRectangle(poly, resampled, minX, minY, maxX, maxY);
            double rectRms = ComputePolygonNormalizedRms(resampled, exactRect, scale);
            double rectConf = Math.Clamp(1.0 - rectRms * 5.0, 0.0, 1.0);
            if (rectConf >= minConfidence && rectRms <= 0.11)
            {
                var closed = CloseAndInterpolatePolygon(exactRect, samplesPerEdge: 16);
                shape = new RecognizedShape(ShapeKind.Rectangle, IsClosed: true, rectConf, closed);
                return true;
            }
        }

        return false;
    }

    public static (double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)[] BuildStrokePoints(
        RecognizedShape shape,
        float pressure = 0.6f,
        long baseTimestampUs = 0)
    {
        var verts = shape.Vertices;
        var result = new (double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)[verts.Length];
        for (int i = 0; i < verts.Length; i++)
        {
            result[i] = (verts[i].X, verts[i].Y, pressure, 0f, 0f, baseTimestampUs + i * 1000L);
        }
        return result;
    }

    private static (double X, double Y)[] ResampleClosedLoop(ReadOnlySpan<(double X, double Y)> points, int targetCount)
    {
        // Build closed sequence
        int srcCount = points.Length;
        bool alreadyClosed = Distance(points[0], points[^1]) < 1.0;
        int n = alreadyClosed ? srcCount : srcCount + 1;

        var cum = new double[n];
        for (int i = 1; i < n; i++)
        {
            var prev = points[i - 1];
            var cur = i < srcCount ? points[i] : points[0];
            cum[i] = cum[i - 1] + Distance(prev, cur);
        }

        double total = cum[^1];
        var result = new (double X, double Y)[targetCount];
        if (total < 1e-6)
        {
            for (int i = 0; i < targetCount; i++) result[i] = points[0];
            return result;
        }

        int seg = 0;
        for (int i = 0; i < targetCount; i++)
        {
            double targetDist = (total * i) / targetCount;
            while (seg < n - 2 && cum[seg + 1] < targetDist) seg++;
            double segLen = Math.Max(1e-9, cum[seg + 1] - cum[seg]);
            double t = Math.Clamp((targetDist - cum[seg]) / segLen, 0.0, 1.0);
            var a = points[seg];
            var b = (seg + 1 < srcCount) ? points[seg + 1] : points[0];
            result[i] = (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }
        return result;
    }

    private static void ComputeCentroid(ReadOnlySpan<(double X, double Y)> pts, out double cx, out double cy)
    {
        double sx = 0, sy = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            sx += pts[i].X;
            sy += pts[i].Y;
        }
        cx = sx / pts.Length;
        cy = sy / pts.Length;
    }

    private static void ComputePcaAxes(
        ReadOnlySpan<(double X, double Y)> pts,
        double cx,
        double cy,
        out double ux,
        out double uy,
        out double rx,
        out double ry)
    {
        double cxx = 0, cxy = 0, cyy = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            cxx += dx * dx;
            cxy += dx * dy;
            cyy += dy * dy;
        }

        double angle = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);
        // Snap nearly axis-aligned ellipse axes cleanly
        double deg = Math.Abs(angle * 180.0 / Math.PI) % 90.0;
        if (deg < 10.0 || deg > 80.0)
        {
            angle = Math.Round(angle / (Math.PI * 0.5)) * (Math.PI * 0.5);
        }

        ux = Math.Cos(angle);
        uy = Math.Sin(angle);
        double vx = -uy;
        double vy = ux;

        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        for (int i = 0; i < pts.Length; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            double u = dx * ux + dy * uy;
            double v = dx * vx + dy * vy;
            if (u < uMin) uMin = u;
            if (u > uMax) uMax = u;
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;
        }

        rx = Math.Max(1.0, (uMax - uMin) * 0.5);
        ry = Math.Max(1.0, (vMax - vMin) * 0.5);
    }

    private static double ComputeOrientedEllipseRms(
        ReadOnlySpan<(double X, double Y)> pts,
        double cx, double cy,
        double ux, double uy,
        double rx, double ry)
    {
        double vx = -uy;
        double vy = ux;
        double sumSq = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            double nx = (dx * ux + dy * uy) / rx;
            double ny = (dx * vx + dy * vy) / ry;
            double err = Math.Sqrt(nx * nx + ny * ny) - 1.0;
            sumSq += err * err;
        }
        return Math.Sqrt(sumSq / pts.Length);
    }

    private static double ComputeRadialCV(ReadOnlySpan<(double X, double Y)> pts, double cx, double cy)
    {
        double sum = 0;
        var radii = new double[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            double r = Math.Sqrt(dx * dx + dy * dy);
            radii[i] = r;
            sum += r;
        }
        double mean = sum / pts.Length;
        if (mean < 1e-6) return 1.0;
        double varSum = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            double d = radii[i] - mean;
            varSum += d * d;
        }
        return Math.Sqrt(varSum / pts.Length) / mean;
    }

    private static double ComputeCircularity(ReadOnlySpan<(double X, double Y)> pts)
    {
        double area2 = 0;
        double perim = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Length];
            area2 += a.X * b.Y - b.X * a.Y;
            perim += Distance(a, b);
        }
        double area = Math.Abs(area2) * 0.5;
        if (perim < 1e-6) return 0;
        return (4.0 * Math.PI * area) / (perim * perim);
    }

    private static List<(double X, double Y)> SimplifyClosedPolygonRobust(
        (double X, double Y)[] resampled,
        double cx,
        double cy,
        double epsilon)
    {
        int n = resampled.Length;

        // Split RDP at i0 = farthest vertex from centroid & i1 = farthest from i0
        int i0 = 0;
        double maxDistC = -1;
        for (int i = 0; i < n; i++)
        {
            double dx = resampled[i].X - cx;
            double dy = resampled[i].Y - cy;
            double d2 = dx * dx + dy * dy;
            if (d2 > maxDistC)
            {
                maxDistC = d2;
                i0 = i;
            }
        }

        // Rotate array so i0 is at index 0
        var rotated = new (double X, double Y)[n];
        for (int i = 0; i < n; i++)
        {
            rotated[i] = resampled[(i0 + i) % n];
        }

        int i1 = 1;
        double maxDist0 = -1;
        for (int i = 1; i < n; i++)
        {
            double d = Distance(rotated[0], rotated[i]);
            if (d > maxDist0)
            {
                maxDist0 = d;
                i1 = i;
            }
        }

        var firstHalf = new List<(double X, double Y)>();
        RdpRecurse(rotated.AsSpan(0, i1 + 1), epsilon, firstHalf);

        var secondSlice = new (double X, double Y)[n - i1 + 1];
        for (int i = 0; i < n - i1; i++) secondSlice[i] = rotated[i1 + i];
        secondSlice[^1] = rotated[0];

        var secondHalf = new List<(double X, double Y)>();
        RdpRecurse(secondSlice, epsilon, secondHalf);

        var verts = new List<(double X, double Y)>(firstHalf.Count + secondHalf.Count);
        verts.AddRange(firstHalf);
        for (int i = 1; i < secondHalf.Count - 1; i++)
        {
            verts.Add(secondHalf[i]);
        }

        // Iterative merge loop while verts.Count > 3
        bool changed = true;
        while (changed && verts.Count > 3)
        {
            changed = false;
            double perimeter = ComputeClosedPerimeter(verts);
            if (perimeter < 1e-3) break;

            // 1. Remove vertex with interior angle > 150 deg (nearly collinear)
            for (int i = 0; i < verts.Count; i++)
            {
                var prev = verts[(i - 1 + verts.Count) % verts.Count];
                var cur = verts[i];
                var next = verts[(i + 1) % verts.Count];
                double angleDeg = InteriorAngleDegrees(prev, cur, next);
                if (angleDeg > 150.0)
                {
                    verts.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
            if (changed) continue;

            // 2. Merge short edge < 0.15 * perimeter
            for (int i = 0; i < verts.Count; i++)
            {
                int iNext = (i + 1) % verts.Count;
                double edgeLen = Distance(verts[i], verts[iNext]);
                if (edgeLen < 0.15 * perimeter)
                {
                    int iPrev = (i - 1 + verts.Count) % verts.Count;
                    int iNext2 = (i + 2) % verts.Count;

                    var a0 = verts[iPrev];
                    var a1 = verts[i];
                    var b0 = verts[iNext];
                    var b1 = verts[iNext2];

                    double midX = 0.5 * (a1.X + b0.X);
                    double midY = 0.5 * (a1.Y + b0.Y);

                    if (TryIntersectLines(a0, a1, b0, b1, out var inter, out double lineAngleDeg) &&
                        lineAngleDeg is >= 35.0 and <= 145.0 &&
                        Distance(inter, (midX, midY)) <= 0.25 * perimeter)
                    {
                        verts[i] = inter;
                        verts.RemoveAt(iNext);
                    }
                    else
                    {
                        double angA = InteriorAngleDegrees(a0, a1, b0);
                        double angB = InteriorAngleDegrees(a1, b0, b1);
                        verts.RemoveAt(angA >= angB ? i : iNext);
                    }

                    changed = true;
                    break;
                }
            }
        }

        return verts;
    }

    private static bool TryIntersectLines(
        (double X, double Y) a0, (double X, double Y) a1,
        (double X, double Y) b0, (double X, double Y) b1,
        out (double X, double Y) intersection,
        out double angleDeg)
    {
        double dax = a1.X - a0.X, day = a1.Y - a0.Y;
        double dbx = b1.X - b0.X, dby = b1.Y - b0.Y;
        double la = Math.Sqrt(dax * dax + day * day);
        double lb = Math.Sqrt(dbx * dbx + dby * dby);
        double denom = dax * dby - day * dbx;
        if (la < 1e-6 || lb < 1e-6 || Math.Abs(denom) < 1e-6)
        {
            intersection = default;
            angleDeg = 0;
            return false;
        }

        double cos = Math.Clamp((dax * dbx + day * dby) / (la * lb), -1.0, 1.0);
        angleDeg = Math.Acos(Math.Abs(cos)) * 180.0 / Math.PI;

        double t = ((b0.X - a0.X) * dby - (b0.Y - a0.Y) * dbx) / denom;
        intersection = (a0.X + t * dax, a0.Y + t * day);
        return true;
    }

    private static double InteriorAngleDegrees(
        (double X, double Y) prev,
        (double X, double Y) cur,
        (double X, double Y) next)
    {
        double ax = prev.X - cur.X, ay = prev.Y - cur.Y;
        double bx = next.X - cur.X, by = next.Y - cur.Y;
        double la = Math.Sqrt(ax * ax + ay * ay);
        double lb = Math.Sqrt(bx * bx + by * by);
        if (la < 1e-6 || lb < 1e-6) return 180.0;
        double cos = Math.Clamp((ax * bx + ay * by) / (la * lb), -1.0, 1.0);
        return Math.Acos(cos) * 180.0 / Math.PI;
    }

    private static double ComputeClosedPerimeter(IReadOnlyList<(double X, double Y)> verts)
    {
        double p = 0;
        for (int i = 0; i < verts.Count; i++)
        {
            p += Distance(verts[i], verts[(i + 1) % verts.Count]);
        }
        return p;
    }

    private static bool IsValidTriangle(IReadOnlyList<(double X, double Y)> tri)
    {
        if (tri.Count != 3) return false;
        for (int i = 0; i < 3; i++)
        {
            double ang = InteriorAngleDegrees(tri[(i + 2) % 3], tri[i], tri[(i + 1) % 3]);
            if (ang < 18.0 || ang > 150.0) return false;
        }
        return true;
    }

    private static bool IsApproximatelyRectangle(IReadOnlyList<(double X, double Y)> corners)
    {
        if (corners.Count != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            double ang = InteriorAngleDegrees(corners[(i + 3) % 4], corners[i], corners[(i + 1) % 4]);
            if (ang < 64.0 || ang > 116.0) return false;
        }
        return true;
    }

    private static List<(double X, double Y)> FitExactRectangle(
        IReadOnlyList<(double X, double Y)> quad,
        ReadOnlySpan<(double X, double Y)> resampled,
        double minX, double minY, double maxX, double maxY)
    {
        // Find longest edge direction
        double bestLen = -1;
        double bestAngle = 0;
        for (int i = 0; i < quad.Count; i++)
        {
            var a = quad[i];
            var b = quad[(i + 1) % quad.Count];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len > bestLen)
            {
                bestLen = len;
                bestAngle = Math.Atan2(dy, dx);
            }
        }

        double degMod90 = Math.Abs(bestAngle * 180.0 / Math.PI) % 90.0;
        if (degMod90 <= 14.0 || degMod90 >= 76.0)
        {
            return new List<(double X, double Y)>
            {
                (minX, minY),
                (maxX, minY),
                (maxX, maxY),
                (minX, maxY)
            };
        }

        // Exact 90-degree oriented rectangle aligned with longest edge
        double ux = Math.Cos(bestAngle);
        double uy = Math.Sin(bestAngle);
        double vx = -uy;
        double vy = ux;

        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        for (int i = 0; i < resampled.Length; i++)
        {
            double u = resampled[i].X * ux + resampled[i].Y * uy;
            double v = resampled[i].X * vx + resampled[i].Y * vy;
            if (u < uMin) uMin = u;
            if (u > uMax) uMax = u;
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;
        }

        return new List<(double X, double Y)>
        {
            (uMin * ux + vMin * vx, uMin * uy + vMin * vy),
            (uMax * ux + vMin * vx, uMax * uy + vMin * vy),
            (uMax * ux + vMax * vx, uMax * uy + vMax * vy),
            (uMin * ux + vMax * vx, uMin * uy + vMax * vy)
        };
    }

    private static double ComputePolygonNormalizedRms(
        ReadOnlySpan<(double X, double Y)> points,
        IReadOnlyList<(double X, double Y)> corners,
        double scale)
    {
        double sumSq = 0;
        int m = corners.Count;
        for (int i = 0; i < points.Length; i++)
        {
            double best = double.PositiveInfinity;
            for (int e = 0; e < m; e++)
            {
                double d = PointToSegmentDistance(points[i], corners[e], corners[(e + 1) % m]);
                if (d < best) best = d;
            }
            double err = best / Math.Max(1.0, scale);
            sumSq += err * err;
        }
        return Math.Sqrt(sumSq / points.Length);
    }

    private static void RdpRecurse(
        ReadOnlySpan<(double X, double Y)> pts,
        double epsilon,
        List<(double X, double Y)> output)
    {
        if (pts.Length <= 2)
        {
            if (output.Count == 0) output.Add(pts[0]);
            if (pts.Length == 2) output.Add(pts[1]);
            return;
        }

        double maxD = -1;
        int idx = 0;
        for (int i = 1; i < pts.Length - 1; i++)
        {
            double d = PointToSegmentDistance(pts[i], pts[0], pts[^1]);
            if (d > maxD)
            {
                maxD = d;
                idx = i;
            }
        }

        if (maxD > epsilon)
        {
            RdpRecurse(pts.Slice(0, idx + 1), epsilon, output);
            var right = new List<(double X, double Y)>();
            RdpRecurse(pts.Slice(idx), epsilon, right);
            for (int i = 1; i < right.Count; i++) output.Add(right[i]);
        }
        else
        {
            if (output.Count == 0) output.Add(pts[0]);
            output.Add(pts[^1]);
        }
    }

    private static (double X, double Y)[] CloseAndInterpolatePolygon(
        IReadOnlyList<(double X, double Y)> corners,
        int samplesPerEdge)
    {
        var closed = new (double X, double Y)[corners.Count + 1];
        for (int i = 0; i < corners.Count; i++) closed[i] = corners[i];
        closed[^1] = corners[0];
        return SamplePolyline(closed, samplesPerEdge);
    }

    private static (double X, double Y)[] SamplePolyline(
        IReadOnlyList<(double X, double Y)> vertices,
        int samplesPerSegment)
    {
        int segs = vertices.Count - 1;
        var outPts = new (double X, double Y)[segs * samplesPerSegment + 1];
        int k = 0;
        for (int s = 0; s < segs; s++)
        {
            var a = vertices[s];
            var b = vertices[s + 1];
            for (int i = 0; i < samplesPerSegment; i++)
            {
                double t = i / (double)samplesPerSegment;
                outPts[k++] = (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            }
        }
        outPts[k] = vertices[^1];
        return outPts;
    }

    private static (double X, double Y)[] SampleOrientedEllipse(
        double cx, double cy,
        double ux, double uy,
        double rx, double ry,
        int segments)
    {
        double vx = -uy;
        double vy = ux;
        var pts = new (double X, double Y)[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            double a = (Math.Tau * i) / segments;
            double lu = Math.Cos(a) * rx;
            double lv = Math.Sin(a) * ry;
            pts[i] = (cx + lu * ux + lv * vx, cy + lu * uy + lv * vy);
        }
        return pts;
    }

    private static (double X, double Y) SnapAxisIfNear(double x0, double y0, double x1, double y1, double angleThresholdDeg)
    {
        double dx = x1 - x0;
        double dy = y1 - y0;
        double rad = Math.Atan2(Math.Abs(dy), Math.Abs(dx));
        double deg = rad * 180.0 / Math.PI;
        if (deg <= angleThresholdDeg) return (x1, y0);
        if (90.0 - deg <= angleThresholdDeg) return (x0, y1);
        return (x1, y1);
    }

    private static double ComputePathLength(ReadOnlySpan<(double X, double Y)> pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Length; i++) len += Distance(pts[i - 1], pts[i]);
        return len;
    }

    private static void ComputeBounds(
        ReadOnlySpan<(double X, double Y)> pts,
        out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = minY = double.PositiveInfinity;
        maxX = maxY = double.NegativeInfinity;
        for (int i = 0; i < pts.Length; i++)
        {
            if (pts[i].X < minX) minX = pts[i].X;
            if (pts[i].Y < minY) minY = pts[i].Y;
            if (pts[i].X > maxX) maxX = pts[i].X;
            if (pts[i].Y > maxY) maxY = pts[i].Y;
        }
    }

    private static double MaxDistanceToSegment(
        ReadOnlySpan<(double X, double Y)> pts,
        (double X, double Y) a,
        (double X, double Y) b)
    {
        double max = 0;
        for (int i = 0; i < pts.Length; i++)
        {
            double d = PointToSegmentDistance(pts[i], a, b);
            if (d > max) max = d;
        }
        return max;
    }

    private static double PointToSegmentDistance((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        double abx = b.X - a.X;
        double aby = b.Y - a.Y;
        double lenSq = abx * abx + aby * aby;
        if (lenSq < 1e-9) return Distance(p, a);
        double t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
        double px = a.X + abx * t;
        double py = a.Y + aby * t;
        return Math.Sqrt((p.X - px) * (p.X - px) + (p.Y - py) * (p.Y - py));
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
