using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

/// <summary>
/// Two-stage spatial index:
/// Stage 1: R-tree over active stroke bounding boxes (O(log N) range query).
/// Stage 2: Per-stroke 16-point segment-chunk AABBs for fast sub-stroke culling during erasing.
/// </summary>
public sealed class RTreeIndex
{
    public const int ChunkSize = 16;
    private const int MaxEntries = 16;
    private const int MinEntries = 6;

    public readonly struct StrokeChunk
    {
        public readonly int StartPointIndex;
        public readonly int EndPointIndex;
        public readonly RectD Bounds;

        public StrokeChunk(int startPointIndex, int endPointIndex, RectD bounds)
        {
            StartPointIndex = startPointIndex;
            EndPointIndex = endPointIndex;
            Bounds = bounds;
        }
    }

    public sealed class IndexedStroke
    {
        public required Stroke Stroke { get; init; }
        public required RectD Bounds { get; init; }
        public required StrokeChunk[] Chunks { get; init; }
    }

    private sealed class Node
    {
        public bool IsLeaf;
        public RectD Bounds = RectD.Empty;
        public List<Node>? Children;
        public List<IndexedStroke>? Items;
    }

    private Node _root = new() { IsLeaf = true, Items = new List<IndexedStroke>(MaxEntries) };
    private readonly Dictionary<Guid, IndexedStroke> _byId = new();

    public int Count => _byId.Count;

    public void Clear()
    {
        _root = new Node { IsLeaf = true, Items = new List<IndexedStroke>(MaxEntries) };
        _byId.Clear();
    }

    public void BulkLoad(IEnumerable<Stroke> strokes)
    {
        Clear();
        var items = new List<IndexedStroke>();
        foreach (var s in strokes)
        {
            if (s.IsDeleted || s.Points.Length == 0) continue;
            var entry = CreateEntry(s);
            _byId[s.Id] = entry;
            items.Add(entry);
        }

        if (items.Count == 0) return;

        // Sort-Tile-Recursive (STR) bulk load for tightly packed O(log N) tree
        _root = BuildStr(items);
    }

    public void Insert(Stroke stroke)
    {
        if (stroke.IsDeleted || stroke.Points.Length == 0) return;
        if (_byId.ContainsKey(stroke.Id))
        {
            Remove(stroke.Id);
        }

        var entry = CreateEntry(stroke);
        _byId[stroke.Id] = entry;

        var split = InsertInternal(_root, entry);
        if (split != null)
        {
            var newRoot = new Node
            {
                IsLeaf = false,
                Children = new List<Node>(MaxEntries) { _root, split },
                Bounds = _root.Bounds.Union(split.Bounds)
            };
            _root = newRoot;
        }
    }

    public bool Remove(Guid strokeId)
    {
        if (!_byId.Remove(strokeId, out var entry)) return false;
        RemoveInternal(_root, entry);
        if (!_root.IsLeaf && _root.Children!.Count == 1)
        {
            _root = _root.Children[0];
        }
        return true;
    }

    public void Query(in RectD queryRect, List<IndexedStroke> results)
    {
        if (queryRect.IsEmpty || _byId.Count == 0) return;
        QueryInternal(_root, in queryRect, results);
    }

    public bool TryGetEntry(Guid strokeId, out IndexedStroke entry) => _byId.TryGetValue(strokeId, out entry!);

    public static IndexedStroke CreateEntry(Stroke stroke)
    {
        var pts = stroke.Points;
        int n = pts.Length;
        double pad = Math.Max(stroke.BaseWidth * 1.25, 2.0);
        int chunkCount = Math.Max(1, (n - 1 + ChunkSize - 1) / ChunkSize);
        var chunks = new StrokeChunk[chunkCount];

        for (int c = 0; c < chunkCount; c++)
        {
            int start = c * ChunkSize;
            int end = Math.Min(n - 1, start + ChunkSize);
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

            for (int i = start; i <= end; i++)
            {
                double wx = stroke.OriginX + pts[i].X;
                double wy = stroke.OriginY + pts[i].Y;
                if (wx < minX) minX = wx;
                if (wy < minY) minY = wy;
                if (wx > maxX) maxX = wx;
                if (wy > maxY) maxY = wy;
            }

            chunks[c] = new StrokeChunk(start, end, RectD.FromMinMax(minX - pad, minY - pad, maxX + pad, maxY + pad));
        }

        return new IndexedStroke
        {
            Stroke = stroke,
            Bounds = stroke.Bounds,
            Chunks = chunks
        };
    }

