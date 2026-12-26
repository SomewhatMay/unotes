using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using PDFiumCore;
using UNotes.Core.Model;

namespace UNotes.Core.Pdf;

public sealed record PdfOutlineItem(string Title, int PageIndex, IReadOnlyList<PdfOutlineItem> Children);

public sealed record PdfDocumentInfo(
    string FilePath,
    int PageCount,
    double DefaultPageWidthPt,
    double DefaultPageHeightPt,
    IReadOnlyList<PdfOutlineItem> Outlines);

public sealed record PdfRenderedTile(
    int PageIndex,
    int WidthPx,
    int HeightPx,
    int StrideBytes,
    byte[] BgraPixels);

public sealed record PdfCharBox(char Character, RectD BoundsPt);

public sealed record PdfPageText(
    int PageIndex,
    string Text,
    IReadOnlyList<PdfCharBox> CharBoxes);

public sealed record PdfLinkItem(
    RectD BoundsPt,
    int? DestPageIndex,
    string? Uri);

/// <summary>
/// Strict single-thread serialized PDFium worker.
/// All calls into pdfium.dll execute on a single dedicated background thread, keeping the
/// UI and Win2D render threads completely free of synchronous PDF work.
/// Supports cancelable viewport-generation tile rasterization.
/// </summary>
public sealed class PdfService : IDisposable
{
    private static readonly object s_libLock = new();
    private static int s_libRefCount;

    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());
    private readonly Thread _workerThread;
    private FpdfDocumentT? _document;
    private string? _filePath;
    private int _pageCount;
    private long _activeViewportGeneration;
    private bool _disposed;

    public bool IsOpen => _document != null;
    public int PageCount => _pageCount;
    public string? FilePath => _filePath;

    public PdfService()
    {
        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "UNotes.PdfiumWorker"
        };
        _workerThread.Start();

        // Initialize PDFium on the worker thread
        RunOnWorkerAsync(() =>
        {
            lock (s_libLock)
            {
                if (s_libRefCount == 0)
                {
                    fpdfview.FPDF_InitLibrary();
                }
                s_libRefCount++;
            }
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    public long AdvanceViewportGeneration() => Interlocked.Increment(ref _activeViewportGeneration);

    public Task<PdfDocumentInfo> OpenAsync(string pdfPath, CancellationToken ct = default)
    {
        return RunOnWorkerAsync(() =>
        {
            CloseDocumentInternal();
            if (!File.Exists(pdfPath))
                throw new FileNotFoundException("PDF file not found.", pdfPath);

            var doc = fpdfview.FPDF_LoadDocument(pdfPath, null);
            if (doc == null || doc.__Instance == IntPtr.Zero)
                throw new InvalidOperationException($"PDFium failed to open '{pdfPath}'.");

            _document = doc;
            _filePath = pdfPath;
            _pageCount = fpdfview.FPDF_GetPageCount(doc);

            double defaultW = 612.0;
            double defaultH = 792.0;
            if (_pageCount > 0)
            {
                var p0 = fpdfview.FPDF_LoadPage(doc, 0);
                if (p0 != null && p0.__Instance != IntPtr.Zero)
                {
                    try
                    {
                        defaultW = fpdfview.FPDF_GetPageWidth(p0);
                        defaultH = fpdfview.FPDF_GetPageHeight(p0);
                    }
                    finally
                    {
                        fpdfview.FPDF_ClosePage(p0);
                    }
                }
            }

            var outlines = ExtractOutlinesInternal(doc, null, maxDepth: 4);
            return new PdfDocumentInfo(pdfPath, _pageCount, defaultW, defaultH, outlines);
        }, ct);
    }

    public Task<(double WidthPt, double HeightPt)> GetPageSizeAsync(int pageIndex, CancellationToken ct = default)
    {
        return RunOnWorkerAsync(() =>
        {
            EnsureOpen(pageIndex);
            var page = fpdfview.FPDF_LoadPage(_document!, pageIndex);
            if (page == null || page.__Instance == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load PDF page {pageIndex}.");
            try
            {
                return (fpdfview.FPDF_GetPageWidth(page), fpdfview.FPDF_GetPageHeight(page));
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        }, ct);
    }

    public Task<PdfRenderedTile?> RenderPageBgraAsync(
        int pageIndex,
        int widthPx,
        int heightPx,
        long? viewportGeneration = null,
        CancellationToken ct = default)
    {
        return RunOnWorkerAsync<PdfRenderedTile?>(() =>
        {
            if (ct.IsCancellationRequested) return null;
            if (viewportGeneration.HasValue && viewportGeneration.Value < Volatile.Read(ref _activeViewportGeneration))
                return null;

            EnsureOpen(pageIndex);
            int w = Math.Max(1, widthPx);
            int h = Math.Max(1, heightPx);

            var page = fpdfview.FPDF_LoadPage(_document!, pageIndex);
            if (page == null || page.__Instance == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load PDF page {pageIndex}.");

            try
            {
                var bitmap = fpdfview.FPDFBitmapCreate(w, h, 1);
                if (bitmap == null || bitmap.__Instance == IntPtr.Zero)
                    throw new InvalidOperationException("FPDFBitmapCreate failed.");

                try
                {
                    fpdfview.FPDFBitmapFillRect(bitmap, 0, 0, w, h, 0xFFFFFFFFu);
                    // Flags: 0x01 = FPDF_ANNOT
                    fpdfview.FPDF_RenderPageBitmap(bitmap, page, 0, 0, w, h, 0, 0x01);

                    IntPtr bufferPtr = fpdfview.FPDFBitmapGetBuffer(bitmap);
                    int stride = fpdfview.FPDFBitmapGetStride(bitmap);
                    var pixels = new byte[stride * h];
                    Marshal.Copy(bufferPtr, pixels, 0, pixels.Length);

                    return new PdfRenderedTile(pageIndex, w, h, stride, pixels);
                }
                finally
                {
                    fpdfview.FPDFBitmapDestroy(bitmap);
                }
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        }, ct);
    }

    public Task<PdfPageText> ExtractPageTextAsync(int pageIndex, CancellationToken ct = default)
    {
        return RunOnWorkerAsync(() =>
        {
            EnsureOpen(pageIndex);
            var page = fpdfview.FPDF_LoadPage(_document!, pageIndex);
            if (page == null || page.__Instance == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load PDF page {pageIndex}.");

            try
            {
                var textPage = fpdf_text.FPDFTextLoadPage(page);
                if (textPage == null || textPage.__Instance == IntPtr.Zero)
                    return new PdfPageText(pageIndex, string.Empty, Array.Empty<PdfCharBox>());

                try
                {
                    int charCount = fpdf_text.FPDFTextCountChars(textPage);
                    if (charCount <= 0)
                        return new PdfPageText(pageIndex, string.Empty, Array.Empty<PdfCharBox>());

                    var buf = new ushort[charCount + 1];
                    int written = fpdf_text.FPDFTextGetText(textPage, 0, charCount, ref buf[0]);
                    int actualLen = Math.Max(0, written - 1); // exclude null terminator
                    var chars = new char[actualLen];
                    for (int i = 0; i < actualLen; i++) chars[i] = (char)buf[i];
                    string text = new string(chars);

                    var boxes = new List<PdfCharBox>(actualLen);
                    for (int i = 0; i < actualLen; i++)
                    {
                        double left = 0, right = 0, bottom = 0, top = 0;
                        if (fpdf_text.FPDFTextGetCharBox(textPage, i, ref left, ref right, ref bottom, ref top) != 0)
                        {
                            var rect = RectD.FromMinMax(
                                Math.Min(left, right),
                                Math.Min(bottom, top),
                                Math.Max(left, right),
                                Math.Max(bottom, top));
                            boxes.Add(new PdfCharBox(chars[i], rect));
                        }
                    }

                    return new PdfPageText(pageIndex, text, boxes);
                }
                finally
                {
                    fpdf_text.FPDFTextClosePage(textPage);
                }
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        }, ct);
    }

    public Task<IReadOnlyList<PdfLinkItem>> GetPageLinksAsync(int pageIndex, CancellationToken ct = default)
    {
        return RunOnWorkerAsync<IReadOnlyList<PdfLinkItem>>(() =>
        {
            EnsureOpen(pageIndex);
            var page = fpdfview.FPDF_LoadPage(_document!, pageIndex);
            if (page == null || page.__Instance == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load PDF page {pageIndex}.");

            try
            {
                var links = new List<PdfLinkItem>();
                IntPtr docPtr = _document!.__Instance;
                IntPtr pagePtr = page.__Instance;
                int startPos = 0;
                IntPtr linkPtr = IntPtr.Zero;

                while (NativePdfiumLinks.FPDFLink_Enumerate(pagePtr, ref startPos, out linkPtr) != 0 &&
                       linkPtr != IntPtr.Zero)
                {
                    if (NativePdfiumLinks.FPDFLink_GetAnnotRect(linkPtr, out var rect) == 0)
                        continue;

                    var bounds = RectD.FromMinMax(
                        Math.Min(rect.Left, rect.Right),
                        Math.Min(rect.Bottom, rect.Top),
                        Math.Max(rect.Left, rect.Right),
                        Math.Max(rect.Bottom, rect.Top));

                    int? destPage = null;
                    string? uri = null;

                    IntPtr destPtr = NativePdfiumLinks.FPDFLink_GetDest(docPtr, linkPtr);
                    if (destPtr != IntPtr.Zero)
                    {
                        int pIdx = NativePdfiumLinks.FPDFDest_GetDestPageIndex(docPtr, destPtr);
                        if (pIdx >= 0) destPage = pIdx;
                    }

                    IntPtr actionPtr = NativePdfiumLinks.FPDFLink_GetAction(linkPtr);
                    if (actionPtr != IntPtr.Zero)
                    {
                        if (!destPage.HasValue)
                        {
                            IntPtr actDest = NativePdfiumLinks.FPDFAction_GetDest(docPtr, actionPtr);
                            if (actDest != IntPtr.Zero)
                            {
                                int pIdx = NativePdfiumLinks.FPDFDest_GetDestPageIndex(docPtr, actDest);
                                if (pIdx >= 0) destPage = pIdx;
                            }
                        }

                        uint uriLen = NativePdfiumLinks.FPDFAction_GetURIPath(docPtr, actionPtr, IntPtr.Zero, 0);
                        if (uriLen > 1)
                        {
                            IntPtr buf = Marshal.AllocHGlobal((int)uriLen);
                            try
                            {
                                NativePdfiumLinks.FPDFAction_GetURIPath(docPtr, actionPtr, buf, uriLen);
                                var bytes = new byte[uriLen - 1];
                                Marshal.Copy(buf, bytes, 0, bytes.Length);
                                uri = Encoding.UTF8.GetString(bytes);
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(buf);
                            }
                        }
                    }

                    if (destPage.HasValue || !string.IsNullOrWhiteSpace(uri))
                    {
                        links.Add(new PdfLinkItem(bounds, destPage, uri));
                    }
                }

                return links;
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        }, ct);
    }

    private static class NativePdfiumLinks
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct FsRectF
        {
            public float Left;
            public float Top;
            public float Right;
            public float Bottom;
        }

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFLink_Enumerate(IntPtr page, ref int startPos, out IntPtr linkAnnot);

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFLink_GetAnnotRect(IntPtr linkAnnot, out FsRectF rect);

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFLink_GetDest(IntPtr document, IntPtr link);

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFLink_GetAction(IntPtr link);

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr FPDFAction_GetDest(IntPtr document, IntPtr action);

        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        public static extern uint FPDFAction_GetURIPath(IntPtr document, IntPtr action, IntPtr buffer, uint buflen);
    }

    public Task CloseAsync()
    {
        if (_disposed) return Task.CompletedTask;
        return RunOnWorkerAsync(() =>
        {
            CloseDocumentInternal();
            return true;
        }, CancellationToken.None);
    }

    private static List<PdfOutlineItem> ExtractOutlinesInternal(FpdfDocumentT doc, FpdfBookmarkT? parent, int maxDepth)
    {
        var list = new List<PdfOutlineItem>();
        if (maxDepth <= 0) return list;

        var bm = fpdf_doc.FPDFBookmarkGetFirstChild(doc, parent);
        while (bm != null && bm.__Instance != IntPtr.Zero)
        {
            string title = GetBookmarkTitle(bm);
            int pageIdx = -1;
            var dest = fpdf_doc.FPDFBookmarkGetDest(doc, bm);
            if (dest != null && dest.__Instance != IntPtr.Zero)
            {
                pageIdx = fpdf_doc.FPDFDestGetDestPageIndex(doc, dest);
            }

            var children = ExtractOutlinesInternal(doc, bm, maxDepth - 1);
            list.Add(new PdfOutlineItem(title, pageIdx, children));

            bm = fpdf_doc.FPDFBookmarkGetNextSibling(doc, bm);
        }

        return list;
    }

    private static string GetBookmarkTitle(FpdfBookmarkT bm)
    {
        uint bytesNeeded = fpdf_doc.FPDFBookmarkGetTitle(bm, IntPtr.Zero, 0);
        if (bytesNeeded <= 2) return string.Empty;

        IntPtr unmanaged = Marshal.AllocHGlobal((int)bytesNeeded);
        try
        {
            fpdf_doc.FPDFBookmarkGetTitle(bm, unmanaged, bytesNeeded);
            var managed = new byte[bytesNeeded];
            Marshal.Copy(unmanaged, managed, 0, (int)bytesNeeded);
            return Encoding.Unicode.GetString(managed, 0, (int)bytesNeeded - 2);
        }
        finally
        {
            Marshal.FreeHGlobal(unmanaged);
        }
    }

    private void EnsureOpen(int pageIndex)
    {
        if (_document == null)
            throw new InvalidOperationException("No PDF document is currently open.");
        if (pageIndex < 0 || pageIndex >= _pageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex), $"Page index {pageIndex} out of range [0..{_pageCount - 1}].");
    }

    private void CloseDocumentInternal()
    {
        if (_document != null)
        {
            fpdfview.FPDF_CloseDocument(_document);
            _document = null;
            _filePath = null;
            _pageCount = 0;
        }
    }

    private Task<T> RunOnWorkerAsync<T>(Func<T> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                tcs.TrySetResult(work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private void WorkerLoop()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            action();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var done = new ManualResetEventSlim(false);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    CloseDocumentInternal();
                    lock (s_libLock)
                    {
                        s_libRefCount--;
                        if (s_libRefCount <= 0)
                        {
                            s_libRefCount = 0;
                            fpdfview.FPDF_DestroyLibrary();
                        }
                    }
                }
                finally
                {
                    done.Set();
                }
            });
            done.Wait(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException)
        {
            // Queue already completed
        }
        finally
        {
            _queue.CompleteAdding();
            _workerThread.Join(TimeSpan.FromSeconds(2));
            _queue.Dispose();
            done.Dispose();
        }
    }
}
