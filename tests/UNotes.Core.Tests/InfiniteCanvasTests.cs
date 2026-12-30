using System.Numerics;
using Microsoft.Data.Sqlite;
using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class InfiniteCanvasTests
{
    [Fact]
    public void DistantWorldCoordinates_MaintainSubPixelCameraRelativePrecision()
    {
        var camera = new ViewportCamera
        {
            Mode = CanvasMode.InfiniteCanvas,
            WorldX = 50_000.0,
            WorldY = -50_000.0,
            ViewportWidthDip = 1280,
            ViewportHeightDip = 800
        };
        camera.SetZoomDirect(2.0);

        var stroke = Stroke.CreateFromWorldPoints(
            pageIndex: 0,
            tool: StrokeTool.FountainPen,
            colorArgb: 0xFF111827,
            baseWidth: 2.5f,
            tipSharpness: 0.5f,
            worldPoints:
            [
                (50_100.25, -49_850.75, 0.6f, 0f, 0f, 1000),
                (50_110.50, -49_840.25, 0.8f, 0f, 0f, 5000),
                (50_120.75, -49_830.00, 0.7f, 0f, 0f, 9000)
            ]);

        // Verify double -> float camera-relative projection has zero jitter
        Vector2 s0 = camera.WorldToScreen(50_100.25, -49_850.75);
        Assert.InRange(Math.Abs(s0.X - 200.5f), 0f, 1e-4f);
        Assert.InRange(Math.Abs(s0.Y - 298.5f), 0f, 1e-4f);

        // Verify StrokeTessellator emits valid outline around expected camera-relative position
        var outline = new Vector2[StrokeTessellator.GetMaxOutlineVertexCount(stroke.Points.Length)];
        int count = StrokeTessellator.TessellateOutline(stroke, camera.WorldX, camera.WorldY, (float)camera.Zoom, outline);
        Assert.Equal(6, count);
        foreach (var v in outline)
        {
            Assert.InRange(v.X, 190f, 260f);
            Assert.InRange(v.Y, 285f, 355f);
        }
    }

    [Fact]
    public void LruTileCache_EnforcesStrictVramBudgetUnderProlongedTraversal()
    {
        const long tileBytes = 512L * 512L * 4L * 3L; // 3 MB per 3-layer 512x512 tile
        const long maxBudget = 64L * 1024L * 1024L;   // 64 MB cap (max 21 tiles)
        int evicted = 0;

        using var cache = new LruTileCache<int>(maxBudget, _ => evicted++);

        // Simulate panning across > 100,000 world units (200+ tiles)
        for (int tx = -100; tx < 100; tx++)
        {
            var key = new TileKey(0, tx, tx / 3, 1);
            cache.Put(key, tx, tileBytes);
            Assert.True(cache.CurrentBytes <= maxBudget, $"Cache exceeded budget: {cache.CurrentBytes} > {maxBudget}");
        }

        Assert.True(evicted > 150, "Expected LRU evictions during prolonged traversal.");
        Assert.True(cache.Count <= (int)(maxBudget / tileBytes));
    }

    [Fact]
    public void SqliteStore_PerPageCamera_PersistsAcrossReloadAndMigratesLegacyV1Database()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"unotes-inf-cam-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "library.db");

        try
        {
            var nbId = Guid.NewGuid();
            var page0Id = Guid.NewGuid();
            var page1Id = Guid.NewGuid();

            // 1. Seed a legacy v1 database WITHOUT camera_x/camera_y/camera_zoom columns on pages
            using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString()))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE notebooks (
                        id TEXT PRIMARY KEY,
                        title TEXT NOT NULL,
                        folder_id TEXT NULL,
                        cover_color_argb INTEGER NOT NULL DEFAULT 4280640491,
                        cover_style INTEGER NOT NULL DEFAULT 1,
                        paper_template INTEGER NOT NULL DEFAULT 1,
                        paper_color INTEGER NOT NULL DEFAULT 0,
                        page_size INTEGER NOT NULL DEFAULT 0,
                        is_landscape INTEGER NOT NULL DEFAULT 0,
                        canvas_mode INTEGER NOT NULL DEFAULT 1,
                        scroll_direction INTEGER NOT NULL DEFAULT 0,
                        is_favorite INTEGER NOT NULL DEFAULT 0,
                        pdf_path TEXT NULL,
                        created_at_ms INTEGER NOT NULL,
                        updated_at_ms INTEGER NOT NULL,
                        deleted_at_ms INTEGER NULL
                    );
                    CREATE TABLE pages (
                        id TEXT PRIMARY KEY,
                        notebook_id TEXT NOT NULL,
                        page_index INTEGER NOT NULL,
                        width REAL NOT NULL DEFAULT 794.0,
                        height REAL NOT NULL DEFAULT 1123.0,
                        paper_template INTEGER NOT NULL DEFAULT 1,
                        paper_color INTEGER NOT NULL DEFAULT 0,
                        rotation_degrees INTEGER NOT NULL DEFAULT 0,
                        is_bookmarked INTEGER NOT NULL DEFAULT 0,
                        pdf_source_path TEXT NULL,
                        pdf_page_index INTEGER NULL,
                        deleted_at_ms INTEGER NULL
                    );
                    CREATE TABLE strokes (
                        id TEXT PRIMARY KEY,
                        document_id TEXT NOT NULL,
                        page_id TEXT NULL,
                        page_index INTEGER NOT NULL,
                        tool INTEGER NOT NULL,
                        color_argb INTEGER NOT NULL,
                        fill_color_argb INTEGER NOT NULL DEFAULT 0,
                        base_width REAL NOT NULL,
                        tip_sharpness REAL NOT NULL,
                        origin_x REAL NOT NULL,
                        origin_y REAL NOT NULL,
                        points_blob BLOB NOT NULL,
                        z_order INTEGER NOT NULL,
                        is_deleted INTEGER NOT NULL DEFAULT 0,
                        updated_at_ms INTEGER NOT NULL,
                        is_geometric_shape INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE canvas_objects (
                        id TEXT PRIMARY KEY,
                        document_id TEXT NOT NULL,
                        page_id TEXT NULL,
                        page_index INTEGER NOT NULL,
                        kind INTEGER NOT NULL,
                        world_x REAL NOT NULL,
                        world_y REAL NOT NULL,
                        world_w REAL NOT NULL,
                        world_h REAL NOT NULL,
                        rotation_degrees REAL NOT NULL DEFAULT 0.0,
                        z_order INTEGER NOT NULL DEFAULT 0,
                        payload_json TEXT NOT NULL,
                        is_deleted INTEGER NOT NULL DEFAULT 0,
                        updated_at_ms INTEGER NOT NULL
                    );
                    PRAGMA user_version = 1;
                    """;
                cmd.ExecuteNonQuery();

                using var insNb = rawConn.CreateCommand();
                insNb.CommandText = "INSERT INTO notebooks (id, title, canvas_mode, created_at_ms, updated_at_ms) VALUES ($id, 'Legacy Infinite', 1, 1000, 1000);";
                insNb.Parameters.AddWithValue("$id", nbId.ToString("D"));
                insNb.ExecuteNonQuery();

                using var insP0 = rawConn.CreateCommand();
                insP0.CommandText = "INSERT INTO pages (id, notebook_id, page_index, paper_template, paper_color) VALUES ($id, $nb, 0, 2, 0);";
                insP0.Parameters.AddWithValue("$id", page0Id.ToString("D"));
                insP0.Parameters.AddWithValue("$nb", nbId.ToString("D"));
                insP0.ExecuteNonQuery();

                using var insP1 = rawConn.CreateCommand();
                insP1.CommandText = "INSERT INTO pages (id, notebook_id, page_index, paper_template, paper_color) VALUES ($id, $nb, 1, 3, 2);";
                insP1.Parameters.AddWithValue("$id", page1Id.ToString("D"));
                insP1.Parameters.AddWithValue("$nb", nbId.ToString("D"));
                insP1.ExecuteNonQuery();
            }

            // 2. Open with SqliteStore -> should migrate seamlessly to v2 with null cameras initially
            using (var store = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = store.LoadDocument(nbId);
                Assert.NotNull(doc);
                Assert.Equal(2, doc!.Pages.Count);
                Assert.False(doc.Pages[0].HasSavedCamera);
                Assert.False(doc.Pages[1].HasSavedCamera);

                // Save distinct per-page cameras (including negative world coords)
                store.SavePageCamera(page0Id, -1250.5, 420.25, 1.75f);
                store.SavePageCamera(page1Id, 8800.0, -3400.75, 0.5f);

                // Add a 3rd page -> unvisited page must have null camera (default 0,0,1.0)
                var page2 = store.AddPage(nbId, 2);
                Assert.False(page2.HasSavedCamera);
            }

            // 3. Reopen fresh SqliteStore and verify all 3 pages' cameras survived
            using (var reopened = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = reopened.LoadDocument(nbId);
                Assert.NotNull(doc);
                Assert.Equal(3, doc!.Pages.Count);

                Assert.True(doc.Pages[0].HasSavedCamera);
                Assert.Equal(-1250.5, doc.Pages[0].CameraWorldX!.Value, precision: 5);
                Assert.Equal(420.25, doc.Pages[0].CameraWorldY!.Value, precision: 5);
                Assert.Equal(1.75f, doc.Pages[0].CameraZoom!.Value, precision: 4);

                Assert.True(doc.Pages[1].HasSavedCamera);
                Assert.Equal(8800.0, doc.Pages[1].CameraWorldX!.Value, precision: 5);
                Assert.Equal(-3400.75, doc.Pages[1].CameraWorldY!.Value, precision: 5);
                Assert.Equal(0.5f, doc.Pages[1].CameraZoom!.Value, precision: 4);

                Assert.False(doc.Pages[2].HasSavedCamera);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SqliteStore_UpdateNotebookCanvasMode_PersistsAndPreservesAllPagesContent()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"unotes-mode-toggle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "library.db");

        try
        {
            Guid nbId;
            using (var store = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = store.CreateNotebook(new NotebookModel
                {
                    Title = "Toggle Mode Test",
                    CanvasMode = CanvasMode.FixedPages
                }, initialPageCount: 2);
                nbId = doc.Id;

                var s0 = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF111111, 2.5f, 0.5f,
                    [(100.0, 120.0, 0.6f, 0f, 0f, 1000), (140.0, 160.0, 0.7f, 0f, 0f, 5000)], zOrder: 1);
                var s1 = Stroke.CreateFromWorldPoints(1, StrokeTool.BallPen, 0xFF2563EB, 3.0f, 0.5f,
                    [(100.0, 1300.0, 0.6f, 0f, 0f, 1000), (180.0, 1360.0, 0.7f, 0f, 0f, 5000)], zOrder: 2);
                store.UpsertStroke(nbId, s0, doc.Pages[0].PageId);
                store.UpsertStroke(nbId, s1, doc.Pages[1].PageId);

                var o1 = CanvasObject.CreateTextBox(1, doc.Pages[1].PageId, new RectD(200, 1400, 180, 60), "Page 2 Note");
                store.UpsertCanvasObject(nbId, o1);

                // Toggle FixedPages -> InfiniteCanvas
                store.UpdateNotebookCanvasMode(nbId, CanvasMode.InfiniteCanvas);
            }

            using (var reopened = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = reopened.LoadDocument(nbId);
                Assert.NotNull(doc);
                Assert.Equal(CanvasMode.InfiniteCanvas, doc!.CanvasMode);
                Assert.Equal(2, doc.Pages.Count);
                Assert.Single(doc.Pages[0].Strokes);
                Assert.Single(doc.Pages[1].Strokes);
                Assert.Single(reopened.LoadCanvasObjects(nbId, pageIndex: 1));

                // Toggle back InfiniteCanvas -> FixedPages
                reopened.UpdateNotebookCanvasMode(nbId, CanvasMode.FixedPages);
            }

            using (var reopened2 = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = reopened2.LoadDocument(nbId);
                Assert.NotNull(doc);
                Assert.Equal(CanvasMode.FixedPages, doc!.CanvasMode);
                Assert.Equal(2, doc.Pages.Count);
                Assert.Single(doc.Pages[0].Strokes);
                Assert.Single(doc.Pages[1].Strokes);
                Assert.Single(reopened2.LoadCanvasObjects(nbId, pageIndex: 1));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MultiPageInfiniteCanvas_IsolatesStrokesObjectsTemplatesAndEraserByPage()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"unotes-inf-iso-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "library.db");

        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: false);
            var doc = store.CreateNotebook(new NotebookModel
            {
                Title = "Multi Infinite",
                CanvasMode = CanvasMode.InfiniteCanvas,
                PaperTemplate = PaperTemplate.Grid,
                PaperColor = PaperColor.White
            }, initialPageCount: 2);

            // Give each infinite canvas its own template and paper color
            store.SetSinglePagePaperTemplate(doc.Pages[0].PageId, PaperTemplate.Dotted);
            store.SetSinglePagePaperColor(doc.Pages[0].PageId, PaperColor.Cream);
            store.SetSinglePagePaperTemplate(doc.Pages[1].PageId, PaperTemplate.IsometricGrid);
            store.SetSinglePagePaperColor(doc.Pages[1].PageId, PaperColor.Dark);

            // Place overlapping world coordinates (same X/Y!) on page 0 and page 1
            var strokeP0 = Stroke.CreateFromWorldPoints(0, StrokeTool.FountainPen, 0xFF111827, 3.0f, 0.5f,
                [(-50.0, -50.0, 0.7f, 0f, 0f, 1000), (50.0, 50.0, 0.7f, 0f, 0f, 5000)], zOrder: 1);
            var strokeP1 = Stroke.CreateFromWorldPoints(1, StrokeTool.BallPen, 0xFFDC2626, 3.0f, 0.5f,
                [(-50.0, -50.0, 0.7f, 0f, 0f, 1000), (50.0, 50.0, 0.7f, 0f, 0f, 5000)], zOrder: 2);
            store.UpsertStroke(doc.Id, strokeP0, doc.Pages[0].PageId);
            store.UpsertStroke(doc.Id, strokeP1, doc.Pages[1].PageId);

            var objP0 = CanvasObject.CreateTextBox(0, doc.Pages[0].PageId, new RectD(-20, -20, 120, 40), "Canvas 0");
            var objP1 = CanvasObject.CreateTextBox(1, doc.Pages[1].PageId, new RectD(-20, -20, 120, 40), "Canvas 1");
            store.UpsertCanvasObject(doc.Id, objP0);
            store.UpsertCanvasObject(doc.Id, objP1);

            // Duplicate page 0 -> should preserve exact world coordinates without FixedPages offset
            var dupPage = store.DuplicatePage(doc.Id, doc.Pages[0].PageId);
            Assert.Equal(1, dupPage.PageIndex);

            var reloaded = store.LoadDocument(doc.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(3, reloaded!.Pages.Count);
            Assert.Equal(PaperTemplate.Dotted, reloaded.Pages[0].Template);
            Assert.Equal(PaperColor.Cream, reloaded.Pages[0].PaperColor);
            Assert.Equal(PaperTemplate.Dotted, reloaded.Pages[1].Template);
            Assert.Equal(PaperColor.Cream, reloaded.Pages[1].PaperColor);
            Assert.Equal(PaperTemplate.IsometricGrid, reloaded.Pages[2].Template);
            Assert.Equal(PaperColor.Dark, reloaded.Pages[2].PaperColor);

            Assert.Single(reloaded.Pages[0].Strokes);
            Assert.Single(reloaded.Pages[1].Strokes);
            Assert.Single(reloaded.Pages[2].Strokes);
            Assert.Equal(-50.0, reloaded.Pages[1].Strokes[0].OriginX, precision: 5);
            Assert.Equal(-50.0, reloaded.Pages[1].Strokes[0].OriginY, precision: 5);

            // EraseEngine on page 2 at (0,0) must ONLY erase page 2's stroke, leaving pages 0 & 1 untouched
            var rtree = new RTreeIndex();
            var allStrokes = reloaded.Pages.SelectMany(p => p.Strokes).ToList();
            rtree.BulkLoad(allStrokes);

            var eraser = new EraseEngine();
            var res = eraser.EraseSegment(rtree, pageIndex: 2, -10, -10, 10, 10, eraserRadius: 15.0, EraserMode.Stroke, highlighterOnly: false);
            Assert.Single(res.RemovedStrokes);
            Assert.Equal(2, res.RemovedStrokes[0].PageIndex);
            Assert.False(reloaded.Pages[0].Strokes[0].IsDeleted);
            Assert.False(reloaded.Pages[1].Strokes[0].IsDeleted);
            Assert.True(reloaded.Pages[2].Strokes[0].IsDeleted);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
