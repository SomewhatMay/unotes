namespace UNotes.Core.Geometry;

public enum DirectShapeKind : byte
{
    AutoSnap = 0,
    Line = 1,
    Rectangle = 2,
    Circle = 3,
    Triangle = 4
}

/// <summary>
/// Generates exact world-space geometry points for direct shape tools (Line, Rectangle, Circle, Triangle),
/// supporting Shift-key proportional constraints (square, circle, symmetrical triangle, 45° angle snap).
/// </summary>
public static class DirectShapeGeometry
{
    public static void BuildPoints(
        DirectShapeKind shape,
        double x0,
        double y0,
        double x1,
        double y1,
        bool isShiftPressed,
        long timestampUs,
        List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> destination)
    {
        destination.Clear();
        const float p = 0.55f;

        void AddSegment(double ax, double ay, double bx, double by, int steps, bool includeStart)
        {
            int start = includeStart ? 0 : 1;
            for (int i = start; i <= steps; i++)
            {
                double t = i / (double)steps;
                destination.Add((ax + (bx - ax) * t, ay + (by - ay) * t, p, 0f, 0f, timestampUs));
            }
        }

        double dx = x1 - x0;
        double dy = y1 - y0;

        switch (shape)
        {
            case DirectShapeKind.Line:
            {
                if (isShiftPressed)
                {
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len > 1e-6)
                    {
                        double angle = Math.Atan2(dy, dx);
                        const double step = Math.PI / 4.0; // 45-degree increments
                        double snappedAngle = Math.Round(angle / step) * step;
                        x1 = x0 + len * Math.Cos(snappedAngle);
                        y1 = y0 + len * Math.Sin(snappedAngle);
                    }
                }
                AddSegment(x0, y0, x1, y1, steps: 12, includeStart: true);
                break;
            }

            case DirectShapeKind.Rectangle:
            {
                if (isShiftPressed)
                {
                    double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    double sx = dx < 0 ? -1.0 : 1.0;
                    double sy = dy < 0 ? -1.0 : 1.0;
                    x1 = x0 + sx * side;
                    y1 = y0 + sy * side;
                }
                double minX = Math.Min(x0, x1);
                double maxX = Math.Max(x0, x1);
                double minY = Math.Min(y0, y1);
                double maxY = Math.Max(y0, y1);
                AddSegment(minX, minY, maxX, minY, steps: 8, includeStart: true);
                AddSegment(maxX, minY, maxX, maxY, steps: 8, includeStart: false);
                AddSegment(maxX, maxY, minX, maxY, steps: 8, includeStart: false);
                AddSegment(minX, maxY, minX, minY, steps: 8, includeStart: false);
                break;
            }

            case DirectShapeKind.Circle:
            {
                if (isShiftPressed)
                {
                    double diameter = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    double sx = dx < 0 ? -1.0 : 1.0;
                    double sy = dy < 0 ? -1.0 : 1.0;
                    x1 = x0 + sx * diameter;
                    y1 = y0 + sy * diameter;
                }
                double cx = (x0 + x1) * 0.5;
                double cy = (y0 + y1) * 0.5;
                double rx = Math.Max(1.0, Math.Abs(x1 - x0) * 0.5);
                double ry = Math.Max(1.0, Math.Abs(y1 - y0) * 0.5);
                const int segments = 48;
                for (int i = 0; i <= segments; i++)
                {
                    double theta = (2.0 * Math.PI * i) / segments;
                    destination.Add((cx + rx * Math.Cos(theta), cy + ry * Math.Sin(theta), p, 0f, 0f, timestampUs));
                }
                break;
            }

            case DirectShapeKind.Triangle:
            {
                if (isShiftPressed)
                {
                    double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    double sx = dx < 0 ? -1.0 : 1.0;
                    double sy = dy < 0 ? -1.0 : 1.0;
                    x1 = x0 + sx * side;
                    y1 = y0 + sy * side;
                }
                double minX = Math.Min(x0, x1);
                double maxX = Math.Max(x0, x1);
                double minY = Math.Min(y0, y1);
                double maxY = Math.Max(y0, y1);
                double midX = (minX + maxX) * 0.5;
                AddSegment(midX, minY, maxX, maxY, steps: 10, includeStart: true);
                AddSegment(maxX, maxY, minX, maxY, steps: 10, includeStart: false);
                AddSegment(minX, maxY, midX, minY, steps: 10, includeStart: false);
                break;
            }
        }
    }
}
