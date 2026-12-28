using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace UNotes.App;

public static class Program
{
    public static Stopwatch AppLaunchStopwatch { get; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        AppLaunchStopwatch.Start();

        // Must run before any UI framework initialization so install/update hooks exit cleanly.
        // Skip loading the updater library on normal launches when no installer/updater hook argument is present.
        if (HasInstallHookArg(args))
        {
            RunInstallHooks();
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }

    private static bool HasInstallHookArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase) ||
                a.StartsWith("--squirrel-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunInstallHooks()
    {
        VelopackApp.Build().Run();
    }
}
