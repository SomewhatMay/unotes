using System.Buffers;
using UNotes.Core.Camera;
using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

public sealed class EraseResult
{
    public List<Stroke> RemovedStrokes { get; } = new();
    public List<Stroke> AddedFragments { get; } = new();
    public RectD DirtyWorldRect { get; set; } = RectD.Empty;
    public HashSet<TileKey> DirtyTiles { get; } = new();
    public bool AnyChanged => RemovedStrokes.Count > 0 || AddedFragments.Count > 0;

    public void Clear()
    {
        RemovedStrokes.Clear();
        AddedFragments.Clear();
        DirtyWorldRect = RectD.Empty;
        DirtyTiles.Clear();
    }
}

/// <summary>
/// High-performance swept-capsule eraser supporting:
/// - Stroke mode (tombstones entire intersected stroke)
/// - Precision / Standard mode (splits intersected stroke into valid surviving fragments)
/// - Highlighter-Only filter (ignores non-highlighter strokes)
/// Computes localized dirty world bounds and affected 512x512 tile keys.
/// </summary>
public sealed class EraseEngine
{
    private readonly List<RTreeIndex.IndexedStroke> _candidates = new(64);
    private long _nextFragmentZOrder = 1_000_000;

    public EraseResult EraseSegment(
        RTreeIndex index,
        int pageIndex,
        double ax, double ay,
        double bx, double by,
        double eraserRadius,
        EraserMode mode,
        bool highlighterOnly,
        int lodBucket = 1)
    {
        var result = new EraseResult();
        EraseSegment(index, pageIndex, ax, ay, bx, by, eraserRadius, mode, highlighterOnly, result, lodBucket);
        return result;
    }

    public void EraseSegment(
        RTreeIndex index,
        int pageIndex,
        double ax, double ay,
        double bx, double by,
        double eraserRadius,
        EraserMode mode,
        bool highlighterOnly,
        EraseResult result,
        int lodBucket = 1)
    {
        result.Clear();
        double minX = Math.Min(ax, bx) - eraserRadius;
        double minY = Math.Min(ay, by) - eraserRadius;
        double maxX = Math.Max(ax, bx) + eraserRadius;
        double maxY = Math.Max(ay, by) + eraserRadius;
        var capsuleRect = RectD.FromMinMax(minX, minY, maxX, maxY);

        _candidates.Clear();
        index.Query(in capsuleRect, _candidates);
        if (_candidates.Count == 0) return;

        RectD dirty = RectD.Empty;

        for (int c = 0; c < _candidates.Count; c++)
        {
            var entry = _candidates[c];
            var stroke = entry.Stroke;
            if (stroke.IsDeleted || stroke.PageIndex != pageIndex) continue;
            if (highlighterOnly && stroke.Tool != StrokeTool.Highlighter) continue;

            double hitRadius = eraserRadius + stroke.BaseWidth * 0.5;
            double hitRadiusSq = hitRadius * hitRadius;

            if (mode == EraserMode.Stroke)
            {
                if (DoesCapsuleIntersectStroke(entry, in capsuleRect, ax, ay, bx, by, hitRadiusSq))
                {
                    stroke.IsDeleted = true;
                    index.Remove(stroke.Id);
                    result.RemovedStrokes.Add(stroke);
                    dirty = dirty.Union(stroke.Bounds);
                }
            }
            else
            {
                // Precision / Standard: split stroke into surviving fragments outside the eraser capsule
                if (TrySplitStroke(entry, in capsuleRect, ax, ay, bx, by, hitRadiusSq, out var fragments, out var localDirty))
                {
                    stroke.IsDeleted = true;
                    index.Remove(stroke.Id);
                    result.RemovedStrokes.Add(stroke);

                    for (int f = 0; f < fragments.Count; f++)
                    {
                        var frag = fragments[f];
                        index.Insert(frag);
                        result.AddedFragments.Add(frag);
                    }

                    dirty = dirty.Union(localDirty);
                }
            }
        }

        if (!dirty.IsEmpty)
        {
            result.DirtyWorldRect = dirty;
            TileKey.CollectIntersectingTiles(pageIndex, dirty, lodBucket, result.DirtyTiles);
        }
    }

