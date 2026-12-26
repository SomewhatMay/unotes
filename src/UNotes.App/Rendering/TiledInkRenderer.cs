using System.Buffers;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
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
/// Wet Active-Stroke Overlay, Zoom Window rendering, and DXGI device-lost recovery.
/// </summary>
public sealed class TiledInkRenderer : IDisposable
{
    public const int TileSize = TileKey.TileSizePx; // 512 DIPs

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
        RectD? zoomWindowWorldRect = null)
    {
        if (_device == null || _mainSwapChain == null) return;
        RenderToSwapChain(_mainSwapChain, camera, spatialIndex, wetStroke, paperTemplate, zoomWindowWorldRect);
    }

    public void RenderZoomFrame(
        ViewportCamera zoomCamera,
        RTreeIndex spatialIndex,
        Stroke? wetStroke,
        PaperTemplate paperTemplate)
    {
        if (_device == null || _zoomSwapChain == null) return;
        RenderToSwapChain(_zoomSwapChain, zoomCamera, spatialIndex, wetStroke, paperTemplate, zoomBoxOverlay: null);
    }

    private void RenderToSwapChain(
        CanvasSwapChain swapChain,
        ViewportCamera camera,
        RTreeIndex spatialIndex,
        Stroke? wetStroke,
        PaperTemplate paperTemplate,
        RectD? zoomBoxOverlay)
    {
        try
        {
            using var ds = swapChain.CreateDrawingSession(Color.FromArgb(255, 240, 242, 246));
            int lod = camera.GetDiscreteLodBucket();
            var visibleWorld = camera.GetVisibleWorldRect();

            foreach (var tileKey in TileKey.EnumerateIntersectingTiles(0, visibleWorld, lod))
            {
                if (!_tileCache.TryGet(tileKey, out var layers))
                {
                    layers = BuildTile(tileKey, spatialIndex, paperTemplate, camera.Mode);
                    _tileCache.Put(tileKey, layers, BytesPerCompositeTile);
                }

                var tileWorld = tileKey.GetWorldRect();
                Vector2 topLeft = camera.WorldToScreen(tileWorld.MinX, tileWorld.MinY);
                Vector2 botRight = camera.WorldToScreen(tileWorld.MaxX, tileWorld.MaxY);
                var destRect = new Rect(topLeft.X, topLeft.Y, Math.Max(1, botRight.X - topLeft.X), Math.Max(1, botRight.Y - topLeft.Y));

                // Single composited tile pass (Paper/PDF -> Multiply Highlighter -> Committed Ink)
                ds.DrawImage(layers.CompositeLayer, destRect);
            }

            // Wet Active-Stroke Overlay: O(1) cost per frame
            if (wetStroke != null && wetStroke.Points.Length > 0)
            {
                DrawStroke(ds, wetStroke, camera.WorldX, camera.WorldY, (float)camera.Zoom);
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

    private TileLayers BuildTile(TileKey key, RTreeIndex spatialIndex, PaperTemplate template, CanvasMode mode)
    {
        var composite = new CanvasRenderTarget(_device!, TileSize, TileSize, _mainDpi);
        var worldRect = key.GetWorldRect();
        float scale = (float)key.LodBucket;

        // Query strokes intersecting this tile once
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
            // Layer 1: Paper or PDF onto scratch target
            using (var pds = _scratchPaper.CreateDrawingSession())
            {
                DrawTileBackground(pds, worldRect, scale, template, mode);
            }

            // Layer 2: Highlighters (white base for Multiply blend) onto scratch target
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

            // Composite Paper * Highlighter (Multiply) + Layer 3 Committed Ink ONCE into cached tile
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
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter) continue;
                DrawStroke(cds, s, worldRect.MinX, worldRect.MinY, scale);
            }
        }
        else
        {
            // Fast path: no highlighters in tile — render Paper/PDF + Committed Ink directly into cached tile
            using var cds = composite.CreateDrawingSession();
            DrawTileBackground(cds, worldRect, scale, template, mode);
            for (int i = 0; i < _queryBuffer.Count; i++)
            {
                var s = _queryBuffer[i].Stroke;
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter) continue;
                DrawStroke(cds, s, worldRect.MinX, worldRect.MinY, scale);
            }
        }

        return new TileLayers
        {
            CompositeLayer = composite
        };
    }

    private void DrawTileBackground(CanvasDrawingSession ds, RectD worldRect, float scale, PaperTemplate template, CanvasMode mode)
    {
        ds.Clear(Color.FromArgb(255, 255, 255, 255));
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
            DrawPaperTemplate(ds, worldRect, scale, template, mode);
        }
    }

    private static void DrawPaperTemplate(CanvasDrawingSession ds, RectD worldRect, float scale, PaperTemplate template, CanvasMode mode)
    {
        var lineColor = Color.FromArgb(255, 226, 232, 240);
        if (template == PaperTemplate.Ruled)
        {
            const double spacing = 32.0;
            double firstY = Math.Floor(worldRect.MinY / spacing) * spacing;
            for (double y = firstY; y <= worldRect.MaxY; y += spacing)
            {
                float sy = (float)((y - worldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }
            if (mode == CanvasMode.FixedPages)
            {
                float marginX = (float)((64.0 - worldRect.MinX) * scale);
                if (marginX >= 0 && marginX <= TileSize)
                {
                    ds.DrawLine(marginX, 0, marginX, TileSize, Color.FromArgb(160, 248, 113, 113), 1.0f);
                }
            }
        }
        else if (template == PaperTemplate.Grid)
        {
            const double spacing = 28.0;
            double firstX = Math.Floor(worldRect.MinX / spacing) * spacing;
            double firstY = Math.Floor(worldRect.MinY / spacing) * spacing;
            for (double x = firstX; x <= worldRect.MaxX; x += spacing)
            {
                float sx = (float)((x - worldRect.MinX) * scale);
                ds.DrawLine(sx, 0, sx, TileSize, lineColor, 1.0f);
            }
            for (double y = firstY; y <= worldRect.MaxY; y += spacing)
            {
                float sy = (float)((y - worldRect.MinY) * scale);
                ds.DrawLine(0, sy, TileSize, sy, lineColor, 1.0f);
            }
        }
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
            pb.BeginFigure(rented[0]);
            for (int i = 1; i < count; i++)
            {
                pb.AddLine(rented[i]);
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            using var geom = CanvasGeometry.CreatePath(pb);
            var c = ArgbToColor(stroke.ColorArgb);
            ds.FillGeometry(geom, c);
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
