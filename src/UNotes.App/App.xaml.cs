using Microsoft.UI.Xaml;
using UNotes.App.Services;
using UNotes.Core.Settings;

namespace UNotes.App;

public sealed record AppLaunchOptions(
    bool Stress10k,
    string? OpenPdfPath,
    bool Benchmark,
    bool SimulateDeviceLost,
    string? DiagnosticsOutPath,
    bool ExitAfterDiagnostics,
    bool SwiftnessBench = false,
    bool InkPerfBench = false,
    AppThemeMode? ThemeOverride = null,
    string? DataDirectory = null)
{
    public static AppLaunchOptions Parse(string[] args)
    {
        bool stress10k = false;
        string? openPdf = null;
        bool benchmark = false;
        bool simDeviceLost = false;
        string? diagOut = null;
        bool exitAfter = false;
        bool swiftnessBench = false;
        bool inkPerfBench = false;
        AppThemeMode? themeOverride = null;
        string? dataDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--stress-10k", StringComparison.OrdinalIgnoreCase)) stress10k = true;
            else if (a.Equals("--benchmark", StringComparison.OrdinalIgnoreCase)) benchmark = true;
            else if (a.Equals("--simulate-device-lost", StringComparison.OrdinalIgnoreCase)) simDeviceLost = true;
            else if (a.Equals("--exit-after-diagnostics", StringComparison.OrdinalIgnoreCase)) exitAfter = true;
            else if (a.Equals("--swiftness-bench", StringComparison.OrdinalIgnoreCase)) swiftnessBench = true;
            else if (a.Equals("--ink-perf-bench", StringComparison.OrdinalIgnoreCase)) inkPerfBench = true;
            else if (a.Equals("--open-pdf", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) openPdf = args[++i];
            else if (a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) dataDir = args[++i];
            else if (a.Equals("--theme", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string t = args[++i];
                if (t.Equals("light", StringComparison.OrdinalIgnoreCase)) themeOverride = AppThemeMode.Light;
                else if (t.Equals("dark", StringComparison.OrdinalIgnoreCase)) themeOverride = AppThemeMode.Dark;
                else if (t.Equals("system", StringComparison.OrdinalIgnoreCase)) themeOverride = AppThemeMode.System;
            }
            else if ((a.Equals("--diagnostics-out", StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("--headless-report", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                diagOut = args[++i];
            }
        }

        return new AppLaunchOptions(stress10k, openPdf, benchmark, simDeviceLost, diagOut, exitAfter, swiftnessBench, inkPerfBench, themeOverride, dataDir);
    }
}

public partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var options = AppLaunchOptions.Parse(Environment.GetCommandLineArgs());
        if (!string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            AppSettings.DataDirectoryOverride = Path.GetFullPath(options.DataDirectory);
            Directory.CreateDirectory(AppSettings.DataDirectoryOverride);
        }
        _window = new MainWindow(options);
        MainWindowInstance = _window;
        if (HiddenWindow.Requested) HiddenWindow.Show(_window);
        else _window.Activate();

        if (!options.ExitAfterDiagnostics && !options.Benchmark && !options.SwiftnessBench && !options.InkPerfBench)
        {
            AppUpdateService.CheckInBackgroundFireAndForget(_window.SelectedUpdateChannel);
        }
    }
}
