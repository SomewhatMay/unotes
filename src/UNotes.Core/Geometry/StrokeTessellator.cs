using System.Buffers;
using System.Numerics;
using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

/// <summary>
/// Zero-allocation-friendly variable-width ribbon tessellator for Fountain Pen, Ball Pen, and Highlighter.
/// Produces closed polygon outline vertices in camera-relative float32 coordinates.
/// </summary>
public static class StrokeTessellator
{
    public static float ComputeHalfWidth(StrokeTool tool, float baseWidth, float tipSharpness, float pressure)
    {
        float p = Math.Clamp(pressure, 0.05f, 1.0f);
        return tool switch
        {
            StrokeTool.FountainPen => baseWidth * 0.5f * (0.25f + 0.95f * MathF.Pow(p, 1.0f + tipSharpness * 0.6f)),
            StrokeTool.BallPen => baseWidth * 0.5f * (0.65f + 0.45f * p),
            StrokeTool.Highlighter => baseWidth * 0.5f,
            _ => baseWidth * 0.5f
        };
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
        int n = pts.Length;
        if (n == 0) return 0;

        double relOriginX = stroke.OriginX - cameraOriginX;
        double relOriginY = stroke.OriginY - cameraOriginY;

        if (n == 1)
        {
            // Single dot: emit octagon
            const int segs = 8;
            if (destination.Length < segs) return 0;
            float cx = (float)((relOriginX + pts[0].X) * scale);
            float cy = (float)((relOriginY + pts[0].Y) * scale);
            float r = Math.Max(0.5f, ComputeHalfWidth(stroke.Tool, stroke.BaseWidth, stroke.TipSharpness, pts[0].Pressure) * scale);
            for (int i = 0; i < segs; i++)
            {
                float a = (MathF.Tau * i) / segs;
                destination[i] = new Vector2(cx + MathF.Cos(a) * r, cy + MathF.Sin(a) * r);
            }
            return segs;
        }

        int required = n * 2;
        if (destination.Length < required) return 0;

        Vector2[]? rentedCenters = n > 256 ? ArrayPool<Vector2>.Shared.Rent(n) : null;
        Span<Vector2> centers = rentedCenters != null ? rentedCenters.AsSpan(0, n) : stackalloc Vector2[n];

        try
        {
            for (int i = 0; i < n; i++)
            {
                centers[i] = new Vector2(
                    (float)((relOriginX + pts[i].X) * scale),
                    (float)((relOriginY + pts[i].Y) * scale));
            }

            Vector2 lastNormal = new(0, 1);
            for (int i = 0; i < n; i++)
            {
                Vector2 tangent;
                if (i == 0)
                {
                    tangent = centers[1] - centers[0];
                }
                else if (i == n - 1)
                {
                    tangent = centers[n - 1] - centers[n - 2];
                }
                else
                {
                    tangent = centers[i + 1] - centers[i - 1];
                }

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

                float hw = Math.Max(0.35f, ComputeHalfWidth(stroke.Tool, stroke.BaseWidth, stroke.TipSharpness, pts[i].Pressure) * scale);
                destination[i] = centers[i] + normal * hw;
                destination[required - 1 - i] = centers[i] - normal * hw;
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
