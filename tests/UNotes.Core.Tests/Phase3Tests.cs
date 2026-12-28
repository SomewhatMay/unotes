using Microsoft.Data.Sqlite;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class Phase3Tests
{
    [Fact]
    public void InkGestureRecognizer_ScribbleToErase_DetectsZigZagAndRejectsNormalWritingAndShapes()
    {
        // Positive: rapid zig-zag scribble back and forth over a compact 60x24 box (5 sweeps = 4 sharp reversals)
        var scribble = new List<StrokePoint>();
        for (int sweep = 0; sweep < 5; sweep++)
        {
            double x0 = (sweep % 2 == 0) ? 0.0 : 60.0;
            double x1 = (sweep % 2 == 0) ? 60.0 : 0.0;
            double y0 = sweep * 4.5;
            double y1 = (sweep + 1) * 4.5;
            for (int k = 0; k < 6; k++)
            {
                double t = k / 5.0;
                scribble.Add(new StrokePoint(
                    (float)(x0 + (x1 - x0) * t),
                    (float)(y0 + (y1 - y0) * t),
                    0.6f, 0f, 0f, sweep * 6 + k));
            }
        }
        Assert.True(InkGestureRecognizer.IsScribbleGesture(scribble.ToArray()));

        // Negative 1: normal straight line
        var line = Enumerable.Range(0, 20)
            .Select(i => new StrokePoint(i * 10f, i * 1.5f, 0.5f, 0f, 0f, i))
            .ToArray();
        Assert.False(InkGestureRecognizer.IsScribbleGesture(line));

        // Negative 2: smooth circle
        var circle = Enumerable.Range(0, 40)
            .Select(i =>
            {
                double a = 2.0 * Math.PI * i / 39.0;
                return new StrokePoint((float)(50 * Math.Cos(a)), (float)(50 * Math.Sin(a)), 0.5f, 0f, 0f, i);
            })
            .ToArray();
        Assert.False(InkGestureRecognizer.IsScribbleGesture(circle));

        // Negative 3: normal cursive wave moving left-to-right (like "minimum")
        var minimum = Enumerable.Range(0, 80)
            .Select(i =>
            {
                double x = i * 3.5;
                double y = 14.0 * Math.Sin(i * 0.55);
                return new StrokePoint((float)x, (float)y, 0.5f, 0f, 0f, i);
            })
            .ToArray();
        Assert.False(InkGestureRecognizer.IsScribbleGesture(minimum));

        // Negative 4: cursive "ello" (tall loops advancing left-to-right)
        var ello = new List<StrokePoint>();
        for (int i = 0; i < 90; i++)
        {
            double t = i / 12.0;
            double x = t * 18.0 + 7.0 * Math.Cos(t * Math.Tau);
            double y = -26.0 * Math.Sin(t * Math.Tau);
            ello.Add(new StrokePoint((float)x, (float)y, 0.5f, 0f, 0f, i));
        }
        Assert.False(InkGestureRecognizer.IsScribbleGesture(ello.ToArray()));

        // Negative 5: cursive "www" (sharp valleys advancing left-to-right)
        var www = new List<StrokePoint>();
        var wwwKeyPts = new (double X, double Y)[]
        {
            (0, 0), (8, 26), (16, 4), (24, 26), (32, 0),
            (40, 26), (48, 4), (56, 26), (64, 0),
            (72, 26), (80, 4), (88, 26), (96, 0)
        };
        for (int s = 0; s < wwwKeyPts.Length - 1; s++)
        {
            var a = wwwKeyPts[s];
            var b = wwwKeyPts[s + 1];
            for (int k = 0; k < 5; k++)
            {
                double u = k / 5.0;
                www.Add(new StrokePoint((float)(a.X + (b.X - a.X) * u), (float)(a.Y + (b.Y - a.Y) * u), 0.5f, 0f, 0f, s * 5 + k));
            }
        }
        Assert.False(InkGestureRecognizer.IsScribbleGesture(www.ToArray()));
    }

    [Fact]
    public void InkGestureRecognizer_CountDistinctIntersections_ClustersAndCountsCrossings()
    {
        // Horizontal target line from (0, 20) to (100, 20)
        var target = new (double X, double Y)[] { (0, 20), (100, 20) };

        // Zig-zag crossing the target line 4 distinct times at x = 20, 40, 60, 80
        var scribble = new (double X, double Y)[]
        {
            (10, 0), (20, 20), (30, 40), (40, 20), (50, 0), (60, 20), (70, 40), (80, 20), (90, 0)
        };
        int hits = InkGestureRecognizer.CountDistinctIntersections(scribble, target, tolerance: 3.0, clusterRadius: 4.0);
        Assert.Equal(4, hits);

        // Parallel stroke 30px away -> 0 crossings
        var farStroke = new (double X, double Y)[] { (0, 50), (100, 50) };
        Assert.Equal(0, InkGestureRecognizer.CountDistinctIntersections(farStroke, target, tolerance: 3.0, clusterRadius: 4.0));

        // Single crossing -> 1 (fails Stage B >= 3 gate)
        var singleCross = new (double X, double Y)[] { (50, 0), (50, 40) };
        Assert.Equal(1, InkGestureRecognizer.CountDistinctIntersections(singleCross, target, tolerance: 3.0, clusterRadius: 4.0));
    }

    [Fact]
    public void InkGestureRecognizer_CircleToLasso_DetectsClosedLoopAndRejectsOpenArc()
    {
        // Positive: closed loop around a 120x90 region
        var loop = Enumerable.Range(0, 48)
            .Select(i =>
            {
                double a = 2.0 * Math.PI * i / 47.0;
                return new StrokePoint((float)(60 * Math.Cos(a)), (float)(45 * Math.Sin(a)), 0.5f, 0f, 0f, i);
            })
            .ToArray();
        Assert.True(InkGestureRecognizer.IsClosedLoopGesture(loop));

        // Negative: open semicircle arc (180 degrees)
        var openArc = Enumerable.Range(0, 25)
            .Select(i =>
            {
                double a = Math.PI * i / 24.0;
                return new StrokePoint((float)(60 * Math.Cos(a)), (float)(60 * Math.Sin(a)), 0.5f, 0f, 0f, i);
            })
            .ToArray();
        Assert.False(InkGestureRecognizer.IsClosedLoopGesture(openArc));
    }

    [Fact]
    public void RulerState_AngleSnappingAndEdgeProjection_WorkAccurately()
    {
        Assert.Equal(0.0, RulerState.SnapAngle(1.8), 6);
        Assert.Equal(0.0, RulerState.SnapAngle(-2.1), 6);
        Assert.Equal(45.0, RulerState.SnapAngle(43.2), 6);
        Assert.Equal(90.0, RulerState.SnapAngle(92.0), 6);
        Assert.Equal(135.0, RulerState.SnapAngle(136.8), 6);
        Assert.Equal(-45.0, RulerState.SnapAngle(-46.5), 6);
        Assert.Equal(27.0, RulerState.SnapAngle(27.0), 6);

        var ruler = new RulerState
        {
            IsVisible = true,
            CenterX = 200.0,
            CenterY = 100.0,
            AngleDegrees = 0.0,
            Length = 400.0,
            Width = 60.0
        };

        // Top edge is at y = 70.0; point at (250, 62) is 8 DIPs away -> snaps to (250, 70)
        Assert.True(ruler.TrySnapPointToEdge(250.0, 62.0, 14.0, out double sx, out double sy));
        Assert.Equal(250.0, sx, 4);
        Assert.Equal(70.0, sy, 4);

        // Bottom edge is at y = 130.0; point at (150, 138) is 8 DIPs away -> snaps to (150, 130)
        Assert.True(ruler.TrySnapPointToEdge(150.0, 138.0, 14.0, out double sx2, out double sy2));
        Assert.Equal(150.0, sx2, 4);
        Assert.Equal(130.0, sy2, 4);

        // Far away point (250, 200) -> does NOT snap
        Assert.False(ruler.TrySnapPointToEdge(250.0, 200.0, 14.0, out _, out _));

        // 45-degree rotated ruler edge projection
        ruler.AngleDegrees = 45.0;
        var (edgeWx, edgeWy) = ruler.LocalToWorld(40.0, -30.0);
        var (nearWx, nearWy) = ruler.LocalToWorld(40.0, -35.0);
        Assert.True(ruler.TrySnapPointToEdge(nearWx, nearWy, 14.0, out double rotSx, out double rotSy));
        Assert.Equal(edgeWx, rotSx, 3);
        Assert.Equal(edgeWy, rotSy, 3);
    }

    [Fact]
    public void AppSettings_FavoritePenSlotsAndSmartInkGestures_RoundTripJson()
    {
        string path = Path.Combine(Path.GetTempPath(), $"unotes-phase3-settings-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new AppSettings();
            Assert.True(settings.EnableSmartInkGestures);
            Assert.Equal(3, settings.FavoritePenSlots.Count);

            settings.EnableSmartInkGestures = false;
            settings.FavoritePenSlots.Add(new FavoritePenSlot
            {
                Name = "Red Brush 4.5",
                Tool = StrokeTool.BrushPen,
                ColorArgb = 0xFFDC2626,
                Width = 4.5f,
                HighlighterSnap = false
            });
            settings.Save(path);

            var loaded = AppSettings.Load(path);
            Assert.False(loaded.EnableSmartInkGestures);
            Assert.Equal(4, loaded.FavoritePenSlots.Count);
            Assert.Equal("Red Brush 4.5", loaded.FavoritePenSlots[3].Name);
            Assert.Equal(StrokeTool.BrushPen, loaded.FavoritePenSlots[3].Tool);
            Assert.Equal(0xFFDC2626u, loaded.FavoritePenSlots[3].ColorArgb);
            Assert.Equal(4.5f, loaded.FavoritePenSlots[3].Width, 2);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void SqliteStore_ElementsSaveListInstantiateDelete_AndHandwritingFts5Search_PersistAcrossRestarts()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-phase3-db-{Guid.NewGuid():N}.db");
        try
        {
            Guid nbId;
            Guid pageId;
            Guid elementId;

            using (var store = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = store.CreateNotebook(new NotebookModel { Title = "Physics Lecture 4" }, initialPageCount: 1);
                nbId = doc.Id;
                pageId = doc.Pages[0].PageId;

                // 1. Elements save & normalize
                var strokePts = new (double, double, float, float, float, long)[]
                {
                    (100, 100, 0.5f, 0f, 0f, 1),
                    (180, 100, 0.5f, 0f, 0f, 2),
                    (180, 160, 0.5f, 0f, 0f, 3)
                };
                var stroke = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.55f, strokePts, 1);
                var boxObj = CanvasObject.CreateTextBox(0, pageId, new RectD(110, 110, 60, 30), "F = ma");

                var elem = SqliteStore.NormalizeAndCreateElement("Physics", "Force Diagram", [stroke], [boxObj]);
                elementId = elem.Id;
                store.SaveElement(elem);

                // 2. Handwriting full-text index
                store.UpsertHandwritingIndex(nbId, pageId, "Thermodynamics entropy conservation equation");
            }

            // Reopen DB to verify persistence across restarts
            using (var reopened = new SqliteStore(dbPath, synchronousFull: false))
            {
                var elements = reopened.ListElements("Physics");
                Assert.Single(elements);
                Assert.Equal(elementId, elements[0].Id);
                Assert.Equal("Force Diagram", elements[0].Title);
                Assert.True(elements[0].Width > 70.0);

                // Instantiate element at (500, 400) on page 2 with fresh Guids
                var targetPageId = Guid.NewGuid();
                var (instStrokes, instObjects) = SqliteStore.InstantiateElement(elements[0], 500.0, 400.0, 2, targetPageId);
                Assert.Single(instStrokes);
                Assert.Single(instObjects);
                Assert.Equal(2, instStrokes[0].PageIndex);
                Assert.Equal(targetPageId, instObjects[0].PageId);
                Assert.Equal("F = ma", instObjects[0].Text);
                Assert.InRange(instStrokes[0].Bounds.MinX, 450.0, 470.0);

                // Delete element
                reopened.DeleteElement(elementId);
                Assert.Empty(reopened.ListElements("Physics"));

                // Search offline handwriting full-text index
                var hits = reopened.Search("Thermodynamics");
                Assert.Single(hits);
                Assert.Equal(nbId, hits[0].DocumentId);
                Assert.Equal("Physics Lecture 4", hits[0].Title);
                Assert.Equal(0, hits[0].PageIndex);
                Assert.Contains("Thermodynamics", hits[0].Snippet);

                // Soft-deleting the page excludes its fts_handwriting hit (no ghost hit)
                reopened.SoftDeletePage(nbId, pageId);
                Assert.Empty(reopened.Search("Thermodynamics"));

                // EmptyTrash() purges orphaned fts_handwriting rows
                reopened.EmptyTrash();
                Assert.Empty(reopened.Search("Thermodynamics"));
            }

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var countCmd = conn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM fts_handwriting;";
                long remaining = (long)(countCmd.ExecuteScalar() ?? -1L);
                Assert.Equal(0L, remaining);
            }
        }
        finally
        {
            foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }
}
