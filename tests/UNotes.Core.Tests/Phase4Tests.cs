using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class Phase4Tests
{
    [Fact]
    public void AppSettings_ThemeMode_AllowOutsidePageBounds_AndSwappedPenButtons_RoundTripAndClone()
    {
        var defaults = new AppSettings();
        Assert.Equal(AppThemeMode.System, defaults.ThemeMode);
        Assert.False(defaults.AllowWritingOutsidePageBounds);
        Assert.Equal(PenButtonAction.Lasso, defaults.PenButton1Action);
        Assert.Equal(PenButtonAction.Eraser, defaults.PenButton2Action);

        var custom = defaults.Clone();
        custom.ThemeMode = AppThemeMode.Dark;
        custom.AllowWritingOutsidePageBounds = true;

        var cloned = custom.Clone();
        Assert.Equal(AppThemeMode.Dark, cloned.ThemeMode);
        Assert.True(cloned.AllowWritingOutsidePageBounds);
        Assert.Equal(PenButtonAction.Lasso, cloned.PenButton1Action);
        Assert.Equal(PenButtonAction.Eraser, cloned.PenButton2Action);

        string tempPath = Path.Combine(Path.GetTempPath(), $"unotes-phase4-settings-{Guid.NewGuid():N}.json");
        try
        {
            custom.Save(tempPath);
            var loaded = AppSettings.Load(tempPath);
            Assert.Equal(AppThemeMode.Dark, loaded.ThemeMode);
            Assert.True(loaded.AllowWritingOutsidePageBounds);
            Assert.Equal(PenButtonAction.Lasso, loaded.PenButton1Action);
            Assert.Equal(PenButtonAction.Eraser, loaded.PenButton2Action);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void RulerState_ProjectOntoAngleRay_ProjectsArbitraryAnchorForwardAndBackward()
    {
        var ruler = new RulerState { IsVisible = true, CenterX = 900, CenterY = 900 };

        // 0 degrees (horizontal): anchor at (120, 240), pointer at (320, 310) -> (320, 240)
        ruler.AngleDegrees = 0.0;
        ruler.ProjectOntoAngleRay(120, 240, 320, 310, out double sx, out double sy);
        Assert.Equal(320.0, sx, 6);
        Assert.Equal(240.0, sy, 6);

        // Moving left (negative direction along ray) works identically
        ruler.ProjectOntoAngleRay(120, 240, 20, 190, out sx, out sy);
        Assert.Equal(20.0, sx, 6);
        Assert.Equal(240.0, sy, 6);

        // 90 degrees (vertical): anchor at (100, 100), pointer at (180, 250) -> (100, 250)
        ruler.AngleDegrees = 90.0;
        ruler.ProjectOntoAngleRay(100, 100, 180, 250, out sx, out sy);
        Assert.Equal(100.0, sx, 6);
        Assert.Equal(250.0, sy, 6);

        // 45 degrees: anchor at (0, 0), pointer at (100, 0) -> projection onto (1/sqrt2, 1/sqrt2) is (50, 50)
        ruler.AngleDegrees = 45.0;
        ruler.ProjectOntoAngleRay(0, 0, 100, 0, out sx, out sy);
        Assert.Equal(50.0, sx, 6);
        Assert.Equal(50.0, sy, 6);
    }

    [Fact]
    public void ViewportCamera_ClampToBounds_CentersWideViewportAndClampsFixedPagesOnly()
    {
        var bounds = new RectD(0, 0, 794, 1123);

        // 1. Viewport wider than padded bounds -> centers horizontally
        var wideCam = new ViewportCamera
        {
            Mode = CanvasMode.FixedPages,
            ViewportWidthDip = 1280,
            ViewportHeightDip = 800,
            WorldX = -5000,
            WorldY = -5000
        };
        wideCam.ClampToBounds(bounds, padX: 80, padTop: 64, padBottom: 110);
        Assert.Equal((794.0 - 1280.0) * 0.5, wideCam.WorldX, 6);
        Assert.Equal(-64.0, wideCam.WorldY, 6);

        // 2. Scroll past bottom -> clamps to maxY = 1123 + 110 - 800 = 433
        wideCam.WorldY = 9999;
        wideCam.ClampToBounds(bounds, padX: 80, padTop: 64, padBottom: 110);
        Assert.Equal(1123.0 + 110.0 - 800.0, wideCam.WorldY, 6);

        // 3. Zoomed-in viewport narrower than padded bounds -> clamps X to [minX, maxX]
        var zoomedCam = new ViewportCamera
        {
            Mode = CanvasMode.FixedPages,
            ViewportWidthDip = 800,
            ViewportHeightDip = 600,
            WorldX = 5000,
            WorldY = 5000
        };
        zoomedCam.SetZoomDirect(2.0); // viewW = 400, viewH = 300
        zoomedCam.ClampToBounds(bounds, padX: 80, padTop: 64, padBottom: 110);
        Assert.Equal(794.0 + 80.0 - 400.0, zoomedCam.WorldX, 6);
        Assert.Equal(1123.0 + 110.0 - 300.0, zoomedCam.WorldY, 6);

        // 4. InfiniteCanvas mode -> never clamps
        var infCam = new ViewportCamera
        {
            Mode = CanvasMode.InfiniteCanvas,
            ViewportWidthDip = 1280,
            ViewportHeightDip = 800,
            WorldX = 50000,
            WorldY = -50000
        };
        infCam.ClampToBounds(bounds);
        Assert.Equal(50000.0, infCam.WorldX, 6);
        Assert.Equal(-50000.0, infCam.WorldY, 6);
    }

    [Fact]
    public void DirectShapeGeometry_ShiftConstrained_ProducesExactSquareCircleTriangleAnd45DegLineWith90DegCorners()
    {
        var pts = new List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)>();

        // 1. Shift-constrained Rectangle -> exact Square with exact 90-degree corners
        DirectShapeGeometry.BuildPoints(DirectShapeKind.Rectangle, 100, 150, 320, 210, isShiftPressed: true, timestampUs: 1000, pts);
        double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        Assert.Equal(220.0, maxX - minX, 6);
        Assert.Equal(220.0, maxY - minY, 6);
        Assert.Equal(maxX - minX, maxY - minY, 6);

        // Verify all 4 corners are exact 90-degree angles (dot product of adjacent edge vectors == 0)
        // Rectangle emits 8 steps per side: corners at indices 0, 8, 16, 24, 32
        var c0 = pts[0];
        var c1 = pts[8];
        var c2 = pts[16];
        var c3 = pts[24];
        var c4 = pts[32];
        Assert.Equal(c0.X, c4.X, 6);
        Assert.Equal(c0.Y, c4.Y, 6);
        double Dot((double X, double Y, float, float, float, long) a, (double X, double Y, float, float, float, long) b, (double X, double Y, float, float, float, long) c) =>
            (b.X - a.X) * (c.X - b.X) + (b.Y - a.Y) * (c.Y - b.Y);
        Assert.Equal(0.0, Dot(c0, c1, c2), 6);
        Assert.Equal(0.0, Dot(c1, c2, c3), 6);
        Assert.Equal(0.0, Dot(c2, c3, c0), 6);
        Assert.Equal(0.0, Dot(c3, c0, c1), 6);

        // 2. Shift-constrained Circle -> exact Circle (rx == ry)
        DirectShapeGeometry.BuildPoints(DirectShapeKind.Circle, 50, 80, 190, 130, isShiftPressed: true, timestampUs: 2000, pts);
        double cMinX = pts.Min(p => p.X), cMaxX = pts.Max(p => p.X);
        double cMinY = pts.Min(p => p.Y), cMaxY = pts.Max(p => p.Y);
        double rx = (cMaxX - cMinX) * 0.5;
        double ry = (cMaxY - cMinY) * 0.5;
        Assert.Equal(70.0, rx, 6);
        Assert.Equal(70.0, ry, 6);
        Assert.Equal(rx, ry, 6);

        // 3. Shift-constrained Triangle -> square-bounded symmetrical triangle
        DirectShapeGeometry.BuildPoints(DirectShapeKind.Triangle, 10, 20, 110, 50, isShiftPressed: true, timestampUs: 3000, pts);
        double tMinX = pts.Min(p => p.X), tMaxX = pts.Max(p => p.X);
        double tMinY = pts.Min(p => p.Y), tMaxY = pts.Max(p => p.Y);
        Assert.Equal(100.0, tMaxX - tMinX, 6);
        Assert.Equal(100.0, tMaxY - tMinY, 6);
        Assert.Equal((tMinX + tMaxX) * 0.5, pts[0].X, 6);
        Assert.Equal(tMinY, pts[0].Y, 6);

        // 4. Shift-constrained Line -> snaps to nearest 45-degree increment
        DirectShapeGeometry.BuildPoints(DirectShapeKind.Line, 0, 0, 100, 92, isShiftPressed: true, timestampUs: 4000, pts);
        var lineEnd = pts[^1];
        double angleDeg = Math.Atan2(lineEnd.Y, lineEnd.X) * 180.0 / Math.PI;
        Assert.Equal(45.0, angleDeg, 5);
    }

    [Fact]
    public void Stroke_IsGeometricShape_PersistsThroughSqliteAndClone()
    {
        var pts = new List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)>();
        DirectShapeGeometry.BuildPoints(DirectShapeKind.Rectangle, 20, 30, 120, 130, isShiftPressed: true, timestampUs: 5000, pts);

        var stroke = Stroke.CreateFromWorldPoints(
            0, StrokeTool.BallPen, 0xFF1A1A2E, 3.0f, 0.55f,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pts),
            zOrder: 1, fillColorArgb: 0x331A1A2E, isGeometricShape: true);

        Assert.True(stroke.IsGeometricShape);
        Assert.True(stroke.Clone().IsGeometricShape);

        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-phase4c-geo-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: false);
            var nb = new NotebookModel { Title = "GeoTest" };
            store.CreateNotebook(nb);
            store.UpsertStroke(nb.Id, stroke);
            var loaded = store.LoadStrokes(nb.Id);
            Assert.Single(loaded);
            Assert.True(loaded[0].IsGeometricShape);
            Assert.Equal(0x331A1A2Eu, loaded[0].FillColorArgb);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }

    [Fact]
    public void MixedPerPagePaperTemplates_PersistAcrossSqliteReopen()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-phase4e-mixed-{Guid.NewGuid():N}.db");
        Guid nbId;
        try
        {
            using (var store = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = store.CreateNotebook(new NotebookModel
                {
                    Title = "Mixed Templates",
                    PaperTemplate = PaperTemplate.Ruled
                }, initialPageCount: 1);
                nbId = doc.Id;

                var p0 = doc.Pages[0];
                Assert.Equal(PaperTemplate.Ruled, p0.Template);

                var p1 = store.AddPage(nbId, 1, p0, templateOverride: PaperTemplate.Grid);
                var p2 = store.AddPage(nbId, 2, p1, templateOverride: PaperTemplate.MusicStaff);
                Assert.Equal(PaperTemplate.Grid, p1.Template);
                Assert.Equal(PaperTemplate.MusicStaff, p2.Template);
                store.CheckpointWal();
            }

            using (var reopened = new SqliteStore(dbPath, synchronousFull: false))
            {
                var pages = reopened.LoadPages(nbId);
                Assert.Equal(3, pages.Count);
                Assert.Equal(PaperTemplate.Ruled, pages[0].Template);
                Assert.Equal(PaperTemplate.Grid, pages[1].Template);
                Assert.Equal(PaperTemplate.MusicStaff, pages[2].Template);
            }
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }

    [Fact]
    public void ChangePageTemplatesOperation_UndoRedo_SinglePageAndApplyToAll_RestoresExactPerPageTemplates()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-phase4e-undo-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: false);
            var undoRedo = new UndoRedoManager();

            var doc = store.CreateNotebook(new NotebookModel
            {
                Title = "Undo Templates",
                PaperTemplate = PaperTemplate.Ruled
            }, initialPageCount: 1);
            var p0 = doc.Pages[0];
            var p1 = store.AddPage(doc.Id, 1, p0, templateOverride: PaperTemplate.Grid);
            var p2 = store.AddPage(doc.Id, 2, p1, templateOverride: PaperTemplate.MusicStaff);

            // 1. Single-page change: Page 1 Grid -> Dotted
            var singleOp = ChangePageTemplatesOperation.ForSinglePage(p1.PageId, PaperTemplate.Grid, PaperTemplate.Dotted);
            singleOp.Apply(store, doc.Id);
            undoRedo.Record(singleOp);

            var afterSingle = store.LoadPages(doc.Id);
            Assert.Equal(PaperTemplate.Ruled, afterSingle[0].Template);
            Assert.Equal(PaperTemplate.Dotted, afterSingle[1].Template);
            Assert.Equal(PaperTemplate.MusicStaff, afterSingle[2].Template);

            // Undo single-page change -> Page 1 back to Grid
            Assert.True(undoRedo.Undo(store, doc.Id));
            var afterSingleUndo = store.LoadPages(doc.Id);
            Assert.Equal(PaperTemplate.Ruled, afterSingleUndo[0].Template);
            Assert.Equal(PaperTemplate.Grid, afterSingleUndo[1].Template);
            Assert.Equal(PaperTemplate.MusicStaff, afterSingleUndo[2].Template);

            // Redo single-page change -> Page 1 back to Dotted
            Assert.True(undoRedo.Redo(store, doc.Id));
            var afterSingleRedo = store.LoadPages(doc.Id);
            Assert.Equal(PaperTemplate.Dotted, afterSingleRedo[1].Template);

            // 2. Apply Style to All Pages: [Ruled, Dotted, MusicStaff] -> all Cornell
            var beforeMap = afterSingleRedo.ToDictionary(p => p.PageId, p => p.Template);
            var allOp = ChangePageTemplatesOperation.ForAllPages(beforeMap, PaperTemplate.Ruled, PaperTemplate.Cornell);
            allOp.Apply(store, doc.Id);
            undoRedo.Record(allOp);

            var afterAll = store.LoadPages(doc.Id);
            Assert.All(afterAll, p => Assert.Equal(PaperTemplate.Cornell, p.Template));
            Assert.Equal(PaperTemplate.Cornell, store.LoadDocument(doc.Id)!.PaperTemplate);

            // Undo Apply-to-All -> restores exact mixed templates [Ruled, Dotted, MusicStaff] and notebook default Ruled
            Assert.True(undoRedo.Undo(store, doc.Id));
            var afterAllUndo = store.LoadPages(doc.Id);
            Assert.Equal(PaperTemplate.Ruled, afterAllUndo[0].Template);
            Assert.Equal(PaperTemplate.Dotted, afterAllUndo[1].Template);
            Assert.Equal(PaperTemplate.MusicStaff, afterAllUndo[2].Template);
            Assert.Equal(PaperTemplate.Ruled, store.LoadDocument(doc.Id)!.PaperTemplate);

            // Redo Apply-to-All -> all Cornell again
            Assert.True(undoRedo.Redo(store, doc.Id));
            var afterAllRedo = store.LoadPages(doc.Id);
            Assert.All(afterAllRedo, p => Assert.Equal(PaperTemplate.Cornell, p.Template));
            Assert.Equal(PaperTemplate.Cornell, store.LoadDocument(doc.Id)!.PaperTemplate);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }
}
