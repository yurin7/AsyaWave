using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AsyaWave.Core.Compiler;
using AsyaWave.Core.Models;
using AsyaWave.Core.Parsers;

namespace AsyaWave.Core.Mihomo;

public readonly record struct TrafficSample(long UpBytesPerSec, long DownBytesPerSec, int ActiveConnections);

public sealed class MihomoService : IDisposable
{
    private readonly string _runtimeDir;
    private readonly bool _allowCoreService;
    private readonly string? _ownerUserSid;
    private readonly HttpClient _http;
    private readonly HttpClient _downloadHttp;
    private readonly HttpClient _apiHttp;
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly WindowsProcessJob _processJob = new();
    private readonly CoreServiceClient _serviceClient = new();
    private Process? _coreProcess;
    private bool _usingCoreService;
    private int? _serviceCorePid;
    private long _lastServiceLogSeq;
    private long _runSessionId;
    private AppSettings? _activeSettings;
    private CancellationTokenSource? _telemetryCts;

    private static readonly string[] GithubMirrors =
    [
        "", // Direct first
        "https://ghfast.top/",
        "https://gh-proxy.com/"
    ];

    public event Action<TrafficSample>? TrafficReceived;
    public event Action<ConnectionsSnapshot>? ConnectionsReceived;
    public event Action<string>? LogReceived;
    public event Action<bool>? RunningStateChanged;
    public event Action<int, int>? PortsAutoAdjusted;
    public event Action<bool, string, string?>? TunRuntimeStateChanged;

    public bool IsRunning
    {
        get
        {
            if (_usingCoreService) return _serviceCorePid.HasValue;
            var proc = _coreProcess;
            if (proc is null) return false;
            try { return !proc.HasExited; }
            catch { return false; }
        }
    }

    public int? ProcessId
    {
        get
        {
            if (_usingCoreService) return _serviceCorePid;
            var proc = _coreProcess;
            if (proc is null) return null;
            try { return !proc.HasExited ? proc.Id : null; }
            catch { return null; }
        }
    }
    public bool IsUsingCoreService => _usingCoreService;
    public bool ActualTunActive { get; private set; }
    public string ActualTunStack { get; private set; } = string.Empty;
    public string? LastTunWarning { get; private set; }
    public string RuntimeDirectory => _runtimeDir;
    public string RuntimeConfigPath => Path.Combine(_runtimeDir, "runtime.yaml");
    public string RulesetDirectory => Path.Combine(_runtimeDir, "ruleset");
    public string DefaultCoreBinaryPath => Path.Combine(_runtimeDir, "core", "mihomo.exe");
    public string StableCoreBinaryPath => Path.Combine(_runtimeDir, "core", "mihomo-stable.exe");
    public string AlphaCoreBinaryPath => Path.Combine(_runtimeDir, "core", "mihomo-alpha.exe");
    public string UpdatesDirectory => Path.Combine(_runtimeDir, "updates");

    public MihomoService(string runtimeDir, bool allowCoreService = true, string? ownerUserSid = null)
    {
        _runtimeDir = runtimeDir;
        _allowCoreService = allowCoreService;
        _ownerUserSid = ownerUserSid;
        Directory.CreateDirectory(_runtimeDir);
        Directory.CreateDirectory(RulesetDirectory);
        Directory.CreateDirectory(Path.Combine(_runtimeDir, "core"));

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AsyaWave/1.0 (Mihomo)");

        _downloadHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd("AsyaWave/1.0 (Mihomo)");

        // Local controller REST calls MUST bypass system proxy so closing or reconfiguring proxy never hangs
        _apiHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public Task<bool> IsCoreServiceAvailableAsync(CancellationToken ct = default) =>
        _allowCoreService ? _serviceClient.IsAvailableAsync(ct) : Task.FromResult(false);

    public Task<CoreServiceResponse?> PingCoreServiceAsync(CancellationToken ct = default) =>
        _allowCoreService ? _serviceClient.PingAsync(ct) : Task.FromResult<CoreServiceResponse?>(null);

    public async Task StopOrphanServiceCoreAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (!_allowCoreService) return;
        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisableTunGracefullyAsync(settings, ct).ConfigureAwait(false);
            await _serviceClient.StopCoreAsync(ct).ConfigureAwait(false);
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    public Task<CoreServiceResponse?> ApplyUwpExemptionsViaServiceAsync(IReadOnlyList<string> sids, CancellationToken ct = default) =>
        _allowCoreService ? _serviceClient.ApplyUwpExemptionsAsync(sids, ct) : Task.FromResult<CoreServiceResponse?>(null);

    public Task<(bool Success, AppReleaseInfo? Latest, bool HasUpdate, string Message)> CheckForAppUpdateAsync(
        string currentVersion,
        string channel,
        CancellationToken ct = default) =>
        AppUpdateService.CheckForUpdateAsync(_http, currentVersion, channel, ct);

    public Task<(bool Success, string InstallerPathOrError)> DownloadAppInstallerAsync(
        AppReleaseInfo release,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        AppUpdateService.DownloadInstallerAsync(_downloadHttp, release, UpdatesDirectory, progress, ct);

    public string? ResolveMihomoBinaryPath(AppSettings settings)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "core", "mihomo.exe");
        var sideBySide = Path.Combine(AppContext.BaseDirectory, "mihomo.exe");
        var channel = (settings.CoreChannel ?? string.Empty).Trim().ToLowerInvariant();

        if (channel == "bundled")
        {
            if (File.Exists(bundled)) return bundled;
            if (File.Exists(sideBySide)) return sideBySide;
        }
        else if (channel == "stable")
        {
            if (File.Exists(StableCoreBinaryPath)) return StableCoreBinaryPath;
            if (File.Exists(DefaultCoreBinaryPath)) return DefaultCoreBinaryPath;
        }
        else if (channel == "alpha")
        {
            if (File.Exists(AlphaCoreBinaryPath)) return AlphaCoreBinaryPath;
        }

        if (!string.IsNullOrWhiteSpace(settings.MihomoBinaryPath) && File.Exists(settings.MihomoBinaryPath))
            return settings.MihomoBinaryPath;

        if (File.Exists(bundled)) return bundled;
        if (File.Exists(sideBySide)) return sideBySide;
        if (File.Exists(StableCoreBinaryPath)) return StableCoreBinaryPath;
        if (File.Exists(DefaultCoreBinaryPath)) return DefaultCoreBinaryPath;
        return null;
    }

