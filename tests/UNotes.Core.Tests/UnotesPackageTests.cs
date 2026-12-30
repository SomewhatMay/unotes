using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Packaging;
using UNotes.Core.Pdf;
using UNotes.Core.Storage;
using Xunit;
using Xunit.Abstractions;

namespace UNotes.Core.Tests;

public sealed class UnotesPackageTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;

    public UnotesPackageTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"unotes-pkg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private SqliteStore CreateStore(string name)
    {
        var dir = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(dir);
        return new SqliteStore(Path.Combine(dir, "library.db"), synchronousFull: false);
    }

    // -------------------------------------------------------------------------
    // Case 1: Full Notebook Round-Trip Fidelity
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(ScrollDirection.Vertical)]
    [InlineData(ScrollDirection.Horizontal)]
    public void FullNotebook_RoundTrip_PreservesMetadataPagesStrokesObjectsAssetsAndLayout(ScrollDirection scrollDirection)
    {
        using var srcStore = CreateStore($"src-{scrollDirection}");
        using var dstStore = CreateStore($"dst-{scrollDirection}");

        // Create a real PDF fixture and a fake PNG asset on disk
        string pdfPath = Path.Combine(_tempDir, $"sample-{scrollDirection}.pdf");
        PdfFixtureGenerator.GenerateMultiPagePdf(pdfPath, pageCount: 2);

        string imgPath = Path.Combine(_tempDir, $"img-{scrollDirection}.png");
        byte[] imgBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];
        File.WriteAllBytes(imgPath, imgBytes);
        string storedImgPath = SqliteStore.StoreImageAsset(imgPath, srcStore.AssetsDirectory);

        var nb = new NotebookModel
        {
            Id = Guid.NewGuid(),
            Title = $"Physics & Math ({scrollDirection})",
            CoverColorArgb = 0xFF0F766E,
            CoverStyle = NotebookCoverStyle.Academic,
            PaperTemplate = PaperTemplate.Cornell,
            PaperColor = PaperColor.Cream,
            PageSize = PageSize.Letter,
            IsLandscape = false,
            CanvasMode = CanvasMode.FixedPages,
            ScrollDirection = scrollDirection,
            IsFavorite = true,
            PdfPath = pdfPath
        };
        var doc = DocumentModel.FromNotebookModel(nb);

        // 3 active pages with mixed templates, colors, rotations, bookmarks, and shared PDF
        var page0 = new PageModel
        {
            PageId = Guid.NewGuid(),
            NotebookId = doc.Id,
            PageIndex = 0,
            Width = 816,
            Height = 1056,
            Template = PaperTemplate.Ruled,
            PaperColor = PaperColor.White,
            RotationDegrees = 0,
            IsBookmarked = true,
            PdfSourcePath = pdfPath,
            PdfPageIndex = 0
        };
        var page1 = new PageModel
        {
            PageId = Guid.NewGuid(),
            NotebookId = doc.Id,
            PageIndex = 1,
            Width = 794,
            Height = 1123,
            Template = PaperTemplate.Grid,
            PaperColor = PaperColor.Cream,
            RotationDegrees = 90,
            IsBookmarked = false,
            PdfSourcePath = pdfPath,
            PdfPageIndex = 1
        };
        var page2 = new PageModel
        {
            PageId = Guid.NewGuid(),
            NotebookId = doc.Id,
            PageIndex = 2,
            Width = 794,
            Height = 1123,
            Template = PaperTemplate.Cornell,
            PaperColor = PaperColor.Dark,
            RotationDegrees = 180,
            IsBookmarked = true
        };
        doc.Pages.AddRange([page0, page1, page2]);
        srcStore.UpsertDocument(doc);

        // Compute world rects using PageLayoutEngine
        var layout = new PageLayoutEngine();
        layout.UpdateLayout(doc.Pages, scrollDirection);
        var r0 = layout.GetPageRect(0);
        var r1 = layout.GetPageRect(1);
        var r2 = layout.GetPageRect(2);

        // Add strokes of all 5 tools + filled geometric shape + soft-deleted stroke
        var tools = new[]
        {
            StrokeTool.FountainPen,
            StrokeTool.BallPen,
            StrokeTool.Highlighter,
            StrokeTool.BrushPen,
            StrokeTool.Pencil
        };

        for (int t = 0; t < tools.Length; t++)
        {
            var pts = new StrokePoint[12];
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = new StrokePoint(i * 4.5f, MathF.Sin(i * 0.5f) * 3.0f, 0.3f + i * 0.05f, 0.12f, -0.08f, 1_000_000L + i * 8333L);
            }
            var stroke = new Stroke(
                Guid.NewGuid(),
                pageIndex: t % 3,
                tool: tools[t],
                colorArgb: 0xFF112233 + (uint)(t * 0x001100),
                baseWidth: 2.0f + t * 0.75f,
                tipSharpness: 0.4f + t * 0.1f,
                originX: (t % 3 == 0 ? r0 : t % 3 == 1 ? r1 : r2).MinX + 40.0 + t * 10.0,
                originY: (t % 3 == 0 ? r0 : t % 3 == 1 ? r1 : r2).MinY + 60.0 + t * 15.0,
                points: pts,
                zOrder: t + 1,
                isDeleted: false,
                fillColorArgb: t == 1 ? 0x442563EB : 0u,
                isGeometricShape: t == 1);

            var pid = doc.Pages[t % 3].PageId;
            srcStore.UpsertStroke(doc.Id, stroke, pid);
        }

        // Soft-deleted tombstone stroke — MUST be excluded from export
        var deletedStroke = new Stroke(
            Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFFFF0000, 3f, 0.5f,
            r0.MinX + 10, r0.MinY + 10,
            [new StrokePoint(0, 0, 0.5f, 0, 0, 0), new StrokePoint(10, 10, 0.5f, 0, 0, 8333)],
            zOrder: 99, isDeleted: true);
        srcStore.UpsertStroke(doc.Id, deletedStroke, page0.PageId);

        // Canvas objects: Image (reused on 2 pages -> deduplicated!), TextBox, Tape, PdfHighlight + soft-deleted object
        var imgObj0 = CanvasObject.CreateImage(0, page0.PageId, new RectD(r0.MinX + 50, r0.MinY + 100, 200, 150), storedImgPath, zOrder: 10);
        imgObj0.CropLeft = 0.1f; imgObj0.CropTop = 0.05f; imgObj0.CropRight = 0.9f; imgObj0.CropBottom = 0.95f;
        imgObj0.RotationDegrees = 15.0;

        var imgObj1 = CanvasObject.CreateImage(1, page1.PageId, new RectD(r1.MinX + 60, r1.MinY + 80, 180, 120), storedImgPath, zOrder: 11);

        var textObj = CanvasObject.CreateTextBox(1, page1.PageId, new RectD(r1.MinX + 30, r1.MinY + 250, 240, 80), "E = mc^2", 0xFF0F172A, 18f, "Georgia", zOrder: 12);
        textObj.BackgroundColorArgb = 0xEEFEF3C7;
        textObj.BorderColorArgb = 0xFFD97706;

        var tapeObj = CanvasObject.CreateTape(2, page2.PageId, new RectD(r2.MinX + 100, r2.MinY + 200, 160, 28), 0xFF2563EB, zOrder: 13);
        tapeObj.IsRevealed = true;

        var hlObj = CanvasObject.CreatePdfHighlight(
            0, page0.PageId,
            [new RectD(r0.MinX + 20, r0.MinY + 30, 120, 14), new RectD(r0.MinX + 20, r0.MinY + 48, 90, 14)],
            0x66FFE600, zOrder: 14);

        var deletedObj = CanvasObject.CreateTextBox(0, page0.PageId, new RectD(r0.MinX, r0.MinY, 50, 20), "DELETED", zOrder: 99);
        deletedObj.IsDeleted = true;

        foreach (var o in new[] { imgObj0, imgObj1, textObj, tapeObj, hlObj, deletedObj })
            srcStore.UpsertCanvasObject(doc.Id, o);

        // Export
        string pkgPath = Path.Combine(_tempDir, $"export-{scrollDirection}.unotes");
        var exp = UnotesPackageService.ExportNotebook(srcStore, doc.Id, pkgPath);
        Assert.Equal(3, exp.PageCount);
        Assert.Equal(5, exp.StrokeCount);   // Soft-deleted stroke excluded
        Assert.Equal(5, exp.ObjectCount);   // Soft-deleted object excluded
        Assert.Equal(2, exp.AssetCount);    // 1 deduplicated PDF + 1 deduplicated PNG
        Assert.Empty(exp.Warnings);

        // Verify mimetype entry #1 is STORED uncompressed
        using (var zip = ZipFile.OpenRead(pkgPath))
        {
            Assert.Equal("mimetype", zip.Entries[0].FullName);
            Assert.Equal(zip.Entries[0].Length, zip.Entries[0].CompressedLength);
            using var sr = new StreamReader(zip.Entries[0].Open(), Encoding.UTF8);
            Assert.Equal("application/vnd.unotes.notebook", sr.ReadToEnd());
        }

        // Import into a brand-new SqliteStore
        var imp = UnotesPackageService.ImportNotebook(dstStore, pkgPath);
        Assert.Empty(imp.Warnings);
        Assert.NotEqual(doc.Id, imp.Notebook.Id); // Fresh GUID
        Assert.Equal(doc.Title, imp.Notebook.Title);
        Assert.Equal(doc.CoverColorArgb, imp.Notebook.CoverColorArgb);
        Assert.Equal(doc.CoverStyle, imp.Notebook.CoverStyle);
        Assert.Equal(doc.PaperTemplate, imp.Notebook.PaperTemplate);
        Assert.Equal(doc.PaperColor, imp.Notebook.PaperColor);
        Assert.Equal(doc.PageSize, imp.Notebook.PageSize);
        Assert.Equal(doc.IsLandscape, imp.Notebook.IsLandscape);
        Assert.Equal(doc.CanvasMode, imp.Notebook.CanvasMode);
        Assert.Equal(scrollDirection, imp.Notebook.ScrollDirection);
        Assert.True(imp.Notebook.IsFavorite);
        Assert.NotNull(imp.Notebook.PdfPath);
        Assert.True(File.Exists(imp.Notebook.PdfPath));
        Assert.StartsWith(dstStore.AssetsDirectory, imp.Notebook.PdfPath, StringComparison.OrdinalIgnoreCase);

        var importedDoc = dstStore.LoadDocument(imp.Notebook.Id);
        Assert.NotNull(importedDoc);
        Assert.Equal(3, importedDoc!.Pages.Count);
        Assert.Equal(PaperTemplate.Ruled, importedDoc.Pages[0].Template);
        Assert.True(importedDoc.Pages[0].IsBookmarked);
        Assert.Equal(90, importedDoc.Pages[1].RotationDegrees);
        Assert.Equal(PaperColor.Cream, importedDoc.Pages[1].PaperColor);
        Assert.Equal(1, importedDoc.Pages[1].PdfPageIndex);
        Assert.Equal(importedDoc.Pages[0].PdfSourcePath, importedDoc.Pages[1].PdfSourcePath); // Deduplicated PDF path
        Assert.Equal(180, importedDoc.Pages[2].RotationDegrees);
        Assert.Equal(PaperColor.Dark, importedDoc.Pages[2].PaperColor);
        Assert.True(importedDoc.Pages[2].IsBookmarked);

        var impStrokes = dstStore.LoadStrokes(imp.Notebook.Id);
        Assert.Equal(5, impStrokes.Count);
        for (int t = 0; t < tools.Length; t++)
        {
            var s = impStrokes[t];
            Assert.Equal(tools[t], s.Tool);
            Assert.Equal(t == 1, s.IsGeometricShape);
            Assert.Equal(t == 1 ? 0x442563EB : 0u, s.FillColorArgb);
            var expectedRect = t % 3 == 0 ? r0 : t % 3 == 1 ? r1 : r2;
            Assert.Equal(expectedRect.MinX + 40.0 + t * 10.0, s.OriginX, precision: 6);
            Assert.Equal(expectedRect.MinY + 60.0 + t * 15.0, s.OriginY, precision: 6);
        }

        var impObjs = dstStore.LoadCanvasObjects(imp.Notebook.Id);
        Assert.Equal(5, impObjs.Count);
        var impImg0 = impObjs.Single(o => o.Kind == CanvasObjectKind.Image && o.PageIndex == 0);
        var impImg1 = impObjs.Single(o => o.Kind == CanvasObjectKind.Image && o.PageIndex == 1);
        Assert.NotNull(impImg0.AssetPath);
        Assert.Equal(impImg0.AssetPath, impImg1.AssetPath); // Same deduplicated file in dstStore/assets
        Assert.True(File.Exists(impImg0.AssetPath));
        Assert.Equal(imgBytes, File.ReadAllBytes(impImg0.AssetPath!));
        Assert.Equal(15.0, impImg0.RotationDegrees, precision: 4);
        Assert.Equal(0.1f, impImg0.CropLeft, precision: 4);

        var impText = impObjs.Single(o => o.Kind == CanvasObjectKind.TextBox);
        Assert.Equal("E = mc^2", impText.Text);
        Assert.Equal("Georgia", impText.FontFamily);
        Assert.Equal(18f, impText.FontSize);
        Assert.Equal(r1.MinX + 30.0, impText.WorldRect.MinX, precision: 4);
        Assert.Equal(r1.MinY + 250.0, impText.WorldRect.MinY, precision: 4);

        var impTape = impObjs.Single(o => o.Kind == CanvasObjectKind.Tape);
        Assert.True(impTape.IsRevealed);
        Assert.Equal(r2.MinX + 100.0, impTape.WorldRect.MinX, precision: 4);

        var impHl = impObjs.Single(o => o.Kind == CanvasObjectKind.PdfHighlight);
        Assert.Equal(2, impHl.HighlightRects.Count);
        Assert.Equal(r0.MinX + 20.0, impHl.HighlightRects[0].MinX, precision: 4);
        Assert.Equal(r0.MinY + 48.0, impHl.HighlightRects[1].MinY, precision: 4);

        // Duplicate import must create a completely independent notebook with new GUIDs
        var imp2 = UnotesPackageService.ImportNotebook(dstStore, pkgPath);
        Assert.NotEqual(imp.Notebook.Id, imp2.Notebook.Id);
        Assert.Equal(2, dstStore.ListNotebooks(allActive: true).Count);
    }

    [Fact]
    public void InfiniteCanvas_RoundTrip_PreservesExactWorldCoordinates()
    {
        using var srcStore = CreateStore("inf-src");
        using var dstStore = CreateStore("inf-dst");

        var doc = DocumentModel.CreateDefault("Infinite Mindmap", CanvasMode.InfiniteCanvas);
        srcStore.UpsertDocument(doc);
        var pid = doc.Pages[0].PageId;

        var stroke = new Stroke(
            Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.55f,
            originX: 123456.75, originY: -98765.25,
            points: [new StrokePoint(0, 0, 0.5f, 0, 0, 0), new StrokePoint(25.5f, -12.25f, 0.8f, 0, 0, 8333)],
            zOrder: 1);
        srcStore.UpsertStroke(doc.Id, stroke, pid);

        var tb = CanvasObject.CreateTextBox(0, pid, new RectD(-50000.5, 42000.25, 300, 100), "Far away node", zOrder: 2);
        srcStore.UpsertCanvasObject(doc.Id, tb);

        string pkgPath = Path.Combine(_tempDir, "infinite.unotes");
        UnotesPackageService.ExportNotebook(srcStore, doc.Id, pkgPath);

        var imp = UnotesPackageService.ImportNotebook(dstStore, pkgPath);
        Assert.Equal(CanvasMode.InfiniteCanvas, imp.Notebook.CanvasMode);

        var impStroke = dstStore.LoadStrokes(imp.Notebook.Id).Single();
        Assert.Equal(123456.75, impStroke.OriginX, precision: 6);
        Assert.Equal(-98765.25, impStroke.OriginY, precision: 6);

        var impTb = dstStore.LoadCanvasObjects(imp.Notebook.Id).Single();
        Assert.Equal(-50000.5, impTb.WorldRect.MinX, precision: 6);
        Assert.Equal(42000.25, impTb.WorldRect.MinY, precision: 6);
    }

    // -------------------------------------------------------------------------
    // Case 2: Compression vs. Imperceptibility Benchmark & Verification
    // -------------------------------------------------------------------------

    [Fact]
    public void CompressionVsImperceptibility_10kStrokes_Subscripts_GeometricShapes_AndIdempotency()
    {
        // (a) 10,000 realistic 120Hz handwriting strokes (60 points each = 600,000 points)
        const int strokeCount = 10_000;
        const int ptsPerStroke = 60;
        var handwritingStrokes = GenerateRealistic120HzHandwriting(strokeCount, ptsPerStroke);

        using var store = CreateStore("bench-10k");
        var doc = DocumentModel.CreateDefault("10k Benchmark", CanvasMode.FixedPages);
        store.UpsertDocument(doc);
        var pid = doc.Pages[0].PageId;

        store.ExecuteInTransaction(() =>
        {
            foreach (var s in handwritingStrokes)
                store.UpsertStroke(doc.Id, s, pid);
        });

        string pkgDefault = Path.Combine(_tempDir, "bench-10k-100x.unotes");
        string pkgAdaptive = Path.Combine(_tempDir, "bench-10k-adaptive.unotes");

        var expDefault = UnotesPackageService.ExportNotebook(
            store, doc.Id, pkgDefault,
            new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: true));
        var expAdaptive = UnotesPackageService.ExportNotebook(
            store, doc.Id, pkgAdaptive,
            new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: false));

        long rawStrokePointBytes = (long)strokeCount * ptsPerStroke * StrokePoint.SerializedByteSize; // 16.8 MB
        // Measure naive JSON size on a 1,000-stroke slice and extrapolate linearly (exact to <0.5%)
        byte[] sampleJson = JsonSerializer.SerializeToUtf8Bytes(
            handwritingStrokes.Take(1000).Select(s => s.Points.Select(p => new { p.X, p.Y, p.Pressure, p.TiltX, p.TiltY, p.TimestampUs })));
        long estimatedNaiveJsonBytes = sampleJson.LongLength * 10L;

        double ratioVsRaw = (double)rawStrokePointBytes / expAdaptive.FileSizeBytes;
        double ratioVsJson = (double)estimatedNaiveJsonBytes / expAdaptive.FileSizeBytes;

        _output.WriteLine($"[10k Strokes / 600k pts] Raw StrokePoint: {rawStrokePointBytes / 1024.0 / 1024.0:F2} MB");
        _output.WriteLine($"[10k Strokes / 600k pts] Naive JSON (est): {estimatedNaiveJsonBytes / 1024.0 / 1024.0:F2} MB");
        _output.WriteLine($"[10k Strokes / 600k pts] .unotes (100x):   {expDefault.FileSizeBytes / 1024.0 / 1024.0:F2} MB ({(double)rawStrokePointBytes / expDefault.FileSizeBytes:F2}x vs raw)");
        _output.WriteLine($"[10k Strokes / 600k pts] .unotes (adapt):  {expAdaptive.FileSizeBytes / 1024.0 / 1024.0:F2} MB ({ratioVsRaw:F2}x vs raw, {ratioVsJson:F2}x vs JSON)");

        Assert.True(ratioVsRaw >= 6.0, $"Expected >= 6x compression vs raw StrokePoint, got {ratioVsRaw:F2}x");
        Assert.True(ratioVsJson >= 15.0, $"Expected >= 15x compression vs naive JSON, got {ratioVsJson:F2}x");

        // Measure imperceptibility at 800% zoom @ 200% DPI (16 physical px / DIP)
        const float extremeScale = 16.0f; // 800% zoom * 200% DPI

        // Sample 200 handwriting strokes for outline vertex deviation
        var hwSlice = handwritingStrokes.Take(200).ToList();
        var (hwPt100, hwOut100) = MeasureMaxDeviation(hwSlice, extremeScale, new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: true));
        var (hwPtAdp, hwOutAdp) = MeasureMaxDeviation(hwSlice, extremeScale, new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: false));
        _output.WriteLine($"[Handwriting @ 16px/DIP] 100x:     maxPt={hwPt100:F4} px, maxOutline={hwOut100:F4} px");
        _output.WriteLine($"[Handwriting @ 16px/DIP] adaptive: maxPt={hwPtAdp:F4} px, maxOutline={hwOutAdp:F4} px");

        // (b) Tiny 4pt subscripts & fine cursive (~5.3 DIP tall, dense spacing ~0.25-0.4 DIP)
        var fineSubscripts = GenerateTiny4ptSubscripts();
        var (subPt100, subOut100) = MeasureMaxDeviation(fineSubscripts, extremeScale, new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: true));
        var (subPtAdp, subOutAdp) = MeasureMaxDeviation(fineSubscripts, extremeScale, new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: false));
        _output.WriteLine($"[4pt Subscripts @ 16px/DIP] 100x:     maxPt={subPt100:F4} px, maxOutline={subOut100:F4} px");
        _output.WriteLine($"[4pt Subscripts @ 16px/DIP] adaptive: maxPt={subPtAdp:F4} px, maxOutline={subOutAdp:F4} px");

        // (c) Geometric shapes (IsGeometricShape = true): 90-degree rectangle, triangle, circle, 45-degree line
        var geoShapes = GenerateGeometricShapes();
        var (geoPt100, geoOut100) = MeasureMaxDeviation(geoShapes, extremeScale, new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: true));
        var (geoPtAdp, geoOutAdp) = MeasureMaxDeviation(geoShapes, extremeScale, new UnotesInkCodec.InkEncodeOptions(ForceDefaultSpatialScale: false));
        _output.WriteLine($"[Geometric Shapes @ 16px/DIP] 100x:     maxPt={geoPt100:F4} px, maxOutline={geoOut100:F4} px");
        _output.WriteLine($"[Geometric Shapes @ 16px/DIP] adaptive: maxPt={geoPtAdp:F4} px, maxOutline={geoOutAdp:F4} px");

        // Assert imperceptibility thresholds for adaptive codec at extreme 800% zoom @ 200% DPI (16 px/DIP):
        Assert.True(hwPtAdp <= 0.16f, $"Handwriting point error {hwPtAdp:F4} px exceeded 0.16 px");
        Assert.True(hwOutAdp <= 0.20f, $"Handwriting outline error {hwOutAdp:F4} px exceeded 0.20 px");
        Assert.True(subPtAdp <= 0.05f, $"4pt subscript point error {subPtAdp:F4} px exceeded 0.05 px");
        Assert.True(subOutAdp <= 0.12f, $"4pt subscript outline error {subOutAdp:F4} px exceeded 0.12 px");
        Assert.True(geoPtAdp <= 0.02f, $"Geometric shape point error {geoPtAdp:F4} px exceeded 0.02 px");
        Assert.True(geoOutAdp <= 0.05f, $"Geometric shape outline error {geoOutAdp:F4} px exceeded 0.05 px");

        // (e) 2nd round-trip (export -> import -> export -> import) exact idempotency (0.0 drift)
        using var storeA = CreateStore("idem-a");
        using var storeB = CreateStore("idem-b");
        var docIdem = DocumentModel.CreateDefault("Idempotency", CanvasMode.FixedPages);
        storeA.UpsertDocument(docIdem);
        var mixedStrokes = hwSlice.Take(20).Concat(fineSubscripts).Concat(geoShapes).ToList();
        storeA.ExecuteInTransaction(() =>
        {
            foreach (var s in mixedStrokes)
                storeA.UpsertStroke(docIdem.Id, s, docIdem.Pages[0].PageId);
        });

        string pkg1 = Path.Combine(_tempDir, "idem-1.unotes");
        string pkg2 = Path.Combine(_tempDir, "idem-2.unotes");
        UnotesPackageService.ExportNotebook(storeA, docIdem.Id, pkg1);
        var imp1 = UnotesPackageService.ImportNotebook(storeB, pkg1);
        UnotesPackageService.ExportNotebook(storeB, imp1.Notebook.Id, pkg2);
        var imp2 = UnotesPackageService.ImportNotebook(storeB, pkg2);

        var strokes1 = storeB.LoadStrokes(imp1.Notebook.Id);
        var strokes2 = storeB.LoadStrokes(imp2.Notebook.Id);
        Assert.Equal(strokes1.Count, strokes2.Count);

        double maxDrift = 0.0;
        for (int i = 0; i < strokes1.Count; i++)
        {
            Assert.Equal(strokes1[i].Points.Length, strokes2[i].Points.Length);
            for (int p = 0; p < strokes1[i].Points.Length; p++)
            {
                var a = strokes1[i].Points[p];
                var b = strokes2[i].Points[p];
                maxDrift = Math.Max(maxDrift, Math.Abs(a.X - b.X));
                maxDrift = Math.Max(maxDrift, Math.Abs(a.Y - b.Y));
                maxDrift = Math.Max(maxDrift, Math.Abs(a.Pressure - b.Pressure));
                maxDrift = Math.Max(maxDrift, Math.Abs(a.TiltX - b.TiltX));
                maxDrift = Math.Max(maxDrift, Math.Abs(a.TiltY - b.TiltY));
                Assert.Equal(a.TimestampUs, b.TimestampUs);
            }
        }

        _output.WriteLine($"[2nd Round-Trip Idempotency] maxDrift = {maxDrift:G}");
        Assert.Equal(0.0, maxDrift);
    }

    // -------------------------------------------------------------------------
    // Case 3: Forward/Backward Compatibility & Security
    // -------------------------------------------------------------------------

    [Fact]
    public void MinReaderVersion_NewerThanSupported_ThrowsClearUserMessage()
    {
        using var store = CreateStore("minver");
        string pkgPath = Path.Combine(_tempDir, "future.unotes");

        var manifest = new UnotesManifest
        {
            FormatVersion = 99,
            MinReaderVersion = 99,
            Notebook = new UnotesNotebookDto { Title = "Future Notebook" }
        };
        WriteCustomZip(pkgPath, [
            ("mimetype", Encoding.UTF8.GetBytes("application/vnd.unotes.notebook"), CompressionLevel.NoCompression),
            ("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), CompressionLevel.Optimal)
        ]);

        var ex = Assert.Throws<UnotesPackageException>(() => UnotesPackageService.ImportNotebook(store, pkgPath));
        Assert.Equal("This .unotes file requires a newer version of uNotes.", ex.Message);
    }

    [Fact]
    public void ForwardCompatibility_UnknownEnumsJsonFieldsZipEntriesAndTrailingInkBytes_LoadCleanly()
    {
        using var store = CreateStore("fwdcompat");
        string pkgPath = Path.Combine(_tempDir, "fwdcompat.unotes");

        // Encode 1 valid stroke, then append 6 unknown trailing bytes and bump byteLength accordingly
        var validStroke = new Stroke(
            Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.5f, 10, 20,
            [new StrokePoint(0, 0, 0.5f, 0, 0, 0), new StrokePoint(10, 5, 0.7f, 0, 0, 8333)], zOrder: 1);
        byte[] rawInk = UnotesInkCodec.EncodePageStrokes([validStroke]);
        byte[] extendedInk = new byte[rawInk.Length + 6];
        rawInk.CopyTo(extendedInk, 0);
        uint origLen = BinaryPrimitives.ReadUInt32LittleEndian(rawInk.AsSpan(11, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(extendedInk.AsSpan(11, 4), origLen + 6);
        extendedInk[^1] = 0xAA;

        string manifestJson = """
            {
              "formatVersion": 2,
              "minReaderVersion": 1,
              "appVersion": "9.0.0",
              "futureTopLevel": { "enabled": true },
              "notebook": {
                "title": "Forward Compat Note",
                "coverStyle": "HolographicCover",
                "paperTemplate": "HexagonalFutureGrid",
                "paperColor": "NeonUltraviolet",
                "pageSize": "A0Poster",
                "canvasMode": "FixedPages",
                "scrollDirection": "Diagonal",
                "futureNotebookProp": 42
              },
              "pages": [
                { "pageId": "11111111-1111-1111-1111-111111111111", "pageIndex": 0, "jsonPath": "pages/p0.json", "inkPath": "pages/p0.ink" }
              ],
              "assets": {}
            }
            """;

        string pageJson = """
            {
              "pageId": "11111111-1111-1111-1111-111111111111",
              "pageIndex": 0,
              "width": 794,
              "height": 1123,
              "paperTemplate": "UnknownTemplateV9",
              "paperColor": "UnknownColorV9",
              "rotationDegrees": 0,
              "coordinateSpace": "page-local",
              "futurePageProp": [1, 2, 3],
              "strokes": [
                {
                  "id": "22222222-2222-2222-2222-222222222222",
                  "tool": "CalligraphyLaserPenV9",
                  "colorArgb": 4279900718,
                  "baseWidth": 2.5,
                  "tipSharpness": 0.5,
                  "originX": 10,
                  "originY": 20,
                  "zOrder": 1,
                  "pointCount": 2,
                  "futureStrokeProp": "ignored"
                }
              ],
              "objects": [
                {
                  "id": "33333333-3333-3333-3333-333333333333",
                  "kind": "AudioStickyV9",
                  "x": 5, "y": 5, "width": 50, "height": 20,
                  "text": "Fallback text",
                  "futureObjProp": true
                }
              ]
            }
            """;

        WriteCustomZip(pkgPath, [
            ("mimetype", Encoding.UTF8.GetBytes("application/vnd.unotes.notebook"), CompressionLevel.NoCompression),
            ("manifest.json", Encoding.UTF8.GetBytes(manifestJson), CompressionLevel.Optimal),
            ("pages/p0.json", Encoding.UTF8.GetBytes(pageJson), CompressionLevel.Optimal),
            ("pages/p0.ink", extendedInk, CompressionLevel.Optimal),
            ("extensions/future-metadata.bin", [1, 2, 3, 4, 5], CompressionLevel.Optimal)
        ]);

        var imp = UnotesPackageService.ImportNotebook(store, pkgPath);
        Assert.Empty(imp.Warnings);
        Assert.Equal("Forward Compat Note", imp.Notebook.Title);
        Assert.Equal(PaperTemplate.Ruled, imp.Notebook.PaperTemplate);     // Safe fallback
        Assert.Equal(PaperColor.White, imp.Notebook.PaperColor);           // Safe fallback
        Assert.Equal(ScrollDirection.Vertical, imp.Notebook.ScrollDirection); // Safe fallback

        var strokes = store.LoadStrokes(imp.Notebook.Id);
        Assert.Single(strokes);
        Assert.Equal(StrokeTool.FountainPen, strokes[0].Tool); // Safe fallback
        Assert.Equal(2, strokes[0].Points.Length);

        var objs = store.LoadCanvasObjects(imp.Notebook.Id);
        Assert.Single(objs);
        Assert.Equal(CanvasObjectKind.TextBox, objs[0].Kind); // Safe fallback
    }

    [Fact]
    public void CorruptedSingleStroke_IsSkippedWithWarningWithoutFailingImport()
    {
        var s0 = new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF000000, 2f, 0.5f, 0, 0,
            [new StrokePoint(0, 0, 0.5f, 0, 0, 0), new StrokePoint(10, 10, 0.5f, 0, 0, 8333)], 1);
        var s1 = new Stroke(Guid.NewGuid(), 0, StrokeTool.BallPen, 0xFF0000FF, 2f, 0.5f, 20, 20,
            [new StrokePoint(0, 0, 0.5f, 0, 0, 0), new StrokePoint(5, 5, 0.5f, 0, 0, 8333)], 2);
        var s2 = new Stroke(Guid.NewGuid(), 0, StrokeTool.BrushPen, 0xFF00FF00, 3f, 0.5f, 40, 40,
            [new StrokePoint(0, 0, 0.5f, 0, 0, 0), new StrokePoint(15, 0, 0.5f, 0, 0, 8333)], 3);

        byte[] ink = UnotesInkCodec.EncodePageStrokes([s0, s1, s2]);

        // Corrupt stroke #1 by setting its pointCount to 5000 while keeping its small byteLength -> truncated varint inside stroke #1 only
        int offset = 10;
        uint len0 = BinaryPrimitives.ReadUInt32LittleEndian(ink.AsSpan(offset + 1, 4));
        int stroke1Header = offset + 9 + (int)len0;
        BinaryPrimitives.WriteUInt32LittleEndian(ink.AsSpan(stroke1Header + 5, 4), 5000u);

        var decoded = UnotesInkCodec.DecodePageStrokes(ink);
        Assert.Equal(3, decoded.Strokes.Length);
        Assert.NotNull(decoded.Strokes[0]);
        Assert.Null(decoded.Strokes[1]);    // Corrupted stroke isolated & skipped
        Assert.NotNull(decoded.Strokes[2]); // Subsequent stroke decoded intact!
        Assert.Single(decoded.Warnings);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("pages/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\evil.txt")]
    public void ZipSlipPath_IsRejected(string evilEntryName)
    {
        using var store = CreateStore("zipslip");
        string pkgPath = Path.Combine(_tempDir, $"slip-{Guid.NewGuid():N}.unotes");
        WriteCustomZip(pkgPath, [
            ("mimetype", Encoding.UTF8.GetBytes("application/vnd.unotes.notebook"), CompressionLevel.NoCompression),
            (evilEntryName, Encoding.UTF8.GetBytes("pwned"), CompressionLevel.Optimal)
        ]);

        Assert.Throws<UnotesPackageException>(() => UnotesPackageService.ImportNotebook(store, pkgPath));
    }

    [Fact]
    public void ZipBomb_ExceedingDecompressedLimit_IsRejected()
    {
        using var store = CreateStore("zipbomb");
        string pkgPath = Path.Combine(_tempDir, "bomb.unotes");

        // 2 MB of zeros compresses to ~2 KB in DEFLATE, triggering a 256 KB test limit
        byte[] payload = new byte[2 * 1024 * 1024];
        var manifest = new UnotesManifest
        {
            FormatVersion = 1,
            MinReaderVersion = 1,
            Notebook = new UnotesNotebookDto { Title = "Bomb" },
            Assets = new Dictionary<string, UnotesAssetEntry>
            {
                ["abc"] = new() { Path = "assets/abc.bin", Extension = ".bin", ByteLength = payload.Length }
            }
        };

        WriteCustomZip(pkgPath, [
            ("mimetype", Encoding.UTF8.GetBytes("application/vnd.unotes.notebook"), CompressionLevel.NoCompression),
            ("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), CompressionLevel.Optimal),
            ("assets/abc.bin", payload, CompressionLevel.Optimal)
        ]);

        var strictOpts = new UnotesImportOptions(MaxTotalDecompressedBytes: 256 * 1024, MaxSingleEntryBytes: 256 * 1024);
        Assert.Throws<UnotesPackageException>(() => UnotesPackageService.ImportNotebook(store, pkgPath, options: strictOpts));
    }

    [Fact]
    public void CraftedUink_InflatedStrokeCountAndPointCount_RejectedWithoutLargeAllocations()
    {
        // 1) Tiny 10-byte UINK header claiming 500,000 strokes (no stroke headers follow)
        byte[] inflatedStrokeCountBlob = new byte[10];
        "UINK"u8.CopyTo(inflatedStrokeCountBlob.AsSpan(0, 4));
        inflatedStrokeCountBlob[4] = UnotesInkCodec.CurrentVersion;
        inflatedStrokeCountBlob[5] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(inflatedStrokeCountBlob.AsSpan(6, 4), 500_000u);

        long allocBefore1 = GC.GetAllocatedBytesForCurrentThread();
        var decoded1 = UnotesInkCodec.DecodePageStrokes(inflatedStrokeCountBlob);
        long allocDelta1 = GC.GetAllocatedBytesForCurrentThread() - allocBefore1;

        Assert.Empty(decoded1.Strokes);
        Assert.Single(decoded1.Warnings);
        Assert.True(allocDelta1 < 64 * 1024, $"Expected < 64 KB allocation for inflated strokeCount, got {allocDelta1} bytes.");

        // 2) Tiny 19-byte UINK blob: 1 stroke claiming pointCount = 1,000,000 with byteLength = 0
        byte[] inflatedPointCountBlob = new byte[19];
        "UINK"u8.CopyTo(inflatedPointCountBlob.AsSpan(0, 4));
        inflatedPointCountBlob[4] = UnotesInkCodec.CurrentVersion;
        inflatedPointCountBlob[5] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(inflatedPointCountBlob.AsSpan(6, 4), 1u);
        inflatedPointCountBlob[10] = (byte)(UnotesInkCodec.ChannelMask.X | UnotesInkCodec.ChannelMask.Y | UnotesInkCodec.ChannelMask.Pressure);
        BinaryPrimitives.WriteUInt32LittleEndian(inflatedPointCountBlob.AsSpan(11, 4), 0u);          // byteLength = 0
        BinaryPrimitives.WriteUInt32LittleEndian(inflatedPointCountBlob.AsSpan(15, 4), 1_000_000u);  // pointCount = 1_000_000

        long allocBefore2 = GC.GetAllocatedBytesForCurrentThread();
        var decoded2 = UnotesInkCodec.DecodePageStrokes(inflatedPointCountBlob);
        long allocDelta2 = GC.GetAllocatedBytesForCurrentThread() - allocBefore2;

        Assert.Single(decoded2.Strokes);
        Assert.Null(decoded2.Strokes[0]);
        Assert.Single(decoded2.Warnings);
        Assert.True(allocDelta2 < 64 * 1024, $"Expected < 64 KB allocation for inflated pointCount, got {allocDelta2} bytes.");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (float MaxPointErrPx, float MaxOutlineErrPx) MeasureMaxDeviation(
        IReadOnlyList<Stroke> strokes,
        float scalePxPerDip,
        UnotesInkCodec.InkEncodeOptions options)
    {
        byte[] encoded = UnotesInkCodec.EncodePageStrokes(strokes, options);
        var decoded = UnotesInkCodec.DecodePageStrokes(encoded);
        Assert.Empty(decoded.Warnings);

        float maxPtErrPx = 0f;
        float maxOutlineErrPx = 0f;

        for (int s = 0; s < strokes.Count; s++)
        {
            var orig = strokes[s];
            var decPts = decoded.Strokes[s]!;
            Assert.Equal(orig.Points.Length, decPts.Length);

            for (int i = 0; i < orig.Points.Length; i++)
            {
                float dx = (orig.Points[i].X - decPts[i].X) * scalePxPerDip;
                float dy = (orig.Points[i].Y - decPts[i].Y) * scalePxPerDip;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist > maxPtErrPx) maxPtErrPx = dist;
            }

            var decStroke = new Stroke(
                orig.Id, orig.PageIndex, orig.Tool, orig.ColorArgb, orig.BaseWidth, orig.TipSharpness,
                orig.OriginX, orig.OriginY, decPts, orig.ZOrder, orig.IsDeleted, orig.FillColorArgb, orig.IsGeometricShape);

            int maxVerts = StrokeTessellator.GetMaxOutlineVertexCount(orig.Points.Length);
            var origVerts = new Vector2[maxVerts];
            var decVerts = new Vector2[maxVerts];

            int nOrig = StrokeTessellator.TessellateOutline(orig, orig.OriginX, orig.OriginY, scalePxPerDip, origVerts);
            int nDec = StrokeTessellator.TessellateOutline(decStroke, decStroke.OriginX, decStroke.OriginY, scalePxPerDip, decVerts);
            Assert.Equal(nOrig, nDec);

            for (int v = 0; v < nOrig; v++)
            {
                float err = Vector2.Distance(origVerts[v], decVerts[v]);
                if (err > maxOutlineErrPx) maxOutlineErrPx = err;
            }
        }

        return (maxPtErrPx, maxOutlineErrPx);
    }

    private static List<Stroke> GenerateRealistic120HzHandwriting(int count, int ptsPerStroke)
    {
        var rng = new Random(2026);
        var strokes = new List<Stroke>(count);
        for (int i = 0; i < count; i++)
        {
            double ox = 40.0 + (i % 25) * 28.0 + rng.NextDouble() * 3.0;
            double oy = 60.0 + (i / 25) * 26.0 + rng.NextDouble() * 2.0;
            var pts = new StrokePoint[ptsPerStroke];
            long baseTs = i * 600_000L;
            float phase = (float)(rng.NextDouble() * Math.PI * 2.0);
            bool hasTilt = (i % 4 == 0); // 25% of strokes have stylus tilt, 75% zero tilt
            for (int p = 0; p < ptsPerStroke; p++)
            {
                float t = p / (float)(ptsPerStroke - 1);
                float x = t * 55.0f + MathF.Sin(t * MathF.Tau * 3.0f + phase) * 3.2f;
                float y = MathF.Sin(t * MathF.Tau * 4.0f + phase) * 6.5f + MathF.Cos(t * MathF.Tau * 2.0f) * 1.8f;
                float pressure = 0.25f + 0.65f * MathF.Sin(t * MathF.PI);
                float tx = hasTilt ? 0.15f + 0.05f * MathF.Sin(t * MathF.PI) : 0f;
                float ty = hasTilt ? -0.10f + 0.04f * MathF.Cos(t * MathF.PI) : 0f;
                pts[p] = new StrokePoint(x, y, pressure, tx, ty, baseTs + p * 8333L);
            }
            strokes.Add(new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.2f, 0.55f, ox, oy, pts, zOrder: i + 1));
        }
        return strokes;
    }

    private static List<Stroke> GenerateTiny4ptSubscripts()
    {
        // 4pt text ≈ 5.33 DIP tall, dense cursive loops (~0.25 - 0.40 DIP spacing between samples)
        var list = new List<Stroke>();
        for (int c = 0; c < 12; c++)
        {
            const int n = 36;
            var pts = new StrokePoint[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)(n - 1);
                float x = t * 5.2f + MathF.Sin(t * MathF.Tau * 2.0f + c) * 0.9f;
                float y = MathF.Sin(t * MathF.Tau * 2.5f + c) * 2.6f;
                float p = 0.30f + 0.45f * MathF.Sin(t * MathF.PI);
                pts[i] = new StrokePoint(x, y, p, 0f, 0f, 50_000L + i * 8333L);
            }
            list.Add(new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF1A1A2E, 0.9f, 0.6f, 100 + c * 7.0, 200, pts, zOrder: c + 1));
        }
        return list;
    }

    private static List<Stroke> GenerateGeometricShapes()
    {
        var list = new List<Stroke>();
        var buf = new List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)>();
        var specs = new (DirectShapeKind Kind, double X0, double Y0, double X1, double Y1, bool Shift)[]
        {
            (DirectShapeKind.Rectangle, 100.125, 120.375, 310.625, 240.875, false),
            (DirectShapeKind.Triangle,  150.250, 300.125, 330.750, 440.625, true),
            (DirectShapeKind.Circle,    400.333, 150.667, 560.333, 310.667, true),
            (DirectShapeKind.Line,       80.125, 500.250, 260.450, 680.575, true)
        };

        for (int i = 0; i < specs.Length; i++)
        {
            var sp = specs[i];
            DirectShapeGeometry.BuildPoints(sp.Kind, sp.X0, sp.Y0, sp.X1, sp.Y1, sp.Shift, 1000L, buf);
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buf);
            list.Add(Stroke.CreateFromWorldPoints(
                0, StrokeTool.BallPen, 0xFF2563EB, 2.4f, 0.5f, span,
                zOrder: i + 1, fillColorArgb: sp.Kind == DirectShapeKind.Rectangle ? 0x332563EB : 0u,
                isGeometricShape: true));
        }

        return list;
    }

    private static void WriteCustomZip(string path, (string Name, byte[] Data, CompressionLevel Level)[] entries)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach (var (name, data, level) in entries)
        {
            var e = zip.CreateEntry(name, level);
            using var s = e.Open();
            s.Write(data, 0, data.Length);
        }
    }

    [Fact]
    public void MultiPageInfiniteCanvas_RoundTrip_PreservesPerPageTemplatesColorsWorldCoordsAndIsolation()
    {
        using var srcStore = CreateStore("src-multi-inf");
        using var dstStore = CreateStore("dst-multi-inf");

        var nb = new NotebookModel
        {
            Id = Guid.NewGuid(),
            Title = "Multi-Canvas Infinite",
            CanvasMode = CanvasMode.InfiniteCanvas,
            PaperTemplate = PaperTemplate.Grid,
            PaperColor = PaperColor.White
        };
        var doc = DocumentModel.FromNotebookModel(nb);

        var p0 = new PageModel
        {
            PageId = Guid.NewGuid(),
            NotebookId = doc.Id,
            PageIndex = 0,
            Template = PaperTemplate.Grid,
            PaperColor = PaperColor.White
        };
        var p1 = new PageModel
        {
            PageId = Guid.NewGuid(),
            NotebookId = doc.Id,
            PageIndex = 1,
            Template = PaperTemplate.Dotted,
            PaperColor = PaperColor.Cream
        };
        var p2 = new PageModel
        {
            PageId = Guid.NewGuid(),
            NotebookId = doc.Id,
            PageIndex = 2,
            Template = PaperTemplate.IsometricGrid,
            PaperColor = PaperColor.Dark
        };
        doc.Pages.AddRange([p0, p1, p2]);
        srcStore.UpsertDocument(doc);

        var s0 = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF111827, 2.5f, 0.55f,
            [(-4200.25, -1850.5, 0.6f, 0f, 0f, 1000), (-4100.75, -1790.25, 0.8f, 0f, 0f, 9000)], zOrder: 1);
        var s1 = Stroke.CreateFromWorldPoints(1, StrokeTool.BallPen, 0xFF2563EB, 3.0f, 0.5f,
            [(12500.5, -900.25, 0.7f, 0f, 0f, 1000), (12620.0, -820.75, 0.7f, 0f, 0f, 9000)], zOrder: 2);
        var s2 = Stroke.CreateFromWorldPoints(2, StrokeTool.Highlighter, 0x66FFE600, 16.0f, 0.5f,
            [(-80.0, 6400.75, 0.5f, 0f, 0f, 1000), (120.0, 6400.75, 0.5f, 0f, 0f, 9000)], zOrder: 3);

        srcStore.UpsertStroke(doc.Id, s0, p0.PageId);
        srcStore.UpsertStroke(doc.Id, s1, p1.PageId);
        srcStore.UpsertStroke(doc.Id, s2, p2.PageId);

        var obj0 = CanvasObject.CreateTextBox(0, p0.PageId, new RectD(-4300.0, -1900.0, 220.0, 60.0), "Negative Quadrant", zOrder: 4);
        var obj2 = CanvasObject.CreateTape(2, p2.PageId, new RectD(-90.0, 6380.0, 240.0, 32.0), 0xFF2563EB, zOrder: 5);
        srcStore.UpsertCanvasObject(doc.Id, obj0);
        srcStore.UpsertCanvasObject(doc.Id, obj2);

        string pkgPath = Path.Combine(_tempDir, "multi-infinite.unotes");
        var exp = UnotesPackageService.ExportNotebook(srcStore, doc.Id, pkgPath);
        Assert.Equal(3, exp.PageCount);
        Assert.Equal(3, exp.StrokeCount);
        Assert.Equal(2, exp.ObjectCount);
        Assert.Empty(exp.Warnings);

        var imp = UnotesPackageService.ImportNotebook(dstStore, pkgPath);
        Assert.Empty(imp.Warnings);
        Assert.Equal(CanvasMode.InfiniteCanvas, imp.Notebook.CanvasMode);

        var importedDoc = dstStore.LoadDocument(imp.Notebook.Id);
        Assert.NotNull(importedDoc);
        Assert.Equal(3, importedDoc!.Pages.Count);

        Assert.Equal(PaperTemplate.Grid, importedDoc.Pages[0].Template);
        Assert.Equal(PaperColor.White, importedDoc.Pages[0].PaperColor);
        Assert.Equal(PaperTemplate.Dotted, importedDoc.Pages[1].Template);
        Assert.Equal(PaperColor.Cream, importedDoc.Pages[1].PaperColor);
        Assert.Equal(PaperTemplate.IsometricGrid, importedDoc.Pages[2].Template);
        Assert.Equal(PaperColor.Dark, importedDoc.Pages[2].PaperColor);

        // Strict per-page stroke isolation and exact world coordinates
        Assert.Single(importedDoc.Pages[0].Strokes);
        Assert.Single(importedDoc.Pages[1].Strokes);
        Assert.Single(importedDoc.Pages[2].Strokes);
        Assert.Equal(-4200.25, importedDoc.Pages[0].Strokes[0].OriginX, precision: 2);
        Assert.Equal(-1850.5, importedDoc.Pages[0].Strokes[0].OriginY, precision: 2);
        Assert.Equal(12500.5, importedDoc.Pages[1].Strokes[0].OriginX, precision: 2);
        Assert.Equal(-900.25, importedDoc.Pages[1].Strokes[0].OriginY, precision: 2);
        Assert.Equal(-80.0, importedDoc.Pages[2].Strokes[0].OriginX, precision: 2);
        Assert.Equal(6400.75, importedDoc.Pages[2].Strokes[0].OriginY, precision: 2);

        // Strict per-page object isolation and exact world coordinates
        var impObj0 = dstStore.LoadCanvasObjects(imp.Notebook.Id, pageIndex: 0);
        var impObj1 = dstStore.LoadCanvasObjects(imp.Notebook.Id, pageIndex: 1);
        var impObj2 = dstStore.LoadCanvasObjects(imp.Notebook.Id, pageIndex: 2);
        Assert.Single(impObj0);
        Assert.Empty(impObj1);
        Assert.Single(impObj2);
        Assert.Equal(-4300.0, impObj0[0].WorldRect.MinX, precision: 4);
        Assert.Equal(-1900.0, impObj0[0].WorldRect.MinY, precision: 4);
        Assert.Equal("Negative Quadrant", impObj0[0].Text);
        Assert.Equal(-90.0, impObj2[0].WorldRect.MinX, precision: 4);
        Assert.Equal(6380.0, impObj2[0].WorldRect.MinY, precision: 4);
    }
}
