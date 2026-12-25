using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class Phase2CTests
{
    [Fact]
    public void AppSettings_JsonRoundTrip_AndDefaults()
    {
        var defaults = new AppSettings();
        Assert.Equal("1.0.0-beta", AppSettings.AppVersion);
        Assert.Equal(PenButtonAction.Lasso, defaults.PenButton1Action);
        Assert.Equal(PenButtonAction.Eraser, defaults.PenButton2Action);
        Assert.Equal(0.35, defaults.StabilizationStrength, 3);
        Assert.Equal(PaperTemplate.Ruled, defaults.DefaultPaperTemplate);
        Assert.True(defaults.DefaultZoomAutoAdvance);
        Assert.False(defaults.ShowTelemetryHudByDefault);

        string tempPath = Path.Combine(Path.GetTempPath(), $"unotes-settings-test-{Guid.NewGuid():N}.json");
        try
        {
            var custom = new AppSettings
            {
                PenButton1Action = PenButtonAction.Pan,
                PenButton2Action = PenButtonAction.Highlighter,
                StabilizationStrength = 0.75,
                DefaultPaperTemplate = PaperTemplate.IsometricGrid,
                DefaultPaperColor = PaperColor.Cream,
                DefaultPageSize = PageSize.Letter,
                DefaultCanvasMode = CanvasMode.InfiniteCanvas,
                DefaultZoomAutoAdvance = false,
                ShowTelemetryHudByDefault = true
            };
            custom.Save(tempPath);

            var loaded = AppSettings.Load(tempPath);
            Assert.Equal(PenButtonAction.Pan, loaded.PenButton1Action);
            Assert.Equal(PenButtonAction.Highlighter, loaded.PenButton2Action);
            Assert.Equal(0.75, loaded.StabilizationStrength, 3);
            Assert.Equal(PaperTemplate.IsometricGrid, loaded.DefaultPaperTemplate);
            Assert.Equal(PaperColor.Cream, loaded.DefaultPaperColor);
            Assert.Equal(PageSize.Letter, loaded.DefaultPageSize);
            Assert.Equal(CanvasMode.InfiniteCanvas, loaded.DefaultCanvasMode);
            Assert.False(loaded.DefaultZoomAutoAdvance);
            Assert.True(loaded.ShowTelemetryHudByDefault);

            // Corrupt JSON gracefully falls back to defaults
            File.WriteAllText(tempPath, "{ not-valid-json");
            var fallback = AppSettings.Load(tempPath);
            Assert.Equal(PenButtonAction.Lasso, fallback.PenButton1Action);
            Assert.Equal(PenButtonAction.Eraser, fallback.PenButton2Action);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void PaperTemplates_AllTwelveSupported_WithDisplayNamesAndPersistence()
    {
        var all = Enum.GetValues<PaperTemplate>();
        Assert.Equal(12, all.Length);

        var expected = new[]
        {
            PaperTemplate.Blank,
            PaperTemplate.Ruled,
            PaperTemplate.Grid,
            PaperTemplate.Dotted,
            PaperTemplate.Cornell,
            PaperTemplate.NarrowRuled,
            PaperTemplate.WideRuled,
            PaperTemplate.IsometricGrid,
            PaperTemplate.MusicStaff,
            PaperTemplate.Checklist,
            PaperTemplate.DailyPlanner,
            PaperTemplate.TwoColumn
        };
        foreach (var tpl in expected)
        {
            Assert.Contains(tpl, all);
            Assert.False(string.IsNullOrWhiteSpace(tpl.GetDisplayName()));
        }

        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-tpl-test-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: false);
            var doc = store.CreateNotebook(new NotebookModel
            {
                Title = "Music & Planner",
                PaperTemplate = PaperTemplate.MusicStaff,
                PaperColor = PaperColor.Cream
            }, initialPageCount: 1);

            var reloaded = store.LoadDocument(doc.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(PaperTemplate.MusicStaff, reloaded!.PaperTemplate);
            Assert.Equal(PaperTemplate.MusicStaff, reloaded.Pages[0].Template);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }

    [Theory]
    [InlineData(1.0, 0.75)]
    [InlineData(1.0, 1.0)]
    [InlineData(1.0, 1.33)]
    [InlineData(1.0, 2.5)]
    [InlineData(1.25, 0.75)]
    [InlineData(1.25, 1.0)]
    [InlineData(1.25, 1.33)]
    [InlineData(1.25, 2.5)]
    [InlineData(1.5, 0.75)]
    [InlineData(1.5, 1.0)]
    [InlineData(1.5, 1.33)]
    [InlineData(1.5, 2.5)]
    public void TileLayoutMath_AdjacentTiles_ShareBitIdenticalContiguousEdges(double dpiScale, double zoom)
    {
        var cam = new ViewportCamera { WorldX = -37.37, WorldY = -108.13 };
        cam.SetZoomDirect(zoom);
        int lod = cam.GetDiscreteLodBucket();

        var tile00 = new TileKey(0, 0, 0, lod).GetWorldRect();
        var tile10 = new TileKey(0, 1, 0, lod).GetWorldRect();
        var tile01 = new TileKey(0, 0, 1, lod).GetWorldRect();

        var r00 = TileLayoutMath.ComputeContiguousTileDestRect(tile00, cam.WorldX, cam.WorldY, zoom, dpiScale);
        var r10 = TileLayoutMath.ComputeContiguousTileDestRect(tile10, cam.WorldX, cam.WorldY, zoom, dpiScale);
        var r01 = TileLayoutMath.ComputeContiguousTileDestRect(tile01, cam.WorldX, cam.WorldY, zoom, dpiScale);

        // Zero gap and zero overlap between horizontally and vertically adjacent 512-DIP tiles
        Assert.Equal(r00.Right, r10.X, 10);
        Assert.Equal(r00.Bottom, r01.Y, 10);
        Assert.True(r00.Width > 0 && r00.Height > 0);
    }

    [Fact]
    public void LaserTrailState_StaysSolidWhileHeld_AndFadesOnlyAfterRelease()
    {
        var trail = new LaserTrailState(fadeDurationMs: 900.0);
        Assert.False(trail.IsActive);
        Assert.Equal(0f, trail.ComputeAlpha(1000));

        trail.OnPointerDown(10, 20);
        trail.OnPointerMove(40, 50);
        trail.OnPointerMove(80, 90);

        Assert.True(trail.IsPointerDown);
        Assert.True(trail.IsActive);
        Assert.Equal(3, trail.Points.Count);

        // Even 5 seconds later while still pressed, entire trail remains 100% solid!
        Assert.Equal(1.0f, trail.ComputeAlpha(6000));
        Assert.True(trail.Tick(6000));
        Assert.Equal(3, trail.Points.Count);

        // Release at t=6000ms -> fade starts now
        trail.OnPointerUp(6000);
        Assert.False(trail.IsPointerDown);
        Assert.Equal(1.0f, trail.ComputeAlpha(6000), 3);

        // Halfway through 900ms fade -> ~0.5 opacity
        Assert.Equal(0.5f, trail.ComputeAlpha(6450), 2);
        Assert.True(trail.Tick(6450));
        Assert.Equal(3, trail.Points.Count);

        // At 900ms after release -> alpha reaches 0 and Tick clears the trail
        Assert.Equal(0.0f, trail.ComputeAlpha(6900), 3);
        Assert.False(trail.Tick(6900));
        Assert.False(trail.IsActive);
        Assert.Empty(trail.Points);
    }

    [Fact]
    public void StrokeStabilizer_Configure_RespectsOffAndStrongSettings()
    {
        var stab = new StrokeStabilizer();
        var offParams = new AppSettings { StabilizationStrength = 0.0 }.GetStabilizerParams();
        Assert.False(offParams.Enabled);

        stab.Configure(offParams.MinCutoff, offParams.Beta, offParams.Enabled);
        stab.Reset();
        var (x0, y0, p0) = stab.Filter(10, 20, 0.5f, 1000);
        var (x1, y1, p1) = stab.Filter(100, 200, 0.8f, 5000);
        Assert.Equal(10, x0, 6);
        Assert.Equal(20, y0, 6);
        Assert.Equal(100, x1, 6);
        Assert.Equal(200, y1, 6);
        Assert.Equal(0.8f, p1, 3);

        var strongParams = new AppSettings { StabilizationStrength = 1.0 }.GetStabilizerParams();
        Assert.True(strongParams.Enabled);
        stab.Configure(strongParams.MinCutoff, strongParams.Beta, strongParams.Enabled);
        stab.Reset();
        stab.Filter(10, 20, 0.5f, 1000);
        var (sx1, sy1, _) = stab.Filter(100, 200, 0.8f, 5000);
        // Strong smoothing dampens sudden jump
        Assert.InRange(sx1, 10.0, 99.0);
        Assert.InRange(sy1, 20.0, 199.0);
    }

    [Fact]
    public void SqliteStore_SetNotebookPaperTemplate_PersistsAcrossReopen()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-set-tpl-test-{Guid.NewGuid():N}.db");
        try
        {
            Guid docId;
            using (var store = new SqliteStore(dbPath, synchronousFull: false))
            {
                var doc = store.CreateNotebook(new NotebookModel
                {
                    Title = "Template Switcher",
                    PaperTemplate = PaperTemplate.Ruled,
                    PaperColor = PaperColor.White
                }, initialPageCount: 2);
                docId = doc.Id;

                store.SetNotebookPaperTemplate(docId, PaperTemplate.IsometricGrid);
            }

            using (var reopened = new SqliteStore(dbPath, synchronousFull: false))
            {
                var loaded = reopened.LoadDocument(docId);
                Assert.NotNull(loaded);
                Assert.Equal(PaperTemplate.IsometricGrid, loaded!.PaperTemplate);
                Assert.Equal(2, loaded.Pages.Count);
                Assert.All(loaded.Pages, p => Assert.Equal(PaperTemplate.IsometricGrid, p.Template));
            }
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }
}
