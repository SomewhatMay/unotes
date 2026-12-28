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
    public const string RepositoryUrl = "https://github.com/SomewhatMay/unotes";

    private static readonly object _updaterInitLock = new();
    private static volatile bool _updaterInitialized;
    private static UpdateInfo? _cachedUpdate;

    // The updater library allows one download at a time and throws otherwise, so an install requested
    // during the startup download waits for it, or cancels it when it is for another version.
    private static readonly SemaphoreSlim _downloadGate = new(1, 1);
    private static readonly CancellationTokenSource _backgroundCancel = new();
    private static volatile string? _backgroundVersion;
    private static volatile Action<int>? _progress;

    public static UpdateInfo? CachedUpdate => _cachedUpdate;

    /// <summary>Channel this build was made for, read from the assembly so startup never loads the updater library.</summary>
    public static UpdateChannel BuildChannel { get; } = UpdateChannels.FromVersion(
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static void EnsureUpdaterInitialized()
    {
        if (_updaterInitialized) return;
        lock (_updaterInitLock)
        {
            if (_updaterInitialized) return;
            if (!VelopackLocator.IsCurrentSet)
            {
                VelopackApp.Build()
                    .SetArgs(Array.Empty<string>())
                    .SetAutoApplyOnStartup(false)
                    .Run();
            }
            _updaterInitialized = true;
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
        EnsureUpdaterInitialized();
        var source = new GithubSource(RepositoryUrl, accessToken: null, prerelease: channel != UpdateChannel.Stable);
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
        _progress = onProgress;
        if (_backgroundVersion != update.TargetFullRelease.Version.ToString()) _backgroundCancel.Cancel();
        await DownloadAsync(mgr, update, CancellationToken.None).ConfigureAwait(false);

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

    private static async Task DownloadAsync(UpdateManager mgr, UpdateInfo update, CancellationToken ct)
    {
        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Returns at once when this version is already on disk.
            await mgr.DownloadUpdatesAsync(update, p => _progress?.Invoke(p), ct).ConfigureAwait(false);
        }
        finally
        {
            _downloadGate.Release();
        }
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
                    _backgroundVersion = info.TargetFullRelease.Version.ToString();
                    await DownloadAsync(mgr, info, _backgroundCancel.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Offline or transient network error — ignore silently on startup.
            }
        });
    }
}
