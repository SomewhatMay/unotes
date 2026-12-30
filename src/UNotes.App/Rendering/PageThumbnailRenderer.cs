using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using UNotes.Core.Storage;

namespace UNotes.App.Rendering;

/// <summary>
/// Fast, lazy, async page thumbnail generator with a bounded 48-entry LRU cache.
/// Renders PDF pages via <see cref="PdfService"/> and non-PDF/ink pages directly into a BGRA
/// pixel buffer on a background thread (paper color, template lines/grid/dots, canvas objects,
/// and strokes), then converts to <see cref="WriteableBitmap"/> on the UI thread.
/// </summary>
public sealed class PageThumbnailRenderer : IDisposable
{
    public const int MaxCacheEntries = 48;
    public const int MaxThumbWidthPx = 168;
    public const int MaxThumbHeightPx = 238;

    private sealed class CacheEntry
    {
        public Guid PageId;
        public int Version;
        public WriteableBitmap Bitmap = null!;
    }

    private readonly Dictionary<Guid, LinkedListNode<CacheEntry>> _lruMap = new();
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly Dictionary<Guid, int> _pageVersions = new();
    private readonly SemaphoreSlim _renderThrottle = new(2, 2);
    private bool _disposed;

    public int GetPageVersion(Guid pageId) =>
        _pageVersions.TryGetValue(pageId, out int v) ? v : 0;

    public int InvalidatePage(Guid pageId)
    {
        int next = GetPageVersion(pageId) + 1;
        _pageVersions[pageId] = next;
        RemoveFromCache(pageId);
        return next;
    }

    public void InvalidateAll()
    {
        foreach (var key in _pageVersions.Keys.ToList())
        {
            _pageVersions[key] = _pageVersions[key] + 1;
        }
        _lruMap.Clear();
        _lruList.Clear();
    }

    public bool TryGetCached(Guid pageId, int expectedVersion, out WriteableBitmap? bitmap)
    {
        if (_lruMap.TryGetValue(pageId, out var node) && node.Value.Version == expectedVersion)
        {
            _lruList.Remove(node);
            _lruList.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return true;
        }

        bitmap = null;
        return false;
    }

    public void PutCache(Guid pageId, int version, WriteableBitmap bitmap)
    {
        if (_lruMap.TryGetValue(pageId, out var existing))
        {
            existing.Value.Version = version;
            existing.Value.Bitmap = bitmap;
            _lruList.Remove(existing);
            _lruList.AddFirst(existing);
            return;
        }

        var entry = new CacheEntry { PageId = pageId, Version = version, Bitmap = bitmap };
        var node = new LinkedListNode<CacheEntry>(entry);
        _lruList.AddFirst(node);
        _lruMap[pageId] = node;

        while (_lruList.Count > MaxCacheEntries && _lruList.Last != null)
        {
            var victim = _lruList.Last;
            _lruList.RemoveLast();
            _lruMap.Remove(victim.Value.PageId);
        }
    }

    private void RemoveFromCache(Guid pageId)
    {
        if (_lruMap.TryGetValue(pageId, out var node))
        {
            _lruList.Remove(node);
            _lruMap.Remove(pageId);
        }
    }

    public static (int WidthPx, int HeightPx) ComputeThumbnailSize(double effectiveWidthDip, double effectiveHeightDip)
    {
        double w = Math.Max(1.0, effectiveWidthDip);
        double h = Math.Max(1.0, effectiveHeightDip);
        double scale = Math.Min(MaxThumbWidthPx / w, MaxThumbHeightPx / h);
        int pw = Math.Clamp((int)Math.Round(w * scale), 48, MaxThumbWidthPx);
        int ph = Math.Clamp((int)Math.Round(h * scale), 48, MaxThumbHeightPx);
        return (pw, ph);
    }

    public static RectD ComputeInfiniteThumbnailWorldRect(RectD contentBounds, int thumbWidthPx, int thumbHeightPx)
    {
        double w = Math.Max(1.0, contentBounds.Width);
        double h = Math.Max(1.0, contentBounds.Height);
        double pad = Math.Max(24.0, Math.Max(w, h) * 0.12);
        var padded = contentBounds.Inflate(pad);

        double targetW = Math.Max(200.0, padded.Width);
        double targetH = Math.Max(200.0, padded.Height);
        double thumbAspect = Math.Max(1.0, thumbWidthPx) / Math.Max(1.0, thumbHeightPx);
        double boxAspect = targetW / targetH;

        if (boxAspect < thumbAspect)
        {
            targetW = targetH * thumbAspect;
        }
        else if (boxAspect > thumbAspect)
        {
            targetH = targetW / thumbAspect;
        }

        double cx = (padded.MinX + padded.MaxX) * 0.5;
        double cy = (padded.MinY + padded.MaxY) * 0.5;
        return new RectD(cx - targetW * 0.5, cy - targetH * 0.5, targetW, targetH);
    }

