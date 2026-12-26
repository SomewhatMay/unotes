using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

[Flags]
public enum LassoFilter : byte
{
    None = 0,
    Handwriting = 1 << 0,
    Images = 1 << 1,
    TextBoxes = 1 << 2,
    Tape = 1 << 3,
    All = Handwriting | Images | TextBoxes | Tape
}

public sealed class LassoSelection
{
    public List<Stroke> Strokes { get; } = new();
    public List<CanvasObject> Objects { get; } = new();
    public RectD Bounds { get; set; } = RectD.Empty;
    public bool IsEmpty => Strokes.Count == 0 && Objects.Count == 0;

    public void RecomputeBounds()
    {
        var r = RectD.Empty;
        for (int i = 0; i < Strokes.Count; i++) r = r.Union(Strokes[i].Bounds);
        for (int i = 0; i < Objects.Count; i++) r = r.Union(Objects[i].GetBounds());
        Bounds = r;
    }
}

/// <summary>
/// Freehand polygon Lasso selection engine with selective filters (Handwriting, Images, TextBoxes, Tape),
/// affine transforms (translate, scale, rotate around pivot), recoloring, and clipboard cloning.
/// </summary>
public static class LassoEngine
{
    public static bool PointInPolygon(double x, double y, ReadOnlySpan<(double X, double Y)> polygon)
    {
        int n = polygon.Length;
        if (n < 3) return false;

        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = polygon[i].X, yi = polygon[i].Y;
            double xj = polygon[j].X, yj = polygon[j].Y;

            bool intersect = ((yi > y) != (yj > y)) &&
                             (x < (xj - xi) * (y - yi) / ((yj - yi) == 0 ? 1e-12 : (yj - yi)) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }

    public static LassoSelection Select(
        ReadOnlySpan<(double X, double Y)> polygon,
        IEnumerable<Stroke> strokes,
        IEnumerable<CanvasObject> objects,
        LassoFilter filter = LassoFilter.All)
    {
        var selection = new LassoSelection();
        if (polygon.Length < 3 || filter == LassoFilter.None)
            return selection;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < polygon.Length; i++)
        {
            if (polygon[i].X < minX) minX = polygon[i].X;
            if (polygon[i].Y < minY) minY = polygon[i].Y;
            if (polygon[i].X > maxX) maxX = polygon[i].X;
            if (polygon[i].Y > maxY) maxY = polygon[i].Y;
        }
        var polyBounds = RectD.FromMinMax(minX, minY, maxX, maxY);

        if ((filter & LassoFilter.Handwriting) != 0)
        {
            foreach (var s in strokes)
            {
                if (s.IsDeleted || s.Points.Length == 0 || !s.Bounds.Intersects(polyBounds))
                    continue;

                int insideCount = 0;
                int step = Math.Max(1, s.Points.Length / 24);
                int sampled = 0;
                for (int i = 0; i < s.Points.Length; i += step)
                {
                    sampled++;
                    var (wx, wy) = s.GetWorldXY(i);
                    if (PointInPolygon(wx, wy, polygon)) insideCount++;
                }

                if (insideCount > 0 && insideCount * 2 >= sampled)
                {
                    selection.Strokes.Add(s);
                }
            }
        }

        foreach (var obj in objects)
        {
            if (obj.IsDeleted) continue;
            bool kindAllowed = obj.Kind switch
            {
                CanvasObjectKind.Image => (filter & LassoFilter.Images) != 0,
                CanvasObjectKind.TextBox => (filter & LassoFilter.TextBoxes) != 0,
                CanvasObjectKind.Tape => (filter & LassoFilter.Tape) != 0,
                _ => false
            };
            if (!kindAllowed) continue;

            var b = obj.GetBounds();
            if (!b.Intersects(polyBounds)) continue;

            double cx = (b.MinX + b.MaxX) * 0.5;
            double cy = (b.MinY + b.MaxY) * 0.5;
            bool centerIn = PointInPolygon(cx, cy, polygon);
            int cornersIn = 0;
            if (PointInPolygon(b.MinX, b.MinY, polygon)) cornersIn++;
            if (PointInPolygon(b.MaxX, b.MinY, polygon)) cornersIn++;
            if (PointInPolygon(b.MaxX, b.MaxY, polygon)) cornersIn++;
            if (PointInPolygon(b.MinX, b.MaxY, polygon)) cornersIn++;

            if (centerIn || cornersIn >= 2)
            {
                selection.Objects.Add(obj);
            }
        }

        selection.RecomputeBounds();
        return selection;
    }

