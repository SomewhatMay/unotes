using UNotes.Core.Settings;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class SidebarSettingsTests
{
    [Fact]
    public void AppSettings_SidebarDefaults_AreRememberLastAndClosed()
    {
        var defaults = new AppSettings();
        Assert.Equal(SidebarOpenBehavior.RememberLast, defaults.SidebarOpenBehavior);
        Assert.False(defaults.LastSidebarOpen);
    }

    [Fact]
    public void AppSettings_SidebarProperties_CloneAndJsonRoundTrip()
    {
        var settings = new AppSettings
        {
            SidebarOpenBehavior = SidebarOpenBehavior.AlwaysOpen,
            LastSidebarOpen = true
        };

        var cloned = settings.Clone();
        Assert.Equal(SidebarOpenBehavior.AlwaysOpen, cloned.SidebarOpenBehavior);
        Assert.True(cloned.LastSidebarOpen);

        string tempFile = Path.Combine(Path.GetTempPath(), $"unotes-sidebar-settings-{Guid.NewGuid():N}.json");
        try
        {
            settings.Save(tempFile);
            string json = File.ReadAllText(tempFile);
            Assert.Contains("\"AlwaysOpen\"", json, StringComparison.Ordinal);

            var reloaded = AppSettings.Load(tempFile);
            Assert.Equal(SidebarOpenBehavior.AlwaysOpen, reloaded.SidebarOpenBehavior);
            Assert.True(reloaded.LastSidebarOpen);

            settings.SidebarOpenBehavior = SidebarOpenBehavior.AlwaysClosed;
            settings.LastSidebarOpen = false;
            settings.Save(tempFile);

            var reloaded2 = AppSettings.Load(tempFile);
            Assert.Equal(SidebarOpenBehavior.AlwaysClosed, reloaded2.SidebarOpenBehavior);
            Assert.False(reloaded2.LastSidebarOpen);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
