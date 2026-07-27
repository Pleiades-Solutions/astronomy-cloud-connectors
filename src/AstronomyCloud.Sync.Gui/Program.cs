using Avalonia;
using AstronomyCloud.SyncAgent;

namespace AstronomyCloud.Sync.Gui;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception exception)
        {
            LogStartupFailure(exception);
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void LogStartupFailure(Exception exception)
    {
        Console.Error.WriteLine(exception);
        try
        {
            Directory.CreateDirectory(AgentPaths.StateDirectory);
            File.WriteAllText(
                Path.Combine(AgentPaths.StateDirectory, "startup-error.log"),
                exception.ToString());
        }
        catch (Exception loggingException)
        {
            Console.Error.WriteLine(loggingException);
        }
    }
}