    public static (List<Stroke> Strokes, List<CanvasObject> Objects) TransformSelection(
        LassoSelection selection,
        double translateX,
        double translateY,
        double scaleX,
        double scaleY,
        double rotationDegrees,
        double pivotX,
        double pivotY)
    {
        double rad = rotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        float avgScale = (float)Math.Clamp((Math.Abs(scaleX) + Math.Abs(scaleY)) * 0.5, 0.15, 10.0);

        var outStrokes = new List<Stroke>(selection.Strokes.Count);
        foreach (var s in selection.Strokes)
        {
            var worldPts = new (double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)[s.Points.Length];
            for (int i = 0; i < s.Points.Length; i++)
            {
                var (wx, wy) = s.GetWorldXY(i);
                var (nx, ny) = TransformPoint(wx, wy, pivotX, pivotY, scaleX, scaleY, cos, sin, translateX, translateY);
                ref readonly var p = ref s.Points[i];
                worldPts[i] = (nx, ny, p.Pressure, p.TiltX, p.TiltY, p.TimestampUs);
            }

            float newWidth = Math.Clamp(s.BaseWidth * avgScale, 0.6f, 64.0f);
            var transformed = Stroke.CreateFromWorldPoints(
                s.PageIndex, s.Tool, s.ColorArgb, newWidth, s.TipSharpness, worldPts, s.ZOrder, s.Id, s.FillColorArgb, s.IsGeometricShape);
            transformed.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outStrokes.Add(transformed);
        }

        var outObjects = new List<CanvasObject>(selection.Objects.Count);
        foreach (var o in selection.Objects)
        {
            var copy = o.Clone();
            double cx = (o.WorldRect.MinX + o.WorldRect.MaxX) * 0.5;
            double cy = (o.WorldRect.MinY + o.WorldRect.MaxY) * 0.5;
            var (ncx, ncy) = TransformPoint(cx, cy, pivotX, pivotY, scaleX, scaleY, cos, sin, translateX, translateY);
            double nw = Math.Max(16.0, o.WorldRect.Width * Math.Abs(scaleX));
            double nh = Math.Max(12.0, o.WorldRect.Height * Math.Abs(scaleY));
            copy.WorldRect = RectD.FromMinMax(ncx - nw * 0.5, ncy - nh * 0.5, ncx + nw * 0.5, ncy + nh * 0.5);
            copy.RotationDegrees = (o.RotationDegrees + rotationDegrees) % 360.0;
            if (copy.Kind == CanvasObjectKind.TextBox)
            {
                copy.FontSize = Math.Clamp(o.FontSize * avgScale, 8.0f, 96.0f);
            }
            copy.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outObjects.Add(copy);
        }

        return (outStrokes, outObjects);
    }

    public static (List<Stroke> Strokes, List<CanvasObject> Objects) RecolorSelection(
        LassoSelection selection,
        uint newColorArgb)
    {
        var outStrokes = new List<Stroke>(selection.Strokes.Count);
        foreach (var s in selection.Strokes)
        {
            uint col = s.Tool == StrokeTool.Highlighter
                ? (0x66000000u | (newColorArgb & 0x00FFFFFFu))
                : (0xFF000000u | (newColorArgb & 0x00FFFFFFu));
            uint fill = s.FillColorArgb != 0
                ? ((s.FillColorArgb & 0xFF000000u) | (newColorArgb & 0x00FFFFFFu))
                : 0u;
            var copy = s.Clone(isDeleted: false, colorArgb: col, fillColorArgb: fill);
            copy.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outStrokes.Add(copy);
        }

        var outObjects = new List<CanvasObject>(selection.Objects.Count);
        foreach (var o in selection.Objects)
        {
            var copy = o.Clone();
            if (copy.Kind == CanvasObjectKind.TextBox)
            {
                copy.TextColorArgb = 0xFF000000u | (newColorArgb & 0x00FFFFFFu);
            }
            else if (copy.Kind == CanvasObjectKind.Tape)
            {
                copy.FillColorArgb = 0xFF000000u | (newColorArgb & 0x00FFFFFFu);
            }
            copy.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outObjects.Add(copy);
        }

        return (outStrokes, outObjects);
    }

    public static (List<Stroke> Strokes, List<CanvasObject> Objects) CloneSelection(
        LassoSelection selection,
        double offsetX = 24.0,
        double offsetY = 24.0,
        int? targetPageIndex = null,
        Guid? targetPageId = null)
    {
        var outStrokes = new List<Stroke>(selection.Strokes.Count);
        foreach (var s in selection.Strokes)
        {
            var copy = new Stroke(
                Guid.NewGuid(),
                targetPageIndex ?? s.PageIndex,
                s.Tool,
                s.ColorArgb,
                s.BaseWidth,
                s.TipSharpness,
                s.OriginX + offsetX,
                s.OriginY + offsetY,
                (StrokePoint[])s.Points.Clone(),
                s.ZOrder,
                isDeleted: false,
                fillColorArgb: s.FillColorArgb,
                isGeometricShape: s.IsGeometricShape);
            outStrokes.Add(copy);
        }

        var outObjects = new List<CanvasObject>(selection.Objects.Count);
        foreach (var o in selection.Objects)
        {
            var copy = o.Clone(isDeleted: false, newId: Guid.NewGuid());
            copy.PageIndex = targetPageIndex ?? o.PageIndex;
            if (targetPageId.HasValue) copy.PageId = targetPageId;
            copy.WorldRect = RectD.FromMinMax(
                o.WorldRect.MinX + offsetX,
                o.WorldRect.MinY + offsetY,
                o.WorldRect.MaxX + offsetX,
                o.WorldRect.MaxY + offsetY);
            copy.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            outObjects.Add(copy);
        }

        return (outStrokes, outObjects);
    }

    private static (double X, double Y) TransformPoint(
        double x, double y,
        double pivotX, double pivotY,
        double scaleX, double scaleY,
        double cos, double sin,
        double translateX, double translateY)
    {
        double lx = (x - pivotX) * scaleX;
        double ly = (y - pivotY) * scaleY;
        double rx = lx * cos - ly * sin;
        double ry = lx * sin + ly * cos;
        return (pivotX + rx + translateX, pivotY + ry + translateY);
    }
}
