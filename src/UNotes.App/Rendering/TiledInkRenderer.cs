using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using Windows.Foundation;
using Windows.UI;

namespace UNotes.App.Rendering;

/// <summary>
/// Reusable mutable wet-stroke buffer owned by RenderThread and consumed by TiledInkRenderer.
/// Avoids per-frame StrokePoint[] allocations and O(N) coordinate/bounds recomputation during active drawing.
/// </summary>
public sealed class WetStrokeBuffer
{
    public Guid Id { get; private set; }
    public int PageIndex { get; set; }
    public StrokeTool Tool { get; set; }
    public uint ColorArgb { get; set; }
    public uint FillColorArgb { get; set; }
    public float BaseWidth { get; set; }
    public float TipSharpness { get; set; }
    public bool IsGeometricShape { get; set; }
    public double OriginX { get; private set; }
    public double OriginY { get; private set; }
    public List<StrokePoint> Points { get; } = new(256);

    private float _minLocalX = float.PositiveInfinity;
    private float _minLocalY = float.PositiveInfinity;
    private float _maxLocalX = float.NegativeInfinity;
    private float _maxLocalY = float.NegativeInfinity;

    public float PressureSum { get; private set; }
    public int Revision { get; private set; }
    public int Count => Points.Count;

    public RectD LocalBounds
    {
        get
        {
            if (Points.Count == 0) return RectD.Empty;
            double pad = Math.Max(BaseWidth * 1.25, 2.0);
            return RectD.FromMinMax(_minLocalX - pad, _minLocalY - pad, _maxLocalX + pad, _maxLocalY + pad);
        }
    }

    public void Begin(
        Guid id,
        int pageIndex,
        StrokeTool tool,
        uint colorArgb,
        float baseWidth,
        float tipSharpness,
        uint fillColorArgb,
        bool isGeometricShape,
        double originX,
        double originY)
    {
        Id = id;
        PageIndex = pageIndex;
        Tool = tool;
        ColorArgb = colorArgb;
        BaseWidth = baseWidth;
        TipSharpness = tipSharpness;
        FillColorArgb = fillColorArgb;
        IsGeometricShape = isGeometricShape;
        OriginX = originX;
        OriginY = originY;
        Points.Clear();
        _minLocalX = float.PositiveInfinity;
        _minLocalY = float.PositiveInfinity;
        _maxLocalX = float.NegativeInfinity;
        _maxLocalY = float.NegativeInfinity;
        PressureSum = 0f;
        Revision++;
    }

    public void AppendWorldPoint(double wx, double wy, float pressure, float tiltX, float tiltY, long tsUs)
    {
        float lx = (float)(wx - OriginX);
        float ly = (float)(wy - OriginY);
        Points.Add(new StrokePoint(lx, ly, pressure, tiltX, tiltY, tsUs));
        if (lx < _minLocalX) _minLocalX = lx;
        if (ly < _minLocalY) _minLocalY = ly;
        if (lx > _maxLocalX) _maxLocalX = lx;
        if (ly > _maxLocalY) _maxLocalY = ly;
        PressureSum += Math.Clamp(pressure, 0.05f, 1.0f);
    }

    public void Clear()
    {
        if (Points.Count == 0 && Id == Guid.Empty) return;
        Id = Guid.Empty;
        Points.Clear();
        _minLocalX = float.PositiveInfinity;
        _minLocalY = float.PositiveInfinity;
        _maxLocalX = float.NegativeInfinity;
        _maxLocalY = float.NegativeInfinity;
        PressureSum = 0f;
        Revision++;
    }
}

/// <summary>
/// Strictly owned by the single RenderThread. Manages CanvasDevice, CanvasSwapChain(s),
/// 3-layer 512x512 CanvasRenderTarget LRU cache (Paper/PDF -> Multiply Highlighter -> Committed Ink),
/// Wet Active-Stroke Overlay, multi-page fixed-page rendering with templates & paper colors,
/// Zoom Window rendering with Auto-Advance guide zone, and GPU device-lost recovery.
/// </summary>
public sealed class TiledInkRenderer : IDisposable
{
    public const int TileSize = TileKey.TileSizePx; // 512 DIPs
    public const int MaxHotStrokes = 96;
    public const int HotBakeBatchSize = 6;
    public const int MaxPdfCachedPages = 16;
    public const long MaxPdfCacheBytes = 64L * 1024 * 1024;
    public const long MaxImageCacheBytes = 64L * 1024 * 1024;
    private const int WetChunkPoints = 32;
    private static readonly int[] LodBuckets = [1, 2, 4];
    private static readonly long TileBudgetTicks = (long)(0.004 * Stopwatch.Frequency);

    private sealed class HotStrokeEntry : IDisposable
    {
        public required Stroke Stroke { get; init; }
        public required CanvasGeometry LocalGeometry { get; init; }
        public CanvasCachedGeometry? CachedFillGeometry { get; init; }
        public CanvasGeometry? FillGeometry { get; init; }
        public required Color Color { get; init; }
        public Color FillColor { get; init; }
        public bool IsGeometricShape { get; init; }
        public bool IsClosedGeometric { get; init; }

        public void Dispose()
        {
            CachedFillGeometry?.Dispose();
            LocalGeometry.Dispose();
            FillGeometry?.Dispose();
        }
    }

    private sealed class PdfPageCacheEntry : IDisposable
    {
        public required CanvasBitmap Bitmap { get; init; }
        public required long ByteSize { get; init; }
        public required LinkedListNode<int> LruNode { get; init; }

        public void Dispose()
        {
            Bitmap.Dispose();
        }
    }

    private sealed class ImageCacheEntry : IDisposable
    {
        public required CanvasBitmap Bitmap { get; init; }
        public required long ByteSize { get; init; }
        public required LinkedListNode<string> LruNode { get; init; }

        public void Dispose()
        {
            Bitmap.Dispose();
        }
    }

    private long BytesPerCompositeTile
    {
        get
        {
            double dpiScale = _mainDpi / 96.0;
            long px = (long)Math.Ceiling(TileSize * dpiScale);
            return px * px * 4L;
        }
    }

    private sealed class TileLayers : IDisposable
    {
        public required CanvasRenderTarget CompositeLayer { get; init; }
        public bool HasAboveInkObjects { get; init; }

        public void Dispose()
        {
            CompositeLayer.Dispose();
        }
    }

    private readonly Action<CanvasSwapChain?> _attachMainSwapChain;
    private readonly Action<CanvasSwapChain?> _attachZoomSwapChain;

    private CanvasDevice? _device;
    private CanvasSwapChain? _mainSwapChain;
    private CanvasSwapChain? _zoomSwapChain;
    private CanvasRenderTarget? _scratchPaper;
    private CanvasRenderTarget? _scratchHighlighter;

    // Bounded pool of evicted tile CanvasRenderTargets (reused across BuildTile misses to avoid GPU texture alloc/free churn)
    private const int MaxPooledTileTargets = 24;
    private readonly Stack<CanvasRenderTarget> _tileTargetPool = new(MaxPooledTileTargets);
    private bool _bypassTilePool;

    // Multi-page PDF bitmap LRU cache (byte-bounded to MaxPdfCacheBytes and MaxPdfCachedPages;
    // drops managed BgraPixels immediately after GPU upload to avoid duplicating ~90 MB on LOH)
    private readonly Dictionary<int, PdfPageCacheEntry> _pdfPageCache = new();
    private readonly LinkedList<int> _pdfLru = new();
    private long _pdfCacheBytes;

