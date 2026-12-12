using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace AsyaWave.Desktop.Services;

public static partial class WindowsSystemProxy
{
    public const string DefaultProxyOverride =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;
    private static readonly object ProxyWriteLock = new();
    private static int _notifyQueued;

    [LibraryImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InternetSetOptionW(nint hInternet, int dwOption, nint lpBuffer, int dwBufferLength);

    [LibraryImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();

    public static bool FlushDnsCache()
    {
        try
        {
            return DnsFlushResolverCache();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Writes HKCU Internet Settings atomically and dispatches WinINet change broadcasts off the calling thread
    /// so fullscreen games or hung top-level windows can never trigger AppHangXProcB1 on the UI thread.
    /// </summary>
    public static bool SetSystemProxy(bool enable, int mixedPort, string? customBypass = null)
    {
        try
        {
            lock (ProxyWriteLock)
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
                if (key is null) return false;

                key.SetValue("ProxyEnable", enable ? 1 : 0, RegistryValueKind.DWord);
                if (enable)
                {
                    key.SetValue("ProxyServer", $"127.0.0.1:{mixedPort}", RegistryValueKind.String);
                    var bypass = string.IsNullOrWhiteSpace(customBypass)
                        ? DefaultProxyOverride
                        : customBypass.Trim();
                    key.SetValue("ProxyOverride", bypass, RegistryValueKind.String);
                }
            }

            ScheduleInternetSettingsBroadcast();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static Task<bool> SetSystemProxyAsync(bool enable, int mixedPort, string? customBypass = null) =>
        Task.Run(() => SetSystemProxy(enable, mixedPort, customBypass));

    private static void ScheduleInternetSettingsBroadcast()
    {
        if (Interlocked.Exchange(ref _notifyQueued, 1) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                // Coalesce burst updates and keep WinINet's synchronous WM_SETTINGCHANGE broadcast off the UI thread
                Thread.Sleep(25);
            }
            catch { /* ignore */ }
            finally
            {
                Interlocked.Exchange(ref _notifyQueued, 0);
            }

            try
            {
                InternetSetOptionW(0, InternetOptionSettingsChanged, 0, 0);
                InternetSetOptionW(0, InternetOptionRefresh, 0, 0);
            }
            catch
            {
                // Best-effort WinINet refresh
            }
        });
    }

    public static string? GetCurrentUserSid()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    public static bool EnsureSystemProxyActive(int mixedPort, string? customBypass = null)
    {
        if (IsSystemProxyPointingToLocalPort(mixedPort))
            return false;

        return SetSystemProxy(true, mixedPort, customBypass);
    }

    public static bool IsSystemProxyPointingToLocalPort(int port)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: false);
            if (key is null) return false;

            if (key.GetValue("ProxyEnable") is not int enabled || enabled != 1)
                return false;

            var server = key.GetValue("ProxyServer") as string;
            if (string.IsNullOrWhiteSpace(server))
                return false;

            var target = $"127.0.0.1:{port}";
            return server.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                   server.Contains(target, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool RelaunchElevated(string? arguments = null)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Success, string Message)> InstallCoreServiceAsync(string? mihomoBinaryPath, CancellationToken ct = default)
    {
        var serviceDir = Path.Combine(AppContext.BaseDirectory, "service");
        var serviceExe = Path.Combine(serviceDir, "AsyaWave.Service.exe");
        if (!File.Exists(serviceExe))
            return (false, "缺少服务组件 AsyaWave.Service.exe");

        if (string.IsNullOrWhiteSpace(mihomoBinaryPath) || !File.Exists(mihomoBinaryPath))
            return (false, "未找到 mihomo.exe 内核，无法安装服务");

        return await RunElevatedServiceCommandAsync(
            serviceExe,
            $"--install --source \"{serviceDir}\" --core \"{mihomoBinaryPath}\"",
            "TUN 服务已安装并启动",
            "服务安装失败，请查看系统权限或杀软拦截",
            ct);
    }

    public static async Task<(bool Success, string Message)> UninstallCoreServiceAsync(CancellationToken ct = default)
    {
        var bundledExe = Path.Combine(AppContext.BaseDirectory, "service", "AsyaWave.Service.exe");
        var installedExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AsyaWave",
            "Service",
            "AsyaWave.Service.exe");
        // Prefer bundled executable so %ProgramFiles%\AsyaWave\Service\ is not locked during removal
        var serviceExe = File.Exists(bundledExe) ? bundledExe : installedExe;

        if (!File.Exists(serviceExe))
            return (false, "未找到服务卸载程序");

        return await RunElevatedServiceCommandAsync(
            serviceExe,
            "--uninstall",
            "已卸载 TUN 后台服务",
            "服务卸载失败",
            ct);
    }

    public static async Task<(bool Success, string Message)> ApplyUwpExemptionsElevatedAsync(
        IReadOnlyList<string> sids,
        CancellationToken ct = default)
    {
        var bundledExe = Path.Combine(AppContext.BaseDirectory, "service", "AsyaWave.Service.exe");
        var installedExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AsyaWave",
            "Service",
            "AsyaWave.Service.exe");
        var serviceExe = File.Exists(bundledExe) ? bundledExe : installedExe;
        if (!File.Exists(serviceExe))
            return (false, "未找到服务执行程序 AsyaWave.Service.exe");

        var tempFile = Path.Combine(Path.GetTempPath(), $"asyawave_uwp_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllLinesAsync(tempFile, sids, ct).ConfigureAwait(false);
            return await RunElevatedServiceCommandAsync(
                serviceExe,
                $"--uwp-exempt \"{tempFile}\"",
                $"已应用 {sids.Count} 个 UWP 应用回环豁免",
                "应用 UWP 回环豁免失败",
                ct).ConfigureAwait(false);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { /* ignore */ }
        }
    }

