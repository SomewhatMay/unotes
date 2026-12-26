using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace UNotes.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Must run before any WinRT/WinUI initialization so Velopack install/update hooks exit cleanly.
        VelopackApp.Build().Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
