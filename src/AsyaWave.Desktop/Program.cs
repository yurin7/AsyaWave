using AsyaWave.Desktop.Services;
using Avalonia;

namespace AsyaWave.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        string? dataDirArg = ResolveDataDirOverride(args);
        if (args.Any(a => string.Equals(a, "--quit", StringComparison.OrdinalIgnoreCase)))
        {
            SingleInstanceGuard.SignalQuitExisting(dataDirArg);
            return;
        }

        bool waitForOldInstance = args.Any(a => string.Equals(a, "--elevated-relaunch", StringComparison.OrdinalIgnoreCase));
        if (!SingleInstanceGuard.AcquireOrSignalExisting(waitForOldInstance, dataDirArg))
            return;

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            SingleInstanceGuard.Release();
        }
    }

    internal static string? ResolveDataDirOverride(string[]? args)
    {
        var arg = args?.FirstOrDefault(a => a.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase));
        if (arg is not null)
        {
            var value = arg["--data-dir=".Length..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(value))
                return Path.GetFullPath(value);
        }

        var env = Environment.GetEnvironmentVariable("ASYAWAVE_DATA_DIR");
        return string.IsNullOrWhiteSpace(env) ? null : Path.GetFullPath(env.Trim());
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