    /// <summary>
    /// Renders the page thumbnail into a BGRA pixel array off the UI thread.
    /// Returns null if canceled or disposed.
    /// </summary>
    public async Task<(int WidthPx, int HeightPx, byte[] Bgra)?> RenderBgraAsync(
        SqliteStore store,
        PdfService pdfService,
        Guid documentId,
        PageModel page,
        RectD pageWorldRect,
        CancellationToken ct,
        CanvasMode canvasMode = CanvasMode.FixedPages)
    {
        if (_disposed || ct.IsCancellationRequested) return null;

        (int w, int h) = ComputeThumbnailSize(page.EffectiveWidth, page.EffectiveHeight);
        int rot = ((page.RotationDegrees % 360) + 360) % 360;

        bool acquired = false;
        try
        {
            await _renderThrottle.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (_disposed || ct.IsCancellationRequested) return null;

            byte[]? bgra = null;

            if (page.PdfPageIndex.HasValue && pdfService.IsOpen)
            {
                int pdfIdx = page.PdfPageIndex.Value;
                if (pdfIdx >= 0 && pdfIdx < pdfService.PageCount)
                {
                    bool swapped = rot == 90 || rot == 270;
                    int renderW = swapped ? h : w;
                    int renderH = swapped ? w : h;
                    var tile = await pdfService.RenderPageBgraAsync(pdfIdx, renderW, renderH, ct: ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return null;
                    if (tile != null)
                    {
                        bgra = ExtractTightBgra(tile.BgraPixels, tile.WidthPx, tile.HeightPx, tile.StrideBytes);
                        if (rot != 0)
                        {
                            bgra = RotateBgra(bgra, renderW, renderH, rot);
                        }
                    }
                }
            }

            if (ct.IsCancellationRequested) return null;

            if (bgra == null)
            {
                bgra = new byte[w * h * 4];
                FillPaperBackground(bgra, w, h, page.PaperColor);
                DrawPaperTemplate(bgra, w, h, page.Template, page.PaperColor, page.EffectiveWidth, page.EffectiveHeight);
            }

            // Overlay strokes and canvas objects for this page
            var objects = store.LoadCanvasObjects(documentId, page.PageIndex, includeDeleted: false);
            var strokes = store.LoadStrokes(documentId, page.PageIndex, includeDeleted: false);

            if (ct.IsCancellationRequested) return null;

            if (objects.Count > 0 || strokes.Count > 0)
            {
                RectD projectionRect = pageWorldRect;
                if (canvasMode == CanvasMode.InfiniteCanvas)
                {
                    var contentBounds = RectD.Empty;
                    for (int i = 0; i < strokes.Count; i++)
                    {
                        if (!strokes[i].IsDeleted && strokes[i].Points.Length > 0)
                        {
                            contentBounds = contentBounds.Union(strokes[i].Bounds);
                        }
                    }
                    for (int i = 0; i < objects.Count; i++)
                    {
                        if (!objects[i].IsDeleted)
                        {
                            var ob = objects[i].GetBounds();
                            if (!ob.IsEmpty) contentBounds = contentBounds.Union(ob);
                        }
                    }

                    if (!contentBounds.IsEmpty)
                    {
                        projectionRect = ComputeInfiniteThumbnailWorldRect(contentBounds, w, h);
                    }
                }

                double sx = w / Math.Max(1.0, projectionRect.Width);
                double sy = h / Math.Max(1.0, projectionRect.Height);
                DrawCanvasObjects(bgra, w, h, objects, projectionRect, sx, sy);
                DrawStrokes(bgra, w, h, strokes, projectionRect, sx, sy);
            }

            return (w, h, bgra);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _renderThrottle.Release(); } catch { }
            }
        }
    }

    /// <summary>
    /// Creates a <see cref="WriteableBitmap"/> from tight BGRA pixels. Must be called on the UI thread.
    /// </summary>
    public static WriteableBitmap CreateBitmapFromBgra(int widthPx, int heightPx, byte[] bgra)
    {
        var bmp = new WriteableBitmap(widthPx, heightPx);
        using var stream = bmp.PixelBuffer.AsStream();
        stream.Write(bgra, 0, Math.Min(bgra.Length, widthPx * heightPx * 4));
        return bmp;
    }

    private static byte[] ExtractTightBgra(byte[] src, int w, int h, int stride)
    {
        int tightStride = w * 4;
        if (stride == tightStride && src.Length == tightStride * h)
        {
            return src;
        }

        var dst = new byte[tightStride * h];
        for (int y = 0; y < h; y++)
        {
            Buffer.BlockCopy(src, y * stride, dst, y * tightStride, tightStride);
        }
        return dst;
    }

    private static byte[] RotateBgra(byte[] src, int srcW, int srcH, int rot)
    {
        int dstW = (rot == 90 || rot == 270) ? srcH : srcW;
        int dstH = (rot == 90 || rot == 270) ? srcW : srcH;
        var dst = new byte[dstW * dstH * 4];

        for (int y = 0; y < srcH; y++)
        {
            for (int x = 0; x < srcW; x++)
            {
                int dx, dy;
                switch (rot)
                {
                    case 90:
                        dx = srcH - 1 - y;
                        dy = x;
                        break;
                    case 180:
                        dx = srcW - 1 - x;
                        dy = srcH - 1 - y;
                        break;
                    case 270:
                        dx = y;
                        dy = srcW - 1 - x;
                        break;
                    default:
                        dx = x;
                        dy = y;
                        break;
                }

                int si = (y * srcW + x) * 4;
                int di = (dy * dstW + dx) * 4;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = src[si + 3];
            }
        }
        return dst;
    }

    private static void FillPaperBackground(byte[] buf, int w, int h, PaperColor color)
    {
        (byte r, byte g, byte b) = color switch
        {
            PaperColor.Cream => ((byte)253, (byte)248, (byte)236),
            PaperColor.Dark => ((byte)30, (byte)36, (byte)48),
            _ => ((byte)255, (byte)255, (byte)255)
        };

        for (int i = 0; i < w * h * 4; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = 255;
        }
    }

    private static void DrawPaperTemplate(
        byte[] buf,
        int w,
        int h,
        PaperTemplate template,
        PaperColor color,
        double pageWidthDip,
        double pageHeightDip)
    {
        if (template == PaperTemplate.Blank) return;

        uint lineArgb = color switch
        {
            PaperColor.Cream => 0xFFE2D9C6u,
            PaperColor.Dark => 0xFF334155u,
            _ => 0xFFDCE4EEu
        };
        uint marginArgb = color == PaperColor.Dark ? 0x8CF87171u : 0x96EF4444u;

        double sx = w / Math.Max(1.0, pageWidthDip);
        double sy = h / Math.Max(1.0, pageHeightDip);

        switch (template)
        {
            case PaperTemplate.Ruled:
            case PaperTemplate.NarrowRuled:
            case PaperTemplate.WideRuled:
            {
                double spacingDip = template switch
                {
                    PaperTemplate.NarrowRuled => 24.0,
                    PaperTemplate.WideRuled => 42.0,
                    _ => 32.0
                };
                double step = Math.Max(4.0, spacingDip * sy);
                int topY = (int)Math.Round(72.0 * sy);
                for (double y = topY; y < h - 4; y += step)
                {
                    DrawHLine(buf, w, h, 4, w - 5, (int)Math.Round(y), lineArgb);
                }
                int marginX = Math.Clamp((int)Math.Round(84.0 * sx), 8, w - 8);
                DrawVLine(buf, w, h, marginX, 0, h - 1, marginArgb);
                break;
            }
            case PaperTemplate.Grid:
            {
                double stepX = Math.Max(5.0, 28.0 * sx);
                double stepY = Math.Max(5.0, 28.0 * sy);
                for (double x = stepX; x < w; x += stepX)
                    DrawVLine(buf, w, h, (int)Math.Round(x), 0, h - 1, lineArgb);
                for (double y = stepY; y < h; y += stepY)
                    DrawHLine(buf, w, h, 0, w - 1, (int)Math.Round(y), lineArgb);
                break;
            }
            case PaperTemplate.Dotted:
            {
                double stepX = Math.Max(6.0, 28.0 * sx);
                double stepY = Math.Max(6.0, 28.0 * sy);
                for (double y = stepY; y < h - 2; y += stepY)
                {
                    int py = (int)Math.Round(y);
                    for (double x = stepX; x < w - 2; x += stepX)
                    {
                        BlendPixel(buf, w, h, (int)Math.Round(x), py, lineArgb);
                    }
                }
                break;
            }
            case PaperTemplate.Cornell:
            {
                int headerY = Math.Clamp((int)Math.Round(96.0 * sy), 10, h / 3);
                int summaryY = Math.Clamp((int)Math.Round((pageHeightDip - 140.0) * sy), h * 2 / 3, h - 10);
                int cueX = Math.Clamp((int)Math.Round(pageWidthDip * 0.28 * sx), 12, w / 2);
                double step = Math.Max(5.0, 32.0 * sy);
                for (double y = headerY + step; y < summaryY; y += step)
                    DrawHLine(buf, w, h, cueX, w - 4, (int)Math.Round(y), lineArgb);
                DrawHLine(buf, w, h, 0, w - 1, headerY, marginArgb);
                DrawHLine(buf, w, h, 0, w - 1, summaryY, marginArgb);
                DrawVLine(buf, w, h, cueX, headerY, summaryY, marginArgb);
                break;
            }
            case PaperTemplate.TwoColumn:
            {
                double step = Math.Max(5.0, 32.0 * sy);
                for (double y = step * 2; y < h - 4; y += step)
                    DrawHLine(buf, w, h, 4, w - 5, (int)Math.Round(y), lineArgb);
                DrawVLine(buf, w, h, w / 2, 0, h - 1, marginArgb);
                break;
            }
            case PaperTemplate.Checklist:
            {
                double step = Math.Max(7.0, 36.0 * sy);
                int boxX = Math.Clamp((int)Math.Round(48.0 * sx), 6, w / 3);
                for (double y = 64.0 * sy; y < h - 6; y += step)
                {
                    int py = (int)Math.Round(y);
                    DrawHLine(buf, w, h, boxX + 7, w - 6, py, lineArgb);
                    DrawRectOutline(buf, w, h, boxX, py - 4, 4, 4, lineArgb);
                }
                break;
            }
            case PaperTemplate.MusicStaff:
            {
                int staffCount = 6;
                double blockH = (h - 20.0) / staffCount;
                for (int s = 0; s < staffCount; s++)
                {
                    int baseY = 10 + (int)Math.Round(s * blockH);
                    for (int l = 0; l < 5; l++)
                    {
                        DrawHLine(buf, w, h, 8, w - 9, baseY + l * 3, lineArgb);
                    }
                }
                break;
            }
            case PaperTemplate.DailyPlanner:
            {
                int headerY = h / 6;
                DrawHLine(buf, w, h, 6, w - 7, headerY, marginArgb);
                DrawVLine(buf, w, h, w / 2, headerY, h - 6, lineArgb);
                double step = Math.Max(6.0, 34.0 * sy);
                for (double y = headerY + step; y < h - 6; y += step)
                    DrawHLine(buf, w, h, 6, w - 7, (int)Math.Round(y), lineArgb);
                break;
            }
            case PaperTemplate.IsometricGrid:
            {
                int step = Math.Max(10, (int)Math.Round(36.0 * sy));
                for (int y = -w; y < h + w; y += step)
                {
                    DrawLine(buf, w, h, 0, y, w - 1, y + (int)(w * 0.577), lineArgb, 1);
                    DrawLine(buf, w, h, 0, y, w - 1, y - (int)(w * 0.577), lineArgb, 1);
                }
                break;
            }
        }
    }

    private static void DrawCanvasObjects(
        byte[] buf,
        int w,
        int h,
        List<CanvasObject> objects,
        RectD pageWorldRect,
        double sx,
        double sy)
    {
        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            if (obj.IsDeleted) continue;

            if (obj.Kind == CanvasObjectKind.PdfHighlight && obj.HighlightRects.Count > 0)
            {
                uint hlColor = (obj.FillColorArgb & 0x00FFFFFFu) | 0x66000000u;
                for (int r = 0; r < obj.HighlightRects.Count; r++)
                {
                    FillWorldRect(buf, w, h, obj.HighlightRects[r], pageWorldRect, sx, sy, hlColor);
                }
                continue;
            }

            var bounds = obj.GetBounds();
            if (bounds.IsEmpty) continue;

            switch (obj.Kind)
            {
                case CanvasObjectKind.TextBox:
                    FillWorldRect(buf, w, h, bounds, pageWorldRect, sx, sy, 0xCCEEF2F7u);
                    OutlineWorldRect(buf, w, h, bounds, pageWorldRect, sx, sy, 0xFF94A3B8u);
                    break;
                case CanvasObjectKind.Image:
                    FillWorldRect(buf, w, h, bounds, pageWorldRect, sx, sy, 0xFFDbeafeu);
                    OutlineWorldRect(buf, w, h, bounds, pageWorldRect, sx, sy, 0xFF60A5FAu);
                    break;
                case CanvasObjectKind.Tape:
                    uint tapeColor = obj.IsRevealed ? 0x332563EBu : ((obj.FillColorArgb & 0x00FFFFFFu) | 0xCC000000u);
                    FillWorldRect(buf, w, h, bounds, pageWorldRect, sx, sy, tapeColor);
                    break;
            }
        }
    }

    private static void DrawStrokes(
        byte[] buf,
        int w,
        int h,
        List<Stroke> strokes,
        RectD pageWorldRect,
        double sx,
        double sy)
    {
        double avgScale = (sx + sy) * 0.5;
        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.IsDeleted || s.Points.Length == 0) continue;

            uint color = s.ColorArgb;
            if (s.Tool == StrokeTool.Highlighter)
            {
                byte a = (byte)((color >> 24) & 0xFF);
                if (a > 120) color = (color & 0x00FFFFFFu) | (100u << 24);
            }

            int radius = Math.Clamp((int)Math.Round(s.BaseWidth * avgScale * 0.5), 0, 5);
            int thickness = Math.Max(1, radius * 2 + 1);

            if (s.FillColorArgb != 0 && s.Points.Length >= 3)
            {
                // Approximate filled geometric shape via its bounding rect with subtle tint
                FillWorldRect(buf, w, h, s.Bounds, pageWorldRect, sx, sy, s.FillColorArgb);
            }

            int step = s.Points.Length > 120 ? Math.Max(1, s.Points.Length / 90) : 1;
            var first = s.GetWorldXY(0);
            int prevX = (int)Math.Round((first.X - pageWorldRect.MinX) * sx);
            int prevY = (int)Math.Round((first.Y - pageWorldRect.MinY) * sy);

            if (s.Points.Length == 1)
            {
                DrawDisc(buf, w, h, prevX, prevY, Math.Max(1, radius), color);
                continue;
            }

            for (int p = step; p < s.Points.Length; p += step)
            {
                var pt = s.GetWorldXY(p);
                int nx = (int)Math.Round((pt.X - pageWorldRect.MinX) * sx);
                int ny = (int)Math.Round((pt.Y - pageWorldRect.MinY) * sy);
                DrawLine(buf, w, h, prevX, prevY, nx, ny, color, thickness);
                prevX = nx;
                prevY = ny;
            }

            var last = s.GetWorldXY(s.Points.Length - 1);
            int lx = (int)Math.Round((last.X - pageWorldRect.MinX) * sx);
            int ly = (int)Math.Round((last.Y - pageWorldRect.MinY) * sy);
            if (lx != prevX || ly != prevY)
            {
                DrawLine(buf, w, h, prevX, prevY, lx, ly, color, thickness);
            }
        }
    }

    private static void FillWorldRect(byte[] buf, int w, int h, RectD worldRect, RectD pageWorldRect, double sx, double sy, uint argb)
    {
        int x0 = Math.Clamp((int)Math.Round((worldRect.MinX - pageWorldRect.MinX) * sx), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Round((worldRect.MinY - pageWorldRect.MinY) * sy), 0, h - 1);
        int x1 = Math.Clamp((int)Math.Round((worldRect.MaxX - pageWorldRect.MinX) * sx), 0, w - 1);
        int y1 = Math.Clamp((int)Math.Round((worldRect.MaxY - pageWorldRect.MinY) * sy), 0, h - 1);
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                BlendPixel(buf, w, h, x, y, argb);
            }
        }
    }

    private static void OutlineWorldRect(byte[] buf, int w, int h, RectD worldRect, RectD pageWorldRect, double sx, double sy, uint argb)
    {
        int x0 = Math.Clamp((int)Math.Round((worldRect.MinX - pageWorldRect.MinX) * sx), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Round((worldRect.MinY - pageWorldRect.MinY) * sy), 0, h - 1);
        int x1 = Math.Clamp((int)Math.Round((worldRect.MaxX - pageWorldRect.MinX) * sx), 0, w - 1);
        int y1 = Math.Clamp((int)Math.Round((worldRect.MaxY - pageWorldRect.MinY) * sy), 0, h - 1);
        DrawHLine(buf, w, h, x0, x1, y0, argb);
        DrawHLine(buf, w, h, x0, x1, y1, argb);
        DrawVLine(buf, w, h, x0, y0, y1, argb);
        DrawVLine(buf, w, h, x1, y0, y1, argb);
    }

    private static void DrawRectOutline(byte[] buf, int w, int h, int x, int y, int rw, int rh, uint argb)
    {
        DrawHLine(buf, w, h, x, x + rw, y, argb);
        DrawHLine(buf, w, h, x, x + rw, y + rh, argb);
        DrawVLine(buf, w, h, x, y, y + rh, argb);
        DrawVLine(buf, w, h, x + rw, y, y + rh, argb);
    }

    private static void DrawHLine(byte[] buf, int w, int h, int x0, int x1, int y, uint argb)
    {
        if (y < 0 || y >= h) return;
        int sx = Math.Clamp(Math.Min(x0, x1), 0, w - 1);
        int ex = Math.Clamp(Math.Max(x0, x1), 0, w - 1);
        for (int x = sx; x <= ex; x++) BlendPixel(buf, w, h, x, y, argb);
    }

    private static void DrawVLine(byte[] buf, int w, int h, int x, int y0, int y1, uint argb)
    {
        if (x < 0 || x >= w) return;
        int sy = Math.Clamp(Math.Min(y0, y1), 0, h - 1);
        int ey = Math.Clamp(Math.Max(y0, y1), 0, h - 1);
        for (int y = sy; y <= ey; y++) BlendPixel(buf, w, h, x, y, argb);
    }

    private static void DrawLine(byte[] buf, int w, int h, int x0, int y0, int x1, int y1, uint argb, int thickness)
    {
        int dx = Math.Abs(x1 - x0);
        int dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1;
        int sy = y0 < y1 ? 1 : -1;
        int err = dx - dy;
        int r = thickness > 1 ? thickness / 2 : 0;

        while (true)
        {
            if (r == 0)
            {
                BlendPixel(buf, w, h, x0, y0, argb);
            }
            else
            {
                DrawDisc(buf, w, h, x0, y0, r, argb);
            }

            if (x0 == x1 && y0 == y1) break;
            int e2 = err * 2;
            if (e2 > -dy)
            {
                err -= dy;
                x0 += sx;
            }
            if (e2 < dx)
            {
                err += dx;
                y0 += sy;
            }
        }
    }

    private static void DrawDisc(byte[] buf, int w, int h, int cx, int cy, int r, uint argb)
    {
        int rSq = r * r;
        for (int dy = -r; dy <= r; dy++)
        {
            int py = cy + dy;
            if (py < 0 || py >= h) continue;
            for (int dx = -r; dx <= r; dx++)
            {
                if (dx * dx + dy * dy > rSq) continue;
                BlendPixel(buf, w, h, cx + dx, py, argb);
            }
        }
    }

    private static void BlendPixel(byte[] buf, int w, int h, int x, int y, uint argb)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
        uint a = (argb >> 24) & 0xFFu;
        if (a == 0) return;

        uint sr = (argb >> 16) & 0xFFu;
        uint sg = (argb >> 8) & 0xFFu;
        uint sb = argb & 0xFFu;
        int idx = (y * w + x) * 4;

        if (a == 255)
        {
            buf[idx] = (byte)sb;
            buf[idx + 1] = (byte)sg;
            buf[idx + 2] = (byte)sr;
            buf[idx + 3] = 255;
        }
        else
        {
            uint invA = 255u - a;
            buf[idx] = (byte)((sb * a + buf[idx] * invA) / 255u);
            buf[idx + 1] = (byte)((sg * a + buf[idx + 1] * invA) / 255u);
            buf[idx + 2] = (byte)((sr * a + buf[idx + 2] * invA) / 255u);
            buf[idx + 3] = 255;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lruMap.Clear();
        _lruList.Clear();
        _renderThrottle.Dispose();
    }
}
