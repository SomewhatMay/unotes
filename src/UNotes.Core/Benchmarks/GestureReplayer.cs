using System.Diagnostics;
using UNotes.Core.Geometry;
using UNotes.Core.Model;

namespace UNotes.Core.Benchmarks;

public sealed record LatencyStats(
    int SampleCount,
    double MinMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    double MeanMs)
{
    public static LatencyStats Compute(ReadOnlySpan<double> samplesMs)
    {
        if (samplesMs.Length == 0)
            return new LatencyStats(0, 0, 0, 0, 0, 0, 0);

        var sorted = samplesMs.ToArray();
        Array.Sort(sorted);
        double sum = 0;
        for (int i = 0; i < sorted.Length; i++) sum += sorted[i];

        return new LatencyStats(
            sorted.Length,
            sorted[0],
            Percentile(sorted, 0.50),
            Percentile(sorted, 0.95),
            Percentile(sorted, 0.99),
            sorted[^1],
            sum / sorted.Length);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1) return sorted[0];
        double idx = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double frac = idx - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }
}

public sealed record EraseReplayReport(
    EraserMode Mode,
    bool HighlighterOnly,
    LatencyStats ComputeLatency,
    int TotalRemovedStrokes,
    int TotalAddedFragments,
    double MedianDirtyTiles,
    int MaxDirtyTiles);

/// <summary>
/// Deterministic 240Hz gesture replayer for repeatable erase and ink benchmarks.
/// </summary>
public static class GestureReplayer
{
    public static EraseReplayReport RunEraseReplay(
        IReadOnlyList<Stroke> initialStrokes,
        EraserMode mode,
        bool highlighterOnly = false,
        int stepCount = 240,
        double eraserRadius = 10.0)
    {
        // Clone stroke deletion flags so replay is isolated & repeatable
        var workingStrokes = new List<Stroke>(initialStrokes.Count);
        foreach (var s in initialStrokes)
        {
            workingStrokes.Add(new Stroke(
                s.Id, s.PageIndex, s.Tool, s.ColorArgb, s.BaseWidth, s.TipSharpness,
                s.OriginX, s.OriginY, s.Points, s.ZOrder, isDeleted: false));
        }

        var index = new RTreeIndex();
        index.BulkLoad(workingStrokes);

        var engine = new EraseEngine();
        var timingsMs = new double[stepCount];
        var dirtyCounts = new List<int>(stepCount);
        int totalRemoved = 0;
        int totalFragments = 0;

        // Warmup JIT with 5 off-canvas steps
        for (int w = 0; w < 5; w++)
        {
            engine.EraseSegment(index, 0, -5000 + w, -5000, -4995 + w, -5000, eraserRadius, mode, highlighterOnly);
        }

        // Sweep across realistic handwriting lines at 240Hz (~4.16ms simulated interval)
        double prevX = 60.0;
        double prevY = 80.0;
        double ticksToMs = 1000.0 / Stopwatch.Frequency;

        for (int step = 0; step < stepCount; step++)
        {
            double t = step / (double)stepCount;
            double nextX = 60.0 + (step % 60) * 11.0;
            double nextY = 80.0 + (step / 60) * 56.0 + Math.Sin(t * Math.PI * 8.0) * 14.0;

            long t0 = Stopwatch.GetTimestamp();
            var res = engine.EraseSegment(index, 0, prevX, prevY, nextX, nextY, eraserRadius, mode, highlighterOnly);
            long t1 = Stopwatch.GetTimestamp();

            timingsMs[step] = (t1 - t0) * ticksToMs;
            totalRemoved += res.RemovedStrokes.Count;
            totalFragments += res.AddedFragments.Count;
            if (res.AnyChanged)
            {
                dirtyCounts.Add(res.DirtyTiles.Count);
            }

            prevX = nextX;
            prevY = nextY;
        }

        double medianDirty = 0;
        int maxDirty = 0;
        if (dirtyCounts.Count > 0)
        {
            dirtyCounts.Sort();
            medianDirty = dirtyCounts[dirtyCounts.Count / 2];
            maxDirty = dirtyCounts[^1];
        }

        return new EraseReplayReport(
            mode,
            highlighterOnly,
            LatencyStats.Compute(timingsMs),
            totalRemoved,
            totalFragments,
            medianDirty,
            maxDirty);
    }
}