    private static Node BuildStr(List<IndexedStroke> items)
    {
        var leaves = new List<Node>();
        int sliceCount = (int)Math.Ceiling(Math.Sqrt(Math.Ceiling((double)items.Count / MaxEntries)));
        int sliceCapacity = Math.Max(MaxEntries, sliceCount * MaxEntries);

        items.Sort((a, b) => (a.Bounds.MinX + a.Bounds.MaxX).CompareTo(b.Bounds.MinX + b.Bounds.MaxX));

        for (int i = 0; i < items.Count; i += sliceCapacity)
        {
            int sliceLen = Math.Min(sliceCapacity, items.Count - i);
            items.Sort(i, sliceLen, Comparer<IndexedStroke>.Create((a, b) =>
                (a.Bounds.MinY + a.Bounds.MaxY).CompareTo(b.Bounds.MinY + b.Bounds.MaxY)));

            for (int j = i; j < i + sliceLen; j += MaxEntries)
            {
                int count = Math.Min(MaxEntries, i + sliceLen - j);
                var leaf = new Node { IsLeaf = true, Items = new List<IndexedStroke>(MaxEntries) };
                RectD b = RectD.Empty;
                for (int k = 0; k < count; k++)
                {
                    var it = items[j + k];
                    leaf.Items.Add(it);
                    b = b.Union(it.Bounds);
                }
                leaf.Bounds = b;
                leaves.Add(leaf);
            }
        }

        var currentLevel = leaves;
        while (currentLevel.Count > 1)
        {
            int nextSliceCount = (int)Math.Ceiling(Math.Sqrt(Math.Ceiling((double)currentLevel.Count / MaxEntries)));
            int nextSliceCap = Math.Max(MaxEntries, nextSliceCount * MaxEntries);
            currentLevel.Sort((a, b) => (a.Bounds.MinX + a.Bounds.MaxX).CompareTo(b.Bounds.MinX + b.Bounds.MaxX));

            var parents = new List<Node>();
            for (int i = 0; i < currentLevel.Count; i += nextSliceCap)
            {
                int sliceLen = Math.Min(nextSliceCap, currentLevel.Count - i);
                currentLevel.Sort(i, sliceLen, Comparer<Node>.Create((a, b) =>
                    (a.Bounds.MinY + a.Bounds.MaxY).CompareTo(b.Bounds.MinY + b.Bounds.MaxY)));

                for (int j = i; j < i + sliceLen; j += MaxEntries)
                {
                    int count = Math.Min(MaxEntries, i + sliceLen - j);
                    var parent = new Node { IsLeaf = false, Children = new List<Node>(MaxEntries) };
                    RectD b = RectD.Empty;
                    for (int k = 0; k < count; k++)
                    {
                        var child = currentLevel[j + k];
                        parent.Children.Add(child);
                        b = b.Union(child.Bounds);
                    }
                    parent.Bounds = b;
                    parents.Add(parent);
                }
            }

            currentLevel = parents;
        }

        return currentLevel[0];
    }