    private static bool DoesCapsuleIntersectStroke(
        RTreeIndex.IndexedStroke entry,
        in RectD capsuleRect,
        double ax, double ay,
        double bx, double by,
        double hitRadiusSq)
    {
        var stroke = entry.Stroke;
        var pts = stroke.Points;
        var chunks = entry.Chunks;

        for (int ci = 0; ci < chunks.Length; ci++)
        {
            ref readonly var chunk = ref chunks[ci];
            if (!chunk.Bounds.Intersects(capsuleRect)) continue;

            if (pts.Length == 1)
            {
                double px = stroke.OriginX + pts[0].X;
                double py = stroke.OriginY + pts[0].Y;
                if (PointToSegmentDistanceSq(px, py, ax, ay, bx, by) <= hitRadiusSq)
                    return true;
                continue;
            }

            for (int i = chunk.StartPointIndex; i < chunk.EndPointIndex; i++)
            {
                double p0x = stroke.OriginX + pts[i].X;
                double p0y = stroke.OriginY + pts[i].Y;
                double p1x = stroke.OriginX + pts[i + 1].X;
                double p1y = stroke.OriginY + pts[i + 1].Y;

                if (SegmentToSegmentDistanceSq(p0x, p0y, p1x, p1y, ax, ay, bx, by) <= hitRadiusSq)
                    return true;
            }
        }

        return false;
    }

