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
/// Pure-C# geometric shape recognizer & snapper for Hold-to-Snap and the dedicated Shapes tool.
/// Classifies raw freehand stroke points into Line, Arc, Circle, Ellipse, Triangle, Rectangle, or Polygon
/// and emits crisp geometric vertices suitable for stroke tessellation and optional interior fill.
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

        // 2. Determine if closed shape
        double closeDistThreshold = Math.Max(28.0, Math.Max(0.26 * Math.Max(bw, bh), 0.16 * pathLen));
        bool isClosed = chord <= closeDistThreshold && points.Length >= 6 && bw >= 8.0 && bh >= 8.0;

        if (!isClosed)
        {
            // 3. Open Arc check (3-point circumcircle through start, mid, end)
            if (points.Length >= 6 && TryFitArc(points, pathLen, out var arcShape) && arcShape.Confidence >= minConfidence)
            {
                shape = arcShape;
                return true;
            }
            return false;
        }

        // 4. Closed shape classification: compare Ellipse/Circle fit vs Polygon (Triangle / Rectangle / Polygon)
        double cx = (minX + maxX) * 0.5;
        double cy = (minY + maxY) * 0.5;
        double rx = Math.Max(1.0, bw * 0.5);
        double ry = Math.Max(1.0, bh * 0.5);

        double ellipseRms = ComputeEllipseNormalizedRms(points, cx, cy, rx, ry);
        double ellipseConf = Math.Clamp(1.0 - ellipseRms * 3.8, 0.0, 1.0);

        // Simplify closed polyline via RDP
        double rdpEps = Math.Max(6.0, 0.065 * Math.Max(bw, bh));
        var poly = SimplifyClosedPolygon(points, rdpEps);
        double polyRms = poly.Count >= 3 ? ComputePolygonNormalizedRms(points, poly, Math.Max(bw, bh)) : 1.0;
        double polyConf = poly.Count >= 3 ? Math.Clamp(1.0 - polyRms * 5.5, 0.0, 1.0) : 0.0;

        // Check Rectangle explicitly (4 corners with near-90 deg angles)
        bool isRect = false;
        if (poly.Count == 4 && IsApproximatelyRectangle(poly))
        {
            isRect = true;
        }

        // Decide between Polygon (Triangle / Rectangle / N-gon) vs Circle / Ellipse
        if (poly.Count == 3 && polyConf >= minConfidence && (polyRms <= ellipseRms * 1.35 || ellipseRms > 0.10))
        {
            var closed = CloseAndInterpolatePolygon(poly, samplesPerEdge: 16);
            shape = new RecognizedShape(ShapeKind.Triangle, IsClosed: true, polyConf, closed);
            return true;
        }

        if (isRect && polyConf >= minConfidence && (polyRms <= ellipseRms * 1.25 || ellipseRms > 0.09))
        {
            var rectCorners = SnapToAxisAlignedRectIfNear(poly, minX, minY, maxX, maxY);
            var closed = CloseAndInterpolatePolygon(rectCorners, samplesPerEdge: 16);
            shape = new RecognizedShape(ShapeKind.Rectangle, IsClosed: true, polyConf, closed);
            return true;
        }

        if (ellipseRms < 0.16 && ellipseConf >= minConfidence && (poly.Count >= 5 || ellipseRms < polyRms))
        {
            double aspectDiff = Math.Abs(rx - ry) / Math.Max(rx, ry);
            if (aspectDiff < 0.18)
            {
                double r = (rx + ry) * 0.5;
                var verts = SampleEllipse(cx, cy, r, r, segments: 48);
                shape = new RecognizedShape(ShapeKind.Circle, IsClosed: true, ellipseConf, verts);
                return true;
            }
            else
            {
                var verts = SampleEllipse(cx, cy, rx, ry, segments: 48);
                shape = new RecognizedShape(ShapeKind.Ellipse, IsClosed: true, ellipseConf, verts);
                return true;
            }
        }

        if (poly.Count is >= 3 and <= 8 && polyConf >= minConfidence)
        {
            var kind = poly.Count switch
            {
                3 => ShapeKind.Triangle,
                4 => isRect ? ShapeKind.Rectangle : ShapeKind.Polygon,
                _ => ShapeKind.Polygon
            };
            var corners = kind == ShapeKind.Rectangle
                ? SnapToAxisAlignedRectIfNear(poly, minX, minY, maxX, maxY)
                : poly;
            var closed = CloseAndInterpolatePolygon(corners, samplesPerEdge: 14);
            shape = new RecognizedShape(kind, IsClosed: true, polyConf, closed);
            return true;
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

    private static bool TryFitArc(
        ReadOnlySpan<(double X, double Y)> points,
        double pathLen,
        out RecognizedShape shape)
    {
        shape = new RecognizedShape(ShapeKind.None, false, 0, Array.Empty<(double, double)>());
        var a = points[0];
        var b = points[points.Length / 2];
        var c = points[^1];

        if (!TryCircumcircle(a, b, c, out double cx, out double cy, out double r))
            return false;
        if (r < 12.0 || r > 5000.0) return false;

        double sumSq = 0;
        for (int i = 0; i < points.Length; i++)
        {
            double d = Math.Sqrt((points[i].X - cx) * (points[i].X - cx) + (points[i].Y - cy) * (points[i].Y - cy));
            double err = (d - r) / r;
            sumSq += err * err;
        }
        double rms = Math.Sqrt(sumSq / points.Length);
        if (rms > 0.12) return false;

        double angA = Math.Atan2(a.Y - cy, a.X - cx);
        double angB = Math.Atan2(b.Y - cy, b.X - cx);
        double angC = Math.Atan2(c.Y - cy, c.X - cx);

        double ccwAC = NormalizePositiveAngle(angC - angA);
        double ccwAB = NormalizePositiveAngle(angB - angA);
        double sweep = ccwAB < ccwAC ? ccwAC : -(Math.Tau - ccwAC);

        double absSweepDeg = Math.Abs(sweep) * 180.0 / Math.PI;
        if (absSweepDeg < 25.0 || absSweepDeg > 325.0) return false;

        double expectedArcLen = r * Math.Abs(sweep);
        if (Math.Abs(expectedArcLen - pathLen) / Math.Max(1.0, expectedArcLen) > 0.25) return false;

        const int segs = 36;
        var verts = new (double X, double Y)[segs + 1];
        for (int i = 0; i <= segs; i++)
        {
            double t = i / (double)segs;
            double ang = angA + sweep * t;
            verts[i] = (cx + Math.Cos(ang) * r, cy + Math.Sin(ang) * r);
        }

        double conf = Math.Clamp(1.0 - rms * 4.5, 0.0, 1.0);
        shape = new RecognizedShape(ShapeKind.Arc, IsClosed: false, conf, verts);
        return true;
    }

    private static bool TryCircumcircle(
        (double X, double Y) a,
        (double X, double Y) b,
        (double X, double Y) c,
        out double cx,
        out double cy,
        out double r)
    {
        double d = 2.0 * (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y));
        if (Math.Abs(d) < 1e-6)
        {
            cx = cy = r = 0;
            return false;
        }
        double a2 = a.X * a.X + a.Y * a.Y;
        double b2 = b.X * b.X + b.Y * b.Y;
        double c2 = c.X * c.X + c.Y * c.Y;
        cx = (a2 * (b.Y - c.Y) + b2 * (c.Y - a.Y) + c2 * (a.Y - b.Y)) / d;
        cy = (a2 * (c.X - b.X) + b2 * (a.X - c.X) + c2 * (b.X - a.X)) / d;
        r = Math.Sqrt((a.X - cx) * (a.X - cx) + (a.Y - cy) * (a.Y - cy));
        return true;
    }

    private static double NormalizePositiveAngle(double rad)
    {
        double v = rad % Math.Tau;
        return v < 0 ? v + Math.Tau : v;
    }

    private static double ComputeEllipseNormalizedRms(
        ReadOnlySpan<(double X, double Y)> points,
        double cx,
        double cy,
        double rx,
        double ry)
    {
        double sumSq = 0;
        for (int i = 0; i < points.Length; i++)
        {
            double nx = (points[i].X - cx) / rx;
            double ny = (points[i].Y - cy) / ry;
            double radial = Math.Sqrt(nx * nx + ny * ny);
            double err = radial - 1.0;
            sumSq += err * err;
        }
        return Math.Sqrt(sumSq / points.Length);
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

    private static List<(double X, double Y)> SimplifyClosedPolygon(
        ReadOnlySpan<(double X, double Y)> points,
        double epsilon)
    {
        // Find the point farthest from points[0] to split closed loop cleanly into two halves
        int n = points.Length;
        int farIdx = 0;
        double maxDist = -1;
        for (int i = 1; i < n; i++)
        {
            double d = Distance(points[0], points[i]);
            if (d > maxDist)
            {
                maxDist = d;
                farIdx = i;
            }
        }

        var firstHalf = new List<(double X, double Y)>();
        RdpRecurse(points.Slice(0, farIdx + 1), epsilon, firstHalf);

        var secondSlice = new (double X, double Y)[n - farIdx + 1];
        for (int i = 0; i < n - farIdx; i++) secondSlice[i] = points[farIdx + i];
        secondSlice[^1] = points[0];

        var secondHalf = new List<(double X, double Y)>();
        RdpRecurse(secondSlice, epsilon, secondHalf);

        var merged = new List<(double X, double Y)>(firstHalf.Count + secondHalf.Count);
        merged.AddRange(firstHalf);
        for (int i = 1; i < secondHalf.Count - 1; i++)
        {
            merged.Add(secondHalf[i]);
        }

        // Remove near-duplicate or nearly-collinear vertices
        double minEdge = epsilon * 1.4;
        bool changed = true;
        while (changed && merged.Count > 3)
        {
            changed = false;
            for (int i = 0; i < merged.Count; i++)
            {
                var prev = merged[(i - 1 + merged.Count) % merged.Count];
                var cur = merged[i];
                var next = merged[(i + 1) % merged.Count];
                if (Distance(cur, next) < minEdge || PointToSegmentDistance(cur, prev, next) < epsilon * 0.65)
                {
                    merged.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }

        return merged;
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

    private static bool IsApproximatelyRectangle(IReadOnlyList<(double X, double Y)> corners)
    {
        if (corners.Count != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            var prev = corners[(i + 3) % 4];
            var cur = corners[i];
            var next = corners[(i + 1) % 4];
            double ax = prev.X - cur.X, ay = prev.Y - cur.Y;
            double bx = next.X - cur.X, by = next.Y - cur.Y;
            double la = Math.Sqrt(ax * ax + ay * ay);
            double lb = Math.Sqrt(bx * bx + by * by);
            if (la < 1e-3 || lb < 1e-3) return false;
            double cos = Math.Abs((ax * bx + ay * by) / (la * lb));
            if (cos > 0.36) return false; // > ~21 degrees off 90 deg
        }
        return true;
    }

    private static List<(double X, double Y)> SnapToAxisAlignedRectIfNear(
        IReadOnlyList<(double X, double Y)> quad,
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        double dx = quad[1].X - quad[0].X;
        double dy = quad[1].Y - quad[0].Y;
        double angleDeg = Math.Abs(Math.Atan2(dy, dx) * 180.0 / Math.PI) % 90.0;
        if (angleDeg < 14.0 || angleDeg > 76.0)
        {
            return new List<(double X, double Y)>
            {
                (minX, minY),
                (maxX, minY),
                (maxX, maxY),
                (minX, maxY)
            };
        }
        return new List<(double X, double Y)>(quad);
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

    private static (double X, double Y)[] SampleEllipse(double cx, double cy, double rx, double ry, int segments)
    {
        var pts = new (double X, double Y)[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            double a = (Math.Tau * i) / segments;
            pts[i] = (cx + Math.Cos(a) * rx, cy + Math.Sin(a) * ry);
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
