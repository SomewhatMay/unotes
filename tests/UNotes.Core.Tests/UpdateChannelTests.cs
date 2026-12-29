using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using UNotes.Core.Updates;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class UpdateChannelTests
{
    private sealed record Build(int Order);

    private static int? Select(UpdateChannel channel, string installed, int installedOrder, params int[] available) =>
        UpdateChannels.SelectTarget(
            channel,
            installed,
            available.Select(o => new Build(o)),
            b => b.Order.CompareTo(installedOrder),
            (a, b) => a.Order.CompareTo(b.Order))?.Order;

    [Theory]
    [InlineData("1.0.2", UpdateChannel.Stable)]
    [InlineData("1.0.2+abc-def", UpdateChannel.Stable)]
    [InlineData("1.1.0-beta.2", UpdateChannel.Beta)]
    [InlineData("1.1.0-nightly.20261228.4+abc", UpdateChannel.Nightly)]
    [InlineData(null, UpdateChannel.Stable)]
    public void FromVersion_UsesPrereleaseLabel(string? version, UpdateChannel expected) =>
        Assert.Equal(expected, UpdateChannels.FromVersion(version));

    [Fact]
    public void Sources_IncludeEveryMoreStableChannel_AndStableNeverSeesPrereleases()
    {
        Assert.Equal([UpdateChannel.Stable], UpdateChannel.Stable.Sources());
        Assert.Equal([UpdateChannel.Stable, UpdateChannel.Beta], UpdateChannel.Beta.Sources());
        Assert.Equal([UpdateChannel.Stable, UpdateChannel.Beta, UpdateChannel.Nightly], UpdateChannel.Nightly.Sources());
        Assert.Equal("win", UpdateChannel.Stable.FeedName());
    }

    [Fact]
    public void SelectTarget_OffersNewestBuildAcrossFeeds()
    {
        Assert.Equal(30, Select(UpdateChannel.Nightly, "1.0.2", 10, 10, 20, 30));
        Assert.Equal(40, Select(UpdateChannel.Beta, "1.1.0-beta.1", 30, 40, 30));
    }

    [Fact]
    public void SelectTarget_IsUpToDateOnSameOrOnlyOlderBuilds()
    {
        Assert.Null(Select(UpdateChannel.Stable, "1.0.2", 10, 10));
        Assert.Null(Select(UpdateChannel.Beta, "1.1.0-beta.1", 30, 10));
        Assert.Null(Select(UpdateChannel.Nightly, "1.1.0-beta.1", 30, 10, 20));
        Assert.Null(Select(UpdateChannel.Stable, "1.1.0-beta.1", 30));
    }

    [Fact]
    public void SelectTarget_GoesBackOnlyWhenLeavingALessStableChannel()
    {
        Assert.Equal(10, Select(UpdateChannel.Stable, "1.1.0-beta.1", 30, 10));
        Assert.Equal(20, Select(UpdateChannel.Beta, "1.1.0-nightly.20261228.1", 40, 10, 20));
    }

    [Fact]
    public void AppSettings_Defaults_RoundTrip_AndClone()
    {
        var defaults = new AppSettings();
        Assert.Equal("1.0.0-beta", AppSettings.AppVersion);
        Assert.Equal(AppThemeMode.System, defaults.ThemeMode);
        Assert.False(defaults.AllowWritingOutsidePageBounds);
        Assert.Equal(PenButtonAction.Lasso, defaults.PenButton1Action);
        Assert.Equal(PenButtonAction.Eraser, defaults.PenButton2Action);
        Assert.Equal(0.35, defaults.StabilizationStrength, 3);
        Assert.True(defaults.EnableSmartInkGestures);
        Assert.Equal(3, defaults.FavoritePenSlots.Count);
        Assert.Equal(StrokeTool.FountainPen, defaults.FavoritePenSlots[0].Tool);
        Assert.Equal(StrokeTool.BallPen, defaults.FavoritePenSlots[1].Tool);
        Assert.Equal(StrokeTool.Highlighter, defaults.FavoritePenSlots[2].Tool);
        Assert.True(defaults.FavoritePenSlots[2].HighlighterSnap);
        Assert.Equal(PaperTemplate.Ruled, defaults.DefaultPaperTemplate);
        Assert.Equal(PaperColor.White, defaults.DefaultPaperColor);
        Assert.Equal(PageSize.A4, defaults.DefaultPageSize);
        Assert.Equal(CanvasMode.FixedPages, defaults.DefaultCanvasMode);
        Assert.True(defaults.DefaultZoomAutoAdvance);
        Assert.False(defaults.ShowTelemetryHudByDefault);
        Assert.Null(defaults.UpdateChannel);

        string path = Path.Combine(Path.GetTempPath(), $"unotes-settings-{Guid.NewGuid():N}.json");
        try
        {
            var custom = defaults.Clone();
            custom.ThemeMode = AppThemeMode.Dark;
            custom.AllowWritingOutsidePageBounds = true;
            custom.PenButton1Action = PenButtonAction.Pan;
            custom.PenButton2Action = PenButtonAction.Highlighter;
            custom.StabilizationStrength = 0.75;
            custom.EnableSmartInkGestures = false;
            custom.FavoritePenSlots.Add(new FavoritePenSlot
            {
                Name = "Snap Highlighter 14",
                Tool = StrokeTool.Highlighter,
                ColorArgb = 0x664ADE80,
                Width = 14.0f,
                HighlighterSnap = true
            });
            custom.DefaultPaperTemplate = PaperTemplate.IsometricGrid;
            custom.DefaultPaperColor = PaperColor.Cream;
            custom.DefaultPageSize = PageSize.Letter;
            custom.DefaultCanvasMode = CanvasMode.InfiniteCanvas;
            custom.DefaultZoomAutoAdvance = false;
            custom.ShowTelemetryHudByDefault = true;
            custom.UpdateChannel = UpdateChannel.Nightly;
            custom.Save(path);

            var loaded = AppSettings.Load(path).Clone();
            Assert.Equal(AppThemeMode.Dark, loaded.ThemeMode);
            Assert.True(loaded.AllowWritingOutsidePageBounds);
            Assert.Equal(PenButtonAction.Pan, loaded.PenButton1Action);
            Assert.Equal(PenButtonAction.Highlighter, loaded.PenButton2Action);
            Assert.Equal(0.75, loaded.StabilizationStrength, 3);
            Assert.False(loaded.EnableSmartInkGestures);
            Assert.Equal(4, loaded.FavoritePenSlots.Count);
            Assert.Equal("Snap Highlighter 14", loaded.FavoritePenSlots[3].Name);
            Assert.Equal(StrokeTool.Highlighter, loaded.FavoritePenSlots[3].Tool);
            Assert.Equal(0x664ADE80u, loaded.FavoritePenSlots[3].ColorArgb);
            Assert.Equal(14.0f, loaded.FavoritePenSlots[3].Width, 2);
            Assert.True(loaded.FavoritePenSlots[3].HighlighterSnap);
            Assert.Equal(PaperTemplate.IsometricGrid, loaded.DefaultPaperTemplate);
            Assert.Equal(PaperColor.Cream, loaded.DefaultPaperColor);
            Assert.Equal(PageSize.Letter, loaded.DefaultPageSize);
            Assert.Equal(CanvasMode.InfiniteCanvas, loaded.DefaultCanvasMode);
            Assert.False(loaded.DefaultZoomAutoAdvance);
            Assert.True(loaded.ShowTelemetryHudByDefault);
            Assert.Equal(UpdateChannel.Nightly, loaded.UpdateChannel);

            // Corrupt JSON gracefully falls back to defaults
            File.WriteAllText(path, "{ not-valid-json");
            var fallback = AppSettings.Load(path);
            Assert.Equal(PenButtonAction.Lasso, fallback.PenButton1Action);
            Assert.Equal(PenButtonAction.Eraser, fallback.PenButton2Action);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LibraryBackup_CopiesUncheckpointedDataWhileOpen_AndPrunesOldCopies()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"unotes-backup-{Guid.NewGuid():N}");
        string db = Path.Combine(dir, "library.db");
        string backups = Path.Combine(dir, "backups");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Null(LibraryBackup.Create(db, backups, "1.0.2"));

            var doc = DocumentModel.CreateDefault("Keep me", CanvasMode.FixedPages);
            string? latest = null;
            using (var store = new SqliteStore(db, synchronousFull: false))
            {
                store.UpsertDocument(doc);
                for (int i = 0; i < LibraryBackup.MaxBackups + 1; i++)
                {
                    latest = LibraryBackup.Create(db, backups, "1.1.0-beta.1");
                    Thread.Sleep(5);
                }
            }

            Assert.Equal(LibraryBackup.MaxBackups, Directory.GetFiles(backups).Length);
            using var restored = new SqliteStore(latest!, synchronousFull: false);
            Assert.Equal("Keep me", restored.LoadDocument(doc.Id)?.Title);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