    public async Task<string> ProbeMihomoVersionAsync(AppSettings settings, CancellationToken ct = default)
    {
        var bin = ResolveMihomoBinaryPath(settings);
        if (bin is null) return "MISSING";
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = bin,
                Arguments = "-v",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            });
            if (p is null) return "READY";
            try
            {
                var line = await p.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) ?? "";
                await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var ver = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(s => s.StartsWith('v'));
                return string.IsNullOrEmpty(ver) ? "BUNDLED" : ver.TrimStart('v');
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return "BUNDLED";
            }
        }
        catch
        {
            return "BUNDLED";
        }
    }

    public void HydrateCachedRuleSetPaths(WorkspaceSnapshot snapshot)
    {
        foreach (var rs in snapshot.RuleSets)
        {
            if (!string.IsNullOrWhiteSpace(rs.LocalCachePath) &&
                File.Exists(rs.LocalCachePath) &&
                new FileInfo(rs.LocalCachePath).Length > 0)
            {
                continue;
            }

            var ext = rs.Format switch
            {
                RuleSetFormat.Mrs => "mrs",
                RuleSetFormat.Text => "list",
                _ => "yaml"
            };
            var safeName = string.Concat(rs.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
            var cleanLower = safeName.ToLowerInvariant().Trim('-');
            string[] candidates =
            [
                Path.Combine(RulesetDirectory, $"{safeName}.{ext}"),
                Path.Combine(RulesetDirectory, $"{cleanLower}.{ext}")
            ];

            foreach (var path in candidates)
            {
                if (File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    rs.LocalCachePath = path;
                    break;
                }
            }
        }
    }

    public async Task<(bool Success, string Message)> ApplyAndStartOrReloadAsync(
        WorkspaceSnapshot snapshot,
        bool forceRestart = false,
        bool suspendTun = false,
        CancellationToken ct = default)
    {
        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            HydrateCachedRuleSetPaths(snapshot);
            var compiled = MihomoConfigCompiler.Compile(snapshot, suspendTun);
            if (compiled.HasErrors)
            {
                var errMsg = string.Join("；", compiled.Diagnostics.Where(d => d.Severity == "Error").Select(d => d.Message));
                return (false, errMsg);
            }

            await File.WriteAllTextAsync(RuntimeConfigPath, compiled.Yaml, new UTF8Encoding(false), ct).ConfigureAwait(false);

            var effectiveSettings = SnapshotRuntimeSettings(snapshot.Settings, suspendTun);
            bool mustRestart = forceRestart || RequiresProcessRestart(effectiveSettings, _activeSettings);
            if (IsRunning && !mustRestart)
            {
                var reloaded = await HotReloadConfigAsync(snapshot.Settings, RuntimeConfigPath, ct).ConfigureAwait(false);
                if (reloaded)
                {
                    await ReplaySelectionsAsync(snapshot, compiled, ct).ConfigureAwait(false);
                    _activeSettings = effectiveSettings;
                    var reloadCompeting = string.IsNullOrEmpty(effectiveSettings.TunStack)
                        ? []
                        : NetworkDiagnostics.DetectCompetingTunAdapters("AsyaWave");
                    await VerifyRuntimeTunStateAsync(effectiveSettings, [], reloadCompeting, ct).ConfigureAwait(false);
                    LogReceived?.Invoke("[SIGNAL] 配置已热重载至 Mihomo 内核。");
                    return (true, BuildStatusMessage(effectiveSettings, false, snapshot.Settings.MixedPort, _usingCoreService));
                }
            }

            bool wasUsingCoreService = _usingCoreService;
            var servicePing = _allowCoreService
                ? await _serviceClient.PingAsync(ct).ConfigureAwait(false)
                : null;
            bool useService = servicePing is { Ok: true };
            var binary = ResolveMihomoBinaryPath(snapshot.Settings);
            if (!useService && binary is null)
            {
                LogReceived?.Invoke($"[CORE] 未找到 mihomo.exe，已保存配置至 {RuntimeConfigPath}。");
                return (false, "未找到 mihomo.exe，请在系统页一键拉取或放置内核");
            }

            await StopInternalAsync(ct).ConfigureAwait(false);

            // If a previous orphan service core from an external/crashed session is still running,
            // stop it BEFORE port preflight so MixedPort doesn't creep 7890 -> 7891 -> 7892!
            if (!wasUsingCoreService && servicePing is { Ok: true, Running: true })
            {
                LogReceived?.Invoke("[CORE] 检测到残留服务内核正在运行，正在释放端口与虚拟网卡...");
                await DisableTunGracefullyAsync(snapshot.Settings, ct).ConfigureAwait(false);
                using var cleanStopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cleanStopCts.CancelAfter(3000);
                await _serviceClient.StopCoreAsync(cleanStopCts.Token).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            // Port preflight checks (retry briefly after Stop() so OS socket teardown settles)
            int originalMixedPort = snapshot.Settings.MixedPort;
            bool mixedPortChanged = false;
            bool apiPortChanged = false;

            bool mixedPortReady = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (IsPortAvailable(snapshot.Settings.MixedPort, snapshot.Settings.AllowLan))
                {
                    mixedPortReady = true;
                    break;
                }
                await Task.Delay(120, ct).ConfigureAwait(false);
            }

            if (!mixedPortReady)
            {
                int newMixed = FindAvailablePort(snapshot.Settings.MixedPort, snapshot.Settings.AllowLan);
                if (newMixed != snapshot.Settings.MixedPort)
                {
                    LogReceived?.Invoke($"[CORE] 混合端口 {snapshot.Settings.MixedPort} 已被占用，自动切换至 {newMixed}");
                    snapshot.Settings.MixedPort = newMixed;
                    mixedPortChanged = true;
                }
                else
                {
                    LogReceived?.Invoke($"[ERR] 端口 {snapshot.Settings.MixedPort} 已被其他进程占用。");
                    return (false, $"本地混合端口 {snapshot.Settings.MixedPort} 已被占用，未找到可用替代端口");
                }
            }

            if (!IsPortAvailable(snapshot.Settings.ApiPort) ||
                snapshot.Settings.ApiPort == snapshot.Settings.MixedPort)
            {
                int oldApi = snapshot.Settings.ApiPort;
                int newApi = FindAvailablePort(oldApi, checkAnyAddress: false, excludePort: snapshot.Settings.MixedPort);
                if (newApi != oldApi)
                {
                    snapshot.Settings.ApiPort = newApi;
                    apiPortChanged = true;
                    LogReceived?.Invoke($"[CORE] 控制端口 {oldApi} 冲突，自动切换至 127.0.0.1:{newApi}");
                }
            }

            if (mixedPortChanged || apiPortChanged)
            {
                compiled = MihomoConfigCompiler.Compile(snapshot, suspendTun);
                await File.WriteAllTextAsync(RuntimeConfigPath, compiled.Yaml, new UTF8Encoding(false), ct).ConfigureAwait(false);
                PortsAutoAdjusted?.Invoke(snapshot.Settings.MixedPort, snapshot.Settings.ApiPort);
            }

            effectiveSettings = SnapshotRuntimeSettings(snapshot.Settings, suspendTun);

            List<string> competingAdapters = [];
            if (!string.IsNullOrEmpty(effectiveSettings.TunStack))
            {
                competingAdapters = NetworkDiagnostics.DetectCompetingTunAdapters("AsyaWave");
                if (competingAdapters.Count > 0)
                {
                    LogReceived?.Invoke($"[WARN] 检测到其他 VPN/TUN 网卡正在运行 ({string.Join(", ", competingAdapters)})，同时开启多个 TUN 可能导致无网或路由冲突！");
                }
            }

            var startupLogs = new List<string>();
            long sessionId = Interlocked.Increment(ref _runSessionId);

            if (useService)
            {
                var resp = await _serviceClient.StartCoreAsync(
                    _runtimeDir,
                    Environment.ProcessId,
                    ct,
                    ownerUserSid: _ownerUserSid,
                    mixedPort: snapshot.Settings.MixedPort,
                    apiHost: snapshot.Settings.ApiHost,
                    apiPort: snapshot.Settings.ApiPort,
                    apiSecret: snapshot.Settings.ApiSecret).ConfigureAwait(false);
                if (resp is not { Ok: true })
                {
                    var err = resp?.Message ?? "服务无响应";
                    LogReceived?.Invoke($"[ERR] 服务启动内核失败：{err}");
                    return (false, $"内核启动异常：{err}");
                }

                _usingCoreService = true;
                _serviceCorePid = resp.Pid;
                _lastServiceLogSeq = 0;
                _activeSettings = effectiveSettings;

                bool ready = await WaitForControllerAndReplayAsync(snapshot, compiled, sessionId, ct).ConfigureAwait(false);
                var logResp = await _serviceClient.FetchLogsAsync(0, ct).ConfigureAwait(false);
                if (logResp?.Lines is { Count: > 0 })
                {
                    foreach (var entry in logResp.Lines)
                    {
                        _lastServiceLogSeq = Math.Max(_lastServiceLogSeq, entry.Seq);
                        startupLogs.Add(entry.Text);
                        LogReceived?.Invoke(entry.Text);
                    }
                }

                if (logResp is { Running: false })
                {
                    await StopInternalAsync(ct).ConfigureAwait(false);
                    var reason = startupLogs.LastOrDefault(l =>
                        l.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
                        l.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? "服务内核已退出，请查看内核日志";
                    return (false, $"内核启动异常：{reason}");
                }

                await VerifyRuntimeTunStateAsync(effectiveSettings, startupLogs, competingAdapters, ct).ConfigureAwait(false);

                RunningStateChanged?.Invoke(true);
                StartTelemetryLoop(effectiveSettings, sessionId);

                LogReceived?.Invoke($"[TX LOCK] 服务模式启动成功 (PID {resp.Pid} · Port {snapshot.Settings.MixedPort})");
                return (true, BuildStatusMessage(effectiveSettings, mixedPortChanged, originalMixedPort, viaService: true));
            }

            var psi = new ProcessStartInfo
            {
                FileName = binary!,
                Arguments = $"-d \"{_runtimeDir}\" -f \"{RuntimeConfigPath}\"",
                WorkingDirectory = _runtimeDir,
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
                lock (startupLogs)
                {
                    if (startupLogs.Count < 80) startupLogs.Add(e.Data);
                }
                if (e.Data.Contains("level=fatal", StringComparison.OrdinalIgnoreCase) ||
                    e.Data.Contains("level=error", StringComparison.OrdinalIgnoreCase))
                    startupError ??= e.Data;
                LogReceived?.Invoke(e.Data);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (startupLogs)
                {
                    if (startupLogs.Count < 80) startupLogs.Add("[ERR] " + e.Data);
                }
                startupError ??= e.Data;
                LogReceived?.Invoke("[ERR] " + e.Data);
            };
            proc.Exited += (_, _) =>
            {
                if (Volatile.Read(ref _runSessionId) != sessionId)
                    return;
                LogReceived?.Invoke("[CORE] Mihomo 内核已停止。");
                ResetTunRuntimeState();
                RunningStateChanged?.Invoke(false);
            };

            proc.Start();
            _processJob.AssignProcess(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _coreProcess = proc;
            _activeSettings = effectiveSettings;

            await Task.Delay(320, ct).ConfigureAwait(false);
            if (proc.HasExited)
            {
                await StopInternalAsync(ct).ConfigureAwait(false);
                var reason = string.IsNullOrWhiteSpace(startupError) ? "请查看系统页内核日志" : startupError;
                return (false, $"内核启动异常：{reason}");
            }

            await WaitForControllerAndReplayAsync(snapshot, compiled, sessionId, ct).ConfigureAwait(false);
            if (proc.HasExited)
            {
                await StopInternalAsync(ct).ConfigureAwait(false);
                var reason = string.IsNullOrWhiteSpace(startupError) ? "请查看系统页内核日志" : startupError;
                return (false, $"内核启动异常：{reason}");
            }

            List<string> snapshotStartupLogs;
            lock (startupLogs)
                snapshotStartupLogs = startupLogs.ToList();

            await VerifyRuntimeTunStateAsync(effectiveSettings, snapshotStartupLogs, competingAdapters, ct).ConfigureAwait(false);

            RunningStateChanged?.Invoke(true);
            StartTelemetryLoop(effectiveSettings, sessionId);

            LogReceived?.Invoke($"[TX LOCK] Mihomo 启动成功 (PID {proc.Id} · Port {snapshot.Settings.MixedPort})");
            return (true, BuildStatusMessage(effectiveSettings, mixedPortChanged, originalMixedPort, viaService: false));
        }
        finally
        {
            _applyLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _applyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    public void Stop()
    {
        try
        {
            // Never Wait() synchronously on the UI SynchronizationContext
            Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(3800);
                await StopAsync(cts.Token).ConfigureAwait(false);
            }).Wait(4000);
        }
        catch
        {
            // Best effort synchronous teardown during Dispose
        }
    }

    private async Task StopInternalAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _runSessionId);

        try { _telemetryCts?.Cancel(); } catch { /* ignore */ }
        _telemetryCts?.Dispose();
        _telemetryCts = null;

        var activeSettings = _activeSettings;
        _activeSettings = null;
        if (activeSettings is not null && (!string.IsNullOrEmpty(activeSettings.TunStack) || ActualTunActive))
        {
            await DisableTunGracefullyAsync(activeSettings, ct).ConfigureAwait(false);
        }

        if (_usingCoreService)
        {
            try
            {
                using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stopCts.CancelAfter(3000);
                await _serviceClient.StopCoreAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch { /* ignore */ }
            finally
            {
                _usingCoreService = false;
                _serviceCorePid = null;
                ResetTunRuntimeState();
                RunningStateChanged?.Invoke(false);
            }
        }

        if (_coreProcess is not null)
        {
            var proc = _coreProcess;
            _coreProcess = null;
            await Task.Run(() =>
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
            }).ConfigureAwait(false);

            ResetTunRuntimeState();
            RunningStateChanged?.Invoke(false);
        }
        else if (ActualTunActive || !string.IsNullOrEmpty(LastTunWarning))
        {
            ResetTunRuntimeState();
        }
    }

    public async Task<bool> CloseAllConnectionsAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/connections";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> CloseConnectionAsync(AppSettings settings, string connectionId, CancellationToken ct = default)
    {
        if (!IsRunning || string.IsNullOrWhiteSpace(connectionId)) return false;
        try
        {
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/connections/{Uri.EscapeDataString(connectionId)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> FlushCachesAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        bool anyOk = false;
        foreach (var endpoint in new[] { "/cache/fakeip/flush", "/cache/dns/flush" })
        {
            try
            {
                using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quickCts.CancelAfter(2500);
                var url = $"http://{settings.ApiHost}:{settings.ApiPort}{endpoint}";
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                ApplyAuthHeader(req, settings);
                using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) anyOk = true;
            }
            catch
            {
                // Older Mihomo builds may not support /cache/dns/flush; ignore non-fatal errors
            }
        }
        return anyOk;
    }

    public async Task<bool> FlushDnsCacheOnlyAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quickCts.CancelAfter(2500);
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/cache/dns/flush";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> CloseNonDirectConnectionsAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (!IsRunning) return 0;
        List<string> proxyConnIds = [];

        try
        {
            using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quickCts.CancelAfter(2500);
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/connections";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return 0;

            var json = await resp.Content.ReadAsStringAsync(quickCts.Token).ConfigureAwait(false);
            var snapshot = ConnectionFilterEngine.ParseSnapshotJson(json);
            foreach (var conn in snapshot.Connections)
            {
                bool isDirect = conn.Chains.Count == 0 ||
                                conn.Chains.Any(ch =>
                                    ch.Equals("DIRECT", StringComparison.OrdinalIgnoreCase) ||
                                    ch.Equals("REJECT", StringComparison.OrdinalIgnoreCase) ||
                                    ch.Equals("REJECT-DROP", StringComparison.OrdinalIgnoreCase));
                if (!isDirect)
                    proxyConnIds.Add(conn.Id);
            }
        }
        catch
        {
            return 0;
        }

        int closed = 0;
        foreach (var id in proxyConnIds)
        {
            if (await CloseConnectionAsync(settings, id, ct).ConfigureAwait(false))
                closed++;
        }
        return closed;
    }

    public async Task<int> CloseConnectionsByProxyNamesAsync(
        AppSettings settings,
        IReadOnlyCollection<string> proxyNames,
        CancellationToken ct = default)
    {
        if (!IsRunning || proxyNames.Count == 0) return 0;
        var nameSet = new HashSet<string>(proxyNames, StringComparer.OrdinalIgnoreCase);
        List<string> matchingIds = [];

        try
        {
            using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quickCts.CancelAfter(2500);
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/connections";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return 0;

            var json = await resp.Content.ReadAsStringAsync(quickCts.Token).ConfigureAwait(false);
            var snapshot = ConnectionFilterEngine.ParseSnapshotJson(json);
            foreach (var conn in snapshot.Connections)
            {
                if (conn.Chains.Any(ch => nameSet.Contains(ch)))
                    matchingIds.Add(conn.Id);
            }
        }
        catch
        {
            return 0;
        }

        int closed = 0;
        foreach (var id in matchingIds)
        {
            if (await CloseConnectionAsync(settings, id, ct).ConfigureAwait(false))
                closed++;
        }
        return closed;
    }

    public async Task<bool> PatchModeAsync(AppSettings settings, string mode, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/configs";
            using var req = new HttpRequestMessage(HttpMethod.Patch, url);
            ApplyAuthHeader(req, settings);
            req.Content = new StringContent(JsonSerializer.Serialize(new { mode = mode.ToLowerInvariant() }), Encoding.UTF8, "application/json");
            using var resp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> HotReloadConfigAsync(AppSettings settings, string configPath, CancellationToken ct = default)
    {
        try
        {
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/configs?force=true";
            using var req = new HttpRequestMessage(HttpMethod.Put, url);
            ApplyAuthHeader(req, settings);
            req.Content = new StringContent(JsonSerializer.Serialize(new { path = configPath }), Encoding.UTF8, "application/json");
            using var resp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> SelectGroupProxyAsync(AppSettings settings, string groupName, string memberName, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/proxies/{Uri.EscapeDataString(groupName)}";
            using var req = new HttpRequestMessage(HttpMethod.Put, url);
            ApplyAuthHeader(req, settings);
            req.Content = new StringContent(JsonSerializer.Serialize(new { name = memberName }), Encoding.UTF8, "application/json");
            using var resp = await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public static async Task<(int LatencyMs, bool IsApprox)> ProbeViaMihomoApiAsync(
        HttpClient apiHttp,
        AppSettings settings,
        string mihomoProxyName,
        CancellationToken ct = default,
        int timeoutMs = 4000)
    {
        try
        {
            var clampedTimeout = Math.Clamp(timeoutMs, 1000, 15000);
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/proxies/{Uri.EscapeDataString(mihomoProxyName)}/delay?timeout={clampedTimeout}&url=https://www.gstatic.com/generate_204";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthHeader(req, settings);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(clampedTimeout + 2000);
            using var resp = await apiHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (-1, false);

            var json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("delay", out var d) && d.TryGetInt32(out var ms) && ms > 0)
                return (ms, false);

            return (-1, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (-1, false);
        }
    }

    public async Task<(int LatencyMs, bool IsApprox)> ProbeProxyDelayAsync(
        AppSettings settings,
        string mihomoProxyName,
        int timeoutMs = 6000,
        CancellationToken ct = default)
    {
        if (!IsRunning || string.IsNullOrWhiteSpace(mihomoProxyName))
            return (-1, false);
        return await ProbeViaMihomoApiAsync(_apiHttp, settings, mihomoProxyName, ct, timeoutMs).ConfigureAwait(false);
    }

    public async Task<(int LatencyMs, bool IsApprox)> TestNodeLatencyAsync(AppSettings settings, ProxyNode node, string? mihomoProxyName = null, CancellationToken ct = default)
    {
        // When Mihomo is running, never silently fall back to raw TCP connect on proxy failure/timeout.
        if (IsRunning && !string.IsNullOrWhiteSpace(mihomoProxyName))
            return await ProbeViaMihomoApiAsync(_apiHttp, settings, mihomoProxyName, ct).ConfigureAwait(false);

        if (node.IsSample && node.Server.EndsWith(".example.net", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(Random.Shared.Next(35, 110), ct).ConfigureAwait(false);
            return (Math.Max(16, (node.LatencyMs ?? 55) + Random.Shared.Next(-5, 6)), true);
        }

        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(3000);
            var sw = Stopwatch.StartNew();
            await tcp.ConnectAsync(node.Server, node.Port, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            return ((int)Math.Max(1, sw.ElapsedMilliseconds), true);
        }
        catch
        {
            return (-1, true);
        }
    }

    public async Task<ImportParseResult> FetchSubscriptionAsync(string url, string subscriptionId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return UniversalImportParser.ParseText(text, subscriptionId);
    }

    public async Task<(bool Success, int EntryCount, string Message)> UpdateRuleSetOnlineAsync(RuleSetSource rs, AppSettings settings, CancellationToken ct = default)
    {
        byte[]? bytes = null;
        string? lastErr = null;

        var candidates = rs.Url.Contains("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            ? GithubMirrors.Select(m => string.IsNullOrEmpty(m) ? rs.Url : m + rs.Url)
            : [rs.Url];

        foreach (var candidateUrl in candidates)
        {
            try
            {
                using var resp = await _http.GetAsync(candidateUrl, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                lastErr = ex.Message;
            }
        }

        if (bytes is null || bytes.Length == 0)
        {
            rs.LastError = lastErr ?? "网络拉取失败";
            return (false, rs.EntryCount, $"更新失败: {rs.LastError}");
        }

        try
        {
            var ext = rs.Format switch
            {
                RuleSetFormat.Mrs => "mrs",
                RuleSetFormat.Text => "list",
                _ => "yaml"
            };
            var safeName = string.Concat(rs.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
            var dest = Path.Combine(RulesetDirectory, $"{safeName}.{ext}");
            await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);

            rs.LocalCachePath = dest;
            rs.LastUpdatedAt = DateTimeOffset.UtcNow;
            rs.LastError = null;

            int count = rs.EntryCount;
            if (rs.Format != RuleSetFormat.Mrs)
            {
                var content = Encoding.UTF8.GetString(bytes);
                var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(l => !l.StartsWith('#') && !l.StartsWith("payload:", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.TrimStart('-', ' ', '\'', '"').TrimEnd('\'', '"'))
                    .Where(l => l.Length > 0)
                    .ToList();
                count = lines.Count;
                rs.SamplePatterns = lines.Take(200).Select(l => l.TrimStart('+', '.')).ToList();
            }
            else if (count == 0)
            {
                count = Math.Max(1, bytes.Length / 18);
            }
            rs.EntryCount = count;

            if (IsRunning)
            {
                try
                {
                    var putUrl = $"http://{settings.ApiHost}:{settings.ApiPort}/providers/rules/{Uri.EscapeDataString(safeName.ToLowerInvariant())}";
                    using var req = new HttpRequestMessage(HttpMethod.Put, putUrl);
                    ApplyAuthHeader(req, settings);
                    await _apiHttp.SendAsync(req, ct).ConfigureAwait(false);
                }
                catch { /* non-fatal */ }
            }

            LogReceived?.Invoke($"[RULESET] 在线规则集「{rs.DisplayName}」已缓存 ({bytes.Length / 1024.0:0.1} KB)");
            return (true, count, $"已更新 ({bytes.Length / 1024.0:0.1} KB)");
        }
        catch (Exception ex)
        {
            rs.LastError = ex.Message;
            return (false, rs.EntryCount, $"写入缓存失败: {ex.Message}");
        }
    }

    public Task<(bool Success, string PathOrError)> DownloadOfficialMihomoAsync(IProgress<string>? progress = null, CancellationToken ct = default) =>
        DownloadMihomoCoreAsync("stable", progress, ct);

    public async Task<(bool Success, string PathOrError)> DownloadMihomoCoreAsync(
        string channel,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        bool isAlpha = string.Equals(channel?.Trim(), "alpha", StringComparison.OrdinalIgnoreCase);
        var releaseEndpoint = isAlpha
            ? "https://api.github.com/repos/MetaCubeX/mihomo/releases/tags/Prerelease-Alpha"
            : "https://api.github.com/repos/MetaCubeX/mihomo/releases/latest";
        var targetPath = isAlpha ? AlphaCoreBinaryPath : StableCoreBinaryPath;
        var label = isAlpha ? "Alpha 预览版" : "Stable 正式版";

        try
        {
            progress?.Report($"正在查询 MetaCubeX/mihomo {label} Windows x64...");
            using var req = new HttpRequestMessage(HttpMethod.Get, releaseEndpoint);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string? downloadUrl = null;
            string? assetName = null;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Contains("mihomo-windows-amd64", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("compatible", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("go120", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    assetName = name;
                    break;
                }
            }
            if (downloadUrl is null) return (false, $"未找到 {label} windows-amd64.zip");

            var zipPath = Path.Combine(_runtimeDir, "core", "mihomo-download.zip");
            Exception? lastDownloadEx = null;
            bool downloaded = false;

            foreach (var mirror in GithubMirrors)
            {
                var url = string.IsNullOrEmpty(mirror) ? downloadUrl : mirror + downloadUrl;
                try
                {
                    progress?.Report(string.IsNullOrEmpty(mirror)
                        ? $"正在下载 {assetName}..."
                        : $"直连超时，尝试镜像下载 {assetName}...");
                    using var zipResp = await _http.GetAsync(url, ct).ConfigureAwait(false);
                    zipResp.EnsureSuccessStatusCode();
                    await using (var fs = File.Create(zipPath))
                        await zipResp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastDownloadEx = ex;
                }
            }

            if (!downloaded)
                return (false, $"下载失败: {lastDownloadEx?.Message ?? "网络异常"}");

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var exeEntry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                if (exeEntry is null) return (false, "压缩包中未发现 .exe");
                exeEntry.ExtractToFile(targetPath, overwrite: true);
            }
            try { File.Delete(zipPath); } catch { /* ignore */ }
            return (true, targetPath);
        }
        catch (Exception ex)
        {
            return (false, $"下载失败: {ex.Message}");
        }
    }

    private async Task<bool> WaitForControllerAndReplayAsync(
        WorkspaceSnapshot snapshot,
        CompiledMihomoOutput compiled,
        long sessionId,
        CancellationToken ct)
    {
        for (int i = 0; i < 20; i++)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _runSessionId) != sessionId)
                return false;
            if (_coreProcess is { HasExited: true })
                return false;

            if (await CheckControllerReadyAsync(snapshot.Settings, ct).ConfigureAwait(false))
            {
                await ReplaySelectionsAsync(snapshot, compiled, ct).ConfigureAwait(false);
                return true;
            }
            await Task.Delay(160, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task DisableTunGracefullyAsync(AppSettings settings, CancellationToken ct)
    {
        try
        {
            using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quickCts.CancelAfter(1200);
            var url = $"http://{settings.ApiHost}:{settings.ApiPort}/configs";
            using var req = new HttpRequestMessage(HttpMethod.Patch, url);
            ApplyAuthHeader(req, settings);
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

    private async Task<(bool? Enabled, string? Stack)> QueryControllerTunStateAsync(
        AppSettings settings,
        CancellationToken ct)
    {
        try
        {
            using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quickCts.CancelAfter(1500);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{settings.ApiHost}:{settings.ApiPort}/configs");
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, null);

            var json = await resp.Content.ReadAsStringAsync(quickCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("tun", out var tunObj) && tunObj.ValueKind == JsonValueKind.Object)
            {
                bool? enabled = tunObj.TryGetProperty("enable", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? en.GetBoolean()
                    : null;
                string? stack = tunObj.TryGetProperty("stack", out var st) && st.ValueKind == JsonValueKind.String
                    ? st.GetString()
                    : null;
                return (enabled, stack);
            }
        }
        catch
        {
            // Ignore transient controller query errors
        }

        return (null, null);
    }

    public Task VerifyRuntimeTunStateForTestAsync(
        AppSettings settings,
        List<string> startupLogs,
        List<string> competingAdapters,
        Func<string, bool>? adapterUpCheck = null,
        int maxAttempts = 12,
        int retryDelayMs = 250,
        CancellationToken ct = default,
        Func<string, bool>? routeTakeoverCheck = null) =>
        VerifyRuntimeTunStateAsync(settings, startupLogs, competingAdapters, ct, adapterUpCheck, maxAttempts, retryDelayMs, routeTakeoverCheck);

    private async Task VerifyRuntimeTunStateAsync(
        AppSettings settings,
        List<string> startupLogs,
        List<string> competingAdapters,
        CancellationToken ct = default,
        Func<string, bool>? adapterUpCheck = null,
        int maxAttempts = 12,
        int retryDelayMs = 250,
        Func<string, bool>? routeTakeoverCheck = null)
    {
        var configuredStack = (settings.TunStack ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(configuredStack))
        {
            ResetTunRuntimeState();
            return;
        }

        var checkAdapter = adapterUpCheck ?? (name => NetworkDiagnostics.IsTunAdapterUp(name));
        var checkRoute = routeTakeoverCheck ?? (adapterUpCheck is null
            ? (Func<string, bool>)(name => NetworkDiagnostics.HasTunTakeoverRoute(name))
            : (_ => true));
        int attempts = Math.Max(1, maxAttempts);
        bool? apiTunEnabled = null;
        string? apiTunStack = null;
        bool adapterUp = false;
        bool routeActive = false;
        string tunErr = string.Empty;

        for (int attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            (apiTunEnabled, apiTunStack) = await QueryControllerTunStateAsync(settings, ct).ConfigureAwait(false);
            adapterUp = checkAdapter("AsyaWave");
            routeActive = adapterUp && checkRoute("AsyaWave");

            if (adapterUp && routeActive && apiTunEnabled != false)
                break;

            if (_usingCoreService)
            {
                var extraLogs = await _serviceClient.FetchLogsAsync(0, ct).ConfigureAwait(false);
                if (extraLogs?.Lines is { Count: > 0 })
                {
                    foreach (var entry in extraLogs.Lines)
                        startupLogs.Add(entry.Text);
                }
            }

            if (NetworkDiagnostics.DetectTunErrorInLogs(startupLogs, out tunErr))
                break;

            if (attempt + 1 < attempts && retryDelayMs > 0)
                await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
        }

        bool active = adapterUp && routeActive && apiTunEnabled != false;

        string? warning = null;
        if (!active)
        {
            if (!string.IsNullOrEmpty(tunErr))
                warning = $"TUN 启动失败：{tunErr}";
            else if (competingAdapters.Count > 0)
                warning = $"检测到其他虚拟网卡 ({string.Join(", ", competingAdapters)}) 正在运行，AsyaWave TUN 未激活";
            else if (apiTunEnabled == false)
                warning = "内核未启用 TUN 模块，当前仅端口代理生效";
            else if (adapterUp && !routeActive)
                warning = "AsyaWave 虚拟网卡已创建但未接管系统路由，部分软件可能绕过代理（建议关闭其他 VPN 或切换 MIXED/GVISOR 重试）";
            else
                warning = "未检测到 AsyaWave 虚拟网卡，TUN 可能未成功接管";

            LogReceived?.Invoke($"[WARN] {warning}");
        }
        else if (competingAdapters.Count > 0)
        {
            warning = $"检测到其他虚拟网卡 ({string.Join(", ", competingAdapters)}) 同时运行，可能抢占路由导致无网";
        }

        ActualTunActive = active;
        ActualTunStack = active ? (string.IsNullOrWhiteSpace(apiTunStack) ? configuredStack : apiTunStack) : string.Empty;
        LastTunWarning = warning;
        TunRuntimeStateChanged?.Invoke(ActualTunActive, ActualTunStack, LastTunWarning);
    }

    private string BuildStatusMessage(AppSettings settings, bool mixedPortChanged, int originalMixedPort, bool viaService)
    {
        var modeSuffix = viaService ? " (服务模式)" : string.Empty;
        string baseMsg = mixedPortChanged
            ? $"端口 {originalMixedPort} 被占用，已自动切换至 {settings.MixedPort}{modeSuffix}"
            : $"信号已锁定 · Port {settings.MixedPort}{modeSuffix}";

        if (!string.IsNullOrEmpty(settings.TunStack) && !ActualTunActive)
            return $"{baseMsg} · ⚠ TUN 未生效（详见系统日志）";

        if (!string.IsNullOrEmpty(LastTunWarning))
            return $"{baseMsg} · ⚠ {LastTunWarning}";

        return baseMsg;
    }

    private static AppSettings SnapshotRuntimeSettings(AppSettings source, bool suspendTun = false) => new()
    {
        ApiHost = source.ApiHost,
        ApiPort = source.ApiPort,
        ApiSecret = source.ApiSecret,
        MixedPort = source.MixedPort,
        AllowLan = source.AllowLan,
        Ipv6 = source.Ipv6,
        TunStack = suspendTun ? string.Empty : source.TunStack,
        TunStrictRoute = source.TunStrictRoute,
        CoreChannel = source.CoreChannel,
        MihomoBinaryPath = source.MihomoBinaryPath,
        TunExcludeInterfaces = [.. source.TunExcludeInterfaces]
    };

    private static bool RequiresProcessRestart(AppSettings next, AppSettings? prev)
    {
        if (prev is null) return false;
        return !string.Equals(next.TunStack ?? "", prev.TunStack ?? "", StringComparison.OrdinalIgnoreCase) ||
               next.TunStrictRoute != prev.TunStrictRoute ||
               next.Ipv6 != prev.Ipv6 ||
               next.MixedPort != prev.MixedPort ||
               next.ApiPort != prev.ApiPort ||
               next.AllowLan != prev.AllowLan ||
               !string.Equals(next.CoreChannel ?? "", prev.CoreChannel ?? "", StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(next.MihomoBinaryPath ?? "", prev.MihomoBinaryPath ?? "", StringComparison.OrdinalIgnoreCase) ||
               !next.TunExcludeInterfaces.SequenceEqual(prev.TunExcludeInterfaces, StringComparer.OrdinalIgnoreCase);
    }

    private void ResetTunRuntimeState()
    {
        if (!ActualTunActive && string.IsNullOrEmpty(ActualTunStack) && LastTunWarning is null)
            return;
        ActualTunActive = false;
        ActualTunStack = string.Empty;
        LastTunWarning = null;
        TunRuntimeStateChanged?.Invoke(false, string.Empty, null);
    }

    private async Task ReplaySelectionsAsync(WorkspaceSnapshot snapshot, CompiledMihomoOutput compiled, CancellationToken ct = default)
    {
        foreach (var g in snapshot.Groups.Where(x => x.Type == ProxyGroupType.Select && !string.IsNullOrWhiteSpace(x.SelectedMemberId)))
        {
            if (compiled.EntityIdToMihomoName.TryGetValue(g.Id, out var gName) &&
                compiled.EntityIdToMihomoName.TryGetValue(g.SelectedMemberId!, out var mName))
            {
                await SelectGroupProxyAsync(snapshot.Settings, gName, mName, ct).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.Settings.GlobalExitId) &&
            compiled.EntityIdToMihomoName.TryGetValue(snapshot.Settings.GlobalExitId, out var globalExitName))
        {
            await SelectGroupProxyAsync(snapshot.Settings, "GLOBAL", globalExitName, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> CheckControllerReadyAsync(AppSettings settings, CancellationToken ct = default)
    {
        try
        {
            using var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quickCts.CancelAfter(1000);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{settings.ApiHost}:{settings.ApiPort}/version");
            ApplyAuthHeader(req, settings);
            using var resp = await _apiHttp.SendAsync(req, quickCts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public static bool IsPortAvailable(int port, bool checkAnyAddress = false)
    {
        if (port is < 1024 or > 65535) return false;
        try
        {
            var addr = checkAnyAddress ? IPAddress.Any : IPAddress.Loopback;
            using var tcp = new TcpListener(addr, port);
            tcp.Start();
            tcp.Stop();

            using var udp = new UdpClient(new IPEndPoint(addr, port));
            udp.Close();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static int FindAvailablePort(
        int preferredPort,
        bool checkAnyAddress = false,
        int? excludePort = null,
        int scanRange = 100)
    {
        int start = Math.Clamp(preferredPort, 1024, 65535);
        int end = Math.Min(65535, start + Math.Max(1, scanRange));

        for (int p = start; p <= end; p++)
        {
            if (excludePort.HasValue && p == excludePort.Value) continue;
            if (IsPortAvailable(p, checkAnyAddress)) return p;
        }

        // Ephemeral OS-assigned fallback via UDP first (avoids Windows Hyper-V/WinNAT UDP-only exclusion ranges)
        for (int attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                var addr = checkAnyAddress ? IPAddress.Any : IPAddress.Loopback;
                int candidate;
                using (var udpProbe = new UdpClient(new IPEndPoint(addr, 0)))
                {
                    candidate = ((IPEndPoint)udpProbe.Client.LocalEndPoint!).Port;
                    udpProbe.Close();
                }

                if (candidate >= 1024 &&
                    (!excludePort.HasValue || candidate != excludePort.Value) &&
                    IsPortAvailable(candidate, checkAnyAddress))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore and retry
            }
        }

        // Deterministic safe fallback outside Windows dynamic ephemeral/WinNAT exclusion range (49152-65535)
        foreach (int basePort in new[] { 17890, 27890, 37890 })
        {
            for (int p = basePort; p <= basePort + 50; p++)
            {
                if (p == start || (excludePort.HasValue && p == excludePort.Value)) continue;
                if (IsPortAvailable(p, checkAnyAddress)) return p;
            }
        }

        return start;
    }

    private void StartTelemetryLoop(AppSettings settings, long sessionId)
    {
        try { _telemetryCts?.Cancel(); } catch { /* ignore */ }
        _telemetryCts?.Dispose();
        _telemetryCts = new CancellationTokenSource();
        var ct = _telemetryCts.Token;

        _ = Task.Run(async () =>
        {
            await Task.Delay(450, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested && IsRunning && Volatile.Read(ref _runSessionId) == sessionId)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    ws.Options.Proxy = null;
                    if (!string.IsNullOrWhiteSpace(settings.ApiSecret))
                        ws.Options.SetRequestHeader("Authorization", $"Bearer {settings.ApiSecret}");

                    await ws.ConnectAsync(new Uri($"ws://{settings.ApiHost}:{settings.ApiPort}/traffic"), ct).ConfigureAwait(false);
                    var buf = new byte[4096];
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        var res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        if (res.Count <= 0) continue;
                        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, res.Count));
                        long up = doc.RootElement.TryGetProperty("up", out var u) ? u.GetInt64() : 0;
                        long down = doc.RootElement.TryGetProperty("down", out var d) ? d.GetInt64() : 0;
                        TrafficReceived?.Invoke(new TrafficSample(up, down, 1));
                    }
                }
                catch when (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                }
                catch { break; }
            }
        }, ct);

        _ = Task.Run(async () =>
        {
            await Task.Delay(550, ct).ConfigureAwait(false);
            var buf = new byte[16384];
            while (!ct.IsCancellationRequested && IsRunning && Volatile.Read(ref _runSessionId) == sessionId)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    ws.Options.Proxy = null;
                    if (!string.IsNullOrWhiteSpace(settings.ApiSecret))
                        ws.Options.SetRequestHeader("Authorization", $"Bearer {settings.ApiSecret}");

                    await ws.ConnectAsync(new Uri($"ws://{settings.ApiHost}:{settings.ApiPort}/connections"), ct).ConfigureAwait(false);
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult res;
                        do
                        {
                            res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                            if (res.MessageType == WebSocketMessageType.Close) break;
                            if (res.Count > 0)
                                ms.Write(buf, 0, res.Count);
                        }
                        while (!res.EndOfMessage);

                        if (res.MessageType == WebSocketMessageType.Close) break;
                        if (ms.Length == 0) continue;

                        var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        var snapshot = ConnectionFilterEngine.ParseSnapshotJson(json);
                        ConnectionsReceived?.Invoke(snapshot);
                    }
                }
                catch when (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                }
                catch { break; }
            }
        }, ct);

        if (!string.IsNullOrEmpty(settings.TunStack))
        {
            var configuredStack = settings.TunStack.Trim().ToLowerInvariant();
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && IsRunning && Volatile.Read(ref _runSessionId) == sessionId)
                {
                    try
                    {
                        await Task.Delay(3000, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || !IsRunning || Volatile.Read(ref _runSessionId) != sessionId)
                            break;

                        var (apiEnabled, apiStack) = await QueryControllerTunStateAsync(settings, ct).ConfigureAwait(false);
                        bool adapterUp = NetworkDiagnostics.IsTunAdapterUp("AsyaWave");
                        bool routeActive = adapterUp && NetworkDiagnostics.HasTunTakeoverRoute("AsyaWave");
                        bool nowActive = adapterUp && routeActive && apiEnabled != false;
                        string nowStack = nowActive
                            ? (string.IsNullOrWhiteSpace(apiStack) ? configuredStack : apiStack)
                            : string.Empty;

                        string? nowWarning = null;
                        if (nowActive)
                        {
                            var competing = NetworkDiagnostics.DetectCompetingTunAdapters("AsyaWave");
                            if (competing.Count > 0)
                                nowWarning = $"检测到其他虚拟网卡 ({string.Join(", ", competing)}) 同时运行，可能抢占路由导致无网";
                        }
                        else if (apiEnabled == false)
                        {
                            nowWarning = "内核未启用 TUN 模块，当前仅端口代理生效";
                        }
                        else if (adapterUp && !routeActive)
                        {
                            nowWarning = "AsyaWave 虚拟网卡已创建但未接管系统路由，部分软件可能绕过代理（建议关闭其他 VPN 或切换 MIXED/GVISOR 重试）";
                        }
                        else
                        {
                            nowWarning = "未检测到 AsyaWave 虚拟网卡，TUN 可能未成功接管";
                        }

                        if (nowActive != ActualTunActive ||
                            !string.Equals(nowStack, ActualTunStack, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(nowWarning, LastTunWarning, StringComparison.Ordinal))
                        {
                            ActualTunActive = nowActive;
                            ActualTunStack = nowStack;
                            LastTunWarning = nowWarning;
                            TunRuntimeStateChanged?.Invoke(ActualTunActive, ActualTunStack, LastTunWarning);
                        }
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        // Ignore transient reconciliation error
                    }
                    catch { break; }
                }
            }, ct);
        }

        if (_usingCoreService)
        {
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && _usingCoreService && IsRunning && Volatile.Read(ref _runSessionId) == sessionId)
                {
                    try
                    {
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        var resp = await _serviceClient.FetchLogsAsync(_lastServiceLogSeq, ct).ConfigureAwait(false);
                        if (resp is null) continue;

                        if (resp.Lines is { Count: > 0 })
                        {
                            foreach (var entry in resp.Lines)
                            {
                                _lastServiceLogSeq = Math.Max(_lastServiceLogSeq, entry.Seq);
                                LogReceived?.Invoke(entry.Text);
                            }
                        }

                        if (!resp.Running && Volatile.Read(ref _runSessionId) == sessionId)
                        {
                            _usingCoreService = false;
                            _serviceCorePid = null;
                            ResetTunRuntimeState();
                            RunningStateChanged?.Invoke(false);
                            break;
                        }
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(1500, ct).ConfigureAwait(false);
                    }
                    catch { break; }
                }
            }, ct);
        }
    }

    private static void ApplyAuthHeader(HttpRequestMessage req, AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ApiSecret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiSecret);
    }

    public void Dispose()
    {
        Stop();
        _processJob.Dispose();
        _applyLock.Dispose();
        _http.Dispose();
        _downloadHttp.Dispose();
        _apiHttp.Dispose();
    }
}
