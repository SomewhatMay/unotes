namespace UNotes.Core.Geometry;

/// <summary>
/// Straight-line snap utility for the Highlighter tool (GoodNotes "Draw in Straight Line").
/// Snaps a sequence of raw world points to a clean straight line between the start and end point,
/// with optional axis-lock when within a small angle threshold of horizontal or vertical.
/// </summary>
public static class HighlighterSnap
{
    public const double DefaultAxisLockDegrees = 5.0;
    public const double DefaultSegmentSpacingDip = 8.0;

    public static List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)> SnapToStraightLine(
        ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)> rawPoints,
        bool snapToAxis = true,
        double axisLockDegrees = DefaultAxisLockDegrees,
        double segmentSpacingDip = DefaultSegmentSpacingDip)
    {
        var result = new List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)>();
        if (rawPoints.Length == 0) return result;
        if (rawPoints.Length == 1)
        {
            result.Add(rawPoints[0]);
            return result;
        }

        var start = rawPoints[0];
        var end = rawPoints[rawPoints.Length - 1];

        double endX = end.X;
        double endY = end.Y;
        double dx = endX - start.X;
        double dy = endY - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);

        if (snapToAxis && len > 4.0)
        {
            double angleRad = Math.Atan2(Math.Abs(dy), Math.Abs(dx));
            double lockRad = axisLockDegrees * Math.PI / 180.0;
            if (angleRad <= lockRad)
            {
                // Snap horizontally
                endY = start.Y;
            }
            else if (Math.Abs(angleRad - Math.PI * 0.5) <= lockRad)
            {
                // Snap vertically
                endX = start.X;
            }
        }

        dx = endX - start.X;
        dy = endY - start.Y;
        len = Math.Sqrt(dx * dx + dy * dy);

        int steps = Math.Clamp((int)Math.Ceiling(len / Math.Max(2.0, segmentSpacingDip)), 1, 256);
        result.Capacity = steps + 1;

        for (int i = 0; i <= steps; i++)
        {
            double t = i / (double)steps;
            double x = start.X + dx * t;
            double y = start.Y + dy * t;
            float p = start.Pressure + (end.Pressure - start.Pressure) * (float)t;
            float tx = start.TiltX + (end.TiltX - start.TiltX) * (float)t;
            float ty = start.TiltY + (end.TiltY - start.TiltY) * (float)t;
            long ts = start.TimestampUs + (long)((end.TimestampUs - start.TimestampUs) * t);
            result.Add((x, y, p, tx, ty, ts));
        }

        return result;
    }
}