    private static Node? InsertInternal(Node node, IndexedStroke entry)
    {
        if (node.IsLeaf)
        {
            node.Items!.Add(entry);
            node.Bounds = node.Bounds.Union(entry.Bounds);
            if (node.Items.Count <= MaxEntries) return null;
            return SplitLeaf(node);
        }

        // Choose child with minimum area enlargement
        var children = node.Children!;
        Node best = children[0];
        double bestEnlargement = double.PositiveInfinity;
        double bestArea = double.PositiveInfinity;

        for (int i = 0; i < children.Count; i++)
        {
            var c = children[i];
            double area = c.Bounds.Area;
            double enlargement = c.Bounds.Union(entry.Bounds).Area - area;
            if (enlargement < bestEnlargement || (enlargement == bestEnlargement && area < bestArea))
            {
                bestEnlargement = enlargement;
                bestArea = area;
                best = c;
            }
        }

        var split = InsertInternal(best, entry);
        if (split != null)
        {
            children.Add(split);
            if (children.Count > MaxEntries)
            {
                return SplitInternal(node);
            }
        }

        node.Bounds = node.Bounds.Union(entry.Bounds);
        return null;
    }

    private static Node SplitLeaf(Node leaf)
    {
        var items = leaf.Items!;
        bool splitByX = leaf.Bounds.Width >= leaf.Bounds.Height;
        items.Sort((a, b) => splitByX
            ? (a.Bounds.MinX + a.Bounds.MaxX).CompareTo(b.Bounds.MinX + b.Bounds.MaxX)
            : (a.Bounds.MinY + a.Bounds.MaxY).CompareTo(b.Bounds.MinY + b.Bounds.MaxY));

        int mid = items.Count / 2;
        var right = new Node { IsLeaf = true, Items = new List<IndexedStroke>(MaxEntries) };
        for (int i = mid; i < items.Count; i++)
        {
            right.Items.Add(items[i]);
        }
        items.RemoveRange(mid, items.Count - mid);

        RecalcBounds(leaf);
        RecalcBounds(right);
        return right;
    }

    private static Node SplitInternal(Node node)
    {
        var children = node.Children!;
        bool splitByX = node.Bounds.Width >= node.Bounds.Height;
        children.Sort((a, b) => splitByX
            ? (a.Bounds.MinX + a.Bounds.MaxX).CompareTo(b.Bounds.MinX + b.Bounds.MaxX)
            : (a.Bounds.MinY + a.Bounds.MaxY).CompareTo(b.Bounds.MinY + b.Bounds.MaxY));

        int mid = children.Count / 2;
        var right = new Node { IsLeaf = false, Children = new List<Node>(MaxEntries) };
        for (int i = mid; i < children.Count; i++)
        {
            right.Children.Add(children[i]);
        }
        children.RemoveRange(mid, children.Count - mid);

        RecalcBounds(node);
        RecalcBounds(right);
        return right;
    }

    private static bool RemoveInternal(Node node, IndexedStroke entry)
    {
        if (!node.Bounds.Intersects(entry.Bounds)) return false;

        if (node.IsLeaf)
        {
            if (node.Items!.Remove(entry))
            {
                RecalcBounds(node);
                return true;
            }
            return false;
        }

        var children = node.Children!;
        for (int i = 0; i < children.Count; i++)
        {
            if (RemoveInternal(children[i], entry))
            {
                if ((children[i].IsLeaf && children[i].Items!.Count == 0) ||
                    (!children[i].IsLeaf && children[i].Children!.Count == 0))
                {
                    children.RemoveAt(i);
                }
                RecalcBounds(node);
                return true;
            }
        }

        return false;
    }

    private static void RecalcBounds(Node node)
    {
        RectD b = RectD.Empty;
        if (node.IsLeaf)
        {
            foreach (var it in node.Items!) b = b.Union(it.Bounds);
        }
        else
        {
            foreach (var c in node.Children!) b = b.Union(c.Bounds);
        }
        node.Bounds = b;
    }

    private static void QueryInternal(Node node, in RectD queryRect, List<IndexedStroke> results)
    {
        if (!node.Bounds.Intersects(queryRect)) return;

        if (node.IsLeaf)
        {
            var items = node.Items!;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (!it.Stroke.IsDeleted && it.Bounds.Intersects(queryRect))
                {
                    results.Add(it);
                }
            }
            return;
        }

        var children = node.Children!;
        for (int i = 0; i < children.Count; i++)
        {
            QueryInternal(children[i], in queryRect, results);
        }
    }
}
