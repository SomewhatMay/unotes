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
    public void Settings_RoundTripAndCloneChannel()
    {
        string path = Path.Combine(Path.GetTempPath(), $"unotes-settings-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Null(new AppSettings().UpdateChannel);
            new AppSettings { UpdateChannel = UpdateChannel.Nightly }.Save(path);
            Assert.Equal(UpdateChannel.Nightly, AppSettings.Load(path).Clone().UpdateChannel);
        }
        finally
        {
            File.Delete(path);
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
            using (var store = new SqliteStore(db, synchronousFull: true))
            {
                store.UpsertDocument(doc);
                for (int i = 0; i < LibraryBackup.MaxBackups + 2; i++)
                {
                    latest = LibraryBackup.Create(db, backups, "1.1.0-beta.1");
                    Thread.Sleep(5);
                }
            }

            Assert.Equal(LibraryBackup.MaxBackups, Directory.GetFiles(backups).Length);
            using var restored = new SqliteStore(latest!, synchronousFull: true);
            Assert.Equal("Keep me", restored.LoadDocument(doc.Id)?.Title);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
