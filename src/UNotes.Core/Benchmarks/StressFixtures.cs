using UNotes.Core.Model;

namespace UNotes.Core.Benchmarks;

/// <summary>
/// Deterministic synthetic stroke fixtures for Phase-1 Go/No-Go benchmarks.
/// </summary>
public static class StressFixtures
{
    /// <summary>
    /// Generates 10,000 realistic handwriting strokes distributed across a multi-page or tall notebook canvas
    /// (~24 points per stroke, mixed FountainPen / BallPen / Highlighter).
    /// </summary>
    public static List<Stroke> GenerateRealistic10kStrokes(int count = 10_000, int pageIndex = 0, int seed = 42)
    {
        var rng = new Random(seed);
        var strokes = new List<Stroke>(count);
        const int strokesPerLine = 25;
        const double lineHeight = 28.0;
        const double marginLeft = 48.0;
        const double wordStep = 28.0;

        for (int i = 0; i < count; i++)
        {
            int line = i / strokesPerLine;
            int col = i % strokesPerLine;
            double ox = marginLeft + col * wordStep + rng.NextDouble() * 4.0;
            double oy = 60.0 + line * lineHeight + rng.NextDouble() * 3.0;

            bool isHighlighter = (i % 15 == 0);
            var tool = isHighlighter
                ? StrokeTool.Highlighter
                : (i % 3 == 0 ? StrokeTool.BallPen : StrokeTool.FountainPen);

            uint color = tool switch
            {
                StrokeTool.Highlighter => 0x66FFE600,
                StrokeTool.BallPen => 0xFF1D4ED8,
                _ => 0xFF1A1A2E
            };

            float width = tool == StrokeTool.Highlighter ? 14.0f : 2.2f;
            int ptCount = isHighlighter ? 16 : 24;
            var pts = new StrokePoint[ptCount];

            for (int p = 0; p < ptCount; p++)
            {
                float t = p / (float)(ptCount - 1);
                float dx = isHighlighter ? t * 64.0f : t * 22.0f + MathF.Sin(t * MathF.Tau * 2.0f) * 2.5f;
                float dy = isHighlighter ? MathF.Sin(t * MathF.PI) * 1.5f : MathF.Sin(t * MathF.Tau * 3.0f + col) * 6.5f;
                float pressure = 0.35f + 0.5f * MathF.Sin(t * MathF.PI);
                pts[p] = new StrokePoint(dx, dy, pressure, 0.1f, -0.1f, i * 100_000L + p * 4166L);
            }

            strokes.Add(new Stroke(
                Guid.NewGuid(),
                pageIndex,
                tool,
                color,
                width,
                0.55f,
                ox,
                oy,
                pts,
                zOrder: i + 1));
        }

        return strokes;
    }

    /// <summary>
    /// Generates 10,000 densely overlapping strokes inside a compact 600x600 region
    /// to stress-test spatial index chunk culling and precision segment splitting.
    /// </summary>
    public static List<Stroke> GenerateDenseOverlappingStrokes(int count = 10_000, int pageIndex = 0, int seed = 1337)
    {
        var rng = new Random(seed);
        var strokes = new List<Stroke>(count);

        for (int i = 0; i < count; i++)
        {
            double ox = 80.0 + rng.NextDouble() * 520.0;
            double oy = 80.0 + rng.NextDouble() * 520.0;
            double angle = rng.NextDouble() * Math.PI * 2.0;
            double length = 40.0 + rng.NextDouble() * 80.0;

            var pts = new StrokePoint[20];
            for (int p = 0; p < pts.Length; p++)
            {
                float t = p / (float)(pts.Length - 1);
                float dx = (float)(Math.Cos(angle) * length * t);
                float dy = (float)(Math.Sin(angle) * length * t + Math.Sin(t * Math.PI * 2.0) * 4.0);
                pts[p] = new StrokePoint(dx, dy, 0.6f, 0f, 0f, i * 50_000L + p * 4166L);
            }

            strokes.Add(new Stroke(
                Guid.NewGuid(),
                pageIndex,
                i % 10 == 0 ? StrokeTool.Highlighter : StrokeTool.FountainPen,
                i % 10 == 0 ? 0x66FFE600 : 0xFF111827,
                i % 10 == 0 ? 12.0f : 2.0f,
                0.5f,
                ox,
                oy,
                pts,
                zOrder: i + 1));
        }

        return strokes;
    }

    /// <summary>
    /// Generates sparse strokes across ±50,000 infinite-canvas world coordinates.
    /// </summary>
    public static List<Stroke> GenerateSparseInfiniteCanvasStrokes(int clusters = 20, int strokesPerCluster = 25, int seed = 99)
    {
        var rng = new Random(seed);
        var strokes = new List<Stroke>(clusters * strokesPerCluster);
        long z = 1;

        for (int c = 0; c < clusters; c++)
        {
            double cx = -50_000.0 + (100_000.0 * c) / Math.Max(1, clusters - 1);
            double cy = (c % 2 == 0 ? 1.0 : -1.0) * (50_000.0 - c * 1500.0);

            for (int s = 0; s < strokesPerCluster; s++)
            {
                double ox = cx + rng.NextDouble() * 300.0;
                double oy = cy + rng.NextDouble() * 300.0;
                var pts = new StrokePoint[16];
                for (int p = 0; p < pts.Length; p++)
                {
                    float t = p / 15.0f;
                    pts[p] = new StrokePoint(t * 45.0f, MathF.Sin(t * MathF.Tau) * 12.0f, 0.5f, 0f, 0f, z * 10_000L + p * 4166L);
                }

                strokes.Add(new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF0F172A, 2.5f, 0.5f, ox, oy, pts, z++));
            }
        }

        return strokes;
    }
}
