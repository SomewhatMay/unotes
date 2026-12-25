using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class Phase2BTests
{
    // -------------------------------------------------------------------------
    // E2E-2: Shapes & Hold-to-Snap (Line, Arc, Circle, Ellipse, Triangle, Rectangle, Polygon)
    // -------------------------------------------------------------------------

    [Fact]
    public void ShapeRecognizer_RecognizesLine_Circle_Ellipse_Triangle_Rectangle_AndPolygon()
    {
        // 1. Line (slightly jittered horizontal line)
        var linePts = new (double X, double Y)[20];
        for (int i = 0; i < 20; i++)
        {
            linePts[i] = (100 + i * 12.0, 200 + Math.Sin(i) * 1.5);
        }
        Assert.True(ShapeRecognizer.TryRecognize(linePts, out var lineShape));
        Assert.Equal(ShapeKind.Line, lineShape.Kind);
        Assert.False(lineShape.IsClosed);
        Assert.True(lineShape.Confidence >= 0.75);

        // 2. Circle
        var circlePts = new (double X, double Y)[48];
        for (int i = 0; i < 48; i++)
        {
            double a = (Math.Tau * i) / 47.0;
            circlePts[i] = (300 + Math.Cos(a) * 80.0, 300 + Math.Sin(a) * 80.0);
        }
        Assert.True(ShapeRecognizer.TryRecognize(circlePts, out var circleShape));
        Assert.Equal(ShapeKind.Circle, circleShape.Kind);
        Assert.True(circleShape.IsClosed);

        // 3. Ellipse
        var ellipsePts = new (double X, double Y)[48];
        for (int i = 0; i < 48; i++)
        {
            double a = (Math.Tau * i) / 47.0;
            ellipsePts[i] = (300 + Math.Cos(a) * 120.0, 300 + Math.Sin(a) * 55.0);
        }
        Assert.True(ShapeRecognizer.TryRecognize(ellipsePts, out var ellipseShape));
        Assert.Equal(ShapeKind.Ellipse, ellipseShape.Kind);
        Assert.True(ellipseShape.IsClosed);

        // 4. Triangle
        var triPts = SampleClosedEdges([(200, 100), (320, 260), (80, 260)], 10);
        Assert.True(ShapeRecognizer.TryRecognize(triPts, out var triShape));
        Assert.Equal(ShapeKind.Triangle, triShape.Kind);
        Assert.True(triShape.IsClosed);

        // 5. Rectangle
        var rectPts = SampleClosedEdges([(100, 100), (340, 100), (340, 240), (100, 240)], 10);
        Assert.True(ShapeRecognizer.TryRecognize(rectPts, out var rectShape));
        Assert.Equal(ShapeKind.Rectangle, rectShape.Kind);
        Assert.True(rectShape.IsClosed);

        // 6. Pentagon (Polygon)
        var pentCorners = new (double X, double Y)[5];
        for (int i = 0; i < 5; i++)
        {
            double a = -Math.PI / 2 + (Math.Tau * i) / 5.0;
            pentCorners[i] = (400 + Math.Cos(a) * 90.0, 400 + Math.Sin(a) * 90.0);
        }
        var pentPts = SampleClosedEdges(pentCorners, 10);
        Assert.True(ShapeRecognizer.TryRecognize(pentPts, out var pentShape));
        Assert.True(pentShape.Kind is ShapeKind.Polygon or ShapeKind.Circle);
        Assert.True(pentShape.IsClosed);

        // 7. Filled shape Stroke creation & tessellation
        var strokePts = ShapeRecognizer.BuildStrokePoints(rectShape);
        var filledStroke = Stroke.CreateFromWorldPoints(
            0, StrokeTool.FountainPen, 0xFF2563EB, 3.0f, 0.55f, strokePts, zOrder: 1, fillColorArgb: 0x332563EB);
        Assert.Equal(0x332563EBu, filledStroke.FillColorArgb);
        var verts = new System.Numerics.Vector2[StrokeTessellator.GetMaxOutlineVertexCount(filledStroke.Points.Length)];
        int count = StrokeTessellator.TessellateOutline(filledStroke, 0, 0, 1.0f, verts);
        Assert.True(count >= 6);
    }

    // -------------------------------------------------------------------------
    // E2E-3: Freehand Lasso (Selective Filters, Transform, Recolor, Clone)
    // -------------------------------------------------------------------------

    [Fact]
    public void LassoEngine_SelectiveFilters_Transform_Recolor_AndClone()
    {
        var strokeIn = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.55f,
            [(120, 120, 0.7f, 0, 0, 1000), (160, 140, 0.7f, 0, 0, 2000), (180, 160, 0.7f, 0, 0, 3000)]);
        var strokeOut = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.55f,
            [(500, 500, 0.7f, 0, 0, 1000), (540, 520, 0.7f, 0, 0, 2000)]);

        var imgObj = CanvasObject.CreateImage(0, null, new RectD(110, 110, 60, 50), "img.png");
        var txtObj = CanvasObject.CreateTextBox(0, null, new RectD(130, 125, 80, 30), "Hello");
        var tapeObj = CanvasObject.CreateTape(0, null, new RectD(120, 170, 90, 24));

        var lassoLoop = new (double X, double Y)[] { (90, 90), (240, 90), (240, 220), (90, 220) };

        // All filter selects strokeIn + all 3 objects, excludes strokeOut
        var selAll = LassoEngine.Select(lassoLoop, [strokeIn, strokeOut], [imgObj, txtObj, tapeObj], LassoFilter.All);
        Assert.Single(selAll.Strokes);
        Assert.Equal(strokeIn.Id, selAll.Strokes[0].Id);
        Assert.Equal(3, selAll.Objects.Count);

        // Selective filter: Handwriting + TextBoxes only
        var selFiltered = LassoEngine.Select(lassoLoop, [strokeIn, strokeOut], [imgObj, txtObj, tapeObj],
            LassoFilter.Handwriting | LassoFilter.TextBoxes);
        Assert.Single(selFiltered.Strokes);
        Assert.Single(selFiltered.Objects);
        Assert.Equal(CanvasObjectKind.TextBox, selFiltered.Objects[0].Kind);

        // Translate + Scale + Rotate
        double pivotX = (selAll.Bounds.MinX + selAll.Bounds.MaxX) * 0.5;
        double pivotY = (selAll.Bounds.MinY + selAll.Bounds.MaxY) * 0.5;
        var (movedStrokes, movedObjs) = LassoEngine.TransformSelection(
            selAll, translateX: 50, translateY: 30, scaleX: 1.5, scaleY: 1.5, rotationDegrees: 45, pivotX, pivotY);
        Assert.Single(movedStrokes);
        Assert.Equal(3, movedObjs.Count);
        Assert.Equal(45.0, movedObjs[0].RotationDegrees, 2);
        Assert.True(movedStrokes[0].BaseWidth > strokeIn.BaseWidth);

        // Recolor
        var (recoloredStrokes, recoloredObjs) = LassoEngine.RecolorSelection(selAll, 0xFFDC2626);
        Assert.Equal(0xFFDC2626u, recoloredStrokes[0].ColorArgb);
        Assert.Equal(0xFFDC2626u, recoloredObjs.First(o => o.Kind == CanvasObjectKind.TextBox).TextColorArgb);
        Assert.Equal(0xFFDC2626u, recoloredObjs.First(o => o.Kind == CanvasObjectKind.Tape).FillColorArgb);

        // Clone (Copy/Paste)
        var (clonedStrokes, clonedObjs) = LassoEngine.CloneSelection(selAll, offsetX: 25, offsetY: 25);
        Assert.NotEqual(strokeIn.Id, clonedStrokes[0].Id);
        Assert.Equal(strokeIn.OriginX + 25, clonedStrokes[0].OriginX, 3);
        Assert.NotEqual(imgObj.Id, clonedObjs[0].Id);
        Assert.Equal(imgObj.WorldRect.MinX + 25, clonedObjs[0].WorldRect.MinX, 3);
    }

    // -------------------------------------------------------------------------
    // E2E-4: Media Objects & Persistence (Image+Crop, TextBox, Tape, PdfHighlight, FillColorArgb, Undo/Redo)
    // -------------------------------------------------------------------------

    [Fact]
    public void SqliteStore_CanvasObjects_FillColor_AndUndoRedo_PersistAcrossRestart()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"unotes-p2b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "phase2b.db");
        string assetsDir = Path.Combine(tempDir, "assets");
        string srcImg = Path.Combine(tempDir, "sample.png");
        File.WriteAllBytes(srcImg, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        try
        {
            Guid docId;
            Guid pageId;
            Guid imgId, txtId, tapeId, hlId, filledStrokeId;

            using (var store = new SqliteStore(dbPath))
            {
                var doc = store.CreateQuickNote();
                docId = doc.Id;
                pageId = doc.Pages[0].PageId;

                // Content-addressed asset copy
                string storedAsset = SqliteStore.StoreImageAsset(srcImg, assetsDir);
                Assert.True(File.Exists(storedAsset));
                Assert.Equal(storedAsset, SqliteStore.StoreImageAsset(srcImg, assetsDir)); // idempotent

                // Filled shape stroke
                var filled = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF2563EB, 3f, 0.55f,
                    [(100, 100, 0.6f, 0, 0, 1), (200, 100, 0.6f, 0, 0, 2), (200, 200, 0.6f, 0, 0, 3), (100, 100, 0.6f, 0, 0, 4)],
                    zOrder: 1, fillColorArgb: 0x332563EB);
                filledStrokeId = filled.Id;
                store.UpsertStroke(docId, filled, pageId);

                // Image with rectangular crop
                var img = CanvasObject.CreateImage(0, pageId, new RectD(50, 60, 200, 150), storedAsset, zOrder: 2);
                img.CropLeft = 0.1f; img.CropTop = 0.15f; img.CropRight = 0.9f; img.CropBottom = 0.85f;
                img.RotationDegrees = 15.0;
                imgId = img.Id;

                // TextBox
                var txt = CanvasObject.CreateTextBox(0, pageId, new RectD(300, 80, 220, 90), "Phase 2B Notes", 0xFF1E293B, 18f, "Segoe UI", zOrder: 3);
                txtId = txt.Id;

                // Tape (reveal toggle)
                var tape = CanvasObject.CreateTape(0, pageId, new RectD(100, 300, 180, 28), 0xFF0EA5E9, zOrder: 4);
                tape.IsRevealed = true;
                tapeId = tape.Id;

                // PdfHighlight
                var hl = CanvasObject.CreatePdfHighlight(0, pageId, [new RectD(80, 400, 160, 16), new RectD(80, 420, 120, 16)], 0x66FFE600, zOrder: 5);
                hlId = hl.Id;

                // Undo/Redo test with AddCanvasObjectOperation & UpdateCanvasObjectOperation
                var undo = new UndoRedoManager();
                var addImg = new AddCanvasObjectOperation(img);
                addImg.Apply(store, docId);
                undo.Record(addImg);

                var addTxt = new AddCanvasObjectOperation(txt);
                addTxt.Apply(store, docId);
                undo.Record(addTxt);

                // Undo TextBox add -> should disappear; Redo -> should reappear
                Assert.True(undo.Undo(store, docId));
                Assert.Single(store.LoadCanvasObjects(docId));
                Assert.True(undo.Redo(store, docId));
                Assert.Equal(2, store.LoadCanvasObjects(docId).Count);

                store.UpsertCanvasObject(docId, tape);
                store.UpsertCanvasObject(docId, hl);
                store.CheckpointWal();
            }

            // Reopen DB after restart
            using (var reopened = new SqliteStore(dbPath))
            {
                var strokes = reopened.LoadStrokes(docId);
                var loadedFilled = Assert.Single(strokes);
                Assert.Equal(filledStrokeId, loadedFilled.Id);
                Assert.Equal(0x332563EBu, loadedFilled.FillColorArgb);

                var objs = reopened.LoadCanvasObjects(docId);
                Assert.Equal(4, objs.Count);

                var loadedImg = objs.Single(o => o.Id == imgId);
                Assert.Equal(0.1f, loadedImg.CropLeft, 3);
                Assert.Equal(0.85f, loadedImg.CropBottom, 3);
                Assert.Equal(15.0, loadedImg.RotationDegrees, 2);

                var loadedTxt = objs.Single(o => o.Id == txtId);
                Assert.Equal("Phase 2B Notes", loadedTxt.Text);
                Assert.Equal(18f, loadedTxt.FontSize, 2);

                var loadedTape = objs.Single(o => o.Id == tapeId);
                Assert.True(loadedTape.IsRevealed);

                var loadedHl = objs.Single(o => o.Id == hlId);
                Assert.Equal(2, loadedHl.HighlightRects.Count);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // E2E-5: Multi-Page PDF Streaming (0, 10, 150, 299) & Hyperlink Extraction
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PdfService_MultiPageRender_AndLinkExtraction()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"unotes-pdf2b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string fixturePdf = Path.Combine(tempDir, "fixture-300.pdf");

        try
        {
            PdfFixtureGenerator.GenerateMultiPagePdf(fixturePdf, pageCount: 300, chapterInterval: 30);

            using var pdf = new PdfService();
            var info = await pdf.OpenAsync(fixturePdf);
            Assert.Equal(300, info.PageCount);

            // Render pages 0, 10, 150, 299 on demand
            foreach (int p in new[] { 0, 10, 150, 299 })
            {
                var tile = await pdf.RenderPageBgraAsync(p, 512, 662);
                Assert.NotNull(tile);
                Assert.Equal(p, tile!.PageIndex);
                Assert.Equal(512 * 4 * 662, tile.BgraPixels.Length);
            }

            // Extract hyperlinks from page 0 (internal page jump to page 10 + external URI)
            var links = await pdf.GetPageLinksAsync(0);
            Assert.True(links.Count >= 2, $"Expected >= 2 links on page 0, got {links.Count}");
            Assert.Contains(links, l => l.DestPageIndex == 10);
            Assert.Contains(links, l => string.Equals(l.Uri, "https://example.com/unotes", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static (double X, double Y)[] SampleClosedEdges((double X, double Y)[] corners, int stepsPerEdge)
    {
        var list = new List<(double X, double Y)>(corners.Length * stepsPerEdge + 1);
        for (int e = 0; e < corners.Length; e++)
        {
            var a = corners[e];
            var b = corners[(e + 1) % corners.Length];
            for (int i = 0; i < stepsPerEdge; i++)
            {
                double t = i / (double)stepsPerEdge;
                list.Add((a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
            }
        }
        list.Add(corners[0]);
        return list.ToArray();
    }
}
