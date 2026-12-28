using System.Reflection;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using UNotes.Core.Updates;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace UNotes.App.Services;

public sealed record UpdateCheckResult(
    bool IsInstalledApp,
    bool UpdateAvailable,
    string? TargetVersion,
    string StatusMessage,
    UpdateInfo? UpdateInfo);

public static class AppUpdateService
{
    public const string GitHubRepoUrl = "https://github.com/SomewhatMay/unotes";

    private static readonly object _velopackInitLock = new();
    private static volatile bool _velopackInitialized;
    private static UpdateInfo? _cachedUpdate;

    public static UpdateInfo? CachedUpdate => _cachedUpdate;

    /// <summary>Channel this build was made for, read from the assembly so startup never loads Velopack.</summary>
    public static UpdateChannel BuildChannel { get; } = UpdateChannels.FromVersion(
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static void EnsureVelopackInitialized()
    {
        if (_velopackInitialized) return;
        lock (_velopackInitLock)
        {
            if (_velopackInitialized) return;
            if (!VelopackLocator.IsCurrentSet)
            {
                VelopackApp.Build()
                    .SetArgs(Array.Empty<string>())
                    .SetAutoApplyOnStartup(false)
                    .Run();
            }
            _velopackInitialized = true;
        }
    }

    public static string CurrentVersionDisplay
    {
        get
        {
            try
            {
                var mgr = CreateManager();
                if (mgr.IsInstalled && mgr.CurrentVersion != null)
                {
                    return mgr.CurrentVersion.ToString();
                }
            }
            catch
            {
                // Fall back to assembly / AppSettings version when running unpacked dev builds.
            }

            var asmVer = Assembly.GetExecutingAssembly().GetName().Version;
            if (asmVer != null && asmVer.Major > 0)
            {
                return $"{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}";
            }
            return AppSettings.AppVersion;
        }
    }

    private static UpdateManager CreateManager(UpdateChannel channel = UpdateChannel.Stable)
    {
        EnsureVelopackInitialized();
        var source = new GithubSource(GitHubRepoUrl, accessToken: null, prerelease: channel != UpdateChannel.Stable);
        return new UpdateManager(source, new UpdateOptions
        {
            ExplicitChannel = channel.FeedName(),
            // Lets each feed report its newest build even when older; UpdateChannels decides whether to offer it.
            AllowVersionDowngrade = true
        });
    }

    private static async Task<UpdateInfo?> FindUpdateAsync(UpdateChannel channel)
    {
        var checks = channel.Sources().Select(c => CreateManager(c).CheckForUpdatesAsync());
        var found = await Task.WhenAll(checks).ConfigureAwait(false);
        var installed = CreateManager().CurrentVersion!;
        return UpdateChannels.SelectTarget(
            channel,
            installed.ToString(),
            found.OfType<UpdateInfo>(),
            u => u.TargetFullRelease.Version.CompareTo(installed),
            (x, y) => x.TargetFullRelease.Version.CompareTo(y.TargetFullRelease.Version));
    }

    /// <summary>Button label for an update, worded as a switch when it leaves a newer pre-release behind.</summary>
    public static string DescribeAction(UpdateInfo update) =>
        $"{(update.IsDowngrade ? "Switch" : "Update")} to v{update.TargetFullRelease.Version}";

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateChannel channel)
    {
        try
        {
            var mgr = CreateManager();
            if (!mgr.IsInstalled)
            {
                return new UpdateCheckResult(
                    IsInstalledApp: false,
                    UpdateAvailable: false,
                    TargetVersion: null,
                    StatusMessage: "Running dev build — install via Setup.exe to enable auto-updates.",
                    UpdateInfo: null);
            }

            var info = await FindUpdateAsync(channel).ConfigureAwait(false);
            if (info == null)
            {
                _cachedUpdate = null;
                return new UpdateCheckResult(
                    IsInstalledApp: true,
                    UpdateAvailable: false,
                    TargetVersion: null,
                    StatusMessage: $"You're up to date on the {channel} channel.",
                    UpdateInfo: null);
            }

            _cachedUpdate = info;
            string targetVer = info.TargetFullRelease.Version.ToString();
            return new UpdateCheckResult(
                IsInstalledApp: true,
                UpdateAvailable: true,
                TargetVersion: targetVer,
                StatusMessage: info.IsDowngrade
                    ? $"v{targetVer} is the newest {channel} build. Switching goes back from v{mgr.CurrentVersion}."
                    : $"Update v{targetVer} available.",
                UpdateInfo: info);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                IsInstalledApp: true,
                UpdateAvailable: false,
                TargetVersion: null,
                StatusMessage: $"Update check failed: {ex.Message}",
                UpdateInfo: null);
        }
    }

    public static async Task DownloadAndRestartAsync(UpdateInfo update, Action<int>? onProgress = null)
    {
        var mgr = CreateManager();
        await mgr.DownloadUpdatesAsync(update, progress => onProgress?.Invoke(progress)).ConfigureAwait(false);

        string installed = mgr.CurrentVersion?.ToString() ?? CurrentVersionDisplay;
        bool prereleaseInvolved =
            UpdateChannels.FromVersion(installed) != UpdateChannel.Stable ||
            UpdateChannels.FromVersion(update.TargetFullRelease.Version.ToString()) != UpdateChannel.Stable;
        if (prereleaseInvolved)
        {
            LibraryBackup.Create(AppSettings.LibraryPath, AppSettings.BackupDirectory, installed);
        }
        string[]? restartArgs = AppSettings.DataDirectoryOverride is { } dataDir ? ["--data-dir", dataDir] : null;
        mgr.ApplyUpdatesAndRestart(update, restartArgs);
    }

    public static void CheckInBackgroundFireAndForget(UpdateChannel channel)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var mgr = CreateManager();
                if (!mgr.IsInstalled) return;

                var info = await FindUpdateAsync(channel).ConfigureAwait(false);
                if (info != null)
                {
                    _cachedUpdate = info;
                    // Silently pre-download package in the background so installing from Settings is instant.
                    await mgr.DownloadUpdatesAsync(info).ConfigureAwait(false);
                }
            }
            catch
            {
                // Offline or transient network error — ignore silently on startup.
            }
        });
    }
}
