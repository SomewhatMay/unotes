using System.Buffers;
using System.Numerics;
using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

/// <summary>
/// Zero-allocation-friendly variable-width ribbon tessellator for Fountain Pen, Ball Pen,
/// Brush Pen, Pencil, and Highlighter.
/// Produces closed polygon outline vertices in camera-relative float32 coordinates.
/// </summary>
public static class StrokeTessellator
{
    public static float ComputeHalfWidth(StrokeTool tool, float baseWidth, float tipSharpness, float pressure)
        => ComputeHalfWidth(tool, baseWidth, tipSharpness, pressure, 0f, 0f);

    public static float ComputeHalfWidth(
        StrokeTool tool,
        float baseWidth,
        float tipSharpness,
        float pressure,
        float tiltX,
        float tiltY)
    {
        float p = Math.Clamp(pressure, 0.05f, 1.0f);
        float tiltMag = Math.Clamp(MathF.Sqrt(tiltX * tiltX + tiltY * tiltY), 0f, 1f);

        return tool switch
        {
            StrokeTool.FountainPen => baseWidth * 0.5f * (0.25f + 0.95f * MathF.Pow(p, 1.0f + tipSharpness * 0.6f)),
            StrokeTool.BallPen => baseWidth * 0.5f * (0.65f + 0.45f * p),
            StrokeTool.BrushPen => baseWidth * 0.5f * (0.14f + 1.48f * MathF.Pow(p, 0.85f) + 0.55f * tiltMag),
            StrokeTool.Pencil => baseWidth * 0.5f * (0.45f + 0.68f * p + 0.42f * tiltMag),
            StrokeTool.Highlighter => baseWidth * 0.5f,
            _ => baseWidth * 0.5f
        };
    }

    /// <summary>
    /// Computes an alpha multiplier for tools with pressure-dependent opacity (e.g., Pencil graphite shading).
    /// </summary>
    public static float ComputeAlphaMultiplier(Stroke stroke)
    {
        if (stroke.Tool != StrokeTool.Pencil || stroke.Points.Length == 0)
            return 1.0f;

        float sum = 0f;
        for (int i = 0; i < stroke.Points.Length; i++)
        {
            sum += Math.Clamp(stroke.Points[i].Pressure, 0.05f, 1.0f);
        }
        float avgP = sum / stroke.Points.Length;
        return Math.Clamp(0.28f + 0.68f * avgP, 0.25f, 0.96f);
    }

    /// <summary>
    /// Tessellates a stroke into a closed outline polygon (left edge forward, right edge backward)
    /// into caller-provided <paramref name="destination"/> span. Returns number of vertices written.
    /// Coordinates are emitted in camera-relative space: (Origin + Point - CameraOrigin) * Scale.
    /// </summary>
    public static int TessellateOutline(
        Stroke stroke,
        double cameraOriginX,
        double cameraOriginY,
        float scale,
        Span<Vector2> destination)
    {
        var pts = stroke.Points;
        if (pts.Length == 0) return 0;
        return TessellateOutlineSlice(
            pts,
            0,
            pts.Length - 1,
            stroke.OriginX,
            stroke.OriginY,
            cameraOriginX,
            cameraOriginY,
            scale,
            stroke.Tool,
            stroke.BaseWidth,
            stroke.TipSharpness,
            destination);
    }

