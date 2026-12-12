using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AsyaWave.Core.Mihomo;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AsyaWave.Service;

internal sealed class ServicePipeHost : IDisposable
{
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint PipeTypeByte = 0x00000000;
    private const uint PipeReadModeByte = 0x00000000;
    private const uint PipeWait = 0x00000000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint PipeUnlimitedInstances = 255;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _pipeName;
    private readonly string? _coreBinaryPathOverride;
    private readonly SemaphoreSlim _coreLock = new(1, 1);
    private readonly WindowsProcessJob _processJob = new();
    private readonly HttpClient _apiHttp = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(2)
    };
    private readonly object _logLock = new();
    private readonly object _procLock = new();
    private readonly Queue<CoreServiceLogEntry> _logs = new();

    private long _logSeq;
    private Process? _coreProcess;
    private string _activeRuntimeDir = string.Empty;
    private int? _ownerPid;
    private string? _ownerUserSid;
    private int? _activeMixedPort;
    private string? _activeApiHost;
    private int? _activeApiPort;
    private string? _activeApiSecret;
    private CancellationTokenSource? _ownerWatchCts;

    public ServicePipeHost(string? pipeName = null, string? coreBinaryPathOverride = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? CoreServiceProtocol.PipeName : pipeName;
        _coreBinaryPathOverride = coreBinaryPathOverride;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = CreateAccessiblePipeServer();
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var connectedPipe = pipe;
                    pipe = null;
                    _ = Task.Run(() => HandleClientSafeAsync(connectedPipe, ct), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    break;
                }
                catch
                {
                    pipe?.Dispose();
                    if (!ct.IsCancellationRequested)
                        await Task.Delay(120, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleClientSafeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            using (pipe)
            using (var clientCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                clientCts.CancelAfter(10000);
                await HandleClientAsync(pipe, clientCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Isolated per-client failure must not crash the accept loop
        }
    }

    private NamedPipeServerStream CreateAccessiblePipeServer()
    {
        if (OperatingSystem.IsWindows())
        {
            // Allow SYSTEM (SY), Built-in Administrators (BA), and Authenticated Users (AU) to connect
            const string sddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;AU)";
            if (ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var sdPtr, out _))
            {
                var sa = new SECURITY_ATTRIBUTES
                {
                    nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    lpSecurityDescriptor = sdPtr,
                    bInheritHandle = false
                };
                IntPtr saPtr = Marshal.AllocHGlobal(sa.nLength);
                try
                {
                    Marshal.StructureToPtr(sa, saPtr, false);
                    var rawHandle = CreateNamedPipeW(
                        $@"\\.\pipe\{_pipeName}",
                        PipeAccessDuplex | FileFlagOverlapped,
                        PipeTypeByte | PipeReadModeByte | PipeWait | PipeRejectRemoteClients,
                        PipeUnlimitedInstances,
                        65536,
                        65536,
                        0,
                        saPtr);

                    if (rawHandle != IntPtr.Zero && rawHandle != new IntPtr(-1))
                    {
                        var safeHandle = new SafePipeHandle(rawHandle, ownsHandle: true);
                        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, safeHandle);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(saPtr);
                    LocalFree(sdPtr);
                }
            }
        }

        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(pipe, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, utf8, 1024, leaveOpen: true) { AutoFlush = true };

        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line)) return;

        CoreServiceRequest? req = null;
        try
        {
            req = JsonSerializer.Deserialize<CoreServiceRequest>(line, JsonOpts);
        }
        catch
        {
            // Invalid JSON falls through to error response
        }

        var resp = req is null
            ? new CoreServiceResponse { Ok = false, Message = "无效的服务请求" }
            : await DispatchAsync(req, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(resp, JsonOpts);
        await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
    }

    private async Task<CoreServiceResponse> DispatchAsync(CoreServiceRequest req, CancellationToken ct)
    {
        var action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        return action switch
        {
            "ping" => BuildStatusResponse(true, "PONG"),
            "start" => await StartCoreAsync(req, ct).ConfigureAwait(false),
            "stop" => await HandleStopAsync().ConfigureAwait(false),
            "logs" => HandleFetchLogs(req.SinceSeq),
            "uwp_exempt" => HandleApplyUwpExemptions(req.Sids),
            _ => new CoreServiceResponse { Ok = false, Message = $"未知指令: {req.Action}" }
        };
    }

    private bool TryGetCoreStatus(out bool running, out int? pid, out string runtimeDir)
    {
        lock (_procLock)
        {
            runtimeDir = _activeRuntimeDir;
            var proc = _coreProcess;
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        running = true;
                        pid = proc.Id;
                        return true;
                    }
                }
                catch
                {
                    // Process disposed concurrently
                }
            }

            running = false;
            pid = null;
            return false;
        }
    }

    private CoreServiceResponse BuildStatusResponse(bool ok, string message)
    {
        TryGetCoreStatus(out bool running, out int? pid, out string runtimeDir);
        return new CoreServiceResponse
        {
            Ok = ok,
            Message = message,
            Running = running,
            Pid = pid,
            Version = CoreServiceProtocol.ProtocolVersion,
            RuntimeDir = runtimeDir
        };
    }

    private async Task<CoreServiceResponse> StartCoreAsync(CoreServiceRequest req, CancellationToken ct)
    {
        if (!CoreServiceValidator.TryValidateStartRequest(req.RuntimeDir, req.ConfigFile, out var fullRuntimeDir, out var fullConfigPath, out var error))
            return new CoreServiceResponse { Ok = false, Message = error };

        var coreExe = !string.IsNullOrWhiteSpace(_coreBinaryPathOverride)
            ? _coreBinaryPathOverride
            : Path.Combine(AppContext.BaseDirectory, "mihomo.exe");

        if (!File.Exists(coreExe))
            return new CoreServiceResponse { Ok = false, Message = $"服务目录缺少内核文件: {coreExe}" };

        await _coreLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisableTunGracefullyAsync().ConfigureAwait(false);
            StopCoreInternal();
            ClearLogs();

            var psi = new ProcessStartInfo
            {
                FileName = coreExe,
                Arguments = $"-d \"{fullRuntimeDir}\" -f \"{fullConfigPath}\"",
                WorkingDirectory = fullRuntimeDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            string? startupError = null;
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                if (e.Data.Contains("level=fatal", StringComparison.OrdinalIgnoreCase) ||
                    e.Data.Contains("level=error", StringComparison.OrdinalIgnoreCase))
                    startupError ??= e.Data;
                AppendLog(e.Data);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                startupError ??= e.Data;
                AppendLog("[ERR] " + e.Data);
            };
            proc.Exited += (_, _) => AppendLog("[CORE] Mihomo 内核已停止。");

            proc.Start();
            _processJob.AssignProcess(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            lock (_procLock)
            {
                _coreProcess = proc;
                _activeRuntimeDir = fullRuntimeDir;
                _ownerPid = req.OwnerPid;
                _ownerUserSid = CoreServiceValidator.IsValidWindowsSid(req.OwnerUserSid) ? req.OwnerUserSid!.Trim() : null;
                _activeMixedPort = CoreServiceValidator.IsValidPort(req.MixedPort) ? req.MixedPort : null;
                _activeApiHost = CoreServiceValidator.IsLoopbackHost(req.ApiHost) ? req.ApiHost!.Trim() : null;
                _activeApiPort = CoreServiceValidator.IsValidPort(req.ApiPort) ? req.ApiPort : null;
                _activeApiSecret = req.ApiSecret;
            }

            await Task.Delay(380, ct).ConfigureAwait(false);
            if (proc.HasExited)
            {
                StopCoreInternal();
                return new CoreServiceResponse
                {
                    Ok = false,
                    Running = false,
                    Message = string.IsNullOrWhiteSpace(startupError) ? "内核启动即退出，请检查配置" : startupError
                };
            }

            StartOwnerWatch(_ownerPid);
            return BuildStatusResponse(true, $"服务已启动内核 (PID {proc.Id})");
        }
        finally
        {
            _coreLock.Release();
        }
    }

    private async Task<CoreServiceResponse> HandleStopAsync()
    {
        await StopCoreAsync().ConfigureAwait(false);
        return new CoreServiceResponse
        {
            Ok = true,
            Running = false,
            Pid = null,
            Version = CoreServiceProtocol.ProtocolVersion,
            Message = "已停止内核"
        };
    }

    private CoreServiceResponse HandleApplyUwpExemptions(List<string>? sids)
    {
        var (ok, msg) = UwpLoopbackHelper.ApplyExemptSids(sids ?? []);
        return BuildStatusResponse(ok, msg);
    }

    private CoreServiceResponse HandleFetchLogs(long sinceSeq)
    {
        List<CoreServiceLogEntry> entries;
        lock (_logLock)
            entries = _logs.Where(l => l.Seq > sinceSeq).ToList();

        var resp = BuildStatusResponse(true, "OK");
        resp.Lines = entries;
        return resp;
    }

    private void StartOwnerWatch(int? ownerPid)
    {
        try { _ownerWatchCts?.Cancel(); } catch { /* ignore */ }
        _ownerWatchCts?.Dispose();
        _ownerWatchCts = null;

        if (ownerPid is not > 0) return;

        var cts = new CancellationTokenSource();
        _ownerWatchCts = cts;
        var token = cts.Token;
        int pid = ownerPid.Value;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(3000, token).ConfigureAwait(false);
                    if (!TryGetCoreStatus(out _, out _, out _)) break;

                    bool alive = false;
                    try
                    {
                        using var owner = Process.GetProcessById(pid);
                        alive = !owner.HasExited;
                    }
                    catch
                    {
                        alive = false;
                    }

                    if (!alive)
                    {
                        AppendLog("[SERVICE] 主程序已退出，服务自动优雅关闭 TUN、停止 Mihomo 并清理残留代理...");
                        await StopCoreAsync(cleanupOrphanOwnerNetwork: true).ConfigureAwait(false);
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
        }, token);
    }

    public async Task StopCoreAsync(bool cleanupOrphanOwnerNetwork = false)
    {
        await _coreLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string? ownerSid;
            int? mixedPort;
            bool hadRunningCore;
            lock (_procLock)
            {
                ownerSid = _ownerUserSid;
                mixedPort = _activeMixedPort;
                hadRunningCore = _coreProcess is not null;
            }

            if (hadRunningCore)
                await DisableTunGracefullyAsync().ConfigureAwait(false);

            StopCoreInternal();

            if (cleanupOrphanOwnerNetwork)
            {
                if (TryClearOrphanUserSystemProxy(ownerSid, mixedPort))
                    AppendLog($"[SERVICE] 已自动清理主程序遗留的系统代理 (127.0.0.1:{mixedPort})。");
            }

            if (hadRunningCore || cleanupOrphanOwnerNetwork)
                FlushSystemDnsCache();
        }
        finally
        {
            _coreLock.Release();
        }
    }

    private async Task DisableTunGracefullyAsync()
    {
        string? apiHost;
        int? apiPort;
        string? apiSecret;
        lock (_procLock)
        {
            if (_coreProcess is null) return;
            try
            {
                if (_coreProcess.HasExited) return;
            }
            catch
            {
                return;
            }
            apiHost = _activeApiHost;
            apiPort = _activeApiPort;
            apiSecret = _activeApiSecret;
        }

        if (!CoreServiceValidator.IsLoopbackHost(apiHost) || !CoreServiceValidator.IsValidPort(apiPort))
            return;

        try
        {
            using var quickCts = new CancellationTokenSource(1200);
            var url = $"http://{apiHost}:{apiPort}/configs";
            using var req = new HttpRequestMessage(HttpMethod.Patch, url);
            if (!string.IsNullOrWhiteSpace(apiSecret))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiSecret);
            req.Content = new StringContent("{\"tun\":{\"enable\":false}}", Encoding.UTF8, "application/json");
            using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                await Task.Delay(220, quickCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Controller may already be down
        }
    }

    private static bool TryClearOrphanUserSystemProxy(string? userSid, int? mixedPort)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (!CoreServiceValidator.IsValidWindowsSid(userSid) || mixedPort is not int port || !CoreServiceValidator.IsValidPort(port))
            return false;

        try
        {
            using var key = Registry.Users.OpenSubKey(
                $@"{userSid!.Trim()}\Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                writable: true);
            if (key is null)
                return false;

            if (key.GetValue("ProxyEnable") is not int enabled || enabled != 1)
                return false;

            var server = key.GetValue("ProxyServer") as string;
            if (string.IsNullOrWhiteSpace(server))
                return false;

            var expected = $"127.0.0.1:{port}";
            if (!server.Equals(expected, StringComparison.OrdinalIgnoreCase) &&
                !server.Contains(expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void FlushSystemDnsCache()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            DnsFlushResolverCache();
        }
        catch
        {
            // Best-effort DNS cache flush
        }
    }

    private void StopCoreInternal()
    {
        try { _ownerWatchCts?.Cancel(); } catch { /* ignore */ }
        _ownerWatchCts?.Dispose();
        _ownerWatchCts = null;

        Process? proc;
        lock (_procLock)
        {
            _ownerPid = null;
            _ownerUserSid = null;
            _activeMixedPort = null;
            _activeApiHost = null;
            _activeApiPort = null;
            _activeApiSecret = null;
            _activeRuntimeDir = string.Empty;
            proc = _coreProcess;
            _coreProcess = null;
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2500);
                }
            }
            catch { /* ignore */ }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private void AppendLog(string line)
    {
        lock (_logLock)
        {
            _logSeq++;
            _logs.Enqueue(new CoreServiceLogEntry { Seq = _logSeq, Text = line });
            while (_logs.Count > 200)
                _logs.Dequeue();
        }
    }

    private void ClearLogs()
    {
        lock (_logLock)
            _logs.Clear();
    }

    public void Dispose()
    {
        StopCoreInternal();
        _apiHttp.Dispose();
        _processJob.Dispose();
        _coreLock.Dispose();
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCache();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }
}