    public static bool LaunchInstaller(string installerPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
                return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            return key?.GetValue("AsyaWave") is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return false;

            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                key.SetValue("AsyaWave", $"\"{exe}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue("AsyaWave", throwOnMissingValue: false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildPowerShellProxyCommand(int mixedPort) =>
        $"$env:HTTP_PROXY=\"http://127.0.0.1:{mixedPort}\"; $env:HTTPS_PROXY=\"http://127.0.0.1:{mixedPort}\"; $env:ALL_PROXY=\"socks5://127.0.0.1:{mixedPort}\"";

    public static bool OpenFolderInExplorer(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(bool Success, string Message)> RunElevatedServiceCommandAsync(
        string serviceExe,
        string arguments,
        string successMessage,
        string failureMessage,
        CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = serviceExe,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc is null)
                return (false, failureMessage);

            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0
                ? (true, successMessage)
                : (false, $"{failureMessage} (code {proc.ExitCode})");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权");
        }
        catch (Exception ex)
        {
            return (false, $"{failureMessage}: {ex.Message}");
        }
    }
}

/// <summary>
/// Watches Windows Modern Standby (S0ix) and Classic Sleep/Hibernate resume notifications via powrprof.dll.
/// Unlike WinForms SystemEvents.PowerModeChanged, PowerRegisterSuspendResumeNotification reliably receives
/// Modern Standby (Event ID 506/507) wakeups on Windows 10/11 without needing a hidden Win32 window.
/// </summary>
public sealed class WindowsPowerResumeWatcher : IDisposable
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DeviceNotifyCallbackRoutine(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public nint Callback;
        public nint Context;
    }

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out nint registrationHandle);

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerUnregisterSuspendResumeNotification(nint registrationHandle);

    private readonly Action _onResume;
    private readonly DeviceNotifyCallbackRoutine _callbackDelegate;
    private nint _handle;
    private int _disposed;

    public WindowsPowerResumeWatcher(Action onResume)
    {
        _onResume = onResume;
        _callbackDelegate = HandlePowerNotification;

        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var parameters = new DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_callbackDelegate),
                Context = nint.Zero
            };
            if (PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref parameters, out var handle) == 0)
                _handle = handle;
        }
        catch
        {
            _handle = nint.Zero;
        }
    }

    private uint HandlePowerNotification(nint context, uint type, nint setting)
    {
        if (Volatile.Read(ref _disposed) == 0 &&
            (type == PbtApmResumeAutomatic || type == PbtApmResumeSuspend))
        {
            try { _onResume(); } catch { /* isolate native callback */ }
        }
        return 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var h = Interlocked.Exchange(ref _handle, nint.Zero);
        if (h != nint.Zero)
        {
            try { PowerUnregisterSuspendResumeNotification(h); } catch { /* ignore */ }
        }
    }
}
