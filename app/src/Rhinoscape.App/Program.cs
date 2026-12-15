using System.Diagnostics;
using Avalonia;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Smoke;

namespace Rhinoscape.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var sinceStart = Stopwatch.StartNew();
        AppOptions options;
        try
        {
            options = AppOptions.Parse(args);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(AppOptions.Usage);
            return 64;
        }
        if (options.Help)
        {
            Console.WriteLine(AppOptions.Usage);
            return 0;
        }
        // The plugin starts the app with fixed arguments, so saving can be requested from the environment.
        if (options.SaveScenePath is null &&
            Environment.GetEnvironmentVariable(Sync.SceneCapture.EnvironmentVariable) is { Length: > 0 } saveScene)
            options.SaveScenePath = saveScene;

        CoreLibrary.SetExplicitDirectory(options.CoreDir);
        CoreLibrary.InstallResolver();

        if (options.IsSmoke)
            return options.Pipe is not null ? PipeSmokeRunner.Run(options, sinceStart) : SmokeRunner.Run(options, sinceStart);

        App.Options = options;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
