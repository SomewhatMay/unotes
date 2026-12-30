using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace UNotes.Core.Model;

public sealed class Stroke
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public int PageIndex { get; init; }
    public StrokeTool Tool { get; init; } = StrokeTool.FountainPen;
    public uint ColorArgb { get; init; } = 0xFF1A1A2E;
    public uint FillColorArgb { get; init; }
    public float BaseWidth { get; init; } = 2.5f;
    public float TipSharpness { get; init; } = 0.55f;

    /// <summary>
    /// Double-precision world origin for this stroke. Each <see cref="StrokePoint"/>'s (X, Y)
    /// is an offset from (OriginX, OriginY), avoiding float32 precision loss on infinite canvases.
    /// </summary>
    public double OriginX { get; init; }
    public double OriginY { get; init; }

    public StrokePoint[] Points { get; }
    public RectD Bounds { get; }
    public bool IsDeleted { get; set; }
    public bool IsGeometricShape { get; set; }
    public long ZOrder { get; init; }
    public long UpdatedAtUtcMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public Stroke(
        Guid id,
        int pageIndex,
        StrokeTool tool,
        uint colorArgb,
        float baseWidth,
        float tipSharpness,
        double originX,
        double originY,
        StrokePoint[] points,
        long zOrder = 0,
        bool isDeleted = false,
        uint fillColorArgb = 0,
        bool isGeometricShape = false)
    {
        Id = id;
        PageIndex = pageIndex;
        Tool = tool;
        ColorArgb = colorArgb;
        FillColorArgb = fillColorArgb;
        BaseWidth = baseWidth;
        TipSharpness = tipSharpness;
        OriginX = originX;
        OriginY = originY;
        Points = points;
        ZOrder = zOrder;
        IsDeleted = isDeleted;
        IsGeometricShape = isGeometricShape;
        Bounds = ComputeBounds(originX, originY, points, baseWidth);
    }

    public static Stroke CreateFromWorldPoints(
        int pageIndex,
        StrokeTool tool,
        uint colorArgb,
        float baseWidth,
        float tipSharpness,
        ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)> worldPoints,
        long zOrder = 0,
        Guid? id = null,
        uint fillColorArgb = 0,
        bool isGeometricShape = false)
    {
        if (worldPoints.Length == 0)
        {
            return new Stroke(id ?? Guid.NewGuid(), pageIndex, tool, colorArgb, baseWidth, tipSharpness, 0, 0, Array.Empty<StrokePoint>(), zOrder, false, fillColorArgb, isGeometricShape);
        }

        double ox = worldPoints[0].X;
        double oy = worldPoints[0].Y;
        var pts = new StrokePoint[worldPoints.Length];
        for (int i = 0; i < worldPoints.Length; i++)
        {
            var wp = worldPoints[i];
            pts[i] = new StrokePoint(
                (float)(wp.X - ox),
                (float)(wp.Y - oy),
                wp.Pressure,
                wp.TiltX,
                wp.TiltY,
                wp.TimestampUs);
        }

        return new Stroke(id ?? Guid.NewGuid(), pageIndex, tool, colorArgb, baseWidth, tipSharpness, ox, oy, pts, zOrder, false, fillColorArgb, isGeometricShape);
    }

    public (double X, double Y) GetWorldXY(int index)
    {
        ref readonly var p = ref Points[index];
        return (OriginX + p.X, OriginY + p.Y);
    }

    public Stroke Clone(bool? isDeleted = null, uint? colorArgb = null, uint? fillColorArgb = null, bool? isGeometricShape = null, int? pageIndex = null) => new(
        Id,
        pageIndex ?? PageIndex,
        Tool,
        colorArgb ?? ColorArgb,
        BaseWidth,
        TipSharpness,
        OriginX,
        OriginY,
        (StrokePoint[])Points.Clone(),
        ZOrder,
        isDeleted ?? IsDeleted,
        fillColorArgb ?? FillColorArgb,
        isGeometricShape ?? IsGeometricShape)
    {
        UpdatedAtUtcMs = UpdatedAtUtcMs
    };

    public static RectD ComputeBounds(double originX, double originY, ReadOnlySpan<StrokePoint> points, float baseWidth)
    {
        if (points.Length == 0) return RectD.Empty;
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        for (int i = 0; i < points.Length; i++)
        {
            double wx = originX + points[i].X;
            double wy = originY + points[i].Y;
            if (wx < minX) minX = wx;
            if (wy < minY) minY = wy;
            if (wx > maxX) maxX = wx;
            if (wy > maxY) maxY = wy;
        }

        double pad = Math.Max(baseWidth * 1.25, 2.0);
        return RectD.FromMinMax(minX - pad, minY - pad, maxX + pad, maxY + pad);
    }

    public static byte[] SerializePoints(ReadOnlySpan<StrokePoint> points)
    {
        var bytes = new byte[points.Length * StrokePoint.SerializedByteSize];
        for (int i = 0; i < points.Length; i++)
        {
            points[i].WriteTo(bytes.AsSpan(i * StrokePoint.SerializedByteSize, StrokePoint.SerializedByteSize));
        }
        return bytes;
    }

    public static StrokePoint[] DeserializePoints(ReadOnlySpan<byte> bytes)
    {
        int count = bytes.Length / StrokePoint.SerializedByteSize;
        if (count == 0) return Array.Empty<StrokePoint>();
        var pts = new StrokePoint[count];
        if (BitConverter.IsLittleEndian && Unsafe.SizeOf<StrokePoint>() == StrokePoint.SerializedByteSize)
        {
            MemoryMarshal.Cast<byte, StrokePoint>(bytes.Slice(0, count * StrokePoint.SerializedByteSize)).CopyTo(pts);
            return pts;
        }
        for (int i = 0; i < count; i++)
        {
            pts[i] = StrokePoint.ReadFrom(bytes.Slice(i * StrokePoint.SerializedByteSize, StrokePoint.SerializedByteSize));
        }
        return pts;
    }
}
