using Avalonia;
using SearchPC.App.Platform;
using SearchPC.App.Services;
using SearchPC.Core;

namespace SearchPC.App;

internal static class Program
{
    public static string[] Args { get; private set; } = Array.Empty<string>();
    public static SingleInstance? Instance { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        Args = args;

        // atalho "SearchPC (administrador)": pede elevação (UAC) e encerra esta cópia
        if (args.Contains("--admin") && SystemIntegration.CanElevate)
        {
            SystemIntegration.StartElevated();
            return 0;
        }

        var instance = new SingleInstance();
        if (!instance.TryAcquire(waitForPrevious: args.Contains("--restarted")))
        {
            // já existe uma cópia aberta: ela abre a janela (ou a pesquisa rápida) e esta encerra
            SingleInstance.SendToRunning(args);
            instance.Dispose();
            return 0;
        }
        Instance = instance;

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception ex)
        {
            Log.Error("Falha fatal", ex);
            throw;
        }
        finally
        {
            instance.Dispose();
        }
    }

    // usado também pelo designer do Avalonia
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions { CompositionMode = new[] { Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface } })
            .With(new X11PlatformOptions { WmClass = "SearchPC" })
            .With(new MacOSPlatformOptions { ShowInDock = false })
            .LogToTrace();
}