    // Byte-bounded LRU cache for image bitmaps keyed by AssetPath (decoded asynchronously off RenderThread)
    private readonly Dictionary<string, ImageCacheEntry> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _imageLru = new();
    private readonly HashSet<string> _pendingImageLoads = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string AssetPath, CanvasBitmap Bitmap, int DeviceGen, RectD Bounds)> _completedImageLoads = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _failedImageLoads = new();
    private long _imageCacheBytes;
    private int _deviceGeneration;
    private readonly Action? _onDeviceRecreated;
    private readonly Action? _onAsyncAssetReady;

    private readonly LruTileCache<TileLayers> _tileCache;
    private readonly List<RTreeIndex.IndexedStroke> _queryBuffer = new(256);
    private readonly List<HotStrokeEntry> _hotStrokes = new(MaxHotStrokes + 16);
    private readonly HashSet<Guid> _hotStrokeIds = new();
    private readonly HashSet<TileKey> _dirtyTileScratch = new();
    private readonly Dictionary<TileKey, RectD> _eraseTileUnionScratch = new();
    private Vector2[] _tessellateScratch = new Vector2[512];

    // Incremental O(1) chunked wet-stroke geometry cache (pre-tessellated GPU meshes)
    private Guid _wetStrokeId;
    private int _wetStrokeRevision = -1;
    private double _wetOriginX;
    private double _wetOriginY;
    private int _wetFrozenUpToIndex;
    private readonly struct WetFrozenChunk : IDisposable
    {
        public required CanvasGeometry VectorGeom { get; init; }
        public CanvasCachedGeometry? CachedFill { get; init; }

        public void Dispose()
        {
            CachedFill?.Dispose();
            VectorGeom.Dispose();
        }
    }

    private readonly List<WetFrozenChunk> _wetFrozenChunks = new(16);
    private StrokeTool _wetFrozenTool;
    private uint _wetFrozenColor;
    private float _wetFrozenWidth;
    private float _wetFrozenTipSharpness;
    private readonly CanvasStrokeStyle _geometricClosedStrokeStyle = new()
    {
        LineJoin = CanvasLineJoin.Miter,
        MiterLimit = 10.0f,
        StartCap = CanvasCapStyle.Square,
        EndCap = CanvasCapStyle.Square
    };
    private readonly CanvasStrokeStyle _geometricOpenStrokeStyle = new()
    {
        LineJoin = CanvasLineJoin.Miter,
        MiterLimit = 10.0f,
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round
    };
    private readonly CanvasStrokeStyle _dashedStrokeStyle = new()
    {
        DashStyle = CanvasDashStyle.Dash
    };
    private readonly CanvasStrokeStyle _roundOverlayStrokeStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };
    private readonly CanvasTextFormat _rulerTextFormat = new()
    {
        FontFamily = "Segoe UI",
        FontSize = 11.5f,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        HorizontalAlignment = CanvasHorizontalAlignment.Center,
        VerticalAlignment = CanvasVerticalAlignment.Center
    };
    private readonly CanvasTextFormat _binderTagTextFormat = new()
    {
        FontFamily = "Segoe UI",
        FontSize = 9.5f,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        HorizontalAlignment = CanvasHorizontalAlignment.Center,
        VerticalAlignment = CanvasVerticalAlignment.Center
    };

    private float _mainWidth = 1280;
    private float _mainHeight = 800;
    private float _mainDpi = 96;
    private float _zoomWidth = 420;
    private float _zoomHeight = 200;
    private float _zoomDpi = 96;
    private bool _zoomEnabled;
    private Color _backdropColor = Color.FromArgb(255, 230, 234, 242); // #E6EAF2 Light default

    public bool IsDeviceReady => _device != null && _mainSwapChain != null;
    public float MainDpi => _mainDpi;
    public long ResidentBytes => _tileCache.CurrentBytes;
    public int ResidentTileCount => _tileCache.Count;
    public bool HasPendingTileWork { get; private set; }

    public void SetBackdropColor(uint argb)
    {
        var c = ArgbToColor(argb);
        if (c == _backdropColor) return;
        _backdropColor = c;
        _tileCache.Clear();
    }

    public TiledInkRenderer(
        Action<CanvasSwapChain?> attachMainSwapChain,
        Action<CanvasSwapChain?> attachZoomSwapChain,
        long vramBudgetBytes = 192L * 1024 * 1024,
        Action? onDeviceRecreated = null,
        Action? onAsyncAssetReady = null)
    {
        _attachMainSwapChain = attachMainSwapChain;
        _attachZoomSwapChain = attachZoomSwapChain;
        _onDeviceRecreated = onDeviceRecreated;
        _onAsyncAssetReady = onAsyncAssetReady;
        _tileCache = new LruTileCache<TileLayers>(vramBudgetBytes, RecycleTileLayers);
    }

    private void RecycleTileLayers(TileLayers layers)
    {
        if (!_bypassTilePool && _device != null && _tileTargetPool.Count < MaxPooledTileTargets)
        {
            _tileTargetPool.Push(layers.CompositeLayer);
        }
        else
        {
            layers.Dispose();
        }
    }

    private void ClearTileTargetPool()
    {
        while (_tileTargetPool.Count > 0)
        {
            _tileTargetPool.Pop().Dispose();
        }
    }

    public void InitializeDevice(float mainWidth, float mainHeight, float dpi)
    {
        _mainWidth = Math.Max(64, mainWidth);
        _mainHeight = Math.Max(64, mainHeight);
        _mainDpi = Math.Max(96, dpi);

        RecreateDeviceAndSwapChains();
    }

    public void ResizeMain(float width, float height, float dpi)
    {
        float newW = Math.Max(64, width);
        float newH = Math.Max(64, height);
        float newDpi = Math.Max(96, dpi);
        if (_device != null && _mainSwapChain != null &&
            Math.Abs(newW - _mainWidth) < 0.5f &&
            Math.Abs(newH - _mainHeight) < 0.5f &&
            Math.Abs(newDpi - _mainDpi) < 0.1f)
        {
            return;
        }

        bool dpiChanged = Math.Abs(newDpi - _mainDpi) > 0.1f;
        _mainWidth = newW;
        _mainHeight = newH;
        _mainDpi = newDpi;

        if (_device == null)
        {
            RecreateDeviceAndSwapChains();
            return;
        }

        if (_mainSwapChain != null)
        {
            _mainSwapChain.ResizeBuffers(_mainWidth, _mainHeight, _mainDpi);
        }

        if (dpiChanged)
        {
            _bypassTilePool = true;
            _tileCache.Clear();
            ClearTileTargetPool();
            _bypassTilePool = false;
            _scratchPaper?.Dispose();
            _scratchHighlighter?.Dispose();
            _scratchPaper = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
            _scratchHighlighter = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
        }
    }

    public void SetZoomEnabled(bool enabled)
    {
        _zoomEnabled = enabled;
        if (enabled && _device != null && _zoomSwapChain == null && _zoomWidth > 0 && _zoomHeight > 0)
        {
            _zoomSwapChain = new CanvasSwapChain(_device, _zoomWidth, _zoomHeight, _zoomDpi);
            _attachZoomSwapChain(_zoomSwapChain);
        }
    }

    public void ResizeZoom(float width, float height, float dpi)
    {
        float newW = Math.Max(64, width);
        float newH = Math.Max(64, height);
        float newDpi = Math.Max(96, dpi);
        bool unchanged = Math.Abs(newW - _zoomWidth) < 0.5f &&
                         Math.Abs(newH - _zoomHeight) < 0.5f &&
                         Math.Abs(newDpi - _zoomDpi) < 0.1f;
        _zoomWidth = newW;
        _zoomHeight = newH;
        _zoomDpi = newDpi;

        if (_device == null || !_zoomEnabled) return;

        if (_zoomSwapChain == null)
        {
            _zoomSwapChain = new CanvasSwapChain(_device, _zoomWidth, _zoomHeight, _zoomDpi);
            _attachZoomSwapChain(_zoomSwapChain);
        }
        else if (!unchanged)
        {
            _zoomSwapChain.ResizeBuffers(_zoomWidth, _zoomHeight, _zoomDpi);
        }
    }

    public void SetPdfBackground(PdfRenderedTile? tile)
    {
        if (tile == null)
        {
            ClearPdfPages();
            ClearHotRing();
            _tileCache.Clear();
            return;
        }
        SetPdfPageTile(tile.PageIndex, tile, invalidateWorldRect: null);
    }

    public bool HasPdfPageTile(int pageIndex) => _pdfPageCache.ContainsKey(pageIndex);

    public void SetPdfPageTile(int pageIndex, PdfRenderedTile tile, RectD? invalidateWorldRect)
    {
        if (_device == null) return;

        if (_pdfPageCache.TryGetValue(pageIndex, out var existing))
        {
            _pdfLru.Remove(existing.LruNode);
            _pdfCacheBytes -= existing.ByteSize;
            existing.Dispose();
            _pdfPageCache.Remove(pageIndex);
        }

        long newBytes = (long)tile.WidthPx * tile.HeightPx * 4L;
        while ((_pdfPageCache.Count >= MaxPdfCachedPages || (_pdfCacheBytes + newBytes > MaxPdfCacheBytes && _pdfPageCache.Count > 0))
               && _pdfLru.Last != null)
        {
            int victim = _pdfLru.Last.Value;
            _pdfLru.RemoveLast();
            if (_pdfPageCache.TryGetValue(victim, out var vEntry))
            {
                _pdfCacheBytes -= vEntry.ByteSize;
                vEntry.Dispose();
                _pdfPageCache.Remove(victim);
            }
        }

        // Upload to GPU immediately and drop the managed BgraPixels array (no LOH duplication)
        CanvasBitmap bmp = CreatePdfBitmap(_device, tile);
        var node = _pdfLru.AddFirst(pageIndex);
        _pdfPageCache[pageIndex] = new PdfPageCacheEntry
        {
            Bitmap = bmp,
            ByteSize = newBytes,
            LruNode = node
        };
        _pdfCacheBytes += newBytes;

        if (invalidateWorldRect.HasValue && !invalidateWorldRect.Value.IsEmpty)
        {
            InvalidateWorldRect(0, invalidateWorldRect.Value);
        }
        else
        {
            _tileCache.Clear();
        }
    }

    public void ClearPdfPages()
    {
        foreach (var entry in _pdfPageCache.Values)
        {
            entry.Dispose();
        }
        _pdfPageCache.Clear();
        _pdfLru.Clear();
        _pdfCacheBytes = 0;
    }

    public void TrimInactiveCaches()
    {
        _bypassTilePool = true;
        _tileCache.Clear();
        ClearTileTargetPool();
        _bypassTilePool = false;
        ClearPdfPages();
        ClearImageBitmaps();
    }

    private CanvasBitmap? TryGetPdfBitmap(int pageIndex)
    {
        if (!_pdfPageCache.TryGetValue(pageIndex, out var entry))
            return null;

        if (_pdfLru.First != entry.LruNode)
        {
            _pdfLru.Remove(entry.LruNode);
            _pdfLru.AddFirst(entry.LruNode);
        }
        return entry.Bitmap;
    }

    private static CanvasBitmap CreatePdfBitmap(CanvasDevice device, PdfRenderedTile tile) =>
        CanvasBitmap.CreateFromBytes(
            device,
            tile.BgraPixels,
            tile.WidthPx,
            tile.HeightPx,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
            96.0f);

    private void ClearImageBitmaps()
    {
        foreach (var entry in _imageCache.Values)
        {
            entry.Dispose();
        }
        _imageCache.Clear();
        _imageLru.Clear();
        _pendingImageLoads.Clear();
        _imageCacheBytes = 0;
        while (_completedImageLoads.TryDequeue(out var completed))
        {
            try { completed.Bitmap.Dispose(); } catch { }
        }
        while (_failedImageLoads.TryDequeue(out _)) { }
    }

    public bool DrainCompletedImageLoads()
    {
        while (_failedImageLoads.TryDequeue(out var failedPath))
        {
            _pendingImageLoads.Remove(failedPath);
        }

        bool anyLoaded = false;
        while (_completedImageLoads.TryDequeue(out var item))
        {
            _pendingImageLoads.Remove(item.AssetPath);
            if (_device == null || item.DeviceGen != _deviceGeneration)
            {
                try { item.Bitmap.Dispose(); } catch { }
                continue;
            }

            if (_imageCache.TryGetValue(item.AssetPath, out var existing))
            {
                _imageLru.Remove(existing.LruNode);
                _imageCacheBytes -= existing.ByteSize;
                existing.Dispose();
                _imageCache.Remove(item.AssetPath);
            }

            long bytes = Math.Max(4096L, (long)item.Bitmap.SizeInPixels.Width * item.Bitmap.SizeInPixels.Height * 4L);
            while (_imageCacheBytes + bytes > MaxImageCacheBytes && _imageLru.Last != null)
            {
                string victim = _imageLru.Last.Value;
                _imageLru.RemoveLast();
                if (_imageCache.TryGetValue(victim, out var vEntry))
                {
                    _imageCacheBytes -= vEntry.ByteSize;
                    vEntry.Dispose();
                    _imageCache.Remove(victim);
                }
            }

            var node = _imageLru.AddFirst(item.AssetPath);
            _imageCache[item.AssetPath] = new ImageCacheEntry
            {
                Bitmap = item.Bitmap,
                ByteSize = bytes,
                LruNode = node
            };
            _imageCacheBytes += bytes;

            if (!item.Bounds.IsEmpty)
            {
                InvalidateWorldRect(0, item.Bounds);
            }
            else
            {
                _tileCache.Clear();
            }
            anyLoaded = true;
        }
        return anyLoaded;
    }

    private CanvasBitmap? TryGetOrLoadImageBitmap(string? assetPath, RectD worldBounds)
    {
        if (_device == null || string.IsNullOrWhiteSpace(assetPath))
            return null;

        if (_imageCache.TryGetValue(assetPath, out var cached))
        {
            if (_imageLru.First != cached.LruNode)
            {
                _imageLru.Remove(cached.LruNode);
                _imageLru.AddFirst(cached.LruNode);
            }
            return cached.Bitmap;
        }

        if (_pendingImageLoads.Add(assetPath))
        {
            var device = _device;
            int gen = _deviceGeneration;
            string path = assetPath;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        _failedImageLoads.Enqueue(path);
                        return;
                    }
                    var bmp = await CanvasBitmap.LoadAsync(device, path).AsTask().ConfigureAwait(false);
                    _completedImageLoads.Enqueue((path, bmp, gen, worldBounds));
                    _onAsyncAssetReady?.Invoke();
                }
                catch
                {
                    _failedImageLoads.Enqueue(path);
                }
            });
        }

        return null;
    }

    public void InvalidateAllTiles() => _tileCache.Clear();

    public void InvalidateTiles(IEnumerable<TileKey> keys) => _tileCache.InvalidateMany(keys);

    public void InvalidateTiles(HashSet<TileKey> keys) => _tileCache.InvalidateMany(keys);

    public void RepaintOrInvalidateErasedRects(
        int activeLod,
        IReadOnlyList<RectD> erasedWorldRects,
        RTreeIndex spatialIndex,
        PaperTemplate paperTemplate,
        PaperColor paperColor,
        CanvasMode mode,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages,
        IReadOnlyList<CanvasObject>? canvasObjects,
        int activeInfinitePageIndex = 0)
    {
        if (erasedWorldRects.Count == 0) return;

        // Always invalidate all OTHER LOD buckets so no stale adjacent-LOD fallback can ever draw erased ink.
        _dirtyTileScratch.Clear();
        for (int r = 0; r < erasedWorldRects.Count; r++)
        {
            var rect = erasedWorldRects[r];
            if (rect.IsEmpty) continue;
            for (int l = 0; l < LodBuckets.Length; l++)
            {
                int lod = LodBuckets[l];
                if (lod == activeLod) continue;
                TileKey.CollectIntersectingTiles(0, rect, lod, _dirtyTileScratch);
            }
        }
        if (_dirtyTileScratch.Count > 0)
        {
            _tileCache.InvalidateMany(_dirtyTileScratch);
        }

        if (_device == null)
        {
            _dirtyTileScratch.Clear();
            for (int r = 0; r < erasedWorldRects.Count; r++)
            {
                TileKey.CollectIntersectingTiles(0, erasedWorldRects[r], activeLod, _dirtyTileScratch);
            }
            if (_dirtyTileScratch.Count > 0) _tileCache.InvalidateMany(_dirtyTileScratch);
            return;
        }

        double dpiScale = _mainDpi / 96.0;
        float scale = (float)Math.Max(1, activeLod);
        double worldSpan = (double)TileSize / Math.Max(1, activeLod);
        double padWorld = 2.0 / Math.Max(1, activeLod);

        // Union erased rects per cached tile so we open at most ONE drawing session per affected tile.
        _eraseTileUnionScratch.Clear();
        for (int r = 0; r < erasedWorldRects.Count; r++)
        {
            var rawRect = erasedWorldRects[r];
            if (rawRect.IsEmpty) continue;
            var inflated = rawRect.Inflate(padWorld);

            int minTx = (int)Math.Floor(inflated.MinX / worldSpan);
            int maxTx = (int)Math.Floor(inflated.MaxX / worldSpan);
            int minTy = (int)Math.Floor(inflated.MinY / worldSpan);
            int maxTy = (int)Math.Floor(inflated.MaxY / worldSpan);

            for (int ty = minTy; ty <= maxTy; ty++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    var tileKey = new TileKey(0, tx, ty, activeLod);
                    if (!_tileCache.TryPeek(tileKey, out _))
                        continue;

                    var tileWorld = tileKey.GetWorldRect();
                    double cMinX = Math.Max(tileWorld.MinX, inflated.MinX);
                    double cMinY = Math.Max(tileWorld.MinY, inflated.MinY);
                    double cMaxX = Math.Min(tileWorld.MaxX, inflated.MaxX);
                    double cMaxY = Math.Min(tileWorld.MaxY, inflated.MaxY);
                    if (cMaxX <= cMinX || cMaxY <= cMinY) continue;

                    var clipped = RectD.FromMinMax(cMinX, cMinY, cMaxX, cMaxY);
                    if (_eraseTileUnionScratch.TryGetValue(tileKey, out var existing))
                    {
                        _eraseTileUnionScratch[tileKey] = existing.Union(clipped);
                    }
                    else
                    {
                        _eraseTileUnionScratch[tileKey] = clipped;
                    }
                }
            }
        }

        if (_eraseTileUnionScratch.Count == 0) return;

        try
        {
            foreach (var kvp in _eraseTileUnionScratch)
            {
                var tileKey = kvp.Key;
                var unionWorld = kvp.Value;
                if (!_tileCache.TryPeek(tileKey, out var layers))
                    continue;

                var tileWorld = tileKey.GetWorldRect();
                double x0 = Math.Clamp(Math.Floor(((unionWorld.MinX - tileWorld.MinX) * scale) * dpiScale) / dpiScale, 0.0, TileSize);
                double y0 = Math.Clamp(Math.Floor(((unionWorld.MinY - tileWorld.MinY) * scale) * dpiScale) / dpiScale, 0.0, TileSize);
                double x1 = Math.Clamp(Math.Ceiling(((unionWorld.MaxX - tileWorld.MinX) * scale) * dpiScale) / dpiScale, 0.0, TileSize);
                double y1 = Math.Clamp(Math.Ceiling(((unionWorld.MaxY - tileWorld.MinY) * scale) * dpiScale) / dpiScale, 0.0, TileSize);
                if (x1 <= x0 || y1 <= y0) continue;

                double clipArea = (x1 - x0) * (y1 - y0);
                if (clipArea >= TileSize * TileSize * 0.75)
                {
                    _tileCache.Invalidate(tileKey);
                    continue;
                }

                var clipTileRect = new Rect(x0, y0, x1 - x0, y1 - y0);
                var snappedClipWorld = RectD.FromMinMax(
                    tileWorld.MinX + x0 / scale,
                    tileWorld.MinY + y0 / scale,
                    tileWorld.MinX + x1 / scale,
                    tileWorld.MinY + y1 / scale);

                RepaintTileSubRect(
                    layers,
                    tileWorld,
                    snappedClipWorld,
                    clipTileRect,
                    scale,
                    spatialIndex,
                    paperTemplate,
                    paperColor,
                    mode,
                    pageLayouts,
                    pages,
                    canvasObjects,
                    activeInfinitePageIndex);
            }
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            RecoverFromDeviceLost();
        }
    }

    private void RepaintTileSubRect(
        TileLayers layers,
        RectD tileWorld,
        RectD clipWorld,
        Rect clipTileRect,
        float scale,
        RTreeIndex spatialIndex,
        PaperTemplate template,
        PaperColor paperColor,
        CanvasMode mode,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages,
        IReadOnlyList<CanvasObject>? canvasObjects,
        int activeInfinitePageIndex = 0)
    {
        _queryBuffer.Clear();
        spatialIndex.Query(in clipWorld, _queryBuffer);

        bool hasHighlighter = false;
        for (int i = 0; i < _queryBuffer.Count; i++)
        {
            var s = _queryBuffer[i].Stroke;
            if (!s.IsDeleted &&
                (mode != CanvasMode.InfiniteCanvas || s.PageIndex == activeInfinitePageIndex) &&
                s.Tool == StrokeTool.Highlighter)
            {
                hasHighlighter = true;
                break;
            }
        }

        bool hasPdfHighlights = false;
        if (!hasHighlighter && canvasObjects != null)
        {
            for (int i = 0; i < canvasObjects.Count; i++)
            {
                var o = canvasObjects[i];
                if (!o.IsDeleted &&
                    (mode != CanvasMode.InfiniteCanvas || o.PageIndex == activeInfinitePageIndex) &&
                    o.Kind == CanvasObjectKind.PdfHighlight &&
                    o.GetBounds().Intersects(clipWorld))
                {
                    hasPdfHighlights = true;
                    break;
                }
            }
        }

        if ((hasHighlighter || hasPdfHighlights) && _scratchPaper != null && _scratchHighlighter != null)
        {
            using (var pds = _scratchPaper.CreateDrawingSession())
            using (pds.CreateLayer(1.0f, clipTileRect))
            {
                DrawTileBackground(pds, tileWorld, scale, template, paperColor, mode, pageLayouts, pages, clipTileRect, activeInfinitePageIndex);
            }

            using (var hds = _scratchHighlighter.CreateDrawingSession())
            using (hds.CreateLayer(1.0f, clipTileRect))
            {
                hds.FillRectangle(clipTileRect, Color.FromArgb(255, 255, 255, 255));
                if (canvasObjects != null)
                {
                    for (int i = 0; i < canvasObjects.Count; i++)
                    {
                        var o = canvasObjects[i];
                        if (o.IsDeleted || o.Kind != CanvasObjectKind.PdfHighlight) continue;
                        if (mode == CanvasMode.InfiniteCanvas && o.PageIndex != activeInfinitePageIndex) continue;
                        if (!o.GetBounds().Intersects(clipWorld)) continue;
                        DrawPdfHighlightObject(hds, o, tileWorld.MinX, tileWorld.MinY, scale);
                    }
                }
                for (int i = 0; i < _queryBuffer.Count; i++)
                {
                    var s = _queryBuffer[i].Stroke;
                    if (s.IsDeleted || s.Tool != StrokeTool.Highlighter) continue;
                    if (mode == CanvasMode.InfiniteCanvas && s.PageIndex != activeInfinitePageIndex) continue;
                    DrawStroke(hds, s, tileWorld.MinX, tileWorld.MinY, scale);
                }
            }

            using var cds = layers.CompositeLayer.CreateDrawingSession();
            using (cds.CreateLayer(1.0f, clipTileRect))
            {
                using var blend = new BlendEffect
                {
                    Background = _scratchPaper,
                    Foreground = _scratchHighlighter,
                    Mode = BlendEffectMode.Multiply
                };
                cds.Antialiasing = CanvasAntialiasing.Aliased;
                cds.DrawImage(blend, clipTileRect, clipTileRect, 1.0f, CanvasImageInterpolation.NearestNeighbor);
                cds.Antialiasing = CanvasAntialiasing.Antialiased;

                DrawTileCanvasObjects(cds, canvasObjects, tileWorld, scale, aboveInk: false, mode, activeInfinitePageIndex);
                for (int i = 0; i < _queryBuffer.Count; i++)
                {
                    var s = _queryBuffer[i].Stroke;
                    if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || _hotStrokeIds.Contains(s.Id)) continue;
                    if (mode == CanvasMode.InfiniteCanvas && s.PageIndex != activeInfinitePageIndex) continue;
                    DrawStroke(cds, s, tileWorld.MinX, tileWorld.MinY, scale);
                }
                DrawTileCanvasObjects(cds, canvasObjects, tileWorld, scale, aboveInk: true, mode, activeInfinitePageIndex);
            }
        }
        else
        {
            using var cds = layers.CompositeLayer.CreateDrawingSession();
            using (cds.CreateLayer(1.0f, clipTileRect))
            {
                DrawTileBackground(cds, tileWorld, scale, template, paperColor, mode, pageLayouts, pages, clipTileRect, activeInfinitePageIndex);
                DrawTileCanvasObjects(cds, canvasObjects, tileWorld, scale, aboveInk: false, mode, activeInfinitePageIndex);
                for (int i = 0; i < _queryBuffer.Count; i++)
                {
                    var s = _queryBuffer[i].Stroke;
                    if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || _hotStrokeIds.Contains(s.Id)) continue;
                    if (mode == CanvasMode.InfiniteCanvas && s.PageIndex != activeInfinitePageIndex) continue;
                    DrawStroke(cds, s, tileWorld.MinX, tileWorld.MinY, scale);
                }
                DrawTileCanvasObjects(cds, canvasObjects, tileWorld, scale, aboveInk: true, mode, activeInfinitePageIndex);
            }
        }
    }

    public void InvalidateWorldRect(int pageIndex, RectD worldRect)
    {
        if (worldRect.IsEmpty) return;
        _dirtyTileScratch.Clear();
        for (int i = 0; i < LodBuckets.Length; i++)
        {
            TileKey.CollectIntersectingTiles(pageIndex, worldRect, LodBuckets[i], _dirtyTileScratch);
        }
        if (_dirtyTileScratch.Count > 0)
        {
            _tileCache.InvalidateMany(_dirtyTileScratch);
        }
    }

    public bool IsHotStroke(Guid strokeId) => _hotStrokeIds.Contains(strokeId);

    public void PromoteToHotRing(Stroke stroke)
    {
        if (stroke.IsDeleted || _hotStrokeIds.Contains(stroke.Id))
            return;

        if (_device == null || stroke.Tool == StrokeTool.Highlighter)
        {
            InvalidateWorldRect(0, stroke.Bounds);
            return;
        }

        if (stroke.IsGeometricShape)
        {
            var geoPath = BuildLocalGeometricPath(stroke, out bool isClosed);
            if (geoPath == null)
            {
                InvalidateWorldRect(0, stroke.Bounds);
                return;
            }

            _hotStrokes.Add(new HotStrokeEntry
            {
                Stroke = stroke,
                LocalGeometry = geoPath,
                FillGeometry = null,
                Color = ComputeStrokeColor(stroke),
                FillColor = stroke.FillColorArgb != 0 ? ArgbToColor(stroke.FillColorArgb) : default,
                IsGeometricShape = true,
                IsClosedGeometric = isClosed
            });
            _hotStrokeIds.Add(stroke.Id);

            if (_hotStrokes.Count > MaxHotStrokes)
            {
                FlushOldestHotStrokes(HotBakeBatchSize);
            }
            return;
        }

        var geom = BuildLocalStrokeGeometry(stroke);
        if (geom == null)
        {
            InvalidateWorldRect(0, stroke.Bounds);
            return;
        }

        CanvasGeometry? fillGeom = stroke.FillColorArgb != 0 ? BuildLocalFillGeometry(stroke) : null;
        CanvasCachedGeometry? cachedFill = CanvasCachedGeometry.CreateFill(geom);

        _hotStrokes.Add(new HotStrokeEntry
        {
            Stroke = stroke,
            LocalGeometry = geom,
            CachedFillGeometry = cachedFill,
            FillGeometry = fillGeom,
            Color = ComputeStrokeColor(stroke),
            FillColor = stroke.FillColorArgb != 0 ? ArgbToColor(stroke.FillColorArgb) : default
        });
        _hotStrokeIds.Add(stroke.Id);

        if (_hotStrokes.Count > MaxHotStrokes)
        {
            FlushOldestHotStrokes(HotBakeBatchSize);
        }
    }

    public void FlushOldestHotStrokes(int count = HotBakeBatchSize)
    {
        int toEvict = Math.Min(count, _hotStrokes.Count);
        if (toEvict <= 0) return;

        _dirtyTileScratch.Clear();
        for (int i = 0; i < toEvict; i++)
        {
            var entry = _hotStrokes[i];
            _hotStrokeIds.Remove(entry.Stroke.Id);
            if (!entry.Stroke.IsDeleted && !entry.Stroke.Bounds.IsEmpty)
            {
                for (int l = 0; l < LodBuckets.Length; l++)
                {
                    TileKey.CollectIntersectingTiles(0, entry.Stroke.Bounds, LodBuckets[l], _dirtyTileScratch);
                }
            }
        }

        bool recovered = false;
        try
        {
            if (_dirtyTileScratch.Count > 0)
            {
                foreach (var key in _dirtyTileScratch)
                {
                    if (!_tileCache.TryPeek(key, out var layers))
                        continue;

                    if (layers.HasAboveInkObjects)
                    {
                        _tileCache.Invalidate(key);
                        continue;
                    }

                    // Incrementally composite evicted hot strokes onto the already-cached tile
                    // in exact FIFO Z-order, avoiding full 1,000-stroke tile re-rasterization.
                    var tileWorld = key.GetWorldRect();
                    float scale = (float)key.LodBucket;
                    using var cds = layers.CompositeLayer.CreateDrawingSession();
                    for (int i = 0; i < toEvict; i++)
                    {
                        var entry = _hotStrokes[i];
                        if (entry.Stroke.IsDeleted || !entry.Stroke.Bounds.Intersects(tileWorld))
                            continue;

                        float tx = (float)((entry.Stroke.OriginX - tileWorld.MinX) * scale);
                        float ty = (float)((entry.Stroke.OriginY - tileWorld.MinY) * scale);
                        cds.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(tx, ty);

                        if (entry.IsGeometricShape)
                        {
                            if (entry.Stroke.FillColorArgb != 0 && entry.IsClosedGeometric)
                            {
                                cds.FillGeometry(entry.LocalGeometry, entry.FillColor);
                            }
                            cds.DrawGeometry(
                                entry.LocalGeometry,
                                entry.Color,
                                entry.Stroke.BaseWidth,
                                entry.IsClosedGeometric ? _geometricClosedStrokeStyle : _geometricOpenStrokeStyle);
                        }
                        else
                        {
                            if (entry.FillGeometry != null)
                            {
                                cds.FillGeometry(entry.FillGeometry, entry.FillColor);
                            }
                            cds.FillGeometry(entry.LocalGeometry, entry.Color);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            recovered = true;
            RecoverFromDeviceLost();
            return;
        }
        finally
        {
            if (!recovered && _hotStrokes.Count >= toEvict)
            {
                for (int i = 0; i < toEvict; i++)
                {
                    _hotStrokes[i].Dispose();
                }
                _hotStrokes.RemoveRange(0, toEvict);
            }
        }
    }

    public bool RemoveFromHotRing(Guid strokeId)
    {
        if (!_hotStrokeIds.Remove(strokeId))
            return false;

        for (int i = 0; i < _hotStrokes.Count; i++)
        {
            if (_hotStrokes[i].Stroke.Id == strokeId)
            {
                _hotStrokes[i].Dispose();
                _hotStrokes.RemoveAt(i);
                return true;
            }
        }
        return true;
    }

    public int RemoveFromHotRing(IEnumerable<Guid> strokeIds)
    {
        int removed = 0;
        foreach (var id in strokeIds)
        {
            if (RemoveFromHotRing(id)) removed++;
        }
        return removed;
    }

    public void ClearHotRing()
    {
        for (int i = 0; i < _hotStrokes.Count; i++)
        {
            _hotStrokes[i].Dispose();
        }
        _hotStrokes.Clear();
        _hotStrokeIds.Clear();
    }

    private void ClearWetFrozenChunks()
    {
        for (int i = 0; i < _wetFrozenChunks.Count; i++)
        {
            _wetFrozenChunks[i].Dispose();
        }
        _wetFrozenChunks.Clear();
        _wetStrokeId = Guid.Empty;
        _wetStrokeRevision = -1;
        _wetFrozenUpToIndex = 0;
    }

    public bool RecoverFromDeviceLost()
    {
        try
        {
            RecreateDeviceAndSwapChains();
            return IsDeviceReady;
        }
        catch
        {
            return false;
        }
    }

    private void RecreateDeviceAndSwapChains()
    {
        _deviceGeneration++;
        ClearWetFrozenChunks();
        ClearHotRing();
        _bypassTilePool = true;
        _tileCache.Clear();
        ClearTileTargetPool();
        _bypassTilePool = false;
        ClearImageBitmaps();
        ClearPdfPages();
        _scratchPaper?.Dispose();
        _scratchPaper = null;
        _scratchHighlighter?.Dispose();
        _scratchHighlighter = null;

        if (_mainSwapChain != null)
        {
            _attachMainSwapChain(null);
        }
        if (_zoomSwapChain != null)
        {
            _attachZoomSwapChain(null);
        }

        _mainSwapChain?.Dispose();
        _mainSwapChain = null;
        _zoomSwapChain?.Dispose();
        _zoomSwapChain = null;
        _device?.Dispose();
        _device = null;

        _device = new CanvasDevice(forceSoftwareRenderer: false);
        _scratchPaper = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
        _scratchHighlighter = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
        _onDeviceRecreated?.Invoke();

        _mainSwapChain = new CanvasSwapChain(_device, _mainWidth, _mainHeight, _mainDpi);
        using (var ds = _mainSwapChain.CreateDrawingSession(_backdropColor)) { }
        _mainSwapChain.Present(0);
        _attachMainSwapChain(_mainSwapChain);

        if (_zoomEnabled && _zoomWidth > 0 && _zoomHeight > 0)
        {
            _zoomSwapChain = new CanvasSwapChain(_device, _zoomWidth, _zoomHeight, _zoomDpi);
            _attachZoomSwapChain(_zoomSwapChain);
        }
    }

    public void RenderMainFrame(
        ViewportCamera camera,
        RTreeIndex spatialIndex,
        WetStrokeBuffer? wetStroke,
        PaperTemplate paperTemplate,
        RectD? zoomWindowWorldRect = null,
        PaperColor paperColor = PaperColor.White,
        IReadOnlyList<PageLayoutRect>? pageLayouts = null,
        IReadOnlyList<PageModel>? pages = null,
        IReadOnlyList<CanvasObject>? canvasObjects = null,
        LassoOverlayState? lassoOverlay = null,
        IReadOnlyList<RectD>? pdfTextSelectionRects = null,
        LaserOverlayState? laserOverlay = null,
        RulerState? rulerOverlay = null,
        BinderTabOverlayState? binderTabOverlay = null,
        int activeInfinitePageIndex = 0)
    {
        HasPendingTileWork = false;
        if (_device == null || _mainSwapChain == null) return;
        RenderToSwapChain(
            _mainSwapChain, camera, spatialIndex, wetStroke, paperTemplate, paperColor,
            pageLayouts, pages, canvasObjects, zoomWindowWorldRect, showAutoAdvanceZone: false,
            lassoOverlay, pdfTextSelectionRects, laserOverlay, rulerOverlay, binderTabOverlay,
            activeInfinitePageIndex);
    }

    public void RenderZoomFrame(
        ViewportCamera zoomCamera,
        RTreeIndex spatialIndex,
        WetStrokeBuffer? wetStroke,
        PaperTemplate paperTemplate,
        PaperColor paperColor = PaperColor.White,
        IReadOnlyList<PageLayoutRect>? pageLayouts = null,
        IReadOnlyList<PageModel>? pages = null,
        bool showAutoAdvanceZone = true,
        IReadOnlyList<CanvasObject>? canvasObjects = null,
        int activeInfinitePageIndex = 0)
    {
        if (_device == null || _zoomSwapChain == null) return;
        RenderToSwapChain(
            _zoomSwapChain, zoomCamera, spatialIndex, wetStroke, paperTemplate, paperColor,
            pageLayouts, pages, canvasObjects, zoomBoxOverlay: null, showAutoAdvanceZone,
            lassoOverlay: null, pdfTextSelectionRects: null, laserOverlay: null, rulerOverlay: null,
            binderTabOverlay: null, activeInfinitePageIndex);
    }

    private void RenderToSwapChain(
        CanvasSwapChain swapChain,
        ViewportCamera camera,
        RTreeIndex spatialIndex,
        WetStrokeBuffer? wetStroke,
        PaperTemplate paperTemplate,
        PaperColor paperColor,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages,
        IReadOnlyList<CanvasObject>? canvasObjects,
        RectD? zoomBoxOverlay,
        bool showAutoAdvanceZone,
        LassoOverlayState? lassoOverlay,
        IReadOnlyList<RectD>? pdfTextSelectionRects,
        LaserOverlayState? laserOverlay,
        RulerState? rulerOverlay,
        BinderTabOverlayState? binderTabOverlay,
        int activeInfinitePageIndex = 0)
    {
        var deskClear = _backdropColor;

        try
        {
            using var ds = swapChain.CreateDrawingSession(deskClear);
            int lod = camera.GetDiscreteLodBucket();
            var visibleWorld = camera.GetVisibleWorldRect();
            double dpiScale = swapChain.Dpi / 96.0;
            bool isOneToOne = Math.Abs(camera.Zoom / lod - 1.0) < 1e-4;
            var fullTileSrcRect = new Rect(0, 0, TileSize, TileSize);

            // Disable per-primitive antialiasing while blitting contiguous physical-pixel-snapped tiles
            // to prevent edge-conflation dark seams at 512-DIP tile boundaries.
            ds.Antialiasing = CanvasAntialiasing.Aliased;
            long tileBudgetStart = Stopwatch.GetTimestamp();
            int tilesBuiltThisFrame = 0;

            if (!visibleWorld.IsEmpty)
            {
                double worldSpan = (double)TileSize / Math.Max(1, lod);
                int minTx = (int)Math.Floor(visibleWorld.MinX / worldSpan);
                int maxTx = (int)Math.Floor(visibleWorld.MaxX / worldSpan);
                int minTy = (int)Math.Floor(visibleWorld.MinY / worldSpan);
                int maxTy = (int)Math.Floor(visibleWorld.MaxY / worldSpan);

                for (int ty = minTy; ty <= maxTy; ty++)
                {
                    for (int tx = minTx; tx <= maxTx; tx++)
                    {
                        var tileKey = new TileKey(0, tx, ty, lod);
                        var tileWorld = tileKey.GetWorldRect();
                        var dest = TileLayoutMath.ComputeContiguousTileDestRect(
                            tileWorld, camera.WorldX, camera.WorldY, camera.Zoom, dpiScale);
                        var destRect = new Rect(dest.X, dest.Y, dest.Width, dest.Height);

                        if (!_tileCache.TryGet(tileKey, out var layers))
                        {
                            bool withinBudget = (Stopwatch.GetTimestamp() - tileBudgetStart) < TileBudgetTicks;
                            if (withinBudget || tilesBuiltThisFrame == 0)
                            {
                                layers = BuildTile(tileKey, spatialIndex, paperTemplate, paperColor, camera.Mode, pageLayouts, pages, canvasObjects, activeInfinitePageIndex);
                                _tileCache.Put(tileKey, layers, BytesPerCompositeTile);
                                tilesBuiltThisFrame++;
                            }
                            else
                            {
                                HasPendingTileWork = true;
                                TryDrawFallbackTile(ds, tileKey, destRect, fullTileSrcRect);
                                continue;
                            }
                        }

                        var interp = isOneToOne
                            ? CanvasImageInterpolation.NearestNeighbor
                            : CanvasImageInterpolation.Linear;
                        ds.DrawImage(layers.CompositeLayer, destRect, fullTileSrcRect, 1.0f, interp);
                    }
                }
            }
            ds.Antialiasing = CanvasAntialiasing.Antialiased;

            // Hot Vector Ring: identical analytical vector path to wet ink (0-pixel-diff on pen-up)
            for (int i = 0; i < _hotStrokes.Count; i++)
            {
                var entry = _hotStrokes[i];
                if (entry.Stroke.IsDeleted || !visibleWorld.Intersects(entry.Stroke.Bounds))
                    continue;

                if (entry.IsGeometricShape)
                {
                    if (entry.Stroke.FillColorArgb != 0 && entry.IsClosedGeometric)
                    {
                        DrawLocalGeometry(ds, entry.LocalGeometry, entry.Stroke.OriginX, entry.Stroke.OriginY, entry.FillColor, camera);
                    }
                    DrawLocalStrokedGeometry(
                        ds,
                        entry.LocalGeometry,
                        entry.Stroke.OriginX,
                        entry.Stroke.OriginY,
                        entry.Color,
                        entry.Stroke.BaseWidth,
                        entry.IsClosedGeometric ? _geometricClosedStrokeStyle : _geometricOpenStrokeStyle,
                        camera);
                }
                else
                {
                    if (entry.FillGeometry != null)
                    {
                        DrawLocalGeometry(ds, entry.FillGeometry, entry.Stroke.OriginX, entry.Stroke.OriginY, entry.FillColor, camera);
                    }
                    if (entry.CachedFillGeometry != null && camera.Zoom <= 1.5)
                    {
                        DrawLocalCachedGeometry(ds, entry.CachedFillGeometry, entry.Stroke.OriginX, entry.Stroke.OriginY, entry.Color, camera);
                    }
                    else
                    {
                        DrawLocalGeometry(ds, entry.LocalGeometry, entry.Stroke.OriginX, entry.Stroke.OriginY, entry.Color, camera);
                    }
                }
            }

            // Wet Active-Stroke Overlay: O(1) incremental chunked geometry per frame
            RenderWetStroke(ds, camera, wetStroke);

            // Restore identity transform before drawing transient overlays
            ds.Transform = Matrix3x2.Identity;

            // Zero-lag Binder Divider Tabs locked to bottom-left edge of every visible page (FixedPages + Edit mode)
            if (binderTabOverlay != null && camera.Mode == CanvasMode.FixedPages && pageLayouts != null && pageLayouts.Count > 0)
            {
                DrawBinderTabs(ds, camera, dpiScale, pageLayouts, binderTabOverlay);
            }

            // PDF Native Text Selection overlay
            if (pdfTextSelectionRects != null && pdfTextSelectionRects.Count > 0)
            {
                var selColor = Color.FromArgb(84, 37, 99, 235);
                for (int i = 0; i < pdfTextSelectionRects.Count; i++)
                {
                    var r = pdfTextSelectionRects[i];
                    if (!visibleWorld.Intersects(r)) continue;
                    var tl = camera.WorldToScreen(r.MinX, r.MinY);
                    var br = camera.WorldToScreen(r.MaxX, r.MaxY);
                    ds.FillRectangle(new Rect(tl.X, tl.Y, Math.Max(2, br.X - tl.X), Math.Max(2, br.Y - tl.Y)), selColor);
                }
            }

            // Lasso Overlay (marching-ants loop + selection bounding box + resize & rotate handles)
            if (lassoOverlay != null)
            {
                DrawLassoOverlay(ds, camera, lassoOverlay);
            }

            // Laser Pointer Overlay (Dot + decaying Trail)
            if (laserOverlay != null)
            {
                DrawLaserOverlay(ds, camera, laserOverlay);
            }

            // On-Screen Ruler & Protractor Overlay
            if (rulerOverlay != null && rulerOverlay.IsVisible)
            {
                DrawRulerOverlay(ds, camera, rulerOverlay);
            }

            // Optional Zoom Window indicator box on main canvas
            if (zoomBoxOverlay.HasValue && !zoomBoxOverlay.Value.IsEmpty)
            {
                var z = zoomBoxOverlay.Value;
                Vector2 tl = camera.WorldToScreen(z.MinX, z.MinY);
                Vector2 br = camera.WorldToScreen(z.MaxX, z.MaxY);
                var rect = new Rect(tl.X, tl.Y, Math.Max(4, br.X - tl.X), Math.Max(4, br.Y - tl.Y));
                ds.DrawRectangle(rect, Color.FromArgb(220, 37, 99, 235), 2.0f);
            }

            // Blue Auto-Advance guide zone on the right 30% of the Zoom Window
            if (showAutoAdvanceZone)
            {
                float zoneX = (float)(camera.ViewportWidthDip * 0.70);
                float zoneW = (float)(camera.ViewportWidthDip * 0.30);
                float zoneH = (float)camera.ViewportHeightDip;
                ds.FillRectangle(zoneX, 0, zoneW, zoneH, Color.FromArgb(26, 37, 99, 235));
                ds.DrawLine(zoneX, 0, zoneX, zoneH, Color.FromArgb(140, 37, 99, 235), 1.5f);
            }
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            RecoverFromDeviceLost();
            return;
        }

        try
        {
            swapChain.Present(syncInterval: 0);
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            RecoverFromDeviceLost();
        }
    }

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        int r = a % b;
        if (r != 0 && a < 0) q--;
        return q;
    }

    private bool TryDrawFallbackTile(CanvasDrawingSession ds, TileKey missingKey, Rect destRect, Rect fullTileSrcRect)
    {
        int lod = missingKey.LodBucket;

        // 1. Coarser parent fallback (zooming in: prefer nearest coarser LOD first, e.g. 2 before 1 for lod=4)
        for (int i = LodBuckets.Length - 1; i >= 0; i--)
        {
            int coarseLod = LodBuckets[i];
            if (coarseLod >= lod) continue;

            int ratio = lod / coarseLod;
            int parentTx = FloorDiv(missingKey.TileX, ratio);
            int parentTy = FloorDiv(missingKey.TileY, ratio);
            var parentKey = new TileKey(missingKey.PageIndex, parentTx, parentTy, coarseLod);
            if (_tileCache.TryPeek(parentKey, out var parentLayers))
            {
                double sub = (double)TileSize / ratio;
                double srcX = (missingKey.TileX - parentTx * ratio) * sub;
                double srcY = (missingKey.TileY - parentTy * ratio) * sub;
                var srcRect = new Rect(srcX, srcY, sub, sub);
                ds.DrawImage(parentLayers.CompositeLayer, destRect, srcRect, 1.0f, CanvasImageInterpolation.Linear);
                return true;
            }
        }

        // 2. Finer children fallback (zooming out: prefer nearest finer LOD first, e.g. 2 before 4 for lod=1)
        for (int i = 0; i < LodBuckets.Length; i++)
        {
            int fineLod = LodBuckets[i];
            if (fineLod <= lod) continue;

            int ratio = fineLod / lod;
            double childW = destRect.Width / ratio;
            double childH = destRect.Height / ratio;
            int baseChildTx = missingKey.TileX * ratio;
            int baseChildTy = missingKey.TileY * ratio;
            bool drewAny = false;

            for (int dy = 0; dy < ratio; dy++)
            {
                for (int dx = 0; dx < ratio; dx++)
                {
                    var childKey = new TileKey(missingKey.PageIndex, baseChildTx + dx, baseChildTy + dy, fineLod);
                    if (_tileCache.TryPeek(childKey, out var childLayers))
                    {
                        var childDest = new Rect(
                            destRect.X + dx * childW,
                            destRect.Y + dy * childH,
                            childW,
                            childH);
                        ds.DrawImage(childLayers.CompositeLayer, childDest, fullTileSrcRect, 1.0f, CanvasImageInterpolation.Linear);
                        drewAny = true;
                    }
                }
            }

            if (drewAny) return true;
        }

        return false;
    }

    private TileLayers BuildTile(
        TileKey key,
        RTreeIndex spatialIndex,
        PaperTemplate template,
        PaperColor paperColor,
        CanvasMode mode,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages,
        IReadOnlyList<CanvasObject>? canvasObjects,
        int activeInfinitePageIndex = 0)
    {
        var composite = _tileTargetPool.Count > 0
            ? _tileTargetPool.Pop()
            : new CanvasRenderTarget(_device!, TileSize, TileSize, _mainDpi);
        var worldRect = key.GetWorldRect();
        float scale = (float)key.LodBucket;

        _queryBuffer.Clear();
        spatialIndex.Query(in worldRect, _queryBuffer);

        bool hasHighlighter = false;
        for (int i = 0; i < _queryBuffer.Count; i++)
        {
            var s = _queryBuffer[i].Stroke;
            if (!s.IsDeleted &&
                (mode != CanvasMode.InfiniteCanvas || s.PageIndex == activeInfinitePageIndex) &&
                s.Tool == StrokeTool.Highlighter)
            {
                hasHighlighter = true;
                break;
            }
        }

        bool hasPdfHighlights = false;
        bool hasAboveInkObjects = false;
        if (canvasObjects != null)
        {
            for (int i = 0; i < canvasObjects.Count; i++)
            {
                var o = canvasObjects[i];
                if (o.IsDeleted) continue;
                if (mode == CanvasMode.InfiniteCanvas && o.PageIndex != activeInfinitePageIndex) continue;
                if (o.Kind == CanvasObjectKind.Tape && o.GetBounds().Intersects(worldRect))
                {
                    hasAboveInkObjects = true;
                }
                else if (!hasHighlighter && !hasPdfHighlights && o.Kind == CanvasObjectKind.PdfHighlight && o.GetBounds().Intersects(worldRect))
                {
                    hasPdfHighlights = true;
                }
            }
        }

        if ((hasHighlighter || hasPdfHighlights) && _scratchPaper != null && _scratchHighlighter != null)
        {
            using (var pds = _scratchPaper.CreateDrawingSession())
            {
                DrawTileBackground(pds, worldRect, scale, template, paperColor, mode, pageLayouts, pages, clipTileRect: null, activeInfinitePageIndex);
            }

            using (var hds = _scratchHighlighter.CreateDrawingSession())
            {
                hds.Clear(Color.FromArgb(255, 255, 255, 255));
                if (canvasObjects != null)
                {
                    for (int i = 0; i < canvasObjects.Count; i++)
                    {
                        var o = canvasObjects[i];
                        if (o.IsDeleted || o.Kind != CanvasObjectKind.PdfHighlight) continue;
                        if (mode == CanvasMode.InfiniteCanvas && o.PageIndex != activeInfinitePageIndex) continue;
                        if (!o.GetBounds().Intersects(worldRect)) continue;
                        DrawPdfHighlightObject(hds, o, worldRect.MinX, worldRect.MinY, scale);
                    }
                }
                for (int i = 0; i < _queryBuffer.Count; i++)
                {
                    var s = _queryBuffer[i].Stroke;
                    if (s.IsDeleted || s.Tool != StrokeTool.Highlighter) continue;
                    if (mode == CanvasMode.InfiniteCanvas && s.PageIndex != activeInfinitePageIndex) continue;
                    DrawStroke(hds, s, worldRect.MinX, worldRect.MinY, scale);
                }
            }

            using var cds = composite.CreateDrawingSession();
            using var blend = new BlendEffect
            {
                Background = _scratchPaper,
                Foreground = _scratchHighlighter,
                Mode = BlendEffectMode.Multiply
            };
            cds.DrawImage(blend);

            DrawTileCanvasObjects(cds, canvasObjects, worldRect, scale, aboveInk: false, mode, activeInfinitePageIndex);
            for (int i = 0; i < _queryBuffer.Count; i++)
            {
                var s = _queryBuffer[i].Stroke;
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || _hotStrokeIds.Contains(s.Id)) continue;
                if (mode == CanvasMode.InfiniteCanvas && s.PageIndex != activeInfinitePageIndex) continue;
                DrawStroke(cds, s, worldRect.MinX, worldRect.MinY, scale);
            }
            DrawTileCanvasObjects(cds, canvasObjects, worldRect, scale, aboveInk: true, mode, activeInfinitePageIndex);
        }
        else
        {
            using var cds = composite.CreateDrawingSession();
            DrawTileBackground(cds, worldRect, scale, template, paperColor, mode, pageLayouts, pages, clipTileRect: null, activeInfinitePageIndex);
            DrawTileCanvasObjects(cds, canvasObjects, worldRect, scale, aboveInk: false, mode, activeInfinitePageIndex);
            for (int i = 0; i < _queryBuffer.Count; i++)
            {
                var s = _queryBuffer[i].Stroke;
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || _hotStrokeIds.Contains(s.Id)) continue;
                if (mode == CanvasMode.InfiniteCanvas && s.PageIndex != activeInfinitePageIndex) continue;
                DrawStroke(cds, s, worldRect.MinX, worldRect.MinY, scale);
            }
            DrawTileCanvasObjects(cds, canvasObjects, worldRect, scale, aboveInk: true, mode, activeInfinitePageIndex);
        }

        return new TileLayers
        {
            CompositeLayer = composite,
            HasAboveInkObjects = hasAboveInkObjects
        };
    }

    private void DrawTileBackground(
        CanvasDrawingSession ds,
        RectD worldRect,
        float scale,
        PaperTemplate defaultTemplate,
        PaperColor defaultPaperColor,
        CanvasMode mode,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages,
        Rect? clipTileRect = null,
        int activeInfinitePageIndex = 0)
    {
        if (mode == CanvasMode.FixedPages && pageLayouts != null && pageLayouts.Count > 0)
        {
            var deskBg = _backdropColor;
            if (clipTileRect.HasValue)
                ds.FillRectangle(clipTileRect.Value, deskBg);
            else
                ds.Clear(deskBg);

            for (int i = 0; i < pageLayouts.Count; i++)
            {
                var pl = pageLayouts[i];
                var shadowCheck = pl.WorldRect.Inflate(10.0);
                if (!worldRect.Intersects(shadowCheck)) continue;

                float px = (float)((pl.WorldRect.MinX - worldRect.MinX) * scale);
                float py = (float)((pl.WorldRect.MinY - worldRect.MinY) * scale);
                float pw = (float)(pl.WorldRect.Width * scale);
                float ph = (float)(pl.WorldRect.Height * scale);
                var pageRectLocal = new Rect(px, py, pw, ph);

                // Subtle drop shadow under each page
                var shadowRect = new Rect(px + 3f * scale, py + 4f * scale, pw, ph);
                ds.FillRectangle(shadowRect, Color.FromArgb(28, 15, 23, 42));

                var pageModel = (pages != null && i < pages.Count) ? pages[i] : null;
                var pageColor = pageModel?.PaperColor ?? defaultPaperColor;
                var pageTemplate = pageModel?.Template ?? defaultTemplate;

                using (ds.CreateLayer(1.0f, pageRectLocal))
                {
                    ds.FillRectangle(pageRectLocal, GetPaperFillColor(pageColor));

                    int pdfPageIdx = pageModel?.PdfPageIndex ?? pl.PageIndex;
                    var pdfBmp = TryGetPdfBitmap(pdfPageIdx);
                    if (pdfBmp != null)
                    {
                        ds.DrawImage(pdfBmp, pageRectLocal);
                    }
                    else
                    {
                        DrawPaperTemplate(ds, worldRect, pl.WorldRect, scale, pageTemplate, pageColor, mode);
                    }
                }

                // Crisp page border
                var borderCol = pageColor == PaperColor.Dark
                    ? Color.FromArgb(80, 148, 163, 184)
                    : Color.FromArgb(45, 15, 23, 42);
                ds.DrawRectangle(pageRectLocal, borderCol, 1.0f);
            }
            return;
        }

        // InfiniteCanvas or fallback single-surface mode
        PageModel? activePage = (pages != null && activeInfinitePageIndex >= 0 && activeInfinitePageIndex < pages.Count)
            ? pages[activeInfinitePageIndex]
            : (pages != null && pages.Count > 0 ? pages[0] : null);
        var activePaperColor = activePage?.PaperColor ?? defaultPaperColor;
        var activeTemplate = activePage?.Template ?? defaultTemplate;

        var paperFill = GetPaperFillColor(activePaperColor);
        if (clipTileRect.HasValue)
            ds.FillRectangle(clipTileRect.Value, paperFill);
        else
            ds.Clear(paperFill);

        CanvasBitmap? activePdf = activePage?.PdfPageIndex is int pdfIdx
            ? TryGetPdfBitmap(pdfIdx)
            : null;
        if (activePdf != null)
        {
            double pdfW = activePage!.EffectiveWidth;
            double pdfH = activePage.EffectiveHeight;
            var pdfWorld = new RectD(0, 0, pdfW, pdfH);
            if (worldRect.Intersects(pdfWorld))
            {
                float dx = (float)((0.0 - worldRect.MinX) * scale);
                float dy = (float)((0.0 - worldRect.MinY) * scale);
                var dest = new Rect(dx, dy, pdfW * scale, pdfH * scale);
                ds.DrawImage(activePdf, dest);
            }
        }
        else
        {
            DrawPaperTemplate(ds, worldRect, worldRect, scale, activeTemplate, activePaperColor, mode);
        }
    }

    private static Color GetPaperFillColor(PaperColor color) => color switch
    {
        PaperColor.Cream => Color.FromArgb(255, 253, 248, 236),
        PaperColor.Dark => Color.FromArgb(255, 30, 36, 48),
        _ => Color.FromArgb(255, 255, 255, 255)
    };

    private static Color GetPaperLineColor(PaperColor color) => color switch
    {
        PaperColor.Cream => Color.FromArgb(255, 226, 217, 198),
        PaperColor.Dark => Color.FromArgb(255, 51, 65, 85),
        _ => Color.FromArgb(255, 226, 232, 240)
    };

    private static Color GetPaperMarginColor(PaperColor color) => color switch
    {
        PaperColor.Dark => Color.FromArgb(140, 248, 113, 113),
        _ => Color.FromArgb(160, 248, 113, 113)
    };

    private static void DrawPaperTemplate(
        CanvasDrawingSession ds,
        RectD tileWorldRect,
        RectD pageWorldRect,
        float scale,
        PaperTemplate template,
        PaperColor paperColor,
        CanvasMode mode)
    {
        if (template == PaperTemplate.Blank) return;

        var lineColor = GetPaperLineColor(paperColor);
        var marginColor = GetPaperMarginColor(paperColor);

        if (template == PaperTemplate.Ruled)
        {
            const double spacing = 32.0;
            double originY = mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0;
            double firstY = originY + Math.Floor((tileWorldRect.MinY - originY) / spacing) * spacing;
            for (double y = firstY; y <= tileWorldRect.MaxY; y += spacing)
            {
                if (mode == CanvasMode.FixedPages && y < pageWorldRect.MinY + 48.0) continue;
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }
            if (mode == CanvasMode.FixedPages)
            {
                float marginX = (float)((pageWorldRect.MinX + 64.0 - tileWorldRect.MinX) * scale);
                if (marginX >= 0 && marginX <= TileSize)
                {
                    ds.DrawLine(marginX, 0, marginX, TileSize, marginColor, 1.0f);
                }
            }
        }
        else if (template == PaperTemplate.Grid)
        {
            const double spacing = 28.0;
            double ox = mode == CanvasMode.FixedPages ? pageWorldRect.MinX : 0.0;
            double oy = mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0;
            double firstX = ox + Math.Floor((tileWorldRect.MinX - ox) / spacing) * spacing;
            double firstY = oy + Math.Floor((tileWorldRect.MinY - oy) / spacing) * spacing;
            for (double x = firstX; x <= tileWorldRect.MaxX; x += spacing)
            {
                float sx = (float)((x - tileWorldRect.MinX) * scale);
                ds.DrawLine(sx, 0, sx, TileSize, lineColor, 1.0f);
            }
            for (double y = firstY; y <= tileWorldRect.MaxY; y += spacing)
            {
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }
        }
        else if (template == PaperTemplate.Dotted)
        {
            const double spacing = 28.0;
            double ox = mode == CanvasMode.FixedPages ? pageWorldRect.MinX : 0.0;
            double oy = mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0;
            double firstX = ox + Math.Floor((tileWorldRect.MinX - ox) / spacing) * spacing;
            double firstY = oy + Math.Floor((tileWorldRect.MinY - oy) / spacing) * spacing;
            float r = Math.Max(1.1f, 1.2f * scale);
            var dotColor = paperColor == PaperColor.Dark
                ? Color.FromArgb(255, 71, 85, 105)
                : Color.FromArgb(255, 180, 190, 205);

            for (double y = firstY; y <= tileWorldRect.MaxY; y += spacing)
            {
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                for (double x = firstX; x <= tileWorldRect.MaxX; x += spacing)
                {
                    float sx = (float)((x - tileWorldRect.MinX) * scale);
                    ds.FillCircle(sx, sy, r, dotColor);
                }
            }
        }
        else if (template == PaperTemplate.Cornell)
        {
            double headerY = pageWorldRect.MinY + 96.0;
            double summaryY = pageWorldRect.MaxY - 160.0;
            double cueX = pageWorldRect.MinX + pageWorldRect.Width * 0.28;

            // Ruled body lines between header and summary
            const double spacing = 30.0;
            double firstY = headerY + Math.Max(0, Math.Floor((tileWorldRect.MinY - headerY) / spacing)) * spacing;
            for (double y = firstY; y <= Math.Min(tileWorldRect.MaxY, summaryY); y += spacing)
            {
                if (y <= headerY + 1.0) continue;
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }

            // Header divider
            float hSy = (float)((headerY - tileWorldRect.MinY) * scale);
            if (hSy >= 0 && hSy <= TileSize)
            {
                ds.DrawLine(0, hSy, TileSize, hSy, marginColor, 1.5f);
            }

            // Summary divider
            float sSy = (float)((summaryY - tileWorldRect.MinY) * scale);
            if (sSy >= 0 && sSy <= TileSize)
            {
                ds.DrawLine(0, sSy, TileSize, sSy, marginColor, 1.5f);
            }

            // Cue column divider
            float cSx = (float)((cueX - tileWorldRect.MinX) * scale);
            if (cSx >= 0 && cSx <= TileSize)
            {
                float topY = Math.Clamp(hSy, 0, TileSize);
                float botY = Math.Clamp(sSy, 0, TileSize);
                if (botY > topY)
                {
                    ds.DrawLine(cSx, topY, cSx, botY, marginColor, 1.5f);
                }
            }
        }
        else if (template is PaperTemplate.NarrowRuled or PaperTemplate.WideRuled)
        {
            double spacing = template == PaperTemplate.NarrowRuled ? 22.0 : 42.0;
            double originY = mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0;
            double firstY = originY + Math.Floor((tileWorldRect.MinY - originY) / spacing) * spacing;
            for (double y = firstY; y <= tileWorldRect.MaxY; y += spacing)
            {
                if (mode == CanvasMode.FixedPages && y < pageWorldRect.MinY + 48.0) continue;
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }
            if (mode == CanvasMode.FixedPages)
            {
                float marginX = (float)((pageWorldRect.MinX + 64.0 - tileWorldRect.MinX) * scale);
                if (marginX >= 0 && marginX <= TileSize)
                {
                    ds.DrawLine(marginX, 0, marginX, TileSize, marginColor, 1.0f);
                }
            }
        }
        else if (template == PaperTemplate.IsometricGrid)
        {
            const double step = 32.0;
            double dx = step * Math.Cos(Math.PI / 6.0); // sqrt(3)/2 * step
            double tan30 = Math.Tan(Math.PI / 6.0);     // 1 / sqrt(3)
            double ox = mode == CanvasMode.FixedPages ? pageWorldRect.MinX : 0.0;
            double oy = mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0;

            // Vertical lines
            double firstX = ox + Math.Floor((tileWorldRect.MinX - ox) / dx) * dx;
            for (double x = firstX; x <= tileWorldRect.MaxX; x += dx)
            {
                float sx = (float)((x - tileWorldRect.MinX) * scale);
                ds.DrawLine(sx, 0, sx, TileSize, lineColor, 0.9f);
            }

            // +30 deg and -30 deg diagonals
            double spanX = tileWorldRect.Width;
            double extraY = spanX * tan30 + step * 2.0;
            double firstY = oy + Math.Floor((tileWorldRect.MinY - extraY - oy) / step) * step;
            double maxY = tileWorldRect.MaxY + extraY;

            for (double y = firstY; y <= maxY; y += step)
            {
                // Rising right (+30 deg)
                double yAtLeft = y + (tileWorldRect.MinX - ox) * tan30;
                double yAtRight = yAtLeft + spanX * tan30;
                ds.DrawLine(
                    0, (float)((yAtLeft - tileWorldRect.MinY) * scale),
                    TileSize, (float)((yAtRight - tileWorldRect.MinY) * scale),
                    lineColor, 0.9f);

                // Falling right (-30 deg)
                double yAtLeftNeg = y - (tileWorldRect.MinX - ox) * tan30;
                double yAtRightNeg = yAtLeftNeg - spanX * tan30;
                ds.DrawLine(
                    0, (float)((yAtLeftNeg - tileWorldRect.MinY) * scale),
                    TileSize, (float)((yAtRightNeg - tileWorldRect.MinY) * scale),
                    lineColor, 0.9f);
            }
        }
        else if (template == PaperTemplate.MusicStaff)
        {
            const double staffLineGap = 8.0;
            const double staffPitch = 88.0; // 4*8 = 32px staff height + 56px gap
            double startY = (mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0) + 64.0;
            double leftX = mode == CanvasMode.FixedPages ? pageWorldRect.MinX + 44.0 : tileWorldRect.MinX;
            double rightX = mode == CanvasMode.FixedPages ? pageWorldRect.MaxX - 44.0 : tileWorldRect.MaxX;
            float sx0 = Math.Clamp((float)((leftX - tileWorldRect.MinX) * scale), 0, TileSize);
            float sx1 = Math.Clamp((float)((rightX - tileWorldRect.MinX) * scale), 0, TileSize);
            if (sx1 <= sx0) return;

            var staffColor = paperColor == PaperColor.Dark
                ? Color.FromArgb(255, 100, 116, 139)
                : Color.FromArgb(255, 148, 163, 184);

            int firstStaff = (int)Math.Floor((tileWorldRect.MinY - startY - 40.0) / staffPitch);
            if (mode == CanvasMode.FixedPages && firstStaff < 0) firstStaff = 0;

            for (int st = firstStaff; ; st++)
            {
                double baseY = startY + st * staffPitch;
                if (baseY > tileWorldRect.MaxY) break;
                if (mode == CanvasMode.FixedPages && baseY + 32.0 > pageWorldRect.MaxY - 40.0) break;

                for (int l = 0; l < 5; l++)
                {
                    double ly = baseY + l * staffLineGap;
                    if (ly < tileWorldRect.MinY || ly > tileWorldRect.MaxY) continue;
                    float sy = (float)((ly - tileWorldRect.MinY) * scale);
                    ds.DrawLine(sx0, sy, sx1, sy, staffColor, 1.0f);
                }
            }
        }
        else if (template == PaperTemplate.Checklist)
        {
            const double spacing = 36.0;
            double originY = mode == CanvasMode.FixedPages ? pageWorldRect.MinY : 0.0;
            double firstY = originY + Math.Floor((tileWorldRect.MinY - originY) / spacing) * spacing;
            double boxX = (mode == CanvasMode.FixedPages ? pageWorldRect.MinX : 0.0) + 46.0;
            var boxStroke = paperColor == PaperColor.Dark
                ? Color.FromArgb(255, 100, 116, 139)
                : Color.FromArgb(255, 148, 163, 184);

            for (double y = firstY; y <= tileWorldRect.MaxY; y += spacing)
            {
                if (mode == CanvasMode.FixedPages && y < pageWorldRect.MinY + 56.0) continue;
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);

                float bx = (float)((boxX - tileWorldRect.MinX) * scale);
                float bs = 14.0f * scale;
                float by = sy - bs - 5.0f * scale;
                if (bx + bs >= 0 && bx <= TileSize)
                {
                    ds.DrawRoundedRectangle(new Rect(bx, by, bs, bs), 3.0f * scale, 3.0f * scale, boxStroke, 1.2f);
                }
            }
        }
        else if (template == PaperTemplate.DailyPlanner)
        {
            double headerY = pageWorldRect.MinY + 76.0;
            double splitX = pageWorldRect.MinX + pageWorldRect.Width * 0.56;
            double midRightY = headerY + (pageWorldRect.MaxY - headerY) * 0.45;
            var accentColor = paperColor == PaperColor.Dark
                ? Color.FromArgb(180, 96, 165, 250)
                : Color.FromArgb(180, 37, 99, 235);

            // Header divider
            float hSy = (float)((headerY - tileWorldRect.MinY) * scale);
            if (hSy >= 0 && hSy <= TileSize)
            {
                ds.DrawLine(0, hSy, TileSize, hSy, accentColor, 1.5f);
            }

            // Center vertical divider
            float splitSx = (float)((splitX - tileWorldRect.MinX) * scale);
            if (splitSx >= 0 && splitSx <= TileSize)
            {
                float topY = Math.Clamp(hSy, 0, TileSize);
                ds.DrawLine(splitSx, topY, splitSx, TileSize, accentColor, 1.2f);
            }

            // Left column: hourly schedule lines (44 DIP spacing)
            float leftEnd = Math.Clamp(splitSx, 0, TileSize);
            if (leftEnd > 0)
            {
                const double hourStep = 44.0;
                double firstY = headerY + Math.Max(1, Math.Floor((tileWorldRect.MinY - headerY) / hourStep)) * hourStep;
                for (double y = firstY; y <= tileWorldRect.MaxY; y += hourStep)
                {
                    float sy = (float)((y - tileWorldRect.MinY) * scale);
                    ds.DrawLine(0, sy, leftEnd, sy, lineColor, 1.0f);
                }
            }

            // Right column: priorities checklist (top) + notes (bottom)
            float rightStart = Math.Clamp(splitSx, 0, TileSize);
            if (rightStart < TileSize)
            {
                float midSy = (float)((midRightY - tileWorldRect.MinY) * scale);
                if (midSy >= 0 && midSy <= TileSize)
                {
                    ds.DrawLine(rightStart, midSy, TileSize, midSy, accentColor, 1.2f);
                }

                const double rightStep = 32.0;
                double firstY = headerY + Math.Max(1, Math.Floor((tileWorldRect.MinY - headerY) / rightStep)) * rightStep;
                double boxX = splitX + 18.0;
                for (double y = firstY; y <= tileWorldRect.MaxY; y += rightStep)
                {
                    float sy = (float)((y - tileWorldRect.MinY) * scale);
                    ds.DrawLine(rightStart, sy, TileSize, sy, lineColor, 1.0f);
                    if (y < midRightY - 4.0)
                    {
                        float bx = (float)((boxX - tileWorldRect.MinX) * scale);
                        float bs = 12.0f * scale;
                        if (bx + bs >= 0 && bx <= TileSize)
                        {
                            ds.DrawRoundedRectangle(new Rect(bx, sy - bs - 4f * scale, bs, bs), 2.5f * scale, 2.5f * scale, accentColor, 1.1f);
                        }
                    }
                }
            }
        }
        else if (template == PaperTemplate.TwoColumn)
        {
            double headerY = pageWorldRect.MinY + 64.0;
            double midX = pageWorldRect.MinX + pageWorldRect.Width * 0.5;
            const double spacing = 30.0;

            double firstY = headerY + Math.Max(0, Math.Floor((tileWorldRect.MinY - headerY) / spacing)) * spacing;
            for (double y = firstY; y <= tileWorldRect.MaxY; y += spacing)
            {
                if (y <= headerY + 1.0) continue;
                float sy = (float)((y - tileWorldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }

            float hSy = (float)((headerY - tileWorldRect.MinY) * scale);
            if (hSy >= 0 && hSy <= TileSize)
            {
                ds.DrawLine(0, hSy, TileSize, hSy, marginColor, 1.5f);
            }

            float mSx = (float)((midX - tileWorldRect.MinX) * scale);
            if (mSx >= 0 && mSx <= TileSize)
            {
                float topY = Math.Clamp(hSy, 0, TileSize);
                ds.DrawLine(mSx, topY, mSx, TileSize, marginColor, 1.5f);
            }
        }
    }

    private void RenderWetStroke(CanvasDrawingSession ds, ViewportCamera camera, WetStrokeBuffer? wetStroke)
    {
        if (wetStroke == null || wetStroke.Count == 0 || _device == null)
        {
            if (_wetFrozenChunks.Count > 0 || _wetStrokeId != Guid.Empty)
            {
                ClearWetFrozenChunks();
            }
            return;
        }

        var pts = CollectionsMarshal.AsSpan(wetStroke.Points);
        int n = pts.Length;

        if (wetStroke.IsGeometricShape)
        {
            if (_wetFrozenChunks.Count > 0 || _wetStrokeId != Guid.Empty)
                ClearWetFrozenChunks();

            using var wetGeo = BuildLocalGeometricPath(pts, out bool isClosed);
            if (wetGeo != null)
            {
                if (wetStroke.FillColorArgb != 0 && isClosed)
                {
                    DrawLocalGeometry(ds, wetGeo, wetStroke.OriginX, wetStroke.OriginY, ArgbToColor(wetStroke.FillColorArgb), camera);
                }
                DrawLocalStrokedGeometry(
                    ds,
                    wetGeo,
                    wetStroke.OriginX,
                    wetStroke.OriginY,
                    ComputeWetStrokeColor(wetStroke),
                    wetStroke.BaseWidth,
                    isClosed ? _geometricClosedStrokeStyle : _geometricOpenStrokeStyle,
                    camera);
            }
            return;
        }

        // Skip chunking for filled shapes or 2-point straight-line snapped highlighters
        if (wetStroke.FillColorArgb != 0 || (wetStroke.Tool == StrokeTool.Highlighter && n <= 2))
        {
            if (_wetFrozenChunks.Count > 0 || _wetStrokeId != Guid.Empty)
                ClearWetFrozenChunks();

            if (wetStroke.FillColorArgb != 0)
            {
                using var wetFill = BuildLocalFillGeometry(pts);
                if (wetFill != null)
                {
                    DrawLocalGeometry(ds, wetFill, wetStroke.OriginX, wetStroke.OriginY, ArgbToColor(wetStroke.FillColorArgb), camera);
                }
            }
            using var wetGeom = BuildLocalSliceGeometry(pts, 0, n - 1, wetStroke.Tool, wetStroke.BaseWidth, wetStroke.TipSharpness);
            if (wetGeom != null)
            {
                DrawLocalGeometry(ds, wetGeom, wetStroke.OriginX, wetStroke.OriginY, ComputeWetStrokeColor(wetStroke), camera);
            }
            return;
        }

        if (wetStroke.Id != _wetStrokeId ||
            wetStroke.Revision != _wetStrokeRevision ||
            n < _wetFrozenUpToIndex ||
            wetStroke.Tool != _wetFrozenTool ||
            wetStroke.ColorArgb != _wetFrozenColor ||
            MathF.Abs(wetStroke.BaseWidth - _wetFrozenWidth) > 1e-4f ||
            MathF.Abs(wetStroke.TipSharpness - _wetFrozenTipSharpness) > 1e-4f ||
            wetStroke.OriginX != _wetOriginX ||
            wetStroke.OriginY != _wetOriginY)
        {
            ClearWetFrozenChunks();
            _wetStrokeId = wetStroke.Id;
            _wetStrokeRevision = wetStroke.Revision;
            _wetOriginX = wetStroke.OriginX;
            _wetOriginY = wetStroke.OriginY;
            _wetFrozenTool = wetStroke.Tool;
            _wetFrozenColor = wetStroke.ColorArgb;
            _wetFrozenWidth = wetStroke.BaseWidth;
            _wetFrozenTipSharpness = wetStroke.TipSharpness;
        }

        // Require chunkEnd + 1 < n so the central-difference tangent at chunkEnd uses the immutable next point.
        while (n - _wetFrozenUpToIndex >= WetChunkPoints + 2)
        {
            int chunkStart = _wetFrozenUpToIndex;
            int chunkEnd = chunkStart + WetChunkPoints;
            var chunkGeom = BuildLocalSliceGeometry(
                pts,
                chunkStart,
                chunkEnd,
                wetStroke.Tool,
                wetStroke.BaseWidth,
                wetStroke.TipSharpness);
            if (chunkGeom != null)
            {
                CanvasCachedGeometry? cachedFill = null;
                try
                {
                    cachedFill = CanvasCachedGeometry.CreateFill(chunkGeom);
                }
                catch
                {
                    chunkGeom.Dispose();
                    throw;
                }
                _wetFrozenChunks.Add(new WetFrozenChunk
                {
                    VectorGeom = chunkGeom,
                    CachedFill = cachedFill
                });
            }
            // 1-segment overlap [chunkEnd - 1 .. chunkEnd] prevents AA hairline seams between chunks.
            _wetFrozenUpToIndex = chunkEnd - 1;
        }

        using var tailGeom = BuildLocalSliceGeometry(
            pts,
            _wetFrozenUpToIndex,
            n - 1,
            wetStroke.Tool,
            wetStroke.BaseWidth,
            wetStroke.TipSharpness);

        Color effectiveColor = ComputeWetStrokeColor(wetStroke);
        float z = (float)camera.Zoom;
        bool useCachedChunks = camera.Zoom <= 1.5;
        Vector2 screenOrigin = camera.WorldToScreen(wetStroke.OriginX, wetStroke.OriginY);
        ds.Transform = Matrix3x2.CreateScale(z) * Matrix3x2.CreateTranslation(screenOrigin.X, screenOrigin.Y);

        if (effectiveColor.A < 255 && _wetFrozenChunks.Count > 0)
        {
            // Wrap translucent multi-chunk strokes in a single opacity layer filled with opaque RGB
            // so overlapping chunk boundaries never double-blend.
            float alphaFloat = effectiveColor.A / 255.0f;
            var opaqueColor = Color.FromArgb(255, effectiveColor.R, effectiveColor.G, effectiveColor.B);
            var localBounds = wetStroke.LocalBounds;
            var clipRect = new Rect(
                localBounds.MinX,
                localBounds.MinY,
                Math.Max(1.0, localBounds.Width),
                Math.Max(1.0, localBounds.Height));
            using (ds.CreateLayer(alphaFloat, clipRect))
            {
                for (int i = 0; i < _wetFrozenChunks.Count; i++)
                {
                    var chunk = _wetFrozenChunks[i];
                    if (useCachedChunks && chunk.CachedFill != null)
                    {
                        ds.DrawCachedGeometry(chunk.CachedFill, opaqueColor);
                    }
                    else
                    {
                        ds.FillGeometry(chunk.VectorGeom, opaqueColor);
                    }
                }
                if (tailGeom != null)
                {
                    ds.FillGeometry(tailGeom, opaqueColor);
                }
            }
        }
        else
        {
            for (int i = 0; i < _wetFrozenChunks.Count; i++)
            {
                var chunk = _wetFrozenChunks[i];
                if (useCachedChunks && chunk.CachedFill != null)
                {
                    ds.DrawCachedGeometry(chunk.CachedFill, effectiveColor);
                }
                else
                {
                    ds.FillGeometry(chunk.VectorGeom, effectiveColor);
                }
            }
            if (tailGeom != null)
            {
                ds.FillGeometry(tailGeom, effectiveColor);
            }
        }
    }

    private CanvasGeometry? BuildLocalSliceGeometry(
        ReadOnlySpan<StrokePoint> pts,
        int startIdx,
        int endIdx,
        StrokeTool tool,
        float baseWidth,
        float tipSharpness)
    {
        if (_device == null || pts.Length == 0) return null;
        int sliceLen = Math.Clamp(endIdx, 0, pts.Length - 1) - Math.Clamp(startIdx, 0, pts.Length - 1) + 1;
        int maxVerts = StrokeTessellator.GetMaxOutlineVertexCount(sliceLen);
        if (maxVerts <= 0) return null;

        Vector2[]? rented = maxVerts > 256 ? ArrayPool<Vector2>.Shared.Rent(maxVerts) : null;
        Span<Vector2> verts = rented != null ? rented.AsSpan(0, maxVerts) : stackalloc Vector2[maxVerts];
        try
        {
            int count = StrokeTessellator.TessellateOutlineSlice(
                pts, startIdx, endIdx, 0.0, 0.0, 0.0, 0.0, 1.0f, tool, baseWidth, tipSharpness, verts);
            if (count < 3) return null;

            using var pb = new CanvasPathBuilder(_device);
            pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
            pb.BeginFigure(verts[0]);
            for (int i = 1; i < count; i++)
            {
                pb.AddLine(verts[i]);
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            return CanvasGeometry.CreatePath(pb);
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<Vector2>.Shared.Return(rented);
            }
        }
    }

    private static Color ComputeWetStrokeColor(WetStrokeBuffer wetStroke)
    {
        var c = ArgbToColor(wetStroke.ColorArgb);
        if (wetStroke.Tool == StrokeTool.Pencil && wetStroke.Count > 0)
        {
            float avgP = wetStroke.PressureSum / wetStroke.Count;
            float alphaMul = Math.Clamp(0.28f + 0.68f * avgP, 0.25f, 0.96f);
            if (alphaMul < 0.999f)
            {
                c = Color.FromArgb((byte)Math.Clamp((int)(c.A * alphaMul), 10, 255), c.R, c.G, c.B);
            }
        }
        return c;
    }

    private CanvasGeometry? BuildLocalStrokeGeometry(Stroke stroke)
    {
        if (_device == null) return null;
        return BuildLocalSliceGeometry(
            stroke.Points, 0, stroke.Points.Length - 1, stroke.Tool, stroke.BaseWidth, stroke.TipSharpness);
    }

    private static bool IsClosedGeometricLoop(ReadOnlySpan<StrokePoint> pts)
    {
        if (pts.Length < 3) return false;
        float dx = pts[^1].X - pts[0].X;
        float dy = pts[^1].Y - pts[0].Y;
        return dx * dx + dy * dy <= 1.0f;
    }

    private CanvasGeometry? BuildLocalGeometricPath(Stroke stroke, out bool isClosed)
        => BuildLocalGeometricPath(stroke.Points, out isClosed);

    private CanvasGeometry? BuildLocalGeometricPath(ReadOnlySpan<StrokePoint> pts, out bool isClosed)
    {
        isClosed = false;
        if (_device == null || pts.Length < 2) return null;
        isClosed = IsClosedGeometricLoop(pts);

        int lastIdx = pts.Length - 1;
        if (isClosed)
        {
            while (lastIdx > 1)
            {
                float dx = pts[lastIdx].X - pts[0].X;
                float dy = pts[lastIdx].Y - pts[0].Y;
                if (dx * dx + dy * dy > 1e-4f) break;
                lastIdx--;
            }
        }

        using var pb = new CanvasPathBuilder(_device);
        if (isClosed) pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        pb.BeginFigure(pts[0].X, pts[0].Y);
        for (int i = 1; i <= lastIdx; i++)
        {
            pb.AddLine(pts[i].X, pts[i].Y);
        }
        pb.EndFigure(isClosed ? CanvasFigureLoop.Closed : CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }

    private static void DrawLocalGeometry(
        CanvasDrawingSession ds,
        CanvasGeometry geom,
        double originX,
        double originY,
        Color color,
        ViewportCamera camera)
    {
        float z = (float)camera.Zoom;
        Vector2 screenOrigin = camera.WorldToScreen(originX, originY);
        ds.Transform = Matrix3x2.CreateScale(z) * Matrix3x2.CreateTranslation(screenOrigin.X, screenOrigin.Y);
        ds.FillGeometry(geom, color);
    }

    private static void DrawLocalCachedGeometry(
        CanvasDrawingSession ds,
        CanvasCachedGeometry cachedGeom,
        double originX,
        double originY,
        Color color,
        ViewportCamera camera)
    {
        float z = (float)camera.Zoom;
        Vector2 screenOrigin = camera.WorldToScreen(originX, originY);
        ds.Transform = Matrix3x2.CreateScale(z) * Matrix3x2.CreateTranslation(screenOrigin.X, screenOrigin.Y);
        ds.DrawCachedGeometry(cachedGeom, color);
    }

    private static void DrawLocalStrokedGeometry(
        CanvasDrawingSession ds,
        CanvasGeometry geom,
        double originX,
        double originY,
        Color color,
        float strokeWidth,
        CanvasStrokeStyle strokeStyle,
        ViewportCamera camera)
    {
        float z = (float)camera.Zoom;
        Vector2 screenOrigin = camera.WorldToScreen(originX, originY);
        ds.Transform = Matrix3x2.CreateScale(z) * Matrix3x2.CreateTranslation(screenOrigin.X, screenOrigin.Y);
        ds.DrawGeometry(geom, color, strokeWidth, strokeStyle);
    }

    private static Color ComputeStrokeColor(Stroke stroke)
    {
        var c = ArgbToColor(stroke.ColorArgb);
        float alphaMul = StrokeTessellator.ComputeAlphaMultiplier(stroke);
        if (alphaMul < 0.999f)
        {
            c = Color.FromArgb((byte)Math.Clamp((int)(c.A * alphaMul), 10, 255), c.R, c.G, c.B);
        }
        return c;
    }

    private CanvasGeometry? BuildLocalFillGeometry(Stroke stroke)
        => BuildLocalFillGeometry(stroke.Points);

    private CanvasGeometry? BuildLocalFillGeometry(ReadOnlySpan<StrokePoint> pts)
    {
        if (_device == null || pts.Length < 3) return null;
        using var pb = new CanvasPathBuilder(_device);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        pb.BeginFigure(pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Length; i++)
        {
            pb.AddLine(pts[i].X, pts[i].Y);
        }
        pb.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(pb);
    }

    private void DrawTileCanvasObjects(
        CanvasDrawingSession ds,
        IReadOnlyList<CanvasObject>? objects,
        RectD worldRect,
        float scale,
        bool aboveInk,
        CanvasMode mode = CanvasMode.FixedPages,
        int activeInfinitePageIndex = 0)
    {
        if (objects == null || objects.Count == 0) return;

        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            if (obj.IsDeleted || obj.Kind == CanvasObjectKind.PdfHighlight) continue;
            if (mode == CanvasMode.InfiniteCanvas && obj.PageIndex != activeInfinitePageIndex) continue;
            bool isTape = obj.Kind == CanvasObjectKind.Tape;
            if (aboveInk != isTape) continue;
            if (!obj.GetBounds().Intersects(worldRect)) continue;

            float x = (float)((obj.WorldRect.MinX - worldRect.MinX) * scale);
            float y = (float)((obj.WorldRect.MinY - worldRect.MinY) * scale);
            float w = (float)(obj.WorldRect.Width * scale);
            float h = (float)(obj.WorldRect.Height * scale);
            var localRect = new Rect(x, y, Math.Max(1, w), Math.Max(1, h));

            var savedTransform = ds.Transform;
            if (Math.Abs(obj.RotationDegrees % 360.0) > 1e-3)
            {
                float cx = x + w * 0.5f;
                float cy = y + h * 0.5f;
                ds.Transform = Matrix3x2.CreateRotation((float)(obj.RotationDegrees * Math.PI / 180.0), new Vector2(cx, cy)) * savedTransform;
            }

            switch (obj.Kind)
            {
                case CanvasObjectKind.Image:
                    DrawImageObject(ds, obj, localRect);
                    break;
                case CanvasObjectKind.TextBox:
                    DrawTextBoxObject(ds, obj, localRect, scale);
                    break;
                case CanvasObjectKind.Tape:
                    DrawTapeObject(ds, obj, localRect, scale);
                    break;
            }

            ds.Transform = savedTransform;
        }
    }

    private void DrawImageObject(CanvasDrawingSession ds, CanvasObject obj, Rect destRect)
    {
        var bmp = TryGetOrLoadImageBitmap(obj.AssetPath, obj.GetBounds());
        if (bmp != null)
        {
            var sz = bmp.SizeInPixels;
            float cl = Math.Clamp(obj.CropLeft, 0f, 0.95f);
            float ct = Math.Clamp(obj.CropTop, 0f, 0.95f);
            float cr = Math.Clamp(obj.CropRight, cl + 0.05f, 1.0f);
            float cb = Math.Clamp(obj.CropBottom, ct + 0.05f, 1.0f);
            var srcRect = new Rect(cl * sz.Width, ct * sz.Height, (cr - cl) * sz.Width, (cb - ct) * sz.Height);
            ds.DrawImage(bmp, destRect, srcRect, 1.0f, CanvasImageInterpolation.HighQualityCubic);
        }
        else
        {
            ds.FillRectangle(destRect, Color.FromArgb(40, 148, 163, 184));
            ds.DrawRectangle(destRect, Color.FromArgb(160, 100, 116, 139), 1.5f);
        }
    }

    private static void DrawTextBoxObject(CanvasDrawingSession ds, CanvasObject obj, Rect destRect, float scale)
    {
        var bg = ArgbToColor(obj.BackgroundColorArgb);
        var border = ArgbToColor(obj.BorderColorArgb);
        var fg = ArgbToColor(obj.TextColorArgb);

        if (bg.A > 0) ds.FillRoundedRectangle(destRect, 6f * scale, 6f * scale, bg);
        if (border.A > 0) ds.DrawRoundedRectangle(destRect, 6f * scale, 6f * scale, border, 1.0f);

        float pad = 8f * scale;
        var textRect = new Rect(
            destRect.X + pad,
            destRect.Y + pad * 0.75,
            Math.Max(4, destRect.Width - pad * 2),
            Math.Max(4, destRect.Height - pad * 1.5));

        using var fmt = new CanvasTextFormat
        {
            FontFamily = string.IsNullOrWhiteSpace(obj.FontFamily) ? "Segoe UI" : obj.FontFamily,
            FontSize = Math.Clamp(obj.FontSize * scale, 6f, 200f),
            WordWrapping = CanvasWordWrapping.Wrap
        };
        ds.DrawText(obj.Text ?? string.Empty, textRect, fg, fmt);
    }

    private void DrawTapeObject(CanvasDrawingSession ds, CanvasObject obj, Rect destRect, float scale)
    {
        var fill = ArgbToColor(obj.FillColorArgb);
        if (obj.IsRevealed)
        {
            ds.FillRoundedRectangle(destRect, 4f * scale, 4f * scale, Color.FromArgb(24, fill.R, fill.G, fill.B));
            ds.DrawRoundedRectangle(destRect, 4f * scale, 4f * scale, Color.FromArgb(140, fill.R, fill.G, fill.B), 1.5f, _dashedStrokeStyle);
        }
        else
        {
            ds.FillRoundedRectangle(destRect, 4f * scale, 4f * scale, Color.FromArgb(245, fill.R, fill.G, fill.B));
            // Subtle diagonal study-tape stripes clipped to tape rect
            using (ds.CreateLayer(1.0f, destRect))
            {
                var stripeCol = Color.FromArgb(42, 255, 255, 255);
                float step = Math.Max(8f, 12f * scale);
                float h = (float)destRect.Height;
                float xEnd = (float)(destRect.X + destRect.Width + h);
                for (float sx = (float)destRect.X - h; sx < xEnd; sx += step)
                {
                    ds.DrawLine(sx, (float)destRect.Y + h, sx + h, (float)destRect.Y, stripeCol, 2.0f * scale);
                }
            }
            ds.DrawRoundedRectangle(destRect, 4f * scale, 4f * scale, Color.FromArgb(200, 15, 23, 42), 1.0f);
        }
    }

    private static void DrawPdfHighlightObject(CanvasDrawingSession ds, CanvasObject obj, double originX, double originY, float scale)
    {
        var c = ArgbToColor(obj.FillColorArgb);
        // Multiply blend expects bright color over white; blend with alpha onto white
        float a = c.A / 255f;
        byte r = (byte)Math.Clamp(255 - (255 - c.R) * a, 0, 255);
        byte g = (byte)Math.Clamp(255 - (255 - c.G) * a, 0, 255);
        byte b = (byte)Math.Clamp(255 - (255 - c.B) * a, 0, 255);
        var mulCol = Color.FromArgb(255, r, g, b);

        for (int i = 0; i < obj.HighlightRects.Count; i++)
        {
            var hr = obj.HighlightRects[i];
            float rx = (float)((hr.MinX - originX) * scale);
            float ry = (float)((hr.MinY - originY) * scale);
            float rw = (float)(hr.Width * scale);
            float rh = (float)(hr.Height * scale);
            ds.FillRectangle(rx, ry, Math.Max(1, rw), Math.Max(1, rh), mulCol);
        }
    }

    private void DrawLassoOverlay(CanvasDrawingSession ds, ViewportCamera camera, LassoOverlayState overlay)
    {
        var accent = Color.FromArgb(230, 37, 99, 235);

        if (overlay.DrawingLoop != null && overlay.DrawingLoop.Count >= 2)
        {
            using var pb = new CanvasPathBuilder(_device!);
            var p0 = camera.WorldToScreen(overlay.DrawingLoop[0].X, overlay.DrawingLoop[0].Y);
            pb.BeginFigure(p0);
            for (int i = 1; i < overlay.DrawingLoop.Count; i++)
            {
                pb.AddLine(camera.WorldToScreen(overlay.DrawingLoop[i].X, overlay.DrawingLoop[i].Y));
            }
            pb.EndFigure(CanvasFigureLoop.Open);
            using var geom = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(geom, accent, 1.8f, _dashedStrokeStyle);
        }

        if (overlay.SelectionBounds.HasValue && !overlay.SelectionBounds.Value.IsEmpty)
        {
            var b = overlay.SelectionBounds.Value;
            var tl = camera.WorldToScreen(b.MinX, b.MinY);
            var br = camera.WorldToScreen(b.MaxX, b.MaxY);
            float w = Math.Max(8, br.X - tl.X);
            float h = Math.Max(8, br.Y - tl.Y);
            var rect = new Rect(tl.X, tl.Y, w, h);

            ds.FillRectangle(rect, Color.FromArgb(22, 37, 99, 235));
            ds.DrawRectangle(rect, accent, 1.6f, _dashedStrokeStyle);

            // 4 corner resize handles (no heap array allocation per frame)
            const float hr = 5.5f;
            var white = Color.FromArgb(255, 255, 255, 255);
            var c0 = new Vector2(tl.X, tl.Y);
            var c1 = new Vector2(tl.X + w, tl.Y);
            var c2 = new Vector2(tl.X + w, tl.Y + h);
            var c3 = new Vector2(tl.X, tl.Y + h);
            ds.FillCircle(c0, hr, white); ds.DrawCircle(c0, hr, accent, 2.0f);
            ds.FillCircle(c1, hr, white); ds.DrawCircle(c1, hr, accent, 2.0f);
            ds.FillCircle(c2, hr, white); ds.DrawCircle(c2, hr, accent, 2.0f);
            ds.FillCircle(c3, hr, white); ds.DrawCircle(c3, hr, accent, 2.0f);

            // Top rotation handle
            float midX = tl.X + w * 0.5f;
            var rotCenter = new Vector2(midX, tl.Y - 24f);
            ds.DrawLine(midX, tl.Y, rotCenter.X, rotCenter.Y + 6f, accent, 1.5f);
            ds.FillCircle(rotCenter, 6.5f, Color.FromArgb(255, 255, 255, 255));
            ds.DrawCircle(rotCenter, 6.5f, accent, 2.0f);
        }
    }

    private void DrawLaserOverlay(CanvasDrawingSession ds, ViewportCamera camera, LaserOverlayState overlay)
    {
        if (_device != null && overlay.TrailPoints != null && overlay.TrailPoints.Count >= 2)
        {
            float fadeAlpha = Math.Clamp(overlay.TrailPoints[^1].Alpha, 0f, 1f);
            if (fadeAlpha > 0.01f)
            {
                using var pb = new CanvasPathBuilder(_device);
                var p0 = camera.WorldToScreen(overlay.TrailPoints[0].X, overlay.TrailPoints[0].Y);
                pb.BeginFigure(p0);
                for (int i = 1; i < overlay.TrailPoints.Count; i++)
                {
                    pb.AddLine(camera.WorldToScreen(overlay.TrailPoints[i].X, overlay.TrailPoints[i].Y));
                }
                pb.EndFigure(CanvasFigureLoop.Open);
                using var geom = CanvasGeometry.CreatePath(pb);

                byte glowAlpha = (byte)Math.Clamp((int)Math.Round(0.28f * fadeAlpha * 255f), 0, 255);
                byte coreAlpha = (byte)Math.Clamp((int)Math.Round(0.95f * fadeAlpha * 255f), 0, 255);
                ds.DrawGeometry(geom, Color.FromArgb(glowAlpha, 239, 68, 68), 10.0f, _roundOverlayStrokeStyle);
                ds.DrawGeometry(geom, Color.FromArgb(coreAlpha, 255, 68, 68), 3.5f, _roundOverlayStrokeStyle);
            }
        }

        if (overlay.ActiveDot.HasValue)
        {
            var pt = camera.WorldToScreen(overlay.ActiveDot.Value.X, overlay.ActiveDot.Value.Y);
            ds.FillCircle(pt, 14f, Color.FromArgb(55, 239, 68, 68));
            ds.FillCircle(pt, 8f, Color.FromArgb(145, 239, 68, 68));
            ds.FillCircle(pt, 4.5f, Color.FromArgb(245, 255, 45, 45));
            ds.FillCircle(pt, 2f, Color.FromArgb(240, 255, 255, 255));
        }
    }

    private void DrawRulerOverlay(CanvasDrawingSession ds, ViewportCamera camera, RulerState ruler)
    {
        var center = camera.WorldToScreen(ruler.CenterX, ruler.CenterY);
        float zoom = (float)camera.Zoom;
        float len = (float)(ruler.Length * zoom);
        float wid = (float)(ruler.Width * zoom);
        float halfL = len * 0.5f;
        float halfW = wid * 0.5f;
        float angleRad = (float)(ruler.AngleDegrees * Math.PI / 180.0);

        var prevTransform = ds.Transform;
        ds.Transform = Matrix3x2.CreateRotation(angleRad) * Matrix3x2.CreateTranslation(center);

        var bodyRect = new Rect(-halfL, -halfW, len, wid);
        bool snapped = RulerState.IsSnappedAngle(ruler.AngleDegrees);
        var accent = snapped
            ? Color.FromArgb(240, 59, 130, 246)
            : Color.FromArgb(200, 148, 163, 184);

        // Frosted dark translucent ruler body
        ds.FillRoundedRectangle(bodyRect, 6f, 6f, Color.FromArgb(214, 31, 36, 48));
        ds.DrawRoundedRectangle(bodyRect, 6f, 6f, accent, 1.5f);

        // Crisp top & bottom drawing edge highlight lines
        ds.DrawLine(-halfL + 4f, -halfW + 0.75f, halfL - 4f, -halfW + 0.75f, Color.FromArgb(170, 226, 232, 240), 1.2f);
        ds.DrawLine(-halfL + 4f, halfW - 0.75f, halfL - 4f, halfW - 0.75f, Color.FromArgb(170, 226, 232, 240), 1.2f);

        // Tick marks every 10 world units (major every 50)
        int maxUnits = (int)(ruler.Length * 0.5);
        var tickColor = Color.FromArgb(190, 203, 213, 225);
        var majorTickColor = Color.FromArgb(240, 248, 250, 252);
        for (int u = -maxUnits; u <= maxUnits; u += 10)
        {
            if (Math.Abs(u) > maxUnits - 6) continue;
            float x = u * zoom;
            bool major = (u % 50 == 0);
            float tickH = major ? Math.Min(13f, wid * 0.24f) : Math.Min(7f, wid * 0.13f);
            var col = major ? majorTickColor : tickColor;
            float strokeW = major ? 1.4f : 1.0f;

            ds.DrawLine(x, -halfW, x, -halfW + tickH, col, strokeW);
            ds.DrawLine(x, halfW, x, halfW - tickH, col, strokeW);
        }

        // Center alignment notch
        ds.DrawLine(0f, -halfW, 0f, -halfW + Math.Min(16f, wid * 0.3f), Color.FromArgb(255, 59, 130, 246), 2.0f);
        ds.DrawLine(0f, halfW, 0f, halfW - Math.Min(16f, wid * 0.3f), Color.FromArgb(255, 59, 130, 246), 2.0f);

        // Rotation handle dots near left and right ends
        float handleOffset = Math.Max(0f, halfL - 24f * zoom);
        float hr = Math.Clamp(6.5f * zoom, 5f, 9f);
        var handleFill = Color.FromArgb(230, 248, 250, 252);
        ds.FillCircle(-handleOffset, 0f, hr, handleFill);
        ds.DrawCircle(-handleOffset, 0f, hr, accent, 1.8f);
        ds.FillCircle(handleOffset, 0f, hr, handleFill);
        ds.DrawCircle(handleOffset, 0f, hr, accent, 1.8f);

        // Live degree readout pill at center
        var pillRect = new Rect(-30f, -12f, 60f, 24f);
        ds.FillRoundedRectangle(pillRect, 12f, 12f, snapped ? Color.FromArgb(245, 37, 99, 235) : Color.FromArgb(235, 15, 23, 42));
        ds.DrawRoundedRectangle(pillRect, 12f, 12f, Color.FromArgb(140, 255, 255, 255), 1.0f);

        double displayAngle = Math.Abs(ruler.AngleDegrees) < 0.05 ? 0.0 : ruler.AngleDegrees;
        ds.DrawText($"{displayAngle:F1}°", pillRect, Color.FromArgb(255, 248, 250, 252), _rulerTextFormat);

        ds.Transform = prevTransform;
    }

    private void DrawBinderTabs(
        CanvasDrawingSession ds,
        ViewportCamera camera,
        double dpiScale,
        IReadOnlyList<PageLayoutRect> pageLayouts,
        BinderTabOverlayState state)
    {
        if (_device == null) return;

        bool isDark = (0.299 * _backdropColor.R + 0.587 * _backdropColor.G + 0.114 * _backdropColor.B) < 128.0;

        Color fillCol = isDark ? Color.FromArgb(245, 30, 34, 45) : Color.FromArgb(248, 255, 255, 255);      // #1E222D / #FFFFFF
        Color borderCol = isDark ? Color.FromArgb(255, 46, 52, 68) : Color.FromArgb(255, 203, 213, 225);    // #2E3444 / #CBD5E1
        Color sepCol = isDark ? Color.FromArgb(190, 46, 52, 68) : Color.FromArgb(210, 226, 232, 240);
        Color iconCol = isDark ? Color.FromArgb(255, 241, 245, 249) : Color.FromArgb(255, 15, 23, 42);      // #F1F5F9 / #0F172A
        Color tagCol = isDark ? Color.FromArgb(255, 148, 163, 184) : Color.FromArgb(255, 100, 116, 139);
        Color disabledCol = isDark ? Color.FromArgb(130, 100, 116, 139) : Color.FromArgb(170, 148, 163, 184);
        Color hoverFillCol = isDark ? Color.FromArgb(88, 99, 102, 241) : Color.FromArgb(42, 79, 107, 255);  // #6366F1 / #4F6BFF
        Color hoverIconCol = isDark ? Color.FromArgb(255, 165, 180, 252) : Color.FromArgb(255, 79, 107, 255);

        const float w = BinderTabLayout.TabWidth;
        const float h = BinderTabLayout.TabHeight;
        const float r = BinderTabLayout.LeftCornerRadius;
        const float tagH = BinderTabLayout.TagHeight;
        const float btnH = BinderTabLayout.ButtonHeight;
        const float gapH = BinderTabLayout.GroupGapHeight;

        var tagFmt = _binderTagTextFormat;
        var iconStrokeStyle = _roundOverlayStrokeStyle;

        int totalPages = Math.Max(1, state.TotalPageCount);
        var visibleWorld = camera.GetVisibleWorldRect().Inflate(BinderTabLayout.TabWidth / Math.Max(0.1, camera.Zoom) + 16.0);

        for (int i = 0; i < pageLayouts.Count; i++)
        {
            var pl = pageLayouts[i];
            if (!visibleWorld.Intersects(pl.WorldRect)) continue;
            var bl = camera.WorldToScreen(pl.WorldRect.MinX, pl.WorldRect.MaxY);
            // Snap to the exact physical-pixel grid used by TileLayoutMath so the tab aligns
            // 0.0px flush with the page's left and bottom edges at 100%/125%/150%/200% DPI.
            double safeScale = Math.Max(0.5, dpiScale);
            float pageLeft = (float)(Math.Floor(bl.X * safeScale) / safeScale);
            float pageBottom = (float)(Math.Floor(bl.Y * safeScale) / safeScale);
            float tx = pageLeft - w;
            float ty = pageBottom - h;

            if (tx + w < 0f || tx > camera.ViewportWidthDip || ty + h < 0f || ty > camera.ViewportHeightDip)
                continue;

            // Fill contour: strictly inside [tx, pageLeft] x [ty, pageBottom]
            using var pb = new CanvasPathBuilder(_device);
            pb.BeginFigure(pageLeft, ty);
            pb.AddLine(pageLeft, pageBottom);
            pb.AddLine(tx + r, pageBottom);
            pb.AddArc(new Vector2(tx + r, pageBottom - r), r, r, MathF.PI * 0.5f, MathF.PI * 0.5f);
            pb.AddLine(tx, ty + r);
            pb.AddArc(new Vector2(tx + r, ty + r), r, r, MathF.PI, MathF.PI * 0.5f);
            pb.EndFigure(CanvasFigureLoop.Closed);
            using var tabGeom = CanvasGeometry.CreatePath(pb);

            // App-themed surface fill
            ds.FillGeometry(tabGeom, fillCol);

            bool isHoveredPage = state.HoveredPageIndex == pl.PageIndex;
            bool canMoveUp = pl.PageIndex > 0;
            bool canMoveDown = pl.PageIndex < totalPages - 1;

            // Hover highlight clipped cleanly to the vertical binder-tab contour
            if (isHoveredPage && state.HoveredButton != BinderTabButton.None)
            {
                bool hoveredEnabled = state.HoveredButton switch
                {
                    BinderTabButton.MoveUp => canMoveUp,
                    BinderTabButton.MoveDown => canMoveDown,
                    _ => true
                };
                if (hoveredEnabled)
                {
                    var (hy, hh) = BinderTabLayout.GetZoneVerticalBounds(ty, state.HoveredButton);
                    using (ds.CreateLayer(1.0f, tabGeom))
                    {
                        ds.FillRectangle(tx, hy, w, hh, hoverFillCol);
                    }
                }
            }

            // Crisp 3-sided outer border inset inward by 0.5 DIP (no right-seam stroke),
            // so the 1.0 DIP stroke never bleeds into the page on the right or below pageBottom.
            const float halfStroke = 0.5f;
            float rIn = MathF.Max(1f, r - halfStroke);
            using var borderPb = new CanvasPathBuilder(_device);
            borderPb.BeginFigure(pageLeft, pageBottom - halfStroke);
            borderPb.AddLine(tx + halfStroke + rIn, pageBottom - halfStroke);
            borderPb.AddArc(new Vector2(tx + halfStroke + rIn, pageBottom - halfStroke - rIn), rIn, rIn, MathF.PI * 0.5f, MathF.PI * 0.5f);
            borderPb.AddLine(tx + halfStroke, ty + halfStroke + rIn);
            borderPb.AddArc(new Vector2(tx + halfStroke + rIn, ty + halfStroke + rIn), rIn, rIn, MathF.PI, MathF.PI * 0.5f);
            borderPb.AddLine(pageLeft, ty + halfStroke);
            borderPb.EndFigure(CanvasFigureLoop.Open);
            using var borderGeom = CanvasGeometry.CreatePath(borderPb);
            ds.DrawGeometry(borderGeom, borderCol, 1.0f);

            float cx = tx + w * 0.5f;

            // Subtle divider below P{n} tag
            ds.DrawLine(tx + 5f, ty + tagH, tx + w - 5f, ty + tagH, sepCol, 1.0f);

            // Subtle divider between '+' and '⌄'
            float addBot = ty + tagH + btnH;
            ds.DrawLine(tx + 7f, addBot, tx + w - 7f, addBot, sepCol, 0.8f);

            // Clear prominent group divider between Add/Style group and Reorder (↑/↓) group
            float groupDividerY = ty + tagH + btnH * 2f + gapH * 0.5f;
            ds.DrawLine(tx + 3f, groupDividerY, tx + w - 3f, groupDividerY, borderCol, 1.25f);

            // Subtle divider between '↑' and '↓'
            float upBot = ty + tagH + btnH * 3f + gapH;
            ds.DrawLine(tx + 7f, upBot, tx + w - 7f, upBot, sepCol, 0.8f);

            // Zone 0: Page tag (P1, P2, ...)
            ds.DrawText($"P{pl.PageIndex + 1}", new Rect(tx + 1f, ty + 1f, w - 2f, tagH - 1f), tagCol, tagFmt);

            // Zone 1: '+' Add page below
            {
                float cy = ty + tagH + btnH * 0.5f;
                var c = (isHoveredPage && state.HoveredButton == BinderTabButton.AddAfter) ? hoverIconCol : iconCol;
                ds.DrawLine(cx - 4.2f, cy, cx + 4.2f, cy, c, 1.5f, iconStrokeStyle);
                ds.DrawLine(cx, cy - 4.2f, cx, cy + 4.2f, c, 1.5f, iconStrokeStyle);
            }

            // Zone 2: '⌄' Page Style & Add Page menu
            {
                float cy = ty + tagH + btnH * 1.5f;
                var c = (isHoveredPage && state.HoveredButton == BinderTabButton.Menu) ? hoverIconCol : iconCol;
                ds.DrawLine(cx - 3.8f, cy - 1.8f, cx, cy + 2.2f, c, 1.5f, iconStrokeStyle);
                ds.DrawLine(cx, cy + 2.2f, cx + 3.8f, cy - 1.8f, c, 1.5f, iconStrokeStyle);
            }

            // Zone 3: '↑' Move page up
            {
                float cy = ty + tagH + btnH * 2.5f + gapH;
                var c = !canMoveUp
                    ? disabledCol
                    : ((isHoveredPage && state.HoveredButton == BinderTabButton.MoveUp) ? hoverIconCol : iconCol);
                ds.DrawLine(cx, cy + 4.2f, cx, cy - 4.2f, c, 1.45f, iconStrokeStyle);
                ds.DrawLine(cx - 3.2f, cy - 1.0f, cx, cy - 4.2f, c, 1.45f, iconStrokeStyle);
                ds.DrawLine(cx + 3.2f, cy - 1.0f, cx, cy - 4.2f, c, 1.45f, iconStrokeStyle);
            }

            // Zone 4: '↓' Move page down
            {
                float cy = ty + tagH + btnH * 3.5f + gapH;
                var c = !canMoveDown
                    ? disabledCol
                    : ((isHoveredPage && state.HoveredButton == BinderTabButton.MoveDown) ? hoverIconCol : iconCol);
                ds.DrawLine(cx, cy - 4.2f, cx, cy + 4.2f, c, 1.45f, iconStrokeStyle);
                ds.DrawLine(cx - 3.2f, cy + 1.0f, cx, cy + 4.2f, c, 1.45f, iconStrokeStyle);
                ds.DrawLine(cx + 3.2f, cy + 1.0f, cx, cy + 4.2f, c, 1.45f, iconStrokeStyle);
            }
        }
    }

    private void DrawStroke(CanvasDrawingSession ds, Stroke stroke, double originX, double originY, float scale)
    {
        if (stroke.IsGeometricShape && stroke.Points.Length >= 2)
        {
            var pts = stroke.Points;
            bool isClosed = IsClosedGeometricLoop(pts);
            int lastIdx = pts.Length - 1;
            if (isClosed)
            {
                while (lastIdx > 1)
                {
                    float dx = pts[lastIdx].X - pts[0].X;
                    float dy = pts[lastIdx].Y - pts[0].Y;
                    if (dx * dx + dy * dy > 1e-4f) break;
                    lastIdx--;
                }
            }

            double relOx = stroke.OriginX - originX;
            double relOy = stroke.OriginY - originY;
            using var geoPb = new CanvasPathBuilder(_device!);
            if (isClosed) geoPb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
            geoPb.BeginFigure((float)((relOx + pts[0].X) * scale), (float)((relOy + pts[0].Y) * scale));
            for (int i = 1; i <= lastIdx; i++)
            {
                geoPb.AddLine((float)((relOx + pts[i].X) * scale), (float)((relOy + pts[i].Y) * scale));
            }
            geoPb.EndFigure(isClosed ? CanvasFigureLoop.Closed : CanvasFigureLoop.Open);
            using var geo = CanvasGeometry.CreatePath(geoPb);
            if (stroke.FillColorArgb != 0 && isClosed)
            {
                ds.FillGeometry(geo, ArgbToColor(stroke.FillColorArgb));
            }
            ds.DrawGeometry(
                geo,
                ComputeStrokeColor(stroke),
                stroke.BaseWidth * scale,
                isClosed ? _geometricClosedStrokeStyle : _geometricOpenStrokeStyle);
            return;
        }

        if (stroke.FillColorArgb != 0 && stroke.Points.Length >= 3)
        {
            using var fillPb = new CanvasPathBuilder(_device!);
            fillPb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
            double relOx = stroke.OriginX - originX;
            double relOy = stroke.OriginY - originY;
            fillPb.BeginFigure((float)((relOx + stroke.Points[0].X) * scale), (float)((relOy + stroke.Points[0].Y) * scale));
            for (int i = 1; i < stroke.Points.Length; i++)
            {
                fillPb.AddLine((float)((relOx + stroke.Points[i].X) * scale), (float)((relOy + stroke.Points[i].Y) * scale));
            }
            fillPb.EndFigure(CanvasFigureLoop.Closed);
            using var fillGeom = CanvasGeometry.CreatePath(fillPb);
            ds.FillGeometry(fillGeom, ArgbToColor(stroke.FillColorArgb));
        }

        int maxVerts = StrokeTessellator.GetMaxOutlineVertexCount(stroke.Points.Length);
        if (maxVerts <= 0) return;

        if (_tessellateScratch.Length < maxVerts)
        {
            _tessellateScratch = new Vector2[Math.Max(maxVerts, _tessellateScratch.Length * 2)];
        }

        int count = StrokeTessellator.TessellateOutline(stroke, originX, originY, scale, _tessellateScratch.AsSpan(0, maxVerts));
        if (count < 3) return;

        using var pb = new CanvasPathBuilder(_device!);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        pb.BeginFigure(_tessellateScratch[0]);
        for (int i = 1; i < count; i++)
        {
            pb.AddLine(_tessellateScratch[i]);
        }
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geom = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geom, ComputeStrokeColor(stroke));
    }

    private static Color ArgbToColor(uint argb)
    {
        byte a = (byte)((argb >> 24) & 0xFF);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        return Color.FromArgb(a, r, g, b);
    }

    public void Dispose()
    {
        _deviceGeneration++;
        ClearWetFrozenChunks();
        ClearHotRing();
        ClearPdfPages();
        ClearImageBitmaps();
        _tileCache.Dispose();
        _scratchPaper?.Dispose();
        _scratchPaper = null;
        _scratchHighlighter?.Dispose();
        _scratchHighlighter = null;

        _attachMainSwapChain(null);
        _attachZoomSwapChain(null);

        _bypassTilePool = true;
        _tileCache.Clear();
        ClearTileTargetPool();
        _bypassTilePool = false;
        _mainSwapChain?.Dispose();
        _mainSwapChain = null;
        _zoomSwapChain?.Dispose();
        _zoomSwapChain = null;
        _geometricClosedStrokeStyle.Dispose();
        _geometricOpenStrokeStyle.Dispose();
        _dashedStrokeStyle.Dispose();
        _roundOverlayStrokeStyle.Dispose();
        _rulerTextFormat.Dispose();
        _binderTagTextFormat.Dispose();
        _device?.Dispose();
        _device = null;
    }
}
