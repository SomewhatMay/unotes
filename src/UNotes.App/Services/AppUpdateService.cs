using System.Reflection;
using UNotes.Core.Settings;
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

    public static UpdateManager CreateManager()
    {
        EnsureVelopackInitialized();
        var source = new GithubSource(GitHubRepoUrl, accessToken: null, prerelease: false);
        return new UpdateManager(source);
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync()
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

            var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info == null)
            {
                _cachedUpdate = null;
                return new UpdateCheckResult(
                    IsInstalledApp: true,
                    UpdateAvailable: false,
                    TargetVersion: null,
                    StatusMessage: "You're up to date.",
                    UpdateInfo: null);
            }

            _cachedUpdate = info;
            string targetVer = info.TargetFullRelease.Version.ToString();
            return new UpdateCheckResult(
                IsInstalledApp: true,
                UpdateAvailable: true,
                TargetVersion: targetVer,
                StatusMessage: $"Update v{targetVer} available.",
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
        mgr.ApplyUpdatesAndRestart(update);
    }

    public static void CheckInBackgroundFireAndForget()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var mgr = CreateManager();
                if (!mgr.IsInstalled) return;

                var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
                if (info != null)
                {
                    _cachedUpdate = info;
                    // Silently pre-download delta in the background so it applies on next exit/restart.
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
