using System.Diagnostics;
using AsyaWave.Core.Mihomo;
using AsyaWave.Service;

internal static class Program
{
    private static readonly string InstallDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "AsyaWave",
        "Service");

    public static async Task<int> Main(string[] args)
    {
        if (HasFlag(args, "--install"))
            return await InstallServiceAsync(GetArg(args, "--source"), GetArg(args, "--core"));

        if (HasFlag(args, "--uninstall"))
            return await UninstallServiceAsync();

        if (HasFlag(args, "--uwp-exempt"))
            return ApplyUwpExemptionsFromFile(GetArg(args, "--uwp-exempt"));

        if (HasFlag(args, "--console"))
        {
            using var host = new ServicePipeHost();
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            await host.RunAsync(cts.Token);
            return 0;
        }

        using var scmHost = new ServicePipeHost();
        bool started = WindowsScmHost.Run(CoreServiceProtocol.ServiceName, scmHost.RunAsync);
        return started ? 0 : 1;
    }

    private static async Task<int> InstallServiceAsync(string? sourceDirArg, string? corePathArg)
    {
        try
        {
            var sourceDir = string.IsNullOrWhiteSpace(sourceDirArg) ? AppContext.BaseDirectory : Path.GetFullPath(sourceDirArg);
            if (string.IsNullOrWhiteSpace(corePathArg) || !File.Exists(corePathArg))
            {
                Console.Error.WriteLine("Missing --core mihomo.exe path.");
                return 2;
            }

            await StopAndWaitServiceAsync();
            Directory.CreateDirectory(InstallDir);

            var exeSrc = Path.Combine(sourceDir, "AsyaWave.Service.exe");
            if (!File.Exists(exeSrc))
            {
                Console.Error.WriteLine($"Missing service file: {exeSrc}");
                return 3;
            }
            await CopyWithRetryAsync(exeSrc, Path.Combine(InstallDir, "AsyaWave.Service.exe"));

            string[] optionalFiles =
            [
                "AsyaWave.Service.dll",
                "AsyaWave.Service.runtimeconfig.json",
                "AsyaWave.Service.deps.json"
            ];

            bool hasFrameworkDependentDll = File.Exists(Path.Combine(sourceDir, "AsyaWave.Service.dll"));
            foreach (var file in optionalFiles)
            {
                var src = Path.Combine(sourceDir, file);
                var dst = Path.Combine(InstallDir, file);
                if (File.Exists(src))
                {
                    await CopyWithRetryAsync(src, dst);
                }
                else if (!hasFrameworkDependentDll && File.Exists(dst))
                {
                    try { File.Delete(dst); } catch { /* ignore stale companion cleanup failure */ }
                }
            }

            await CopyWithRetryAsync(Path.GetFullPath(corePathArg), Path.Combine(InstallDir, "mihomo.exe"));

            var installedExe = Path.Combine(InstallDir, "AsyaWave.Service.exe");
            var binPathQuoted = $"\"\\\"{installedExe}\\\"\"";

            // Check if service already exists
            var (queryExit, _) = await RunScAsync($"query \"{CoreServiceProtocol.ServiceName}\"");
            if (queryExit == 0)
            {
                await RunScAsync($"config \"{CoreServiceProtocol.ServiceName}\" binPath= {binPathQuoted} start= auto DisplayName= \"{CoreServiceProtocol.ServiceDisplayName}\"");
            }
            else
            {
                var (createExit, createOut) = await RunScAsync(
                    $"create \"{CoreServiceProtocol.ServiceName}\" binPath= {binPathQuoted} start= auto DisplayName= \"{CoreServiceProtocol.ServiceDisplayName}\"");
                if (createExit != 0)
                {
                    Console.Error.WriteLine(createOut);
                    return 4;
                }
            }

            await RunScAsync($"description \"{CoreServiceProtocol.ServiceName}\" \"{CoreServiceProtocol.ServiceDescription}\"");
            await RunScAsync($"failure \"{CoreServiceProtocol.ServiceName}\" reset= 86400 actions= restart/3000/restart/5000/\"\"/0");

            var (startExit, startOut) = await RunScAsync($"start \"{CoreServiceProtocol.ServiceName}\"");
            if (startExit != 0 && !startOut.Contains("1056")) // 1056 = already running
            {
                Console.Error.WriteLine(startOut);
                return 5;
            }

            // Wait for named pipe readiness (up to 6s)
            var client = new PipeProbe();
            for (int i = 0; i < 30; i++)
            {
                if (await client.IsReadyAsync())
                    return 0;
                await Task.Delay(200);
            }

            Console.Error.WriteLine("Service started but named pipe did not become ready in time.");
            return 6;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<int> UninstallServiceAsync()
    {
        try
        {
            await StopAndWaitServiceAsync();
            await RunScAsync($"delete \"{CoreServiceProtocol.ServiceName}\"");
            await Task.Delay(300);

            try
            {
                if (Directory.Exists(InstallDir))
                    Directory.Delete(InstallDir, recursive: true);
            }
            catch
            {
                // Ignore if currently running binary cannot delete itself immediately
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int ApplyUwpExemptionsFromFile(string? sidFilePath)
    {
        try
        {
            IEnumerable<string> sids = !string.IsNullOrWhiteSpace(sidFilePath) && File.Exists(sidFilePath)
                ? File.ReadAllLines(sidFilePath)
                : [];
            var (ok, msg) = UwpLoopbackHelper.ApplyExemptSids(sids);
            if (!ok)
                Console.Error.WriteLine(msg);
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task CopyWithRetryAsync(string src, string dst)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                File.Copy(src, dst, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && (ex is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(250);
            }
        }
        File.Copy(src, dst, overwrite: true);
    }

    private static async Task StopAndWaitServiceAsync()
    {
        await RunScAsync($"stop \"{CoreServiceProtocol.ServiceName}\"");
        for (int i = 0; i < 25; i++)
        {
            var (code, output) = await RunScAsync($"query \"{CoreServiceProtocol.ServiceName}\"");
            if (code != 0 || output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(200);
        }
    }

    private static async Task<(int ExitCode, string Output)> RunScAsync(string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc is null) return (-1, string.Empty);
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, stdout + "\n" + stderr);
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private sealed class PipeProbe
    {
        public async Task<bool> IsReadyAsync()
        {
            try
            {
                using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", CoreServiceProtocol.PipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                using var cts = new CancellationTokenSource(500);
                await pipe.ConnectAsync(cts.Token);
                using var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, new System.Text.UTF8Encoding(false), false, 1024, leaveOpen: true);
                await writer.WriteLineAsync("""{"action":"ping"}""");
                var line = await reader.ReadLineAsync(cts.Token);
                return !string.IsNullOrWhiteSpace(line) && line.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
