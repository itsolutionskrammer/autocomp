using Avalonia;
using Avalonia.Controls;
using Velopack;

namespace AutoComp.Mac;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        VelopackApp.Build().Run(); // muss zuerst laufen (Install-/Update-Hooks)
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }
}
