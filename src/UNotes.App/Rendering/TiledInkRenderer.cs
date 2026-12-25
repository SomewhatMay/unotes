using System.Buffers;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using Windows.Foundation;
using Windows.UI;

namespace UNotes.App.Rendering;

/// <summary>
/// Strictly owned by the single RenderThread. Manages CanvasDevice, CanvasSwapChain(s),
/// 3-layer 512x512 CanvasRenderTarget LRU cache (Paper/PDF -> Multiply Highlighter -> Committed Ink),
/// Wet Active-Stroke Overlay, multi-page fixed-page rendering with templates & paper colors,
/// Zoom Window rendering with Auto-Advance guide zone, and DXGI device-lost recovery.
/// </summary>
public sealed class TiledInkRenderer : IDisposable
{
    public const int TileSize = TileKey.TileSizePx; // 512 DIPs
    public const int MaxHotStrokes = 96;
    public const int HotBakeBatchSize = 32;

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

        public void Dispose()
        {
            CompositeLayer.Dispose();
        }
    }

    private sealed class HotStrokeEntry : IDisposable
    {
        public required Stroke Stroke { get; init; }
        public required CanvasGeometry LocalGeometry { get; init; }
        public required Color Color { get; init; }

        public void Dispose()
        {
            LocalGeometry.Dispose();
        }
    }

    private readonly Action<CanvasSwapChain?> _attachMainSwapChain;
    private readonly Action<CanvasSwapChain?> _attachZoomSwapChain;

    private CanvasDevice? _device;
    private CanvasSwapChain? _mainSwapChain;
    private CanvasSwapChain? _zoomSwapChain;
    private CanvasRenderTarget? _scratchPaper;
    private CanvasRenderTarget? _scratchHighlighter;
    private CanvasBitmap? _pdfPageBitmap;
    private PdfRenderedTile? _lastPdfTile;

    private readonly LruTileCache<TileLayers> _tileCache;
    private readonly List<RTreeIndex.IndexedStroke> _queryBuffer = new(256);
    private readonly List<HotStrokeEntry> _hotStrokes = new(MaxHotStrokes + 16);
    private readonly HashSet<Guid> _hotStrokeIds = new();

    private float _mainWidth = 1280;
    private float _mainHeight = 800;
    private float _mainDpi = 96;
    private float _zoomWidth = 420;
    private float _zoomHeight = 200;
    private float _zoomDpi = 96;

    public bool IsDeviceReady => _device != null && _mainSwapChain != null;
    public long ResidentBytes => _tileCache.CurrentBytes;
    public int ResidentTileCount => _tileCache.Count;

    public TiledInkRenderer(
        Action<CanvasSwapChain?> attachMainSwapChain,
        Action<CanvasSwapChain?> attachZoomSwapChain,
        long vramBudgetBytes = 192L * 1024 * 1024)
    {
        _attachMainSwapChain = attachMainSwapChain;
        _attachZoomSwapChain = attachZoomSwapChain;
        _tileCache = new LruTileCache<TileLayers>(vramBudgetBytes, layers => layers.Dispose());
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
        float newDpi = Math.Max(96, dpi);
        bool dpiChanged = Math.Abs(newDpi - _mainDpi) > 0.1f;
        _mainWidth = Math.Max(64, width);
        _mainHeight = Math.Max(64, height);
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
            _tileCache.Clear();
            _scratchPaper?.Dispose();
            _scratchHighlighter?.Dispose();
            _scratchPaper = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
            _scratchHighlighter = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
        }
    }

    public void ResizeZoom(float width, float height, float dpi)
    {
        _zoomWidth = Math.Max(64, width);
        _zoomHeight = Math.Max(64, height);
        _zoomDpi = Math.Max(96, dpi);

        if (_device == null) return;

        if (_zoomSwapChain == null)
        {
            _zoomSwapChain = new CanvasSwapChain(_device, _zoomWidth, _zoomHeight, _zoomDpi);
            _attachZoomSwapChain(_zoomSwapChain);
        }
        else
        {
            _zoomSwapChain.ResizeBuffers(_zoomWidth, _zoomHeight, _zoomDpi);
        }
    }

    public void SetPdfBackground(PdfRenderedTile? tile)
    {
        _lastPdfTile = tile;
        _pdfPageBitmap?.Dispose();
        _pdfPageBitmap = null;

        RestorePdfBitmap();
        ClearHotRing();
        _tileCache.Clear();
    }

    private void RestorePdfBitmap()
    {
        if (_lastPdfTile != null && _device != null)
        {
            _pdfPageBitmap = CanvasBitmap.CreateFromBytes(
                _device,
                _lastPdfTile.BgraPixels,
                _lastPdfTile.WidthPx,
                _lastPdfTile.HeightPx,
                Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                96.0f);
        }
    }

    public void InvalidateAllTiles() => _tileCache.Clear();

    public void InvalidateTiles(IEnumerable<TileKey> keys) => _tileCache.InvalidateMany(keys);

    public void InvalidateWorldRect(int pageIndex, RectD worldRect)
    {
        foreach (int lod in new[] { 1, 2, 4 })
        {
            foreach (var key in TileKey.EnumerateIntersectingTiles(pageIndex, worldRect, lod))
            {
                _tileCache.Invalidate(key);
            }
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

        var geom = BuildLocalStrokeGeometry(stroke);
        if (geom == null)
        {
            InvalidateWorldRect(0, stroke.Bounds);
            return;
        }

        _hotStrokes.Add(new HotStrokeEntry
        {
            Stroke = stroke,
            LocalGeometry = geom,
            Color = ComputeStrokeColor(stroke)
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

        RectD dirtyBounds = RectD.Empty;
        for (int i = 0; i < toEvict; i++)
        {
            var entry = _hotStrokes[i];
            _hotStrokeIds.Remove(entry.Stroke.Id);
            if (!entry.Stroke.IsDeleted)
            {
                dirtyBounds = dirtyBounds.Union(entry.Stroke.Bounds);
            }
            entry.Dispose();
        }
        _hotStrokes.RemoveRange(0, toEvict);

        if (!dirtyBounds.IsEmpty)
        {
            InvalidateWorldRect(0, dirtyBounds);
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
        ClearHotRing();
        _tileCache.Clear();
        _scratchPaper?.Dispose();
        _scratchPaper = null;
        _scratchHighlighter?.Dispose();
        _scratchHighlighter = null;
        _pdfPageBitmap?.Dispose();
        _pdfPageBitmap = null;

        _attachMainSwapChain(null);
        _attachZoomSwapChain(null);

        _mainSwapChain?.Dispose();
        _mainSwapChain = null;
        _zoomSwapChain?.Dispose();
        _zoomSwapChain = null;
        _device?.Dispose();
        _device = null;

        _device = new CanvasDevice(forceSoftwareRenderer: false);
        _scratchPaper = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
        _scratchHighlighter = new CanvasRenderTarget(_device, TileSize, TileSize, _mainDpi);
        RestorePdfBitmap();

        _mainSwapChain = new CanvasSwapChain(_device, _mainWidth, _mainHeight, _mainDpi);
        _attachMainSwapChain(_mainSwapChain);

        if (_zoomWidth > 0 && _zoomHeight > 0)
        {
            _zoomSwapChain = new CanvasSwapChain(_device, _zoomWidth, _zoomHeight, _zoomDpi);
            _attachZoomSwapChain(_zoomSwapChain);
        }
    }

    public void RenderMainFrame(
        ViewportCamera camera,
        RTreeIndex spatialIndex,
        Stroke? wetStroke,
        PaperTemplate paperTemplate,
        RectD? zoomWindowWorldRect = null,
        PaperColor paperColor = PaperColor.White,
        IReadOnlyList<PageLayoutRect>? pageLayouts = null,
        IReadOnlyList<PageModel>? pages = null)
    {
        if (_device == null || _mainSwapChain == null) return;
        RenderToSwapChain(
            _mainSwapChain, camera, spatialIndex, wetStroke, paperTemplate, paperColor,
            pageLayouts, pages, zoomWindowWorldRect, showAutoAdvanceZone: false);
    }

    public void RenderZoomFrame(
        ViewportCamera zoomCamera,
        RTreeIndex spatialIndex,
        Stroke? wetStroke,
        PaperTemplate paperTemplate,
        PaperColor paperColor = PaperColor.White,
        IReadOnlyList<PageLayoutRect>? pageLayouts = null,
        IReadOnlyList<PageModel>? pages = null,
        bool showAutoAdvanceZone = true)
    {
        if (_device == null || _zoomSwapChain == null) return;
        RenderToSwapChain(
            _zoomSwapChain, zoomCamera, spatialIndex, wetStroke, paperTemplate, paperColor,
            pageLayouts, pages, zoomBoxOverlay: null, showAutoAdvanceZone);
    }

    private void RenderToSwapChain(
        CanvasSwapChain swapChain,
        ViewportCamera camera,
        RTreeIndex spatialIndex,
        Stroke? wetStroke,
        PaperTemplate paperTemplate,
        PaperColor paperColor,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages,
        RectD? zoomBoxOverlay,
        bool showAutoAdvanceZone)
    {
        var deskClear = paperColor == PaperColor.Dark
            ? Color.FromArgb(255, 15, 23, 42)
            : Color.FromArgb(255, 232, 236, 242);

        try
        {
            using var ds = swapChain.CreateDrawingSession(deskClear);
            int lod = camera.GetDiscreteLodBucket();
            var visibleWorld = camera.GetVisibleWorldRect();
            double dpiScale = swapChain.Dpi / 96.0;
            bool isOneToOne = Math.Abs(camera.Zoom / lod - 1.0) < 1e-4;
            var tileSrcRect = new Rect(0, 0, TileSize, TileSize);

            foreach (var tileKey in TileKey.EnumerateIntersectingTiles(0, visibleWorld, lod))
            {
                if (!_tileCache.TryGet(tileKey, out var layers))
                {
                    layers = BuildTile(tileKey, spatialIndex, paperTemplate, paperColor, camera.Mode, pageLayouts, pages);
                    _tileCache.Put(tileKey, layers, BytesPerCompositeTile);
                }

                var tileWorld = tileKey.GetWorldRect();
                double leftDip = (tileWorld.MinX - camera.WorldX) * camera.Zoom;
                double topDip = (tileWorld.MinY - camera.WorldY) * camera.Zoom;

                if (isOneToOne)
                {
                    float snappedX = (float)(Math.Round(leftDip * dpiScale) / dpiScale);
                    float snappedY = (float)(Math.Round(topDip * dpiScale) / dpiScale);
                    ds.DrawImage(layers.CompositeLayer, new Vector2(snappedX, snappedY));
                }
                else
                {
                    double rightDip = (tileWorld.MaxX - camera.WorldX) * camera.Zoom;
                    double bottomDip = (tileWorld.MaxY - camera.WorldY) * camera.Zoom;

                    double x0 = Math.Floor(leftDip * dpiScale) / dpiScale;
                    double y0 = Math.Floor(topDip * dpiScale) / dpiScale;
                    double x1 = Math.Ceiling(rightDip * dpiScale) / dpiScale;
                    double y1 = Math.Ceiling(bottomDip * dpiScale) / dpiScale;

                    var destRect = new Rect(x0, y0, Math.Max(1.0 / dpiScale, x1 - x0), Math.Max(1.0 / dpiScale, y1 - y0));
                    ds.DrawImage(layers.CompositeLayer, destRect, tileSrcRect, 1.0f, CanvasImageInterpolation.HighQualityCubic);
                }
            }

            // Hot Vector Ring: identical analytical vector path to wet ink (0-pixel-diff on pen-up)
            for (int i = 0; i < _hotStrokes.Count; i++)
            {
                var entry = _hotStrokes[i];
                if (entry.Stroke.IsDeleted || !visibleWorld.Intersects(entry.Stroke.Bounds))
                    continue;

                DrawLocalGeometry(ds, entry.LocalGeometry, entry.Stroke.OriginX, entry.Stroke.OriginY, entry.Color, camera);
            }

            // Wet Active-Stroke Overlay: O(1) cost per frame, identical vector path for non-Highlighter pens
            if (wetStroke != null && wetStroke.Points.Length > 0)
            {
                if (wetStroke.Tool != StrokeTool.Highlighter)
                {
                    using var wetGeom = BuildLocalStrokeGeometry(wetStroke);
                    if (wetGeom != null)
                    {
                        DrawLocalGeometry(ds, wetGeom, wetStroke.OriginX, wetStroke.OriginY, ComputeStrokeColor(wetStroke), camera);
                    }
                }
                else
                {
                    ds.Transform = Matrix3x2.Identity;
                    DrawStroke(ds, wetStroke, camera.WorldX, camera.WorldY, (float)camera.Zoom);
                }
            }

            // Restore identity transform before drawing overlays
            ds.Transform = Matrix3x2.Identity;

            // Optional Zoom Window indicator box on main canvas
            if (zoomBoxOverlay.HasValue && !zoomBoxOverlay.Value.IsEmpty)
            {
                var z = zoomBoxOverlay.Value;
                Vector2 tl = camera.WorldToScreen(z.MinX, z.MinY);
                Vector2 br = camera.WorldToScreen(z.MaxX, z.MaxY);
                var rect = new Rect(tl.X, tl.Y, Math.Max(4, br.X - tl.X), Math.Max(4, br.Y - tl.Y));
                ds.DrawRectangle(rect, Color.FromArgb(220, 37, 99, 235), 2.0f);
            }

            // GoodNotes-style blue Auto-Advance guide zone on the right 30% of the Zoom Window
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

    private TileLayers BuildTile(
        TileKey key,
        RTreeIndex spatialIndex,
        PaperTemplate template,
        PaperColor paperColor,
        CanvasMode mode,
        IReadOnlyList<PageLayoutRect>? pageLayouts,
        IReadOnlyList<PageModel>? pages)
    {
        var composite = new CanvasRenderTarget(_device!, TileSize, TileSize, _mainDpi);
        var worldRect = key.GetWorldRect();
        float scale = (float)key.LodBucket;

        _queryBuffer.Clear();
        spatialIndex.Query(in worldRect, _queryBuffer);

        bool hasHighlighter = false;
        for (int i = 0; i < _queryBuffer.Count; i++)
        {
            var s = _queryBuffer[i].Stroke;
            if (!s.IsDeleted && s.Tool == StrokeTool.Highlighter)
            {
                hasHighlighter = true;
                break;
            }
        }

        if (hasHighlighter && _scratchPaper != null && _scratchHighlighter != null)
        {
            using (var pds = _scratchPaper.CreateDrawingSession())
            {
                DrawTileBackground(pds, worldRect, scale, template, paperColor, mode, pageLayouts, pages);
            }

            using (var hds = _scratchHighlighter.CreateDrawingSession())
            {
                hds.Clear(Color.FromArgb(255, 255, 255, 255));
                for (int i = 0; i < _queryBuffer.Count; i++)
                {
                    var s = _queryBuffer[i].Stroke;
                    if (s.IsDeleted || s.Tool != StrokeTool.Highlighter) continue;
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

            for (int i = 0; i < _queryBuffer.Count; i++)
            {
                var s = _queryBuffer[i].Stroke;
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || _hotStrokeIds.Contains(s.Id)) continue;
                DrawStroke(cds, s, worldRect.MinX, worldRect.MinY, scale);
            }
        }
        else
        {
            using var cds = composite.CreateDrawingSession();
            DrawTileBackground(cds, worldRect, scale, template, paperColor, mode, pageLayouts, pages);
            for (int i = 0; i < _queryBuffer.Count; i++)
            {
                var s = _queryBuffer[i].Stroke;
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || _hotStrokeIds.Contains(s.Id)) continue;
                DrawStroke(cds, s, worldRect.MinX, worldRect.MinY, scale);
            }
        }

        return new TileLayers
        {
            CompositeLayer = composite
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
        IReadOnlyList<PageModel>? pages)
    {
        if (mode == CanvasMode.FixedPages && pageLayouts != null && pageLayouts.Count > 0)
        {
            var deskBg = defaultPaperColor == PaperColor.Dark
                ? Color.FromArgb(255, 15, 23, 42)
                : Color.FromArgb(255, 232, 236, 242);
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

                    if (_pdfPageBitmap != null && (_lastPdfTile == null || _lastPdfTile.PageIndex == pl.PageIndex))
                    {
                        ds.DrawImage(_pdfPageBitmap, pageRectLocal);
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
        ds.Clear(GetPaperFillColor(defaultPaperColor));
        if (_pdfPageBitmap != null)
        {
            var pdfWorld = new RectD(0, 0, 794.0, 1123.0);
            if (worldRect.Intersects(pdfWorld))
            {
                float dx = (float)((0.0 - worldRect.MinX) * scale);
                float dy = (float)((0.0 - worldRect.MinY) * scale);
                var dest = new Rect(dx, dy, 794.0 * scale, 1123.0 * scale);
                ds.DrawImage(_pdfPageBitmap, dest);
            }
        }
        else
        {
            DrawPaperTemplate(ds, worldRect, worldRect, scale, defaultTemplate, defaultPaperColor, mode);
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
    }

    private CanvasGeometry? BuildLocalStrokeGeometry(Stroke stroke)
    {
        if (_device == null) return null;
        int maxVerts = StrokeTessellator.GetMaxOutlineVertexCount(stroke.Points.Length);
        if (maxVerts <= 0) return null;

        var rented = ArrayPool<Vector2>.Shared.Rent(maxVerts);
        try
        {
            int count = StrokeTessellator.TessellateOutline(stroke, stroke.OriginX, stroke.OriginY, 1.0f, rented.AsSpan(0, maxVerts));
            if (count < 3) return null;

            using var pb = new CanvasPathBuilder(_device);
            pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
            pb.BeginFigure(rented[0]);
            for (int i = 1; i < count; i++)
            {
                pb.AddLine(rented[i]);
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            return CanvasGeometry.CreatePath(pb);
        }
        finally
        {
            ArrayPool<Vector2>.Shared.Return(rented);
        }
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

    private void DrawStroke(CanvasDrawingSession ds, Stroke stroke, double originX, double originY, float scale)
    {
        int maxVerts = StrokeTessellator.GetMaxOutlineVertexCount(stroke.Points.Length);
        if (maxVerts <= 0) return;

        var rented = ArrayPool<Vector2>.Shared.Rent(maxVerts);
        try
        {
            int count = StrokeTessellator.TessellateOutline(stroke, originX, originY, scale, rented.AsSpan(0, maxVerts));
            if (count < 3) return;

            using var pb = new CanvasPathBuilder(_device!);
            pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
            pb.BeginFigure(rented[0]);
            for (int i = 1; i < count; i++)
            {
                pb.AddLine(rented[i]);
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            using var geom = CanvasGeometry.CreatePath(pb);
            ds.FillGeometry(geom, ComputeStrokeColor(stroke));
        }
        finally
        {
            ArrayPool<Vector2>.Shared.Return(rented);
        }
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
        ClearHotRing();
        _tileCache.Dispose();
        _scratchPaper?.Dispose();
        _scratchPaper = null;
        _scratchHighlighter?.Dispose();
        _scratchHighlighter = null;
        _pdfPageBitmap?.Dispose();
        _pdfPageBitmap = null;
        _lastPdfTile = null;

        _attachMainSwapChain(null);
        _attachZoomSwapChain(null);

        _mainSwapChain?.Dispose();
        _mainSwapChain = null;
        _zoomSwapChain?.Dispose();
        _zoomSwapChain = null;
        _device?.Dispose();
        _device = null;
    }
}