    private bool TrySplitStroke(
        RTreeIndex.IndexedStroke entry,
        in RectD capsuleRect,
        double ax, double ay,
        double bx, double by,
        double hitRadiusSq,
        out List<Stroke> fragments,
        out RectD localDirty)
    {
        var stroke = entry.Stroke;
        var pts = stroke.Points;
        int n = pts.Length;
        fragments = null!;
        localDirty = RectD.Empty;

        // First check if any chunk intersects the capsule at all
        bool anyChunkHit = false;
        var chunks = entry.Chunks;
        for (int ci = 0; ci < chunks.Length; ci++)
        {
            if (chunks[ci].Bounds.Intersects(capsuleRect))
            {
                anyChunkHit = true;
                break;
            }
        }
        if (!anyChunkHit) return false;

        if (n == 1)
        {
            double px = stroke.OriginX + pts[0].X;
            double py = stroke.OriginY + pts[0].Y;
            if (PointToSegmentDistanceSq(px, py, ax, ay, bx, by) <= hitRadiusSq)
            {
                fragments = new List<Stroke>(0);
                localDirty = stroke.Bounds;
                return true;
            }
            return false;
        }

        // Mark points that are erased (either point itself or its incident segment intersects capsule)
        bool[] erased = ArrayPool<bool>.Shared.Rent(n);
        try
        {
            Array.Clear(erased, 0, n);
            bool anyErased = false;
            double pad = Math.Max(stroke.BaseWidth * 1.25, 2.0);

            for (int ci = 0; ci < chunks.Length; ci++)
            {
                ref readonly var chunk = ref chunks[ci];
                if (!chunk.Bounds.Intersects(capsuleRect)) continue;

                for (int i = chunk.StartPointIndex; i < chunk.EndPointIndex; i++)
                {
                    double p0x = stroke.OriginX + pts[i].X;
                    double p0y = stroke.OriginY + pts[i].Y;
                    double p1x = stroke.OriginX + pts[i + 1].X;
                    double p1y = stroke.OriginY + pts[i + 1].Y;

                    if (SegmentToSegmentDistanceSq(p0x, p0y, p1x, p1y, ax, ay, bx, by) <= hitRadiusSq)
                    {
                        erased[i] = true;
                        erased[i + 1] = true;
                        anyErased = true;
                    }
                }
            }

            if (!anyErased) return false;

            fragments = new List<Stroke>(2);
            int runStart = -1;
            for (int i = 0; i <= n; i++)
            {
                bool keep = i < n && !erased[i];
                if (keep && runStart < 0)
                {
                    runStart = i;
                }
                else if (!keep && runStart >= 0)
                {
                    int runLen = i - runStart;
                    if (runLen >= 2)
                    {
                        var fragPts = new StrokePoint[runLen];
                        Array.Copy(pts, runStart, fragPts, 0, runLen);
                        fragments.Add(new Stroke(
                            Guid.NewGuid(),
                            stroke.PageIndex,
                            stroke.Tool,
                            stroke.ColorArgb,
                            stroke.BaseWidth,
                            stroke.TipSharpness,
                            stroke.OriginX,
                            stroke.OriginY,
                            fragPts,
                            Interlocked.Increment(ref _nextFragmentZOrder)));
                    }
                    else
                    {
                        // Dropped 1-point run is not kept in any surviving fragment
                        erased[runStart] = true;
                    }
                    runStart = -1;
                }
            }

            // Union ALL removed segments (any segment whose endpoints are not both kept in a surviving >=2-point fragment)
            for (int j = 0; j < n - 1; j++)
            {
                if (erased[j] || erased[j + 1])
                {
                    double p0x = stroke.OriginX + pts[j].X;
                    double p0y = stroke.OriginY + pts[j].Y;
                    double p1x = stroke.OriginX + pts[j + 1].X;
                    double p1y = stroke.OriginY + pts[j + 1].Y;

                    var segRect = RectD.FromMinMax(
                        Math.Min(p0x, p1x) - pad,
                        Math.Min(p0y, p1y) - pad,
                        Math.Max(p0x, p1x) + pad,
                        Math.Max(p0y, p1y) + pad);
                    localDirty = localDirty.Union(segRect);
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(erased);
        }
    }

    public static double PointToSegmentDistanceSq(double px, double py, double ax, double ay, double bx, double by)
    {
        double abx = bx - ax;
        double aby = by - ay;
        double lenSq = abx * abx + aby * aby;
        if (lenSq < 1e-12)
        {
            double dx0 = px - ax;
            double dy0 = py - ay;
            return dx0 * dx0 + dy0 * dy0;
        }

        double t = Math.Clamp(((px - ax) * abx + (py - ay) * aby) / lenSq, 0.0, 1.0);
        double cx = ax + t * abx;
        double cy = ay + t * aby;
        double dx = px - cx;
        double dy = py - cy;
        return dx * dx + dy * dy;
    }

    public static double SegmentToSegmentDistanceSq(
        double a1x, double a1y, double a2x, double a2y,
        double b1x, double b1y, double b2x, double b2y)
    {
        if (SegmentsIntersect(a1x, a1y, a2x, a2y, b1x, b1y, b2x, b2y))
            return 0.0;

        double d1 = PointToSegmentDistanceSq(a1x, a1y, b1x, b1y, b2x, b2y);
        double d2 = PointToSegmentDistanceSq(a2x, a2y, b1x, b1y, b2x, b2y);
        double d3 = PointToSegmentDistanceSq(b1x, b1y, a1x, a1y, a2x, a2y);
        double d4 = PointToSegmentDistanceSq(b2x, b2y, a1x, a1y, a2x, a2y);
        return Math.Min(Math.Min(d1, d2), Math.Min(d3, d4));
    }

    private static bool SegmentsIntersect(
        double a1x, double a1y, double a2x, double a2y,
        double b1x, double b1y, double b2x, double b2y)
    {
        double o1 = Cross(a1x, a1y, a2x, a2y, b1x, b1y);
        double o2 = Cross(a1x, a1y, a2x, a2y, b2x, b2y);
        double o3 = Cross(b1x, b1y, b2x, b2y, a1x, a1y);
        double o4 = Cross(b1x, b1y, b2x, b2y, a2x, a2y);

        if (((o1 > 0 && o2 < 0) || (o1 < 0 && o2 > 0)) &&
            ((o3 > 0 && o4 < 0) || (o3 < 0 && o4 > 0)))
        {
            return true;
        }

        return false;
    }

    private static double Cross(double ax, double ay, double bx, double by, double cx, double cy)
        => (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
}