    /// <summary>
    /// Tessellates a contiguous slice [startIdx .. endIdx] (inclusive) of stroke points into a
    /// closed outline polygon anchored relative to (cameraOriginX, cameraOriginY) at the given scale.
    /// Uses central-difference tangents from pts[i - 1] and pts[i + 1] (clamped to [0, pts.Length - 1])
    /// so adjacent chunks meet seamlessly with identical boundary normals and offset vertices.
    /// </summary>
    public static int TessellateOutlineSlice(
        ReadOnlySpan<StrokePoint> pts,
        int startIdx,
        int endIdx,
        double strokeOriginX,
        double strokeOriginY,
        double cameraOriginX,
        double cameraOriginY,
        float scale,
        StrokeTool tool,
        float baseWidth,
        float tipSharpness,
        Span<Vector2> destination)
    {
        int total = pts.Length;
        if (total == 0) return 0;

        startIdx = Math.Clamp(startIdx, 0, total - 1);
        endIdx = Math.Clamp(endIdx, startIdx, total - 1);
        int sliceLen = endIdx - startIdx + 1;

        double relOriginX = strokeOriginX - cameraOriginX;
        double relOriginY = strokeOriginY - cameraOriginY;

        if (sliceLen == 1)
        {
            const int segs = 8;
            if (destination.Length < segs) return 0;
            float cx = (float)((relOriginX + pts[startIdx].X) * scale);
            float cy = (float)((relOriginY + pts[startIdx].Y) * scale);
            float r = Math.Max(0.5f, ComputeHalfWidth(tool, baseWidth, tipSharpness, pts[startIdx].Pressure, pts[startIdx].TiltX, pts[startIdx].TiltY) * scale);
            for (int i = 0; i < segs; i++)
            {
                float a = (MathF.Tau * i) / segs;
                destination[i] = new Vector2(cx + MathF.Cos(a) * r, cy + MathF.Sin(a) * r);
            }
            return segs;
        }

        int required = sliceLen * 2;
        if (destination.Length < required) return 0;

        int ctxStart = Math.Max(0, startIdx - 1);
        int ctxEnd = Math.Min(total - 1, endIdx + 1);
        int ctxLen = ctxEnd - ctxStart + 1;

        Vector2[]? rentedCenters = ctxLen > 256 ? ArrayPool<Vector2>.Shared.Rent(ctxLen) : null;
        Span<Vector2> centers = rentedCenters != null ? rentedCenters.AsSpan(0, ctxLen) : stackalloc Vector2[ctxLen];

        try
        {
            for (int i = ctxStart; i <= ctxEnd; i++)
            {
                centers[i - ctxStart] = new Vector2(
                    (float)((relOriginX + pts[i].X) * scale),
                    (float)((relOriginY + pts[i].Y) * scale));
            }

            Vector2 lastNormal = new(0, 1);
            if (startIdx > 0)
            {
                Vector2 seedTangent = centers[startIdx - ctxStart] - centers[startIdx - 1 - ctxStart];
                float seedLenSq = seedTangent.LengthSquared();
                if (seedLenSq > 1e-6f)
                {
                    float inv = 1.0f / MathF.Sqrt(seedLenSq);
                    lastNormal = new Vector2(-seedTangent.Y * inv, seedTangent.X * inv);
                }
            }

            for (int i = startIdx; i <= endIdx; i++)
            {
                int prev = Math.Max(0, i - 1);
                int next = Math.Min(total - 1, i + 1);
                Vector2 tangent = centers[next - ctxStart] - centers[prev - ctxStart];

                float lenSq = tangent.LengthSquared();
                Vector2 normal;
                if (lenSq > 1e-6f)
                {
                    float invLen = 1.0f / MathF.Sqrt(lenSq);
                    normal = new Vector2(-tangent.Y * invLen, tangent.X * invLen);
                    lastNormal = normal;
                }
                else
                {
                    normal = lastNormal;
                }

                float hw = Math.Max(0.35f, ComputeHalfWidth(tool, baseWidth, tipSharpness, pts[i].Pressure, pts[i].TiltX, pts[i].TiltY) * scale);
                Vector2 center = centers[i - ctxStart];
                int localIdx = i - startIdx;
                destination[localIdx] = center + normal * hw;
                destination[required - 1 - localIdx] = center - normal * hw;
            }

            return required;
        }
        finally
        {
            if (rentedCenters != null)
            {
                ArrayPool<Vector2>.Shared.Return(rentedCenters);
            }
        }
    }

    public static int GetMaxOutlineVertexCount(int pointCount)
    {
        if (pointCount <= 0) return 0;
        if (pointCount == 1) return 8;
        return pointCount * 2;
    }
}
