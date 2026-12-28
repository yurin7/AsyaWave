using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Reflection;
using AsyaWave.Core.Compiler;
using AsyaWave.Core.Mihomo;
using AsyaWave.Core.Models;
using AsyaWave.Core.Parsers;
using AsyaWave.Core.Presets;
using AsyaWave.Core.Storage;
using AsyaWave.Desktop.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsyaWave.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly WorkspaceRepository _repo;
    private readonly MihomoService _mihomo;
    private readonly bool _isTestMode;
    private readonly Stack<WorkspaceSnapshot> _undoStack = new();
    private readonly Stack<WorkspaceSnapshot> _redoStack = new();
    private readonly Dictionary<string, bool> _groupRulesExpandedMap = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, ConnectionRecord> _activeConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ConnectionRecord> _closedConnections = [];
    private DateTimeOffset _lastConnectionsTick = DateTimeOffset.UtcNow;
    private List<string> _lastProcessOptionKeys = [];
    private List<string> _lastRuleOptionKeys = [];

    private WorkspaceSnapshot _ws;
    private CompiledMihomoOutput _lastCompiled = new();
    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _proxyGuardCts;
    private AppReleaseInfo? _latestReleaseInfo;
    private readonly List<UwpAppItemViewModel> _allUwpApps = [];
    private readonly object _toastLock = new();
    private readonly object _logLock = new();
    private readonly object _testStateLock = new();
    private readonly object _recoveryLock = new();
    private readonly object _gameModeLock = new();
    private readonly DialTimeoutRecoveryTracker _timeoutRecovery = new();
    private readonly HashSet<string> _recentTimeoutProxies = new(StringComparer.OrdinalIgnoreCase);
    private readonly GameModeStateTracker _gameModeTracker = new();
    private CancellationTokenSource? _recoveryDebounceCts;
    private CancellationTokenSource? _gameModeCts;
    private WindowsPowerResumeWatcher? _powerResumeWatcher;
    private string _lastPhysicalNetSig = string.Empty;
    private bool _systemNetworkHooksRegistered;
    private bool _gameModeUserOverrodeTun;
    private DateTimeOffset _lastRelaySniDiagUtc = DateTimeOffset.MinValue;
    private readonly HashSet<string> _testingNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _syncingSubIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _nodeFlashCts = new(StringComparer.OrdinalIgnoreCase);
    private Task _lastReloadTask = Task.CompletedTask;
    private Task _lastAutoTestTask = Task.CompletedTask;
    private bool _logFlushScheduled;
    private volatile bool _isIntentionalStopOrRestart;
    private bool _isSyncingConnectionOptions;
    private bool _isSyncingSettings;
    private int _disposed;
    private readonly Dictionary<string, int> _relayChainLatencyByGroupId = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConnectionFilterOption AllProcessOption = new() { Value = string.Empty, Label = "全部进程" };
    private static readonly ConnectionFilterOption AllRuleOption = new() { Value = string.Empty, Label = "全部规则" };

    public event Action<IReadOnlyList<ProxyNode>, IReadOnlyList<ProxyNode>>? GlobeTopologyChanged;
    public event Action<bool, bool>? CoreRunningVisualChanged;
    public event Action<double, double>? TrafficSampleReceived;
    public event Action<int>? ActiveTabChanged;
    public event Action? ExplicitExitRequested;
    public event Action? BeforeElevationRelaunch;
    public event Action? RelayLatencyVisualChanged;

    internal Func<AppSettings, ProxyNode, string?, CancellationToken, Task<(int LatencyMs, bool IsApprox)>>? NodeLatencyTesterOverride { get; set; }
    internal bool AutoTestNewNodesEnabled { get; set; }
    internal Task LastAutoTestTask => _lastAutoTestTask;

    private static void PostUi(Action action)
    {
        if (Avalonia.Application.Current is null) action();
        else Dispatcher.UIThread.Post(action);
    }

    private static Task InvokeUiAsync(Func<Task> action)
    {
        if (Avalonia.Application.Current is null) return action();
        return Dispatcher.UIThread.InvokeAsync(action);
    }

    // ──────────────────────────────────────────────────────────────────
    // Navigation & Global Chrome
    // ──────────────────────────────────────────────────────────────────
    [ObservableProperty] private int _activeTabIndex; // 0=信号, 1=代理, 2=规则, 3=连接, 4=系统
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastAccentHex = "#E26D53";
    [ObservableProperty] private bool _toastPulse;

    // ──────────────────────────────────────────────────────────────────
    // View 0: Signal Home (3D Arctic Globe + Mode + Transmit Monolith)
    // ──────────────────────────────────────────────────────────────────
    public string AppVersionText { get; } = ResolveAppVersionText();
    public string CurrentAppVersion { get; } = ResolveCurrentAppVersion();

    private static string ResolveCurrentAppVersion()
    {
        var raw = typeof(MainViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var normalized = AppUpdateService.NormalizeVersion(raw);
            if (!string.IsNullOrWhiteSpace(normalized))
                return normalized;
        }

        var v = typeof(MainViewModel).Assembly.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
    }

    private static string ResolveAppVersionText()
    {
        var raw = typeof(MainViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
        {
            var v = typeof(MainViewModel).Assembly.GetName().Version;
            return v is not null ? $"AsyaWave v{v.Major}.{v.Minor}.{v.Build}" : "AsyaWave";
        }

        var plusIdx = raw.IndexOf('+');
        if (plusIdx > 0)
        {
            var verPart = raw[..plusIdx];
            var shaPart = raw[(plusIdx + 1)..];
            var shortSha = shaPart.Length > 7 ? shaPart[..7] : shaPart;
            return $"AsyaWave v{verPart.TrimStart('v')} ({shortSha})";
        }

        return $"AsyaWave v{raw.TrimStart('v')}";
    }

    [ObservableProperty] private bool _isCoreRunning;
    [ObservableProperty] private string _mihomoVersionText = "检测中";
    [ObservableProperty] private string _coreStatusBadge = "待机";
    [ObservableProperty] private string _activeMode = "rule";
    [ObservableProperty] private string _homeRouteTitle = "规则分流";
    [ObservableProperty] private string _homeChainBadge = string.Empty;
    [ObservableProperty] private bool _hasHomeChainBadge;
    [ObservableProperty] private string _homeLatencyBig = "—";
    [ObservableProperty] private string _homeLatencyUnit = "ms";
    [ObservableProperty] private string _homeLatencyColorHex = "#D6DDE8";
    [ObservableProperty] private bool _isHomeLatencyTesting;
    [ObservableProperty] private string _homeSummaryLine = "3 策略组 · 8 规则 · 5 节点";
    [ObservableProperty] private string _upRateText = "↑ 0.0 KB/s";
    [ObservableProperty] private string _downRateText = "↓ 0.0 KB/s";
    [ObservableProperty] private string _txButtonText = "启动代理";
    [ObservableProperty] private string _globalExitLabel = "跟随默认 (DIRECT)";
    [ObservableProperty] private bool _isGlobalMode;

    public bool IsCoreMissing => string.Equals(MihomoVersionText, "未找到内核", StringComparison.Ordinal);
    public bool IsCoreIdle => !IsCoreRunning && !IsCoreMissing;

    // ──────────────────────────────────────────────────────────────────
    // View 1: ProxyBoard (Left Node Pool + Right Strategy Groups + Relay Blueprints)
    // ──────────────────────────────────────────────────────────────────
    [ObservableProperty] private string _nodeSearchText = string.Empty;
    [ObservableProperty] private string _selectedProtocolFilter = "ALL";
    [ObservableProperty] private bool _isTestingDelays;
    [ObservableProperty] private string _testProgressText = "全部测速";
    [ObservableProperty] private int _totalNodeCount;
    [ObservableProperty] private int _totalGroupCount;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private string _validationBannerText = "配置校验通过";
    [ObservableProperty] private bool _validationHasIssues;

    public ObservableCollection<NodeItemViewModel> FilteredNodes { get; } = [];
    public ObservableCollection<GroupItemViewModel> Groups { get; } = [];
    public ObservableCollection<SystemPolicyCardViewModel> SystemPolicyCards { get; } = [];

    // ──────────────────────────────────────────────────────────────────
    // View 2: Rules Workbench (Left Targets Rail + 4-Zone Priority List)
    // ──────────────────────────────────────────────────────────────────
    [ObservableProperty] private string _selectedRuleTargetFilter = "ALL";
    [ObservableProperty] private string _ruleSearchText = string.Empty;
    [ObservableProperty] private string _routeTraceQuery = "api.openai.com";
    [ObservableProperty] private string _routeTraceResultText = string.Empty;
    [ObservableProperty] private bool _hasRouteTraceResult;
    [ObservableProperty] private bool _localZoneOpen = true;
    [ObservableProperty] private bool _onlineZoneOpen = true;
    [ObservableProperty] private bool _geoZoneOpen = true;
    [ObservableProperty] private bool _terminalZoneOpen = true;
    [ObservableProperty] private bool _ruleAutoUpdate = true;
    [ObservableProperty] private int _ruleUpdateIntervalHours = 24;
    [ObservableProperty] private bool _isUpdatingRuleSets;

    public ObservableCollection<RuleTargetRailItem> RuleTargetRail { get; } = [];
    public ObservableCollection<RuleRowViewModel> LocalRules { get; } = [];
    public ObservableCollection<RuleRowViewModel> OnlineRules { get; } = [];
    public ObservableCollection<RuleRowViewModel> GeoRules { get; } = [];
    public ObservableCollection<RuleRowViewModel> TerminalRules { get; } = [];

    // ──────────────────────────────────────────────────────────────────
    // View 3: Connections Inspector (Live Active & Closed Connections)
    // ──────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _showClosedConnections;
    [ObservableProperty] private bool _isConnectionsPaused;
    [ObservableProperty] private int _activeConnectionCount;
    [ObservableProperty] private int _closedConnectionCount;
    [ObservableProperty] private string _totalDownloadText = "0.00 B";
    [ObservableProperty] private string _totalUploadText = "0.00 B";
    [ObservableProperty] private string _connectionSearchText = string.Empty;
    [ObservableProperty] private string _connectionFilterScopeKey = "ALL";
    [ObservableProperty] private bool _connectionFilterCaseSensitive;
    [ObservableProperty] private bool _connectionFilterExactMatch;
    [ObservableProperty] private bool _connectionFilterUseRegex;
    [ObservableProperty] private string _connectionRegexError = string.Empty;
    [ObservableProperty] private string _selectedConnectionProcess = string.Empty;
    [ObservableProperty] private string _selectedConnectionRule = string.Empty;
    [ObservableProperty] private ConnectionFilterOption? _selectedConnectionProcessOption = AllProcessOption;
    [ObservableProperty] private ConnectionFilterOption? _selectedConnectionRuleOption = AllRuleOption;
    [ObservableProperty] private string _selectedConnectionSort = "newest";
    [ObservableProperty] private bool _hasFilteredConnections;
    [ObservableProperty] private string _connectionsTruncatedNote = string.Empty;
    [ObservableProperty] private bool _isConnectionDetailOpen;
    [ObservableProperty] private ConnectionItemViewModel? _selectedConnectionDetail;

    public bool IsShowingActiveConnections => !ShowClosedConnections;
    public string ActiveConnectionsTabText => $"活跃 {ActiveConnectionCount}";
    public string ClosedConnectionsTabText => $"已关闭 {ClosedConnectionCount}";
    public string CloseConnectionsButtonText => ShowClosedConnections ? "清空记录" : "关闭全部";
    public string PauseConnectionsLabel => IsConnectionsPaused ? "继续" : "暂停";
    public bool HasConnectionRegexError => !string.IsNullOrEmpty(ConnectionRegexError);
    public bool HasConnectionsTruncatedNote => !string.IsNullOrEmpty(ConnectionsTruncatedNote);
    public bool HasActiveConnectionFilters =>
        !string.IsNullOrWhiteSpace(ConnectionSearchText) ||
        ConnectionFilterScopeKey != "ALL" ||
        !string.IsNullOrEmpty(SelectedConnectionProcess) ||
        !string.IsNullOrEmpty(SelectedConnectionRule) ||
        ConnectionFilterCaseSensitive ||
        ConnectionFilterExactMatch ||
        ConnectionFilterUseRegex;
    public string ConnectionsEmptyTitle =>
        HasActiveConnectionFilters ? "当前筛选条件下暂无连接" : "暂无连接";
    public string ConnectionsEmptySubtitle =>
        HasActiveConnectionFilters
            ? (ShowClosedConnections
                ? "已关闭记录中无匹配项，可切换「活跃」或点击下方重置筛选"
                : "当前活跃连接中无匹配项（连接可能已结束，可切换「已关闭」或点击下方重置筛选）")
            : "启动代理后将在此实时显示各软件的网络连接；可点击进程、规则或输入 IP/网址筛选";
    public string ConnectionSortLabel => SelectedConnectionSort switch
    {
        "download" => "按下载量",
        "upload" => "按上传量",
        "speed" => "按速率",
        _ => "按时间"
    };

    public ObservableCollection<ConnectionItemViewModel> FilteredConnections { get; } = [];
    public ObservableCollection<ConnectionFilterOption> ConnectionProcessOptions { get; } = [AllProcessOption];
    public ObservableCollection<ConnectionFilterOption> ConnectionRuleOptions { get; } = [AllRuleOption];

    // ──────────────────────────────────────────────────────────────────
    // View 4: System & Engine + Subscriptions + Logs + YAML Inspector
    // ──────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _systemProxyEnabled;
    [ObservableProperty] private bool _systemProxyGuardEnabled = true;
    [ObservableProperty] private string _bypassProcessesText = string.Empty;
    [ObservableProperty] private bool _autoGameModeEnabled = true;
    [ObservableProperty] private bool _gameModePauseTun = true;
    [ObservableProperty] private string _gameModeProcessesText = string.Empty;
    [ObservableProperty] private bool _isGameModeActive;
    [ObservableProperty] private string _activeGameProcessName = string.Empty;
    [ObservableProperty] private bool _isGameModeTunSuspended;
    [ObservableProperty] private string _coreChannel = "bundled";
    [ObservableProperty] private string _updateChannel = "release";
    [ObservableProperty] private bool _isCheckingUpdate;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private bool _hasAvailableUpdate;
    [ObservableProperty] private string _availableUpdateVersion = string.Empty;
    [ObservableProperty] private string _availableUpdateNotes = string.Empty;
    [ObservableProperty] private string _updateStatusText = string.Empty;
    [ObservableProperty] private string _uwpSummaryText = "点击「管理豁免」或「一键全部豁免」配置 UWP 回环权限";
    [ObservableProperty] private bool _isApplyingUwp;
    [ObservableProperty] private int _mixedPort = 7890;
    [ObservableProperty] private bool _allowLan;
    [ObservableProperty] private bool _ipv6Enabled;
    [ObservableProperty] private string _tunStack = "";
    [ObservableProperty] private bool _tunStrictRoute;
    [ObservableProperty] private bool _closeToTray = true;
    [ObservableProperty] private bool _autoStartOnBoot;
    [ObservableProperty] private bool _autoStartProxy;
    [ObservableProperty] private bool _isAdminElevated;
    [ObservableProperty] private bool _isServiceInstalled;
    [ObservableProperty] private bool _isServiceOutdated;
    [ObservableProperty] private bool _isAuthorizingService;
    [ObservableProperty] private bool _isCoreBusy;
    [ObservableProperty] private bool _isTunRuntimeActive;
    [ObservableProperty] private string _tunRuntimeWarning = string.Empty;
    [ObservableProperty] private bool _isDownloadingCore;
    [ObservableProperty] private bool _yamlExpanded;
    [ObservableProperty] private string _compiledYaml = string.Empty;
    [ObservableProperty] private string _coreLogsText = "等待内核启动...";

    public bool IsTunEnabled => !string.IsNullOrEmpty(TunStack);
    public bool ShouldSuspendTunForGameMode => IsGameModeActive && GameModePauseTun && !_gameModeUserOverrodeTun && IsTunEnabled;
    public bool HasTunRuntimeWarning => !string.IsNullOrEmpty(TunRuntimeWarning) && !IsGameModeTunSuspended;
    public bool CanRetryTunActivation => IsCoreRunning && IsTunEnabled && !IsTunRuntimeActive && !IsGameModeTunSuspended;
    public bool IsTunHealthyActive => IsCoreRunning && IsTunRuntimeActive && !HasTunRuntimeWarning && !IsGameModeTunSuspended;
    public bool IsTunStatusNeutral => !IsTunHealthyActive && !HasTunRuntimeWarning;
    public bool IsHomeTunPillActive => IsCoreRunning && IsTunRuntimeActive && !IsGameModeTunSuspended;
    public string GameModeHomePillText
    {
        get
        {
            if (!AutoGameModeEnabled) return "游戏模式 关";
            if (IsGameModeActive && !string.IsNullOrWhiteSpace(ActiveGameProcessName))
                return $"游戏模式 · {Path.GetFileNameWithoutExtension(ActiveGameProcessName)}";
            return "游戏模式";
        }
    }
    public string GameModeWatchedCountText => $"已配置 {GameModeProcessChips.Count} 个游戏进程";
    public string GameModeStatusText
    {
        get
        {
            if (!AutoGameModeEnabled)
                return "已关闭，保持当前 TUN 接管状态";
            if (IsGameModeActive)
            {
                return IsGameModeTunSuspended
                    ? $"生效中 ({ActiveGameProcessName}) · 已暂停 TUN，游戏直连或走加速器，退出 15 秒后恢复"
                    : $"生效中 ({ActiveGameProcessName}) · 已暂停后台渲染并抑制超时重建";
            }
            return GameModePauseTun
                ? $"待机监测中 · 已配置 {GameModeProcessChips.Count} 个游戏，启动时自动暂停 TUN"
                : $"待机监测中 · 已配置 {GameModeProcessChips.Count} 个游戏（当前不暂停 TUN）";
        }
    }
    public bool IsSelectedConnectionInGameMode
    {
        get
        {
            if (SelectedConnectionDetail is not { CanCreateProcessRule: true } detail)
                return false;
            var normalized = GameModeDetector.NormalizeProcessNames([detail.ProcessName]).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(normalized)) return false;
            var list = _ws?.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames];
            return list.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
        }
    }
    public string SelectedConnectionGameModeButtonText =>
        IsSelectedConnectionInGameMode ? "移出游戏模式" : "加入游戏模式";
    public string HomeTunPillText
    {
        get
        {
            if (!IsTunEnabled) return "TUN 关";
            if (!IsCoreRunning) return "TUN 预设";
            if (IsGameModeTunSuspended) return "TUN 游戏暂停";
            return IsTunRuntimeActive ? $"TUN · {TunStack.ToUpperInvariant()}" : "TUN 未生效";
        }
    }
    public string TunLiveStatusText
    {
        get
        {
            if (!IsCoreRunning)
                return IsTunEnabled
                    ? $"待机 · 启动代理后将启用 {FormatTunStackLabel(TunStack)} 虚拟网卡"
                    : "仅端口代理模式，不创建虚拟网卡";
            if (!IsTunEnabled)
                return "运行中 · 仅端口代理模式";
            if (IsGameModeTunSuspended)
                return $"游戏模式暂停中 ({ActiveGameProcessName}) · 退出后恢复 {FormatTunStackLabel(TunStack)}";
            if (IsTunRuntimeActive)
                return HasTunRuntimeWarning
                    ? $"TUN 已激活 ({FormatTunStackLabel(TunStack)}) · {TunRuntimeWarning}"
                    : $"TUN 虚拟网卡已接管 ({FormatTunStackLabel(TunStack)})";
            return HasTunRuntimeWarning
                ? $"TUN 未生效 · {TunRuntimeWarning}"
                : "TUN 未能生效，当前仅端口代理可用";
        }
    }
    private static string FormatTunStackLabel(string? stack) =>
        stack?.ToLowerInvariant() switch
        {
            "mixed" => "Mixed",
            "system" => "System",
            "gvisor" => "gVisor",
            _ => stack ?? string.Empty
        };
    public string HomeConnectionsBadge => $"连接 {ActiveConnectionCount}";
    public string DownloadCoreButtonText => IsDownloadingCore
        ? "下载中..."
        : (string.Equals(CoreChannel, "alpha", StringComparison.OrdinalIgnoreCase) ? "更新 Alpha" : "更新 Stable");
    public string UpdateCheckButtonText => IsCheckingUpdate
        ? "检查中..."
        : (HasAvailableUpdate ? $"更新 {AvailableUpdateVersion}" : "检查更新");
    public string UpdateInstallButtonText => IsDownloadingUpdate ? "正在下载..." : $"下载并安装 v{AvailableUpdateVersion}";
    public bool HasUpdateStatus => !string.IsNullOrWhiteSpace(UpdateStatusText);
    public string PowerShellProxyCommand => WindowsSystemProxy.BuildPowerShellProxyCommand(MixedPort);
    public bool CanUseTunWithoutPrompt => IsServiceInstalled || IsAdminElevated;
    public bool NeedsTunAuthorization => !CanUseTunWithoutPrompt;
    public bool CanInstallPersistentService => IsAdminElevated && !IsServiceInstalled;
    public string TunAuthBadgeText => IsServiceInstalled
        ? (IsServiceOutdated
            ? "后台服务已授权 · 发现服务新版，建议更新"
            : "后台服务已授权 · 后续开启 TUN 免提权")
        : (IsAdminElevated
            ? "当前为管理员权限 · 可安装持久服务免 UAC"
            : "首次开启 TUN 将请求一次授权，之后免提权");

    partial void OnTunStackChanged(string value)
    {
        OnPropertyChanged(nameof(IsTunEnabled));
        OnPropertyChanged(nameof(CanRetryTunActivation));
        OnPropertyChanged(nameof(IsTunHealthyActive));
        OnPropertyChanged(nameof(IsTunStatusNeutral));
        OnPropertyChanged(nameof(HomeTunPillText));
        OnPropertyChanged(nameof(TunLiveStatusText));
    }

    partial void OnIsTunRuntimeActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRetryTunActivation));
        OnPropertyChanged(nameof(IsTunHealthyActive));
        OnPropertyChanged(nameof(IsTunStatusNeutral));
        OnPropertyChanged(nameof(IsHomeTunPillActive));
        OnPropertyChanged(nameof(HomeTunPillText));
        OnPropertyChanged(nameof(TunLiveStatusText));
    }

    partial void OnTunRuntimeWarningChanged(string value)
    {
        OnPropertyChanged(nameof(HasTunRuntimeWarning));
        OnPropertyChanged(nameof(IsTunHealthyActive));
        OnPropertyChanged(nameof(IsTunStatusNeutral));
        OnPropertyChanged(nameof(TunLiveStatusText));
    }

    partial void OnIsCoreRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRetryTunActivation));
        OnPropertyChanged(nameof(IsTunHealthyActive));
        OnPropertyChanged(nameof(IsTunStatusNeutral));
        OnPropertyChanged(nameof(IsHomeTunPillActive));
        OnPropertyChanged(nameof(HomeTunPillText));
        OnPropertyChanged(nameof(TunLiveStatusText));
        OnPropertyChanged(nameof(IsCoreIdle));
    }

    partial void OnMihomoVersionTextChanged(string value)
    {
        OnPropertyChanged(nameof(IsCoreMissing));
        OnPropertyChanged(nameof(IsCoreIdle));
    }

    partial void OnIsGameModeActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShouldSuspendTunForGameMode));
        OnPropertyChanged(nameof(GameModeHomePillText));
        OnPropertyChanged(nameof(GameModeStatusText));
        OnPropertyChanged(nameof(HomeTunPillText));
        OnPropertyChanged(nameof(TunLiveStatusText));
    }

    partial void OnActiveGameProcessNameChanged(string value)
    {
        OnPropertyChanged(nameof(GameModeHomePillText));
        OnPropertyChanged(nameof(GameModeStatusText));
        OnPropertyChanged(nameof(TunLiveStatusText));
    }

    partial void OnIsGameModeTunSuspendedChanged(bool value)
    {
        OnPropertyChanged(nameof(HasTunRuntimeWarning));
        OnPropertyChanged(nameof(CanRetryTunActivation));
        OnPropertyChanged(nameof(IsTunHealthyActive));
        OnPropertyChanged(nameof(IsTunStatusNeutral));
        OnPropertyChanged(nameof(IsHomeTunPillActive));
        OnPropertyChanged(nameof(HomeTunPillText));
        OnPropertyChanged(nameof(TunLiveStatusText));
        OnPropertyChanged(nameof(GameModeStatusText));
    }

    partial void OnSelectedConnectionDetailChanged(ConnectionItemViewModel? value)
    {
        OnPropertyChanged(nameof(IsSelectedConnectionInGameMode));
        OnPropertyChanged(nameof(SelectedConnectionGameModeButtonText));
    }

    partial void OnIsServiceOutdatedChanged(bool value) => OnPropertyChanged(nameof(TunAuthBadgeText));

    partial void OnIsDownloadingCoreChanged(bool value) => OnPropertyChanged(nameof(DownloadCoreButtonText));
    partial void OnCoreChannelChanged(string value) => OnPropertyChanged(nameof(DownloadCoreButtonText));
    partial void OnIsCheckingUpdateChanged(bool value) => OnPropertyChanged(nameof(UpdateCheckButtonText));
    partial void OnHasAvailableUpdateChanged(bool value) => OnPropertyChanged(nameof(UpdateCheckButtonText));
    partial void OnAvailableUpdateVersionChanged(string value)
    {
        OnPropertyChanged(nameof(UpdateCheckButtonText));
        OnPropertyChanged(nameof(UpdateInstallButtonText));
    }
    partial void OnIsDownloadingUpdateChanged(bool value) => OnPropertyChanged(nameof(UpdateInstallButtonText));
    partial void OnUpdateStatusTextChanged(string value) => OnPropertyChanged(nameof(HasUpdateStatus));

    partial void OnMixedPortChanged(int value) => OnPropertyChanged(nameof(PowerShellProxyCommand));

    partial void OnIsServiceInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseTunWithoutPrompt));
        OnPropertyChanged(nameof(NeedsTunAuthorization));
        OnPropertyChanged(nameof(CanInstallPersistentService));
        OnPropertyChanged(nameof(TunAuthBadgeText));
    }

    partial void OnIsAdminElevatedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseTunWithoutPrompt));
        OnPropertyChanged(nameof(NeedsTunAuthorization));
        OnPropertyChanged(nameof(CanInstallPersistentService));
        OnPropertyChanged(nameof(TunAuthBadgeText));
    }

    public ObservableCollection<SubscriptionItemViewModel> Subscriptions { get; } = [];
    private readonly Queue<string> _logLines = new();

    // ──────────────────────────────────────────────────────────────────
    // Modals (Zero-Clutter On-Demand Drawers / Dialogs)
    // ──────────────────────────────────────────────────────────────────
    // 1. Universal Signal Capture (Ctrl+K / +)
    [ObservableProperty] private bool _isImportModalOpen;
    [ObservableProperty] private string _importText = string.Empty;
    [ObservableProperty] private string _importDetectSummary = "等待信号输入 · 支持分享链接 / Base64 / Clash YAML / 订阅 URL / 规则集 URL";
    [ObservableProperty] private string _importTargetGroupId = ""; // "" = 仅入节点池
    [ObservableProperty] private bool _isImporting;
    public ObservableCollection<RuleTargetRailItem> ImportGroupOptions { get; } = [];

    // 2. Manual / Edit Node Modal
    [ObservableProperty] private bool _isNodeModalOpen;
    [ObservableProperty] private string _nodeModalTitle = "新建节点";
    [ObservableProperty] private string? _editingNodeId;
    [ObservableProperty] private string _nodeFormName = string.Empty;
    [ObservableProperty] private ProxyProtocol _nodeFormProtocol = ProxyProtocol.Vless;
    [ObservableProperty] private string _nodeFormServer = string.Empty;
    [ObservableProperty] private string _nodeFormPort = "443";
    [ObservableProperty] private string _nodeFormCredential = string.Empty;
    [ObservableProperty] private string _nodeFormSni = string.Empty;
    [ObservableProperty] private string _nodeFormCipher = "auto";
    [ObservableProperty] private string _nodeFormNetwork = "tcp";
    [ObservableProperty] private string _nodeFormWsPath = "";
    [ObservableProperty] private bool _nodeFormTls = true;
    [ObservableProperty] private bool _nodeFormSkipCert;
    public bool IsEditingExistingNode => !string.IsNullOrEmpty(EditingNodeId);

    // 3. Create / Edit Group Modal
    [ObservableProperty] private bool _isGroupModalOpen;
    [ObservableProperty] private string _groupModalTitle = "新建策略组";
    [ObservableProperty] private string? _editingGroupId;
    [ObservableProperty] private string _groupFormName = string.Empty;
    [ObservableProperty] private ProxyGroupType _groupFormType = ProxyGroupType.Select;
    [ObservableProperty] private bool _groupFormWithDirect = true;
    [ObservableProperty] private bool _groupFormWithReject;
    [ObservableProperty] private bool _groupFormAutoIncludeNewNodes;
    [ObservableProperty] private string _groupFormTestUrl = "https://www.gstatic.com/generate_204";
    [ObservableProperty] private string _groupFormInterval = "300";
    public bool IsCreatingNewNonRelayGroup => string.IsNullOrEmpty(EditingGroupId) && GroupFormType != ProxyGroupType.Relay;
    public bool GroupFormSupportsAutoInclude => GroupFormType != ProxyGroupType.Relay;
    public bool GroupFormNeedsUrlTest => GroupFormType is ProxyGroupType.UrlTest or ProxyGroupType.Fallback or ProxyGroupType.LoadBalance;

    // 4. Multi-Select Member Picker Modal (for Strategy Group `+ 添加成员` & Relay `+ 加一阶`)
    [ObservableProperty] private bool _isMemberPickerOpen;
    [ObservableProperty] private string _memberPickerTitle = "添加成员";
    [ObservableProperty] private string _memberPickerSubtitle = string.Empty;
    [ObservableProperty] private string _memberPickerGroupId = string.Empty;
    public ObservableCollection<SelectablePickerItem> MemberPickerItems { get; } = [];

    // 5. Rule Create / Edit Modal
    [ObservableProperty] private bool _isRuleModalOpen;
    [ObservableProperty] private string _ruleModalTitle = "新建规则";
    [ObservableProperty] private string? _editingRuleId;
    [ObservableProperty] private RuleKind _ruleFormKind = RuleKind.DomainSuffix;
    [ObservableProperty] private string _ruleFormValue = string.Empty;
    [ObservableProperty] private string _ruleFormLabel = string.Empty;
    [ObservableProperty] private string _ruleFormTargetId = "DIRECT";
    [ObservableProperty] private bool _ruleFormNoResolve;
    [ObservableProperty] private string? _selectedRuleRunningProcess;
    [ObservableProperty] private string _ruleFormProcessSearchQuery = string.Empty;
    private readonly List<string> _allRuleFormRunningProcesses = [];
    public ObservableCollection<RuleTargetRailItem> RuleFormTargets { get; } = [];
    public ObservableCollection<string> RuleFormRunningProcesses { get; } = [];
    public bool IsEditingExistingRule => !string.IsNullOrEmpty(EditingRuleId);
    public bool CanEditRuleMatcher => !IsEditingExistingRule || (RuleFormKind != RuleKind.Match && RuleFormKind != RuleKind.RuleSet);
    public bool IsRuleFormProcessName => CanEditRuleMatcher && RuleFormKind == RuleKind.ProcessName;
    public string RuleFormValueWatermark => RuleFormKind == RuleKind.ProcessName
        ? "例如：cs2.exe、Antigravity.exe（可直接填写或点击右侧选择）"
        : "例如：claude.ai 或 192.168.0.0/16";
    public string ReadOnlyRuleSummary => RuleFormKind == RuleKind.Match
        ? "MATCH · 兜底规则（始终位于最底部，仅调整目标出口）"
        : $"RULE-SET · {RuleFormLabel}（在线规则集，可在下方修改目标策略）";

    partial void OnRuleFormKindChanged(RuleKind value)
    {
        OnPropertyChanged(nameof(CanEditRuleMatcher));
        OnPropertyChanged(nameof(IsRuleFormProcessName));
        OnPropertyChanged(nameof(RuleFormValueWatermark));
        OnPropertyChanged(nameof(ReadOnlyRuleSummary));
        if (value == RuleKind.ProcessName)
            RefreshRuleFormRunningProcesses();
    }

    partial void OnSelectedRuleRunningProcessChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            RuleFormValue = value;
    }

    partial void OnRuleFormProcessSearchQueryChanged(string value) => ApplyRuleFormProcessFilter();

    public void SelectRuleRunningProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        SelectedRuleRunningProcess = processName;
        RuleFormValue = processName;
    }

    // 6. Online RuleSet Preset Importer Modal (6 Built-in Official Sources + Dedicated Custom URL Tab)
    [ObservableProperty] private bool _isOnlinePresetModalOpen;
    [ObservableProperty] private string _onlinePresetFilter = "MetaCubeX .MRS";
    [ObservableProperty] private string _onlinePresetSearchQuery = string.Empty;
    [ObservableProperty] private string _onlineCustomUrl = string.Empty;
    [ObservableProperty] private string _onlineCustomName = string.Empty;
    [ObservableProperty] private string _onlineCustomBehavior = "AUTO";
    [ObservableProperty] private string _onlinePresetTargetId = "";
    [ObservableProperty] private RuleTargetRailItem? _selectedOnlinePresetTarget;
    private readonly HashSet<string> _selectedOnlinePresetIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removedOnlinePresetIds = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> OnlineCustomBehaviorOptions { get; } = ["AUTO", "DOMAIN", "IPCIDR", "CLASSICAL"];
    public ObservableCollection<SelectablePickerItem> OnlinePresetItems { get; } = [];
    public string OnlineMetaTabLabel => $"MetaCubeX .MRS ({RulePresetCatalog.OnlinePresets.Count(p => p.SourceGroup == "MetaCubeX .MRS")})";
    public string OnlineBlackMatrixTabLabel => $"BlackMatrix7 ({RulePresetCatalog.OnlinePresets.Count(p => p.SourceGroup == "BlackMatrix7")})";
    public string OnlineDustinTabLabel => $"DustinWin .MRS ({RulePresetCatalog.OnlinePresets.Count(p => p.SourceGroup == "DustinWin .MRS")})";
    public string OnlineAclTabLabel => $"ACL4SSR ({RulePresetCatalog.OnlinePresets.Count(p => p.SourceGroup == "ACL4SSR")})";
    public string OnlineSukkaTabLabel => $"SukkaW ({RulePresetCatalog.OnlinePresets.Count(p => p.SourceGroup == "SukkaW")})";
    public string OnlineLoyalTabLabel => $"Loyalsoldier ({RulePresetCatalog.OnlinePresets.Count(p => p.SourceGroup == "Loyalsoldier")})";
    public string OnlineCustomTabLabel => string.IsNullOrWhiteSpace(OnlineCustomUrl) ? "+ 自定义 URL" : "+ 自定义 URL · 已填";
    public bool IsOnlineCustomTab => string.Equals(OnlinePresetFilter, "CUSTOM", StringComparison.OrdinalIgnoreCase);
    public bool IsOnlineBuiltInTab => !IsOnlineCustomTab;
    public string OnlinePresetSourceDescription => OnlinePresetFilter switch
    {
        "BlackMatrix7" => "blackmatrix7/ios_rule_script · 社区高人气全场景细分 YAML 规则集（AI / 流媒体 / 游戏 / 国内外站点）",
        "DustinWin .MRS" => "DustinWin/ruleset_geodata · 高频维护 Mihomo 原生 .mrs 二进制规则集（高速低内存）",
        "ACL4SSR" => "ACL4SSR/ACL4SSR · 经典按应用与流媒体细分的 .list 规则集（国内外站点 / AI / 游戏 / 流媒体）",
        "SukkaW" => "ruleset.skk.moe (SukkaW) · 精准防误杀现代分流规则集（广告拦截 / AIGC / CDN / 国内外 IPv4+v6）",
        "Loyalsoldier" => "Loyalsoldier/clash-rules · 官方 release 分支全量 14 项经典黑白名单与 IP 网段（YAML）",
        "CUSTOM" => "导入他人分享或自建的在线规则集链接（支持 .mrs / .list / .yaml / .txt）",
        _ => "MetaCubeX/meta-rules-dat · Mihomo 原生 .mrs 二进制规则集（GeoSite 域名 + GeoIP 网段，解析最快最省内存）"
    };
    public string OnlineImportSelectionSummary
    {
        get
        {
            var addCount = _selectedOnlinePresetIds.Count;
            var removeCount = _removedOnlinePresetIds.Count;
            var hasCustom = !string.IsNullOrWhiteSpace(OnlineCustomUrl);
            var parts = new List<string>();
            if (addCount > 0) parts.Add($"新增 {addCount} 个");
            if (hasCustom) parts.Add("自定义 URL");
            if (removeCount > 0) parts.Add($"移除 {removeCount} 个");
            if (parts.Count > 0)
                return $"即将生效：{string.Join(" · ", parts)}";
            return "点击勾选添加，再次点击已添加项可取消移除";
        }
    }
    public string OnlineConfirmButtonText
    {
        get
        {
            var hasAdd = _selectedOnlinePresetIds.Count > 0 || !string.IsNullOrWhiteSpace(OnlineCustomUrl);
            var hasRemove = _removedOnlinePresetIds.Count > 0;
            if (hasRemove && !hasAdd) return "保存移除";
            if (hasRemove && hasAdd) return "应用并拉取缓存";
            return "导入并拉取缓存";
        }
    }

    partial void OnOnlinePresetFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsOnlineCustomTab));
        OnPropertyChanged(nameof(IsOnlineBuiltInTab));
        OnPropertyChanged(nameof(OnlinePresetSourceDescription));
    }
    partial void OnOnlinePresetSearchQueryChanged(string value) => RebuildOnlinePresetList();
    partial void OnOnlineCustomUrlChanged(string value)
    {
        OnPropertyChanged(nameof(OnlineImportSelectionSummary));
        OnPropertyChanged(nameof(OnlineConfirmButtonText));
        OnPropertyChanged(nameof(OnlineCustomTabLabel));
    }
    partial void OnSelectedOnlinePresetTargetChanged(RuleTargetRailItem? value)
    {
        if (value is not null && !string.Equals(OnlinePresetTargetId, value.Id, StringComparison.OrdinalIgnoreCase))
            OnlinePresetTargetId = value.Id;
    }

    private void NotifyOnlinePresetSelectionSummary()
    {
        OnPropertyChanged(nameof(OnlineImportSelectionSummary));
        OnPropertyChanged(nameof(OnlineConfirmButtonText));
    }

    // 7. GEO Categorized Importer Modal (GEOSITE / GEOIP)
    [ObservableProperty] private bool _isGeoModalOpen;
    [ObservableProperty] private string _geoCategoryFilter = "ALL";
    [ObservableProperty] private string _geoCustomCode = string.Empty;
    [ObservableProperty] private string _geoTargetId = "";
    private readonly HashSet<string> _selectedGeoKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removedGeoKeys = new(StringComparer.OrdinalIgnoreCase);
    public ObservableCollection<SelectablePickerItem> GeoPresetItems { get; } = [];

    // 8. Group "Add Existing Rules" Picker Modal + Global Exit Picker Modal
    [ObservableProperty] private bool _isExistingRulePickerOpen;
    [ObservableProperty] private string _existingRulePickerTargetId = string.Empty;
    [ObservableProperty] private string _existingRulePickerTitle = "添加已有规则";
    public ObservableCollection<SelectablePickerItem> ExistingRulePickerItems { get; } = [];

    [ObservableProperty] private bool _isGlobalExitPickerOpen;
    public ObservableCollection<SelectablePickerItem> GlobalExitPickerItems { get; } = [];

    // 9. UWP Loopback Exemption & Running Process Bypass Picker Modals
    [ObservableProperty] private bool _isUwpModalOpen;
    [ObservableProperty] private string _uwpSearchQuery = string.Empty;
    public ObservableCollection<UwpAppItemViewModel> FilteredUwpApps { get; } = [];

    [ObservableProperty] private bool _isProcessPickerModalOpen;
    [ObservableProperty] private string _processSearchQuery = string.Empty;
    public ObservableCollection<RunningProcessItemViewModel> RunningProcesses { get; } = [];
    private readonly List<RunningProcessItemViewModel> _allRunningProcesses = [];

    [ObservableProperty] private bool _isGameModeModalOpen;
    [ObservableProperty] private string _gameModeManualProcessInput = string.Empty;
    [ObservableProperty] private string _gameModeProcessSearchQuery = string.Empty;
    public ObservableCollection<string> GameModeProcessChips { get; } = [];
    public ObservableCollection<RunningProcessItemViewModel> GameModeRunningProcesses { get; } = [];
    private readonly List<RunningProcessItemViewModel> _allGameModeRunningProcesses = [];

    public ProxyProtocol[] AllProtocols { get; } = Enum.GetValues<ProxyProtocol>();
    public ProxyGroupType[] AllGroupTypes { get; } = Enum.GetValues<ProxyGroupType>();
    public RuleKind[] EditableRuleKinds { get; } =
    [
        RuleKind.DomainSuffix,
        RuleKind.Domain,
        RuleKind.DomainKeyword,
        RuleKind.DomainRegex,
        RuleKind.IpCidr,
        RuleKind.IpCidr6,
        RuleKind.ProcessName,
        RuleKind.GeoSite,
        RuleKind.GeoIp
    ];

    public MainViewModel() : this(null) { }

    public MainViewModel(string? dataDirOverride)
    {
        _isTestMode = !string.IsNullOrWhiteSpace(dataDirOverride);
        AutoTestNewNodesEnabled = !_isTestMode;
        var appData = _isTestMode
            ? dataDirOverride!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AsyaWave");
        _repo = new WorkspaceRepository(Path.Combine(appData, "workspace_v2.db"));
        _mihomo = new MihomoService(
            Path.Combine(appData, "runtime"),
            allowCoreService: !_isTestMode,
            ownerUserSid: _isTestMode ? null : WindowsSystemProxy.GetCurrentUserSid());

        _mihomo.TrafficReceived += OnTrafficReceived;
        _mihomo.ConnectionsReceived += OnConnectionsReceived;
        _mihomo.LogReceived += OnCoreLogReceived;
        _mihomo.RunningStateChanged += OnRunningStateChanged;
        _mihomo.PortsAutoAdjusted += OnPortsAutoAdjusted;
        _mihomo.TunRuntimeStateChanged += OnTunRuntimeStateChanged;

        _ws = _repo.LoadOrCreateDefault();
        MihomoConfigCompiler.NormalizeNonRelayGroupMemberOrders(_ws);
        IsAdminElevated = WindowsSystemProxy.IsElevated();
        SyncSettingsToProperties();
        RebuildAllViews(recompile: true);

        if (!_isTestMode)
        {
            _ = ProbeCoreAsync();
            StartSystemProxyGuardLoop();
            RegisterSystemPowerAndNetworkHooks();
            StartGameModeMonitorLoop();
        }
    }

    public WorkspaceSnapshot CurrentSnapshotForTest => _ws;

    private async Task ProbeCoreAsync()
    {
        var verTask = _mihomo.ProbeMihomoVersionAsync(_ws.Settings);
        var pingTask = _mihomo.PingCoreServiceAsync();
        await Task.WhenAll(verTask, pingTask);

        var ver = verTask.Result;
        var ping = pingTask.Result;
        bool svcOk = ping is { Ok: true };
        bool svcOutdated = svcOk && !string.Equals(ping!.Version, CoreServiceProtocol.ProtocolVersion, StringComparison.OrdinalIgnoreCase);

        if (ping is { Ok: true, Running: true })
        {
            OnCoreLogReceived("[CORE] 检测到上次异常残留的后台内核，正在释放端口与虚拟网卡...");
            await _mihomo.StopOrphanServiceCoreAsync(_ws.Settings);
        }

        if (!_mihomo.IsRunning && WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
        {
            WindowsSystemProxy.SetSystemProxy(false, _ws.Settings.MixedPort);
            OnCoreLogReceived("[CORE] 已清理上次遗留的系统代理设置");
        }

        // Evaluate running games once before auto-starting Mihomo so we launch directly with TUN paused
        // instead of creating Wintun and tearing it down 1.8s later.
        if (AutoGameModeEnabled)
        {
            var running = GameModeDetector.SnapshotRunningProcessNames();
            await ProcessGameModeTickAsync(running, DateTimeOffset.UtcNow, CancellationToken.None);
        }

        bool shouldAutoStart = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsServiceInstalled = svcOk;
            IsServiceOutdated = svcOutdated;
            MihomoVersionText = ver == "MISSING" ? "未找到内核" : ver;
            CoreStatusBadge = ver == "MISSING" ? "未找到内核" : (IsCoreRunning ? "运行中" : "待机");
            return _ws.Settings.AutoStartProxy &&
                   !IsCoreRunning &&
                   (string.IsNullOrEmpty(_ws.Settings.TunStack) || CanUseTunWithoutPrompt);
        });

        if (shouldAutoStart)
            await Dispatcher.UIThread.InvokeAsync(ToggleTransmitAsync);

        _ = RunBackgroundAutoUpdatesAsync();
    }

    private async Task RunBackgroundAutoUpdatesAsync()
    {
        try
        {
            await Task.Delay(4000);
            if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0) return;

            var now = DateTimeOffset.UtcNow;
            if (_ws.Settings.RuleAutoUpdate)
            {
                int intervalHrs = Math.Max(1, _ws.Settings.RuleUpdateIntervalHours);
                var dueRulesets = _ws.RuleSets
                    .Where(rs => !string.IsNullOrWhiteSpace(rs.Url) &&
                                 (rs.LastUpdatedAt is null || (now - rs.LastUpdatedAt.Value).TotalHours >= intervalHrs))
                    .ToList();
                if (dueRulesets.Count > 0)
                    await InvokeUiAsync(() => RefreshRuleSetsAsync(dueRulesets, silent: true));
            }

            var dueSubs = _ws.Subscriptions
                .Where(s => s.Enabled &&
                            s.AutoUpdateIntervalHours > 0 &&
                            !string.IsNullOrWhiteSpace(s.Url) &&
                            (s.LastUpdatedAt is null || (now - s.LastUpdatedAt.Value).TotalHours >= s.AutoUpdateIntervalHours))
                .ToList();

            foreach (var sub in dueSubs)
            {
                if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0) return;
                await InvokeUiAsync(() => SyncSubscriptionCoreAsync(sub.Id, silent: true));
            }
        }
        catch
        {
            // Background maintenance never surfaces fatal errors
        }
    }

    // ──────────────────────────────────────────────────────────────────
    // Undo / Redo + Persistence + Live Hot Reload
    // ──────────────────────────────────────────────────────────────────
    private void CommitMutation(string? toastMsg = null, bool pushUndo = true, bool hotReloadIfRunning = true)
    {
        if (pushUndo)
        {
            // Snapshot BEFORE mutation should already have been pushed by BeginUndoPoint
            CanUndo = _undoStack.Count > 0;
            CanRedo = _redoStack.Count > 0;
        }

        MihomoConfigCompiler.NormalizeNonRelayGroupMemberOrders(_ws);
        _repo.Save(_ws);
        RebuildAllViews(recompile: true);

        if (hotReloadIfRunning && IsCoreRunning)
            _lastReloadTask = ReloadCoreSafeAsync();

        if (!string.IsNullOrWhiteSpace(toastMsg))
            ShowToast(toastMsg);
    }

    private async Task ReloadCoreSafeAsync()
    {
        try
        {
            bool suspendTun = ShouldSuspendTunForGameMode;
            var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, suspendTun: suspendTun);
            if (ok)
                IsGameModeTunSuspended = suspendTun;
            else if (!string.IsNullOrWhiteSpace(msg))
                ShowToast(msg, "warn");
        }
        catch
        {
            // Non-fatal background reload error
        }
    }

    private async Task RestartCoreWithFeedbackAsync(string successToast, bool flushDns = false)
    {
        if (IsCoreBusy) return;
        IsCoreBusy = true;
        _isIntentionalStopOrRestart = true;
        try
        {
            bool suspendTun = ShouldSuspendTunForGameMode;
            var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, forceRestart: true, suspendTun: suspendTun);
            if (ok)
            {
                IsGameModeTunSuspended = suspendTun;
                if (flushDns)
                    await Task.Run(WindowsSystemProxy.FlushDnsCache);
                ShowToast(successToast);
            }
            else
            {
                ShowToast($"内核重启失败：{msg}");
            }
        }
        finally
        {
            _isIntentionalStopOrRestart = false;
            IsCoreBusy = false;
        }
    }

    private void PushUndoPoint()
    {
        _undoStack.Push(WorkspaceRepository.DeepClone(_ws));
        if (_undoStack.Count > 40)
        {
            var trimmed = _undoStack.Take(40).Reverse().ToList();
            _undoStack.Clear();
            foreach (var s in trimmed) _undoStack.Push(s);
        }
        _redoStack.Clear();
        CanUndo = _undoStack.Count > 0;
        CanRedo = false;
    }

    [RelayCommand]
    public void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Push(WorkspaceRepository.DeepClone(_ws));
        _ws = _undoStack.Pop();
        SyncSettingsToProperties();
        if (IsCoreRunning && !_isTestMode)
            WindowsSystemProxy.SetSystemProxy(_ws.Settings.SystemProxyEnabled, _ws.Settings.MixedPort);
        CanUndo = _undoStack.Count > 0;
        CanRedo = _redoStack.Count > 0;
        CommitMutation("已撤销上一步改动", pushUndo: false);
    }

    [RelayCommand]
    public void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Push(WorkspaceRepository.DeepClone(_ws));
        _ws = _redoStack.Pop();
        SyncSettingsToProperties();
        if (IsCoreRunning && !_isTestMode)
            WindowsSystemProxy.SetSystemProxy(_ws.Settings.SystemProxyEnabled, _ws.Settings.MixedPort);
        CanUndo = _undoStack.Count > 0;
        CanRedo = _redoStack.Count > 0;
        CommitMutation("已重做改动", pushUndo: false);
    }

    public void ShowToast(string message, string kind = "info")
    {
        CancellationToken token;
        lock (_toastLock)
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            _toastCts = new CancellationTokenSource();
            token = _toastCts.Token;
        }

        var accent = kind switch
        {
            "ok" => "#6EB596",
            "warn" => "#D9AB73",
            "error" => "#D95852",
            _ => "#E26D53"
        };

        PostUi(() =>
        {
            bool alreadyVisible = IsToastVisible;
            ToastAccentHex = accent;
            ToastMessage = message;
            IsToastVisible = true;
            if (alreadyVisible)
            {
                ToastPulse = true;
                _ = Task.Delay(170, token).ContinueWith(t =>
                {
                    if (!t.IsCanceled)
                        PostUi(() => ToastPulse = false);
                });
            }
            else
            {
                ToastPulse = false;
            }
        });

        _ = Task.Delay(2400, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            PostUi(() =>
            {
                IsToastVisible = false;
                ToastPulse = false;
            });
        });
    }

    // ──────────────────────────────────────────────────────────────────
    // Navigation & Mode Switching
    // ──────────────────────────────────────────────────────────────────
    [RelayCommand]
    public void SwitchTab(object? param)
    {
        if (param is null || !int.TryParse(param.ToString(), out int idx)) return;
        idx = Math.Clamp(idx, 0, 4);
        ActiveTabIndex = idx;
        if (idx == 3)
        {
            SyncConnectionFilterOptions();
            RebuildFilteredConnections();
        }
        else if (idx == 4)
        {
            FlushLogsToUi();
        }
        ActiveTabChanged?.Invoke(idx);
    }

    [RelayCommand]
    public async Task SetModeAsync(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        var normalized = mode.Trim().ToLowerInvariant();
        if (normalized == _ws.Settings.Mode) return;

        _ws.Settings.Mode = normalized;
        ActiveMode = normalized;
        IsGlobalMode = normalized == "global";
        _repo.Save(_ws);
        RebuildAllViews(recompile: true);

        if (IsCoreRunning)
        {
            await _mihomo.PatchModeAsync(_ws.Settings, normalized);
            await _mihomo.CloseAllConnectionsAsync(_ws.Settings);
        }

        ShowToast($"分流模式 // {normalized.ToUpperInvariant()}");
    }

    [RelayCommand]
    public async Task ToggleTransmitAsync()
    {
        if (IsCoreBusy) return;
        IsCoreBusy = true;
        try
        {
            if (IsCoreRunning || _mihomo.IsRunning)
            {
                bool hadTun = IsTunEnabled || IsTunRuntimeActive;
                TxButtonText = "正在停止...";
                _isIntentionalStopOrRestart = true;
                try
                {
                    if (SystemProxyEnabled || WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
                        await WindowsSystemProxy.SetSystemProxyAsync(false, _ws.Settings.MixedPort);
                    await _mihomo.StopAsync();
                    IsGameModeTunSuspended = false;
                    if (hadTun)
                        await Task.Run(WindowsSystemProxy.FlushDnsCache);
                }
                finally
                {
                    _isIntentionalStopOrRestart = false;
                }
                ShowToast("电波待机 // STANDBY");
                return;
            }

            if (!string.IsNullOrEmpty(_ws.Settings.TunStack) && !CanUseTunWithoutPrompt)
            {
                bool availNow = await _mihomo.IsCoreServiceAvailableAsync();
                if (availNow)
                {
                    IsServiceInstalled = true;
                }
                else
                {
                    var authorized = await InstallCoreServiceAsync();
                    if (!authorized)
                    {
                        ShowToast("未授权 TUN 后台服务，可在「05 系统」页切换为「仅端口」模式");
                        return;
                    }
                }
            }

            TxButtonText = "正在启动...";
            _isIntentionalStopOrRestart = true;
            try
            {
                bool suspendTun = ShouldSuspendTunForGameMode;
                var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, forceRestart: true, suspendTun: suspendTun);
                if (ok)
                {
                    IsGameModeTunSuspended = suspendTun;
                    if (SystemProxyEnabled)
                        await WindowsSystemProxy.SetSystemProxyAsync(true, _ws.Settings.MixedPort, _ws.Settings.SystemProxyBypass);
                    if (IsTunEnabled)
                        await Task.Run(WindowsSystemProxy.FlushDnsCache);
                    CoreRunningVisualChanged?.Invoke(true, true);
                }
                else
                {
                    IsCoreRunning = false;
                    IsTunRuntimeActive = false;
                    IsGameModeTunSuspended = false;
                    TxButtonText = "启动代理";
                    CoreStatusBadge = "待机";
                    if (!_isTestMode && WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
                        await WindowsSystemProxy.SetSystemProxyAsync(false, _ws.Settings.MixedPort);
                }
                ShowToast(suspendTun && ok
                    ? $"游戏模式生效中 ({ActiveGameProcessName}) · 已以系统代理模式启动并暂缓 TUN"
                    : msg);
            }
            finally
            {
                _isIntentionalStopOrRestart = false;
            }
        }
        finally
        {
            IsCoreBusy = false;
        }
    }

    // ──────────────────────────────────────────────────────────────────
    // Global Exit Picker (ONLY for GLOBAL mode!) & Pure DragDrop Evaluation
    // ──────────────────────────────────────────────────────────────────
    [RelayCommand]
    public void OpenGlobalExitPicker()
    {
        GlobalExitPickerItems.Clear();
        var cur = _ws.Settings.GlobalExitId ?? "";
        GlobalExitPickerItems.Add(new SelectablePickerItem
        {
            Id = "",
            Title = "跟随默认 (DIRECT)",
            Subtitle = "不强制覆盖 GLOBAL 出口",
            Badge = "DEFAULT",
            Section = "系统策略",
            IsSelected = string.IsNullOrEmpty(cur)
        });
        GlobalExitPickerItems.Add(new SelectablePickerItem
        {
            Id = "DIRECT",
            Title = "DIRECT 直连",
            Subtitle = "所有流量直接出站",
            Badge = "DIRECT",
            Section = "系统策略",
            IsSelected = cur == "DIRECT"
        });
        foreach (var g in _ws.Groups)
        {
            GlobalExitPickerItems.Add(new SelectablePickerItem
            {
                Id = g.Id,
                Title = g.Name,
                Subtitle = g.IsRelay ? $"链式代理 · {g.MemberIds.Count} 阶" : $"{g.TypeDisplayName} · {g.MemberIds.Count} 成员",
                Badge = g.TypeBadge,
                Section = "策略组",
                IsSelected = string.Equals(cur, g.Id, StringComparison.OrdinalIgnoreCase)
            });
        }
        foreach (var n in _ws.Nodes)
        {
            GlobalExitPickerItems.Add(new SelectablePickerItem
            {
                Id = n.Id,
                Title = n.Name,
                Subtitle = $"{n.Server}:{n.Port}",
                Badge = n.ProtocolBadge,
                Section = "节点",
                IsSelected = string.Equals(cur, n.Id, StringComparison.OrdinalIgnoreCase)
            });
        }
        IsGlobalExitPickerOpen = true;
    }

    [RelayCommand]
    public async Task SelectGlobalExitAsync(string? targetId)
    {
        IsGlobalExitPickerOpen = false;
        _ws.Settings.GlobalExitId = string.IsNullOrWhiteSpace(targetId) ? null : targetId;
        _repo.Save(_ws);
        RebuildAllViews(recompile: false);

        if (IsCoreRunning && !string.IsNullOrWhiteSpace(targetId) &&
            _lastCompiled.EntityIdToMihomoName.TryGetValue(targetId, out var mName))
        {
            await _mihomo.SelectGroupProxyAsync(_ws.Settings, "GLOBAL", mName);
        }
        ShowToast($"全局出口 → {ResolveEntityName(targetId ?? "DIRECT")}");
    }

    public DropCheckResult EvaluateMemberDropOnGroup(string memberId, string? fromGroupId, bool isGroup, bool isBuiltin, string targetGroupId) =>
        DragDropRules.EvaluateMemberDropOnGroup(_ws, memberId, fromGroupId, isGroup, isBuiltin, targetGroupId);

    public DropCheckResult EvaluateMemberDropOnNodePool(string? fromGroupId) =>
        DragDropRules.EvaluateMemberDropOnNodePool(_ws, fromGroupId);

    public DropCheckResult EvaluateRuleDropOnTarget(string ruleId, string targetId) =>
        DragDropRules.EvaluateRuleDropOnTarget(_ws, ruleId, targetId);

    public DropCheckResult EvaluateRuleReorder(string sourceRuleId, string targetRuleId) =>
        DragDropRules.EvaluateRuleReorder(_ws, sourceRuleId, targetRuleId);

    public void MoveBuiltinToGroup(string targetGroupId, string builtinId, string fromGroupId)
    {
        var check = EvaluateMemberDropOnGroup(builtinId, fromGroupId, isGroup: false, isBuiltin: true, targetGroupId);
        if (check.Verdict != DropVerdict.Accept)
        {
            if (check.Verdict == DropVerdict.Reject) ShowToast($"不可放入：{check.Message}");
            return;
        }
        var target = _ws.Groups.FirstOrDefault(g => g.Id == targetGroupId);
        if (target is null) return;

        PushUndoPoint();
        var src = _ws.Groups.FirstOrDefault(g => g.Id == fromGroupId);
        if (src is not null)
        {
            src.MemberIds.Remove(builtinId);
            if (string.Equals(src.SelectedMemberId, builtinId, StringComparison.OrdinalIgnoreCase))
                src.SelectedMemberId = src.MemberIds.FirstOrDefault();
        }
        target.MemberIds.Add(builtinId);
        CommitMutation($"已将 {builtinId} 移至「{target.Name}」");
    }

    // ──────────────────────────────────────────────────────────────────
    // Universal Signal Capture (Ctrl+K / +)
    // ──────────────────────────────────────────────────────────────────
    [RelayCommand]
    public void OpenImportModal()
    {
        RefreshImportGroupOptions();
        ImportTargetGroupId = "";
        ImportText = string.Empty;
        ImportDetectSummary = "等待信号输入 · 支持分享链接 / Base64 / Clash YAML / 订阅 URL / 规则集 URL";
        IsImportModalOpen = true;
    }

    [RelayCommand]
    public void CloseAllModals()
    {
        IsImportModalOpen = false;
        IsNodeModalOpen = false;
        IsGroupModalOpen = false;
        IsMemberPickerOpen = false;
        IsRuleModalOpen = false;
        IsOnlinePresetModalOpen = false;
        IsGeoModalOpen = false;
        IsExistingRulePickerOpen = false;
        IsGlobalExitPickerOpen = false;
        IsConnectionDetailOpen = false;
        IsUwpModalOpen = false;
        IsProcessPickerModalOpen = false;
        IsGameModeModalOpen = false;
    }

    partial void OnImportTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            ImportDetectSummary = "等待信号输入 · 支持分享链接 / Base64 / Clash YAML / 订阅 URL / 规则集 URL";
            return;
        }
        var preview = UniversalImportParser.ParseText(value);
        var parts = new List<string>();
        if (preview.Nodes.Count > 0) parts.Add($"{preview.Nodes.Count} 个节点");
        if (preview.DetectedSubscriptionUrls.Count > 0) parts.Add($"{preview.DetectedSubscriptionUrls.Count} 个订阅源");
        if (preview.DetectedRuleSetUrls.Count > 0) parts.Add($"{preview.DetectedRuleSetUrls.Count} 个规则集 URL");
        ImportDetectSummary = parts.Count > 0
            ? $"已识别：{string.Join(" · ", parts)}"
            : "未识别出有效链接（请检查 vless:// / vmess:// / hy2:// / https:// 前缀）";
    }

    [RelayCommand]
    public void FillSampleImport()
    {
        ImportText =
            "vless://77777777-8888-9999-aaaa-bbbbbbbbbbbb@osaka.signal.io:443?security=reality&sni=www.apple.com&pbk=SAMPLEKEY&flow=xtls-rprx-vision#大阪 · 难波微光\n" +
            "hy2://asya1986@london.signal.io:8443?sni=london.signal.io#伦敦 · 泰晤士雾雨";
    }

    [RelayCommand]
    public async Task ExecuteImportAsync()
    {
        if (string.IsNullOrWhiteSpace(ImportText) || IsImporting) return;
        IsImporting = true;
        try
        {
            var parsed = UniversalImportParser.ParseText(ImportText);
            int addedNodes = 0, updatedNodes = 0, addedSubs = 0, addedRuleSets = 0;
            var addedNodeIds = new List<string>();
            var newlyCreatedNodeIds = new List<string>();

            PushUndoPoint();

            foreach (var node in parsed.Nodes)
            {
                var (id, isNew) = UpsertNodeByFingerprint(node);
                addedNodeIds.Add(id);
                if (isNew)
                {
                    addedNodes++;
                    newlyCreatedNodeIds.Add(id);
                }
                else
                {
                    updatedNodes++;
                }
            }

            foreach (var subUrl in parsed.DetectedSubscriptionUrls)
            {
                var sub = _ws.Subscriptions.FirstOrDefault(s => string.Equals(s.Url, subUrl, StringComparison.OrdinalIgnoreCase));
                if (sub is null)
                {
                    sub = new SubscriptionSource
                    {
                        Name = Uri.TryCreate(subUrl, UriKind.Absolute, out var u) ? u.Host : "订阅源",
                        Url = subUrl
                    };
                    _ws.Subscriptions.Add(sub);
                    addedSubs++;
                }
                try
                {
                    var fetched = await _mihomo.FetchSubscriptionAsync(subUrl, sub.Id);
                    sub.LastUpdatedAt = DateTimeOffset.UtcNow;
                    sub.LastNodeCount = fetched.Nodes.Count;
                    sub.LastError = null;
                    foreach (var n in fetched.Nodes)
                    {
                        var (id, isNew) = UpsertNodeByFingerprint(n);
                        addedNodeIds.Add(id);
                        if (isNew)
                        {
                            addedNodes++;
                            newlyCreatedNodeIds.Add(id);
                        }
                        else
                        {
                            updatedNodes++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    sub.LastError = ex.Message;
                }
            }

            foreach (var rsUrl in parsed.DetectedRuleSetUrls)
            {
                var fileName = Path.GetFileNameWithoutExtension(Uri.TryCreate(rsUrl, UriKind.Absolute, out var u) ? u.AbsolutePath : "custom");
                var rs = new RuleSetSource
                {
                    Name = string.IsNullOrWhiteSpace(fileName) ? $"rs-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}" : fileName,
                    DisplayName = string.IsNullOrWhiteSpace(fileName) ? "在线规则集" : fileName,
                    Url = rsUrl,
                    Format = rsUrl.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase) ? RuleSetFormat.Mrs
                        : rsUrl.EndsWith(".list", StringComparison.OrdinalIgnoreCase) ? RuleSetFormat.Text
                        : RuleSetFormat.Yaml,
                    Behavior = rsUrl.EndsWith(".list", StringComparison.OrdinalIgnoreCase) ? RuleSetBehavior.Classical : RuleSetBehavior.Domain
                };
                _ws.RuleSets.Add(rs);
                _ws.Rules.Add(new RuleChip
                {
                    DisplayName = rs.DisplayName,
                    Kind = RuleKind.RuleSet,
                    Value = rs.Id,
                    TargetId = string.IsNullOrWhiteSpace(ImportTargetGroupId) ? _ws.Settings.DefaultGroupId : ImportTargetGroupId,
                    Priority = NextPriorityInZone(RuleZone.Online)
                });
                addedRuleSets++;
            }

            // If user picked a target strategy group, also append imported nodes to it!
            if (!string.IsNullOrWhiteSpace(ImportTargetGroupId) && addedNodeIds.Count > 0)
            {
                var targetGroup = _ws.Groups.FirstOrDefault(g => string.Equals(g.Id, ImportTargetGroupId, StringComparison.OrdinalIgnoreCase));
                if (targetGroup is not null)
                {
                    foreach (var nid in addedNodeIds)
                    {
                        if (!targetGroup.MemberIds.Contains(nid, StringComparer.OrdinalIgnoreCase))
                            targetGroup.MemberIds.Add(nid);
                    }
                }
            }

            var autoIncludedGroups = AutoIncludeNodesInEligibleGroups(newlyCreatedNodeIds);

            IsImportModalOpen = false;
            ImportText = string.Empty;

            var summaryParts = new List<string>();
            if (addedNodes > 0) summaryParts.Add($"新增 {addedNodes} 节点");
            if (updatedNodes > 0) summaryParts.Add($"更新 {updatedNodes} 节点");
            if (addedSubs > 0) summaryParts.Add($"{addedSubs} 订阅源");
            if (addedRuleSets > 0) summaryParts.Add($"{addedRuleSets} 规则集");
            if (autoIncludedGroups.Count > 0) summaryParts.Add($"自动加入「{string.Join("、", autoIncludedGroups)}」");

            CommitMutation(summaryParts.Count > 0 ? $"捕获成功 // {string.Join(" · ", summaryParts)}" : "未发现新增条目");
            if (addedNodeIds.Count > 0)
                ScheduleAutoTestNodes(addedNodeIds);
        }
        finally
        {
            IsImporting = false;
        }
    }

    public void ImportFromDroppedFile(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            OpenImportModal();
            ImportText = text;
            ShowToast($"已载入文件：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            ShowToast($"读取文件失败：{ex.Message}");
        }
    }

    private (string Id, bool IsNew) UpsertNodeByFingerprint(ProxyNode incoming)
    {
        var existing = _ws.Nodes.FirstOrDefault(n =>
            !string.IsNullOrEmpty(incoming.Fingerprint) &&
            string.Equals(n.Fingerprint, incoming.Fingerprint, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Name = incoming.Name;
            existing.Server = incoming.Server;
            existing.Port = incoming.Port;
            existing.Protocol = incoming.Protocol;
            existing.RawConfig = incoming.RawConfig;
            existing.RegionCode = incoming.RegionCode;
            existing.CityLabel = incoming.CityLabel;
            existing.UtcOffsetHours = incoming.UtcOffsetHours;
            existing.Latitude = incoming.Latitude;
            existing.Longitude = incoming.Longitude;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            existing.IsSample = false;
            return (existing.Id, false);
        }

        _ws.Nodes.Add(incoming);
        return (incoming.Id, true);
    }

    private List<string> AutoIncludeNodesInEligibleGroups(IEnumerable<string> newNodeIds)
    {
        var ids = newNodeIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ids.Count == 0) return [];

        var updatedGroupNames = new List<string>();
        foreach (var group in _ws.Groups.Where(g => g.EffectiveAutoIncludeNewNodes))
        {
            bool changed = false;
            foreach (var nid in ids)
            {
                if (!group.MemberIds.Contains(nid, StringComparer.OrdinalIgnoreCase))
                {
                    group.MemberIds.Add(nid);
                    changed = true;
                }
            }
            if (changed)
                updatedGroupNames.Add(group.Name);
        }
        return updatedGroupNames;
    }

    // ──────────────────────────────────────────────────────────────────
    // Node Pool CRUD & Delay Probing
    // ──────────────────────────────────────────────────────────────────
    partial void OnNodeSearchTextChanged(string value) => RebuildNodeList();
    partial void OnSelectedProtocolFilterChanged(string value) => RebuildNodeList();

    [RelayCommand]
    public void SetProtocolFilter(string proto) => SelectedProtocolFilter = proto;

    [RelayCommand]
    public void OpenNewNodeModal()
    {
        EditingNodeId = null;
        NodeModalTitle = "手动添加节点";
        NodeFormName = string.Empty;
        NodeFormProtocol = ProxyProtocol.Vless;
        NodeFormServer = string.Empty;
        NodeFormPort = "443";
        NodeFormCredential = string.Empty;
        NodeFormSni = string.Empty;
        NodeFormCipher = "auto";
        NodeFormNetwork = "tcp";
        NodeFormWsPath = string.Empty;
        NodeFormTls = true;
        NodeFormSkipCert = false;
        OnPropertyChanged(nameof(IsEditingExistingNode));
        IsNodeModalOpen = true;
    }

    [RelayCommand]
    public void OpenNodeEditor(string nodeId)
    {
        var node = _ws.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
        if (node is null) return;
        CloseAllModals();

        EditingNodeId = node.Id;
        NodeModalTitle = $"编辑节点 // {node.ProtocolBadge}";
        NodeFormName = node.Name;
        NodeFormProtocol = node.Protocol;
        NodeFormServer = node.Server;
        NodeFormPort = node.Port.ToString();

        if (node.Protocol == ProxyProtocol.Tuic)
        {
            var uuid = node.RawConfig.GetValueOrDefault("uuid")?.ToString() ?? string.Empty;
            var pass = node.RawConfig.GetValueOrDefault("password")?.ToString() ?? string.Empty;
            NodeFormCredential = string.IsNullOrEmpty(pass) ? uuid : $"{uuid}:{pass}";
        }
        else if (node.Protocol is ProxyProtocol.Socks5 or ProxyProtocol.Http)
        {
            var user = node.RawConfig.GetValueOrDefault("username")?.ToString() ?? string.Empty;
            var pass = node.RawConfig.GetValueOrDefault("password")?.ToString() ?? string.Empty;
            NodeFormCredential = string.IsNullOrEmpty(pass) ? user : $"{user}:{pass}";
        }
        else
        {
            NodeFormCredential = node.RawConfig.GetValueOrDefault("uuid")?.ToString()
                ?? node.RawConfig.GetValueOrDefault("password")?.ToString()
                ?? node.RawConfig.GetValueOrDefault("private-key")?.ToString()
                ?? string.Empty;
        }

        NodeFormSni = node.RawConfig.GetValueOrDefault("servername")?.ToString()
            ?? node.RawConfig.GetValueOrDefault("sni")?.ToString()
            ?? string.Empty;
        NodeFormCipher = node.RawConfig.GetValueOrDefault("cipher")?.ToString() ?? "auto";
        NodeFormNetwork = node.RawConfig.GetValueOrDefault("network")?.ToString() ?? "tcp";
        NodeFormTls = node.RawConfig.GetValueOrDefault("tls") is true;
        NodeFormSkipCert = node.RawConfig.GetValueOrDefault("skip-cert-verify") is true;
        NodeFormWsPath = string.Empty;
        if (node.RawConfig.GetValueOrDefault("ws-opts") is IDictionary<string, object?> ws &&
            ws.TryGetValue("path", out var wsP) && wsP is string p)
        {
            NodeFormWsPath = p;
        }
        else if (node.RawConfig.GetValueOrDefault("grpc-opts") is IDictionary<string, object?> grpc &&
                 grpc.TryGetValue("grpc-service-name", out var gSn) && gSn is string sn)
        {
            NodeFormWsPath = sn;
        }
        else if (node.RawConfig.GetValueOrDefault("h2-opts") is IDictionary<string, object?> h2 &&
                 h2.TryGetValue("path", out var h2P) && h2P is string hp)
        {
            NodeFormWsPath = hp;
        }

        OnPropertyChanged(nameof(IsEditingExistingNode));
        IsNodeModalOpen = true;
    }

    [RelayCommand]
    public void SaveNodeForm()
    {
        if (string.IsNullOrWhiteSpace(NodeFormServer))
        {
            ShowToast("请填写服务器地址");
            return;
        }
        if (!int.TryParse(NodeFormPort?.Trim(), out int port) || port is < 1 or > 65535)
        {
            ShowToast("端口必须为 1–65535 之间的整数");
            return;
        }
        PushUndoPoint();

        if (string.IsNullOrEmpty(EditingNodeId))
        {
            var built = UniversalImportParser.CreateManualNode(
                NodeFormName, NodeFormProtocol, NodeFormServer, port, NodeFormCredential,
                NodeFormSni, NodeFormCipher, NodeFormNetwork, NodeFormWsPath, NodeFormTls, NodeFormSkipCert);
            _ws.Nodes.Add(built);
            var autoGroups = AutoIncludeNodesInEligibleGroups([built.Id]);
            IsNodeModalOpen = false;
            var suffix = autoGroups.Count > 0 ? $"（已自动加入「{string.Join("、", autoGroups)}」）" : string.Empty;
            CommitMutation($"已添加节点 // {built.Name}{suffix}");
            ScheduleAutoTestNodes([built.Id]);
        }
        else
        {
            var existing = _ws.Nodes.FirstOrDefault(n => n.Id == EditingNodeId);
            string displayName = NodeFormName;
            bool endpointChanged = false;
            if (existing is not null)
            {
                var beforeSig = BuildNodeEndpointSignature(existing);
                UniversalImportParser.UpdateNodePreservingAdvancedConfig(
                    existing, NodeFormName, NodeFormProtocol, NodeFormServer, port, NodeFormCredential,
                    NodeFormSni, NodeFormCipher, NodeFormNetwork, NodeFormWsPath, NodeFormTls, NodeFormSkipCert);
                displayName = existing.Name;
                endpointChanged = !string.Equals(beforeSig, BuildNodeEndpointSignature(existing), StringComparison.Ordinal);
                if (endpointChanged)
                {
                    existing.LatencyMs = null;
                    existing.LatencyIsApprox = false;
                }
            }
            IsNodeModalOpen = false;
            CommitMutation($"已更新节点 // {displayName}");
            if (existing is not null && endpointChanged)
                ScheduleAutoTestNodes([existing.Id]);
        }
    }

    private static string BuildNodeEndpointSignature(ProxyNode node)
    {
        var sni = node.RawConfig.GetValueOrDefault("servername")?.ToString()
            ?? node.RawConfig.GetValueOrDefault("sni")?.ToString()
            ?? string.Empty;
        var net = node.RawConfig.GetValueOrDefault("network")?.ToString() ?? "tcp";
        var tls = node.RawConfig.GetValueOrDefault("tls") is true;
        var skip = node.RawConfig.GetValueOrDefault("skip-cert-verify") is true;
        var path = string.Empty;
        if (node.RawConfig.GetValueOrDefault("ws-opts") is IDictionary<string, object?> ws && ws.TryGetValue("path", out var wsP))
            path = wsP?.ToString() ?? string.Empty;
        else if (node.RawConfig.GetValueOrDefault("grpc-opts") is IDictionary<string, object?> grpc && grpc.TryGetValue("grpc-service-name", out var gSn))
            path = gSn?.ToString() ?? string.Empty;
        else if (node.RawConfig.GetValueOrDefault("h2-opts") is IDictionary<string, object?> h2 && h2.TryGetValue("path", out var h2P))
            path = h2P?.ToString() ?? string.Empty;
        return $"{node.Protocol}|{node.Server}|{node.Port}|{node.Fingerprint}|{sni}|{net}|{path}|{tls}|{skip}";
    }

    [RelayCommand]
    public void DeleteEditingNode()
    {
        if (string.IsNullOrEmpty(EditingNodeId)) return;
        var id = EditingNodeId;
        IsNodeModalOpen = false;
        DeleteNode(id);
    }

    [RelayCommand]
    public void DeleteNode(string nodeId)
    {
        var node = _ws.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is null) return;

        PushUndoPoint();
        _ws.Nodes.Remove(node);
        foreach (var g in _ws.Groups)
        {
            g.MemberIds.RemoveAll(m => string.Equals(m, nodeId, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(g.SelectedMemberId, nodeId, StringComparison.OrdinalIgnoreCase))
                g.SelectedMemberId = g.MemberIds.FirstOrDefault();
        }
        if (string.Equals(_ws.Settings.GlobalExitId, nodeId, StringComparison.OrdinalIgnoreCase))
            _ws.Settings.GlobalExitId = null;

        RemovePickerItemsById(nodeId);
        CommitMutation($"已删除节点 // {node.Name}");
    }

    private void RemovePickerItemsById(string entityId)
    {
        for (int i = MemberPickerItems.Count - 1; i >= 0; i--)
        {
            if (string.Equals(MemberPickerItems[i].Id, entityId, StringComparison.OrdinalIgnoreCase))
                MemberPickerItems.RemoveAt(i);
        }
        for (int i = GlobalExitPickerItems.Count - 1; i >= 0; i--)
        {
            if (string.Equals(GlobalExitPickerItems[i].Id, entityId, StringComparison.OrdinalIgnoreCase))
                GlobalExitPickerItems.RemoveAt(i);
        }
    }

    [RelayCommand]
    public async Task TestAllNodesAsync() => await TestNodesAsync(_ws.Nodes.ToList());

    [RelayCommand]
    public async Task TestSingleNodeAsync(string nodeId)
    {
        var node = _ws.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
        if (node is not null) await TestNodesAsync([node]);
    }

    [RelayCommand]
    public async Task TestGroupNodesAsync(string groupId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (grp is null) return;
        var nodes = grp.MemberIds
            .Select(id => _ws.Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase)))
            .Where(n => n is not null)
            .Cast<ProxyNode>()
            .ToList();
        if (nodes.Count == 0) { ShowToast("该组内暂无可测速节点", "warn"); return; }
        await TestNodesAsync(nodes);

        if (grp.IsRelay && IsCoreRunning &&
            _lastCompiled.RelayChainProxyNamesByGroupId.TryGetValue(grp.Id, out var chainNames) &&
            chainNames.Count >= 2)
        {
            var tailProxy = chainNames[^1];
            var (chainMs, _) = await _mihomo.ProbeProxyDelayAsync(_ws.Settings, tailProxy, timeoutMs: 6000);
            _relayChainLatencyByGroupId[grp.Id] = chainMs;

            bool allHopsIndividuallyOk = nodes.All(n => n.LatencyMs is > 0);
            var sniRisk = chainMs <= 0 && allHopsIndividuallyOk
                ? MihomoConfigCompiler.InspectRelaySniHijackRisk(_ws, grp.Id)
                : null;

            PostUi(() =>
            {
                var gvm = Groups.FirstOrDefault(g => string.Equals(g.Id, grp.Id, StringComparison.OrdinalIgnoreCase));
                if (gvm is not null)
                {
                    gvm.CurrentExitLabel = sniRisk is not null
                        ? $"疑似「{sniRisk.Hop1Name}」服务端开启 TLS SNI 覆盖，劫持了「{sniRisk.Hop2Name}」伪装域名 {sniRisk.CamouflageSni}（可点「反转」或在第一跳开 Route Only）"
                        : FormatRelayChainLatencyLabel(chainMs);
                }
            });

            if (chainMs > 0)
            {
                ShowToast($"链式全链路可用：{grp.Name} · {chainMs}ms", "ok");
            }
            else if (sniRisk is not null)
            {
                OnCoreLogReceived(
                    $"[DIAG] 链式组「{grp.Name}」单节点均正常但全链路超时：第一跳「{sniRisk.Hop1Name}」服务端疑似开启了 TLS Sniffing 目标覆盖（destOverride: tls 且未启用 routeOnly），" +
                    $"导致第二跳「{sniRisk.Hop2Name}」({sniRisk.Hop2Endpoint}) 的 REALITY 伪装 SNI「{sniRisk.CamouflageSni}」被劫持覆盖了真实落地 IP。" +
                    $"解决：① 在第一跳服务端（Xray/3x-ui）入站 Sniffing 勾选 Route Only（或 sing-box 关闭 sniff_override_destination）；② 或点击「反转」将无劫持节点放第一跳。");
                ShowToast($"疑似第一跳「{sniRisk.Hop1Name}」SNI 劫持导致链式超时（可点「反转」或查看系统日志）", "warn");
            }
            else
            {
                ShowToast($"链式全链路超时：{grp.Name}（单节点正常但中转到落地超时，可点「重置链路」）", "warn");
            }
        }
    }

    [RelayCommand]
    public async Task ReverseRelayGroupHopsAsync(string groupId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (grp is null || !grp.IsRelay || grp.MemberIds.Count < 2)
        {
            ShowToast("至少需要 2 阶节点才能反转链式顺序", "info");
            return;
        }

        PushUndoPoint();
        grp.MemberIds.Reverse();
        _relayChainLatencyByGroupId.Remove(grp.Id);
        CommitMutation($"已反转「{grp.Name}」链式顺序");

        if (IsCoreRunning)
        {
            try { await _lastReloadTask; } catch { /* ignore */ }
            await ResetRelayGroupConnectionsAsync(grp.Id);
        }
    }

    [RelayCommand]
    public async Task ResetRelayGroupConnectionsAsync(string groupId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (grp is null || !grp.IsRelay) return;

        if (!IsCoreRunning)
        {
            ShowToast("内核尚未启动，无需重置链路连接", "info");
            return;
        }

        var matchProxyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_lastCompiled.EntityIdToMihomoName.TryGetValue(grp.Id, out var grpMihomoName))
            matchProxyNames.Add(grpMihomoName);
        if (_lastCompiled.RelayChainProxyNamesByGroupId.TryGetValue(grp.Id, out var chainNames))
        {
            foreach (var name in chainNames)
                matchProxyNames.Add(name);
        }

        var staleIds = _activeConnections.Values
            .Where(c => c.Chains.Any(ch => matchProxyNames.Contains(ch)))
            .Select(c => c.Id)
            .ToList();

        int closedCount = 0;
        foreach (var id in staleIds)
        {
            if (await _mihomo.CloseConnectionAsync(_ws.Settings, id))
            {
                closedCount++;
                if (_activeConnections.Remove(id, out var removed))
                {
                    _closedConnections.Insert(0, removed with
                    {
                        IsClosed = true,
                        ClosedAt = DateTimeOffset.UtcNow,
                        UploadSpeedBytesPerSec = 0,
                        DownloadSpeedBytesPerSec = 0
                    });
                }
            }
        }

        if (closedCount > 0)
        {
            TrimClosedConnections();
            ActiveConnectionCount = _activeConnections.Count;
            ClosedConnectionCount = _closedConnections.Count;
            SyncConnectionFilterOptions();
            if (ActiveTabIndex == 3)
                RebuildFilteredConnections();
        }

        ShowToast(closedCount > 0
            ? $"已断开「{grp.Name}」{closedCount} 条旧连接，正在复测全链路..."
            : $"「{grp.Name}」无残留连接，正在复测全链路...", "info");

        await TestGroupNodesAsync(groupId);
    }

    private static string FormatRelayChainLatencyLabel(int chainMs) =>
        chainMs > 0
            ? $"全链路 {chainMs}ms"
            : "全链路超时（可点「重置链路」或检查中转到落地）";

    private void ScheduleAutoTestNodes(IEnumerable<string> nodeIds)
    {
        if (!AutoTestNewNodesEnabled || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return;

        var idSet = new HashSet<string>(nodeIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
        if (idSet.Count == 0) return;

        var targets = _ws.Nodes.Where(n => idSet.Contains(n.Id)).ToList();
        if (targets.Count == 0) return;

        _lastAutoTestTask = TestNodesAsync(targets, isAutoTest: true);
    }

    private bool IsNodeTesting(string nodeId)
    {
        lock (_testStateLock)
            return _testingNodeIds.Contains(nodeId);
    }

    private bool IsGroupTesting(ProxyGroup group)
    {
        lock (_testStateLock)
        {
            if (_testingNodeIds.Count == 0) return false;
            return group.MemberIds.Any(id => _testingNodeIds.Contains(id));
        }
    }

    private static string FormatChipLatencyText(ProxyNode node) => node.LatencyMs switch
    {
        < 0 => "超时",
        > 0 => node.LatencyIsApprox ? $"≈{node.LatencyMs}ms" : $"{node.LatencyMs}ms",
        _ => string.Empty
    };

    private async Task TestNodesAsync(List<ProxyNode> targets, bool isAutoTest = false)
    {
        if (targets.Count == 0 || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return;

        List<ProxyNode> batch;
        lock (_testStateLock)
        {
            batch = targets
                .Where(n => n is not null && _testingNodeIds.Add(n.Id))
                .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        if (batch.Count == 0)
        {
            if (!isAutoTest)
                ShowToast("所选节点正在测速中...", "info");
            return;
        }

        int done = 0;
        PostUi(() =>
        {
            IsTestingDelays = true;
            TestProgressText = batch.Count == 1 ? "测速中..." : $"测速 0/{batch.Count}";
            SyncTestingStatesToUi();
            RebuildHomeTelemetry();
        });

        try
        {
            if (IsCoreRunning)
            {
                var pendingReload = _lastReloadTask;
                if (!pendingReload.IsCompleted)
                    await pendingReload;
            }

            using var sem = new SemaphoreSlim(6);
            var tasks = batch.Select(async node =>
            {
                await sem.WaitAsync();
                int ms;
                bool approx;
                try
                {
                    _lastCompiled.EntityIdToMihomoName.TryGetValue(node.Id, out var mName);
                    if (NodeLatencyTesterOverride is { } tester)
                        (ms, approx) = await tester(_ws.Settings, node, mName, CancellationToken.None);
                    else
                        (ms, approx) = await _mihomo.TestNodeLatencyAsync(_ws.Settings, node, mName);
                }
                catch
                {
                    ms = -1;
                    approx = !IsCoreRunning;
                }
                finally
                {
                    sem.Release();
                }

                node.LatencyMs = ms;
                node.LatencyIsApprox = approx;

                bool anyTestingLeft;
                lock (_testStateLock)
                {
                    _testingNodeIds.Remove(node.Id);
                    anyTestingLeft = _testingNodeIds.Count > 0;
                }

                int cur = Interlocked.Increment(ref done);
                PostUi(() =>
                {
                    if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                        return;

                    ApplyNodeLatencyResultToUi(node);
                    TriggerNodeTestFlash(node.Id, ms > 0 ? "ok" : "fail");
                    if (batch.Count > 1 && anyTestingLeft)
                        TestProgressText = $"测速 {cur}/{batch.Count}";
                    RebuildHomeTelemetry();
                });
            });
            await Task.WhenAll(tasks);

            if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                return;

            _repo.Save(_ws);

            var batchIds = new HashSet<string>(batch.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
            bool affectsUrlTest = _ws.Groups.Any(g =>
                g.Type == ProxyGroupType.UrlTest &&
                g.MemberIds.Any(id => batchIds.Contains(id)));

            PostUi(() =>
            {
                if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                    return;

                if (affectsUrlTest)
                    RebuildGroupsBoard();
                else
                    SyncTestingStatesToUi();

                RebuildHomeTelemetry();
            });

            int okCount = batch.Count(n => n.LatencyMs is > 0);
            int failCount = batch.Count - okCount;
            bool anyApprox = batch.Any(n => n.LatencyMs is > 0 && n.LatencyIsApprox);

            if (batch.Count == 1)
            {
                var n = batch[0];
                if (n.LatencyMs is > 0)
                {
                    var msText = n.LatencyIsApprox ? $"≈{n.LatencyMs}ms (TCP 近似)" : $"{n.LatencyMs}ms";
                    ShowToast(isAutoTest ? $"新节点可用：{n.Name} · {msText}" : $"{n.Name} · {msText}", "ok");
                }
                else
                {
                    var failMsg = IsCoreRunning ? "代理测速超时" : "连接超时";
                    ShowToast(isAutoTest ? $"新节点{failMsg}：{n.Name}" : $"{n.Name} · {failMsg}", "warn");
                }
            }
            else
            {
                var prefix = isAutoTest ? "新节点测速完成" : "测速完成";
                var failPart = failCount > 0 ? $" · {failCount} 超时" : string.Empty;
                var approxPart = anyApprox ? " (≈ TCP 近似)" : string.Empty;
                ShowToast($"{prefix}：{okCount}/{batch.Count} 可用{failPart}{approxPart}", okCount > 0 ? "ok" : "warn");
            }
        }
        finally
        {
            bool stillTesting;
            lock (_testStateLock)
            {
                foreach (var node in batch)
                    _testingNodeIds.Remove(node.Id);
                stillTesting = _testingNodeIds.Count > 0;
            }

            PostUi(() =>
            {
                IsTestingDelays = stillTesting;
                if (!stillTesting)
                    TestProgressText = "全部测速";
                SyncTestingStatesToUi();
                RebuildHomeTelemetry();
            });
        }
    }

    private void SyncTestingStatesToUi()
    {
        foreach (var nvm in FilteredNodes)
            nvm.IsTesting = IsNodeTesting(nvm.Id);

        foreach (var gvm in Groups)
        {
            gvm.IsTesting = IsGroupTesting(gvm.Model);
            if (gvm.IsRelay)
            {
                foreach (var hop in gvm.RelayHops)
                    hop.IsTesting = IsNodeTesting(hop.NodeId);
            }
            else
            {
                foreach (var chip in gvm.Members)
                {
                    if (chip.IsNode)
                        chip.IsTesting = IsNodeTesting(chip.MemberId);
                }
            }
        }

        RelayLatencyVisualChanged?.Invoke();
    }

    private void ApplyNodeLatencyResultToUi(ProxyNode node)
    {
        foreach (var nvm in FilteredNodes)
        {
            if (string.Equals(nvm.Id, node.Id, StringComparison.OrdinalIgnoreCase))
            {
                nvm.IsTesting = IsNodeTesting(node.Id);
                nvm.RefreshLatency();
            }
        }

        var chipText = FormatChipLatencyText(node);
        bool isTimeout = node.LatencyMs is < 0;

        foreach (var gvm in Groups)
        {
            gvm.IsTesting = IsGroupTesting(gvm.Model);
            if (gvm.IsRelay)
            {
                foreach (var hop in gvm.RelayHops)
                {
                    if (string.Equals(hop.NodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        hop.IsTesting = IsNodeTesting(node.Id);
                        hop.IsTimeout = isTimeout;
                        hop.LatencyText = chipText;
                    }
                }
            }
            else
            {
                foreach (var chip in gvm.Members)
                {
                    if (chip.IsNode && string.Equals(chip.MemberId, node.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        chip.IsTesting = IsNodeTesting(node.Id);
                        chip.IsLatencyTimeout = isTimeout;
                        chip.LatencyText = chipText;
                    }
                }
            }
        }

        RelayLatencyVisualChanged?.Invoke();
    }

    private void TriggerNodeTestFlash(string nodeId, string state)
    {
        CancellationToken token;
        lock (_testStateLock)
        {
            if (_nodeFlashCts.TryGetValue(nodeId, out var prev))
            {
                prev.Cancel();
                prev.Dispose();
            }
            var cts = new CancellationTokenSource();
            _nodeFlashCts[nodeId] = cts;
            token = cts.Token;
        }

        foreach (var nvm in FilteredNodes)
        {
            if (string.Equals(nvm.Id, nodeId, StringComparison.OrdinalIgnoreCase))
                nvm.TestFlashState = state;
        }

        _ = Task.Delay(850, token).ContinueWith(t =>
        {
            if (t.IsCanceled || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                return;
            PostUi(() =>
            {
                foreach (var nvm in FilteredNodes)
                {
                    if (string.Equals(nvm.Id, nodeId, StringComparison.OrdinalIgnoreCase) &&
                        nvm.TestFlashState == state)
                    {
                        nvm.TestFlashState = string.Empty;
                    }
                }
            });
        });
    }

    // ──────────────────────────────────────────────────────────────────
    // Strategy Groups + Relay Blueprint Chain Operations (ClashAndroid HCI!)
    // ──────────────────────────────────────────────────────────────────
    partial void OnGroupFormTypeChanged(ProxyGroupType value)
    {
        OnPropertyChanged(nameof(IsCreatingNewNonRelayGroup));
        OnPropertyChanged(nameof(GroupFormSupportsAutoInclude));
        OnPropertyChanged(nameof(GroupFormNeedsUrlTest));
        if (string.IsNullOrEmpty(EditingGroupId))
            GroupFormAutoIncludeNewNodes = value == ProxyGroupType.UrlTest;
    }

    [RelayCommand]
    public void OpenNewGroupModal()
    {
        EditingGroupId = null;
        GroupModalTitle = "新建策略组";
        GroupFormName = string.Empty;
        GroupFormType = ProxyGroupType.Select;
        GroupFormWithDirect = true;
        GroupFormWithReject = false;
        GroupFormAutoIncludeNewNodes = false;
        GroupFormTestUrl = "https://www.gstatic.com/generate_204";
        GroupFormInterval = "300";
        OnPropertyChanged(nameof(IsCreatingNewNonRelayGroup));
        OnPropertyChanged(nameof(GroupFormSupportsAutoInclude));
        OnPropertyChanged(nameof(GroupFormNeedsUrlTest));
        IsGroupModalOpen = true;
    }

    [RelayCommand]
    public void OpenEditGroupModal(string groupId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == groupId);
        if (grp is null) return;
        CloseAllModals();
        EditingGroupId = grp.Id;
        GroupModalTitle = $"编辑策略组 // {grp.Name}";
        GroupFormName = grp.Name;
        GroupFormType = grp.Type;
        GroupFormAutoIncludeNewNodes = grp.EffectiveAutoIncludeNewNodes;
        GroupFormTestUrl = grp.TestUrl;
        GroupFormInterval = grp.IntervalSeconds.ToString();
        OnPropertyChanged(nameof(IsCreatingNewNonRelayGroup));
        OnPropertyChanged(nameof(GroupFormSupportsAutoInclude));
        OnPropertyChanged(nameof(GroupFormNeedsUrlTest));
        IsGroupModalOpen = true;
    }

    [RelayCommand]
    public void SaveGroupForm()
    {
        var name = GroupFormName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowToast("请输入策略组名称");
            return;
        }
        int interval = int.TryParse(GroupFormInterval, out var iv) && iv >= 30 ? iv : 300;
        PushUndoPoint();

        if (string.IsNullOrEmpty(EditingGroupId))
        {
            var accents = new[] { "#FF5E3A", "#F3B87E", "#8EC5D6", "#86C2A8" };
            var members = new List<string>();
            if (GroupFormType != ProxyGroupType.Relay)
            {
                if (GroupFormWithDirect) members.Add("DIRECT");
                if (GroupFormWithReject) members.Add("REJECT");
            }
            var grp = new ProxyGroup
            {
                Name = name,
                Type = GroupFormType,
                AccentHex = GroupFormType == ProxyGroupType.Relay ? "#FF5E3A" : accents[_ws.Groups.Count % accents.Length],
                MemberIds = members,
                SelectedMemberId = members.FirstOrDefault(),
                AutoIncludeNewNodes = GroupFormType == ProxyGroupType.Relay ? false : GroupFormAutoIncludeNewNodes,
                TestUrl = string.IsNullOrWhiteSpace(GroupFormTestUrl) ? "https://www.gstatic.com/generate_204" : GroupFormTestUrl.Trim(),
                IntervalSeconds = interval
            };
            _ws.Groups.Add(grp);
            IsGroupModalOpen = false;
            CommitMutation(grp.IsRelay ? $"已新建链式策略组 // {name}" : $"已新建策略组 // {name}");
        }
        else
        {
            var grp = _ws.Groups.FirstOrDefault(g => g.Id == EditingGroupId);
            if (grp is not null)
            {
                grp.Name = name;
                grp.Type = GroupFormType;
                grp.AutoIncludeNewNodes = grp.Type == ProxyGroupType.Relay ? false : GroupFormAutoIncludeNewNodes;
                grp.TestUrl = string.IsNullOrWhiteSpace(GroupFormTestUrl) ? "https://www.gstatic.com/generate_204" : GroupFormTestUrl.Trim();
                grp.IntervalSeconds = interval;
                if (grp.Type == ProxyGroupType.Relay)
                {
                    // Relay groups only contain proxy nodes (mirrors ClashAndroid)
                    var nodeIds = new HashSet<string>(_ws.Nodes.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
                    grp.MemberIds = grp.MemberIds.Where(m => nodeIds.Contains(m)).ToList();
                    grp.SelectedMemberId = null;
                    grp.AccentHex = "#FF5E3A";
                }
                else if (grp.Type == ProxyGroupType.Select && string.IsNullOrWhiteSpace(grp.SelectedMemberId))
                {
                    grp.SelectedMemberId = grp.MemberIds.FirstOrDefault();
                }
            }
            IsGroupModalOpen = false;
            CommitMutation($"已更新策略组 // {name}");
        }
    }

    [RelayCommand]
    public void DeleteGroup(string groupId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == groupId);
        if (grp is null) return;

        PushUndoPoint();
        _ws.Groups.Remove(grp);
        foreach (var other in _ws.Groups)
        {
            other.MemberIds.RemoveAll(m => string.Equals(m, groupId, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(other.SelectedMemberId, groupId, StringComparison.OrdinalIgnoreCase))
                other.SelectedMemberId = other.MemberIds.FirstOrDefault();
        }
        var fallback = _ws.Groups.FirstOrDefault()?.Id ?? "DIRECT";
        foreach (var rule in _ws.Rules.Where(r => string.Equals(r.TargetId, groupId, StringComparison.OrdinalIgnoreCase)))
            rule.TargetId = fallback;

        if (string.Equals(_ws.Settings.DefaultGroupId, groupId, StringComparison.OrdinalIgnoreCase))
            _ws.Settings.DefaultGroupId = fallback;
        if (string.Equals(_ws.Settings.GlobalExitId, groupId, StringComparison.OrdinalIgnoreCase))
            _ws.Settings.GlobalExitId = null;
        if (string.Equals(SelectedRuleTargetFilter, groupId, StringComparison.OrdinalIgnoreCase))
            SelectedRuleTargetFilter = "ALL";
        RemovePickerItemsById(groupId);

        CommitMutation($"已删除策略组 // {grp.Name}");
    }

    /// <summary>
    /// Click a member chip inside a `select` strategy group -> immediately switches active exit!
    /// </summary>
    [RelayCommand]
    public async Task SelectGroupMemberAsync(GroupMemberChipViewModel? chip)
    {
        if (chip is null) return;
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == chip.GroupId);
        if (grp is null) return;
        if (grp.Type != ProxyGroupType.Select)
        {
            ShowToast($"「{grp.Name}」为 {grp.TypeDisplayName} 组，由内核自动决定出口");
            return;
        }

        var prevMemberId = grp.SelectedMemberId;
        grp.SelectedMemberId = chip.MemberId;
        _repo.Save(_ws);

        // Update selected state IN-PLACE so RelayBlueprintChainControl and scroll position are NEVER recreated!
        var groupVm = Groups.FirstOrDefault(g => string.Equals(g.Id, grp.Id, StringComparison.OrdinalIgnoreCase));
        if (groupVm is not null)
        {
            foreach (var m in groupVm.Members)
                m.IsSelected = string.Equals(m.MemberId, chip.MemberId, StringComparison.OrdinalIgnoreCase);
            groupVm.CurrentExitLabel = $"当前 {chip.Label}";
        }
        RebuildHomeTelemetry();

        if (IsCoreRunning &&
            _lastCompiled.EntityIdToMihomoName.TryGetValue(grp.Id, out var gName) &&
            _lastCompiled.EntityIdToMihomoName.TryGetValue(chip.MemberId, out var mName))
        {
            await _mihomo.SelectGroupProxyAsync(_ws.Settings, gName, mName);
            if (!string.Equals(prevMemberId, chip.MemberId, StringComparison.OrdinalIgnoreCase))
            {
                // Close stalled/old connections pinned to the previous node so browsers switch immediately
                var closeTargets = new List<string> { gName };
                if (!string.IsNullOrWhiteSpace(prevMemberId) &&
                    _lastCompiled.RelayChainProxyNamesByGroupId.TryGetValue(prevMemberId, out var prevChain))
                {
                    closeTargets.AddRange(prevChain);
                }
                _ = _mihomo.CloseConnectionsByProxyNamesAsync(_ws.Settings, closeTargets);
            }
        }

        ShowToast($"「{grp.Name}」当前选中 → {chip.Label}");
    }

    public ProxyNode? FindNodeById(string nodeId) =>
        _ws.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));

    public ProxyGroup? FindGroupById(string groupId) =>
        _ws.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));

    public string? ExportNodeYaml(string nodeId)
    {
        var node = FindNodeById(nodeId);
        return node is null ? null : MihomoConfigCompiler.SerializeNodeYaml(node);
    }

    public IReadOnlyList<(string GroupId, string Name, string TypeBadge, bool IsRelay, bool AlreadyMember)> GetGroupsForNodeQuickAdd(string nodeId)
    {
        return _ws.Groups
            .Select(g => (
                g.Id,
                g.Name,
                g.TypeBadge,
                g.IsRelay,
                g.MemberIds.Any(m => string.Equals(m, nodeId, StringComparison.OrdinalIgnoreCase))))
            .ToList();
    }

    public void AddNodeToAnyGroup(string groupId, string nodeId)
    {
        var grp = FindGroupById(groupId);
        if (grp is null) return;
        if (grp.IsRelay)
            InsertNodeIntoRelay(groupId, nodeId, grp.MemberIds.Count);
        else
            AddNodeToGroup(groupId, nodeId, fromGroupId: null);
    }

    public void AddNodeToGroup(string groupId, string nodeId, string? fromGroupId = null)
    {
        var target = _ws.Groups.FirstOrDefault(g => g.Id == groupId);
        if (target is null) return;
        if (string.Equals(fromGroupId, groupId, StringComparison.OrdinalIgnoreCase)) return;

        if (target.MemberIds.Contains(nodeId))
        {
            ShowToast($"该节点已在「{target.Name}」里");
            return;
        }

        PushUndoPoint();
        if (!string.IsNullOrEmpty(fromGroupId))
        {
            var src = _ws.Groups.FirstOrDefault(g => g.Id == fromGroupId);
            if (src is not null)
            {
                src.MemberIds.Remove(nodeId);
                if (string.Equals(src.SelectedMemberId, nodeId, StringComparison.OrdinalIgnoreCase))
                    src.SelectedMemberId = src.MemberIds.FirstOrDefault();
            }
        }
        bool hadNoProxyBefore = target.Type == ProxyGroupType.Select &&
            !target.MemberIds.Any(id => id is not ("DIRECT" or "REJECT"));
        target.MemberIds.Add(nodeId);
        if (target.Type == ProxyGroupType.Select &&
            (string.IsNullOrEmpty(target.SelectedMemberId) ||
             (hadNoProxyBefore && target.SelectedMemberId is "DIRECT" or "REJECT")))
        {
            target.SelectedMemberId = nodeId;
        }

        CommitMutation(fromGroupId is null
            ? $"已加入「{target.Name}」"
            : $"已移至「{target.Name}」");
    }

    public void MoveNestedGroupToGroup(string targetGroupId, string memberGroupId, string fromGroupId)
    {
        var target = _ws.Groups.FirstOrDefault(g => g.Id == targetGroupId);
        if (target is null) return;
        if (target.Type != ProxyGroupType.Select)
        {
            ShowToast("只有手动选择组 (SELECT) 可以嵌套其他策略组");
            return;
        }
        if (MihomoConfigCompiler.WouldCreateGroupCycle(_ws, targetGroupId, memberGroupId))
        {
            ShowToast("阻断：策略组不能直接或间接循环引用自己");
            return;
        }
        if (target.MemberIds.Contains(memberGroupId))
        {
            ShowToast($"该策略组已在「{target.Name}」里");
            return;
        }

        PushUndoPoint();
        var src = _ws.Groups.FirstOrDefault(g => g.Id == fromGroupId);
        src?.MemberIds.Remove(memberGroupId);
        target.MemberIds.Add(memberGroupId);
        CommitMutation($"已将策略组移至「{target.Name}」");
    }

    [RelayCommand]
    public void RemoveMember(GroupMemberChipViewModel? chip)
    {
        if (chip is not null) RemoveMemberFromGroup(chip.GroupId, chip.MemberId);
    }

    public void SyncGlobeNow()
    {
        var (_, _, hops) = MihomoConfigCompiler.ResolveActiveGlobeRoute(_ws);
        GlobeTopologyChanged?.Invoke(_ws.Nodes, hops);
        CoreRunningVisualChanged?.Invoke(IsCoreRunning, false);
    }

    public void RemoveMemberFromGroup(string groupId, string memberId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == groupId);
        if (grp is null || !grp.MemberIds.Contains(memberId)) return;

        PushUndoPoint();
        grp.MemberIds.Remove(memberId);
        if (string.Equals(grp.SelectedMemberId, memberId, StringComparison.OrdinalIgnoreCase))
            grp.SelectedMemberId = grp.MemberIds.FirstOrDefault();

        CommitMutation($"已从「{grp.Name}」移出");
    }

    // Relay Blueprint Chain specific operations!
    public void InsertNodeIntoRelay(string groupId, string nodeId, int insertIndex)
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == groupId && g.Type == ProxyGroupType.Relay);
        if (grp is null) return;
        if (grp.MemberIds.Contains(nodeId))
        {
            ShowToast($"该节点已在链式组「{grp.Name}」中");
            return;
        }

        PushUndoPoint();
        int idx = Math.Clamp(insertIndex, 0, grp.MemberIds.Count);
        grp.MemberIds.Insert(idx, nodeId);
        CommitMutation($"已插入「{grp.Name}」第 {idx + 1:D2} 阶");
    }

    public void ReorderRelayHop(string groupId, int fromIndex, int toIndex)
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == groupId && g.Type == ProxyGroupType.Relay);
        if (grp is null) return;
        if (fromIndex < 0 || fromIndex >= grp.MemberIds.Count || toIndex < 0 || toIndex >= grp.MemberIds.Count || fromIndex == toIndex)
            return;

        PushUndoPoint();
        var id = grp.MemberIds[fromIndex];
        grp.MemberIds.RemoveAt(fromIndex);
        grp.MemberIds.Insert(toIndex, id);
        CommitMutation($"链式顺序已更新 // {grp.Name}");
    }

    // Multi-Select Member Picker (ClashAndroid NodePickerSheet HCI!)
    public void OpenMemberPicker(string groupId)
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == groupId);
        if (grp is null) return;

        MemberPickerGroupId = grp.Id;
        MemberPickerTitle = grp.IsRelay ? $"为链式代理「{grp.Name}」添加一阶" : $"为「{grp.Name}」添加成员";
        MemberPickerSubtitle = grp.IsRelay ? "链式代理仅支持添加节点（按勾选顺序接入链尾）" : "可多选节点、策略组或系统策略";
        MemberPickerItems.Clear();

        foreach (var n in _ws.Nodes)
        {
            bool alreadyAdded = grp.MemberIds.Contains(n.Id);
            MemberPickerItems.Add(new SelectablePickerItem
            {
                Id = n.Id,
                Title = n.Name,
                Subtitle = $"{n.Server}:{n.Port}",
                Badge = n.ProtocolBadge,
                Section = "节点",
                AlreadyAdded = alreadyAdded,
                IsSelected = alreadyAdded
            });
        }

        if (!grp.IsRelay && grp.Type == ProxyGroupType.Select)
        {
            foreach (var other in _ws.Groups)
            {
                if (other.Id == grp.Id || MihomoConfigCompiler.WouldCreateGroupCycle(_ws, grp.Id, other.Id))
                    continue;
                bool alreadyAdded = grp.MemberIds.Contains(other.Id);
                MemberPickerItems.Add(new SelectablePickerItem
                {
                    Id = other.Id,
                    Title = other.Name,
                    Subtitle = other.IsRelay ? $"链式代理 · {other.MemberIds.Count} 阶" : $"{other.TypeDisplayName} · {other.MemberIds.Count} 成员",
                    Badge = other.TypeBadge,
                    Section = "策略组",
                    AlreadyAdded = alreadyAdded,
                    IsSelected = alreadyAdded
                });
            }
        }

        if (!grp.IsRelay)
        {
            foreach (var b in new[] { ("DIRECT", "直连出站"), ("REJECT", "拒绝拦截") })
            {
                bool alreadyAdded = grp.MemberIds.Contains(b.Item1);
                MemberPickerItems.Add(new SelectablePickerItem
                {
                    Id = b.Item1,
                    Title = b.Item1,
                    Subtitle = b.Item2,
                    Badge = "SYSTEM",
                    Section = "系统策略",
                    AlreadyAdded = alreadyAdded,
                    IsSelected = alreadyAdded
                });
            }
        }

        IsMemberPickerOpen = true;
    }

    [RelayCommand]
    public void ConfirmMemberPicker()
    {
        var grp = _ws.Groups.FirstOrDefault(g => g.Id == MemberPickerGroupId);
        var added = MemberPickerItems.Where(i => i.IsSelected && !i.AlreadyAdded).ToList();
        var removed = MemberPickerItems.Where(i => !i.IsSelected && i.AlreadyAdded).ToList();
        IsMemberPickerOpen = false;
        if (grp is null || (added.Count == 0 && removed.Count == 0)) return;

        PushUndoPoint();
        bool hadNoProxyBefore = grp.Type == ProxyGroupType.Select &&
            !grp.MemberIds.Any(id => id is not ("DIRECT" or "REJECT"));
        string? firstNonBuiltinPicked = null;

        foreach (var item in removed)
            grp.MemberIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));

        foreach (var item in added)
        {
            if (!grp.MemberIds.Contains(item.Id))
            {
                grp.MemberIds.Add(item.Id);
                if (firstNonBuiltinPicked is null && item.Id is not ("DIRECT" or "REJECT"))
                    firstNonBuiltinPicked = item.Id;
            }
        }

        if (grp.Type == ProxyGroupType.Select)
        {
            if (!string.IsNullOrEmpty(grp.SelectedMemberId) && !grp.MemberIds.Contains(grp.SelectedMemberId))
                grp.SelectedMemberId = null;

            if (firstNonBuiltinPicked is not null &&
                (string.IsNullOrEmpty(grp.SelectedMemberId) ||
                 (hadNoProxyBefore && grp.SelectedMemberId is "DIRECT" or "REJECT")))
            {
                grp.SelectedMemberId = firstNonBuiltinPicked;
            }
            else if (string.IsNullOrEmpty(grp.SelectedMemberId))
            {
                grp.SelectedMemberId = grp.MemberIds.FirstOrDefault();
            }
        }

        var msg = (added.Count, removed.Count) switch
        {
            (> 0, > 0) => $"已更新「{grp.Name}」：新增 {added.Count} 项，移出 {removed.Count} 项",
            (> 0, 0) => $"已加入 {added.Count} 项至「{grp.Name}」",
            _ => $"已从「{grp.Name}」移出 {removed.Count} 项"
        };
        CommitMutation(msg);
    }

    public void RememberGroupRulesExpanded(string targetId, bool expanded) =>
        _groupRulesExpandedMap[targetId] = expanded;

    // ──────────────────────────────────────────────────────────────────
    // Rules Workbench (4-Zone Priority + Drag-to-Target + Online / GEO Presets)
    // ──────────────────────────────────────────────────────────────────
    partial void OnRuleSearchTextChanged(string value) => RebuildRulesView();

    [RelayCommand]
    public void SelectRuleTargetFilter(string targetId)
    {
        SelectedRuleTargetFilter = targetId;
        RebuildRulesView();
    }

    [RelayCommand]
    public void ToggleZone(string zoneKey)
    {
        switch (zoneKey)
        {
            case "Local": LocalZoneOpen = !LocalZoneOpen; break;
            case "Online": OnlineZoneOpen = !OnlineZoneOpen; break;
            case "Geo": GeoZoneOpen = !GeoZoneOpen; break;
            case "Terminal": TerminalZoneOpen = !TerminalZoneOpen; break;
        }
    }

    public void RetargetRule(string ruleId, string newTargetId)
    {
        var rule = _ws.Rules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null || string.Equals(rule.TargetId, newTargetId, StringComparison.OrdinalIgnoreCase)) return;

        PushUndoPoint();
        rule.TargetId = newTargetId;
        CommitMutation($"规则已切至 → {ResolveEntityName(newTargetId)}");
    }

    public void ReorderRuleInZone(string sourceRuleId, string targetRuleId)
    {
        var src = _ws.Rules.FirstOrDefault(r => r.Id == sourceRuleId);
        var dst = _ws.Rules.FirstOrDefault(r => r.Id == targetRuleId);
        if (src is null || dst is null || src.Id == dst.Id || src.Zone != dst.Zone || src.Zone == RuleZone.Terminal)
            return;

        PushUndoPoint();
        var zoneList = _ws.Rules.Where(r => r.Zone == src.Zone).OrderBy(r => r.Priority).ToList();
        int fromIdx = zoneList.IndexOf(src);
        int toIdx = zoneList.IndexOf(dst);
        if (fromIdx < 0 || toIdx < 0) return;

        zoneList.RemoveAt(fromIdx);
        zoneList.Insert(toIdx, src);
        for (int i = 0; i < zoneList.Count; i++)
            zoneList[i].Priority = (i + 1) * 10;

        CommitMutation("已调整规则匹配优先级");
    }

    [RelayCommand]
    public void NudgeRuleUp(string ruleId) => NudgeRule(ruleId, -1);

    [RelayCommand]
    public void NudgeRuleDown(string ruleId) => NudgeRule(ruleId, +1);

    private void NudgeRule(string ruleId, int delta)
    {
        var rule = _ws.Rules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null || rule.Zone == RuleZone.Terminal) return;

        var zoneList = _ws.Rules.Where(r => r.Zone == rule.Zone).OrderBy(r => r.Priority).ToList();
        int idx = zoneList.IndexOf(rule);
        int swapIdx = idx + delta;
        if (idx < 0 || swapIdx < 0 || swapIdx >= zoneList.Count) return;

        PushUndoPoint();
        (zoneList[idx], zoneList[swapIdx]) = (zoneList[swapIdx], zoneList[idx]);
        for (int i = 0; i < zoneList.Count; i++)
            zoneList[i].Priority = (i + 1) * 10;
        CommitMutation("已更新规则顺序");
    }

    [RelayCommand]
    public void OpenNewRuleModal(string? presetTargetId = null)
    {
        RefreshRuleFormTargets();
        EditingRuleId = null;
        RuleModalTitle = "新建分流规则";
        RuleFormKind = RuleKind.DomainSuffix;
        RuleFormValue = string.Empty;
        RuleFormLabel = string.Empty;
        SelectedRuleRunningProcess = null;
        RuleFormProcessSearchQuery = string.Empty;
        RuleFormTargetId = string.IsNullOrWhiteSpace(presetTargetId)
            ? (SelectedRuleTargetFilter != "ALL" ? SelectedRuleTargetFilter : _ws.Settings.DefaultGroupId)
            : presetTargetId;
        RuleFormNoResolve = false;
        OnPropertyChanged(nameof(IsEditingExistingRule));
        OnPropertyChanged(nameof(CanEditRuleMatcher));
        OnPropertyChanged(nameof(IsRuleFormProcessName));
        OnPropertyChanged(nameof(RuleFormValueWatermark));
        OnPropertyChanged(nameof(ReadOnlyRuleSummary));
        IsRuleModalOpen = true;
    }

    [RelayCommand]
    public void OpenEditRuleModal(string ruleId)
    {
        var rule = _ws.Rules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null) return;
        RefreshRuleFormTargets();
        EditingRuleId = rule.Id;
        RuleModalTitle = rule.Kind == RuleKind.Match ? "修改兜底目标 (MATCH)" : $"编辑规则 // {rule.KindBadge}";
        RuleFormKind = rule.Kind;
        SelectedRuleRunningProcess = null;
        RuleFormProcessSearchQuery = string.Empty;
        RuleFormValue = rule.Value;
        RuleFormLabel = rule.DisplayName;
        RuleFormTargetId = rule.TargetId;
        RuleFormNoResolve = rule.NoResolve;
        OnPropertyChanged(nameof(IsEditingExistingRule));
        OnPropertyChanged(nameof(CanEditRuleMatcher));
        OnPropertyChanged(nameof(IsRuleFormProcessName));
        OnPropertyChanged(nameof(RuleFormValueWatermark));
        OnPropertyChanged(nameof(ReadOnlyRuleSummary));
        if (RuleFormKind == RuleKind.ProcessName)
            RefreshRuleFormRunningProcesses();
        IsRuleModalOpen = true;
    }

    [RelayCommand]
    public void RefreshRuleFormRunningProcesses()
    {
        SelectedRuleRunningProcess = null;
        _allRuleFormRunningProcesses.Clear();
        _allRuleFormRunningProcesses.AddRange(EnumerateRunningExeProcessNames());
        ApplyRuleFormProcessFilter();
    }

    private void ApplyRuleFormProcessFilter()
    {
        var q = (RuleFormProcessSearchQuery ?? string.Empty).Trim();
        RuleFormRunningProcesses.Clear();
        IEnumerable<string> src = _allRuleFormRunningProcesses;
        if (!string.IsNullOrEmpty(q))
            src = src.Where(p => p.Contains(q, StringComparison.OrdinalIgnoreCase));
        foreach (var name in src)
            RuleFormRunningProcesses.Add(name);
    }

    [RelayCommand]
    public void SaveRuleForm()
    {
        var sanitizedValue = (RuleFormValue ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (RuleFormKind != RuleKind.Match && RuleFormKind != RuleKind.RuleSet)
        {
            if (string.IsNullOrWhiteSpace(sanitizedValue))
            {
                ShowToast("请填写规则匹配内容（如 openai.com 或 192.168.0.0/16）");
                return;
            }

            var prefix = new RuleChip { Kind = RuleFormKind }.KindBadge + ",";
            if (sanitizedValue.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                sanitizedValue = sanitizedValue[prefix.Length..].Trim();

            if (RuleFormKind != RuleKind.DomainRegex && sanitizedValue.Contains(','))
            {
                ShowToast("规则匹配内容不能包含逗号或额外规则前缀（只需填写域名/IP/进程名）");
                return;
            }
            if (string.IsNullOrWhiteSpace(sanitizedValue))
            {
                ShowToast("请填写有效的规则匹配内容");
                return;
            }
            RuleFormValue = sanitizedValue;
        }

        var safeTargetId = string.IsNullOrWhiteSpace(RuleFormTargetId) ? _ws.Settings.DefaultGroupId : RuleFormTargetId;

        PushUndoPoint();
        if (string.IsNullOrEmpty(EditingRuleId))
        {
            var newRule = new RuleChip
            {
                Kind = RuleFormKind,
                Value = sanitizedValue,
                DisplayName = string.IsNullOrWhiteSpace(RuleFormLabel) ? sanitizedValue : RuleFormLabel.Trim(),
                TargetId = safeTargetId,
                NoResolve = RuleFormNoResolve
            };
            // Insert at TOP of its priority zone cleanly and renumber to prevent priority collisions
            var zonePeers = _ws.Rules.Where(r => r.Zone == newRule.Zone).OrderBy(r => r.Priority).ToList();
            zonePeers.Insert(0, newRule);
            for (int i = 0; i < zonePeers.Count; i++)
                zonePeers[i].Priority = (i + 1) * 10;
            _ws.Rules.Add(newRule);
            IsRuleModalOpen = false;
            CommitMutation($"已添加规则 // {newRule.DisplayName}");
        }
        else
        {
            var existing = _ws.Rules.FirstOrDefault(r => r.Id == EditingRuleId);
            if (existing is not null)
            {
                if (existing.Kind != RuleKind.Match && existing.Kind != RuleKind.RuleSet)
                {
                    existing.Kind = RuleFormKind;
                    existing.Value = sanitizedValue;
                }
                if (!string.IsNullOrWhiteSpace(RuleFormLabel))
                    existing.DisplayName = RuleFormLabel.Trim();
                existing.TargetId = safeTargetId;
                existing.NoResolve = RuleFormNoResolve;
            }
            IsRuleModalOpen = false;
            CommitMutation("规则已更新");
        }
    }

    [RelayCommand]
    public void DeleteRule(string ruleId)
    {
        var rule = _ws.Rules.FirstOrDefault(r => r.Id == ruleId);
        if (rule is null || rule.Kind == RuleKind.Match) return;

        PushUndoPoint();
        _ws.Rules.Remove(rule);

        // Clean up orphaned online RuleSetSource so preset can be re-imported cleanly!
        if (rule.Kind == RuleKind.RuleSet &&
            !_ws.Rules.Any(r => r.Kind == RuleKind.RuleSet && string.Equals(r.Value, rule.Value, StringComparison.OrdinalIgnoreCase)))
        {
            _ws.RuleSets.RemoveAll(rs => string.Equals(rs.Id, rule.Value, StringComparison.OrdinalIgnoreCase));
        }

        IsRuleModalOpen = false;
        CommitMutation($"已删除规则 // {rule.DisplayName}");
    }

    [RelayCommand]
    public void OpenExistingRulePicker(string targetId)
    {
        ExistingRulePickerTargetId = targetId;
        ExistingRulePickerTitle = $"添加已有规则至「{ResolveEntityName(targetId)}」";
        ExistingRulePickerItems.Clear();

        foreach (var r in _ws.Rules.OrderBy(x => (int)x.Zone).ThenBy(x => x.Priority))
        {
            if (string.Equals(r.TargetId, targetId, StringComparison.OrdinalIgnoreCase)) continue;
            ExistingRulePickerItems.Add(new SelectablePickerItem
            {
                Id = r.Id,
                Title = string.IsNullOrWhiteSpace(r.DisplayName) ? r.Value : r.DisplayName,
                Subtitle = $"当前目标：{ResolveEntityName(r.TargetId)}",
                Badge = r.KindBadge,
                Section = r.Zone.ToString()
            });
        }
        IsExistingRulePickerOpen = true;
    }

    [RelayCommand]
    public void ConfirmExistingRulePicker()
    {
        var picked = ExistingRulePickerItems.Where(i => i.IsSelected).ToList();
        IsExistingRulePickerOpen = false;
        if (picked.Count == 0) return;

        PushUndoPoint();
        foreach (var item in picked)
        {
            var r = _ws.Rules.FirstOrDefault(x => x.Id == item.Id);
            if (r is not null) r.TargetId = ExistingRulePickerTargetId;
        }
        CommitMutation($"已将 {picked.Count} 条规则挂至「{ResolveEntityName(ExistingRulePickerTargetId)}」");
    }

    // Online RuleSet Presets Modal (6 Built-in Sources + Dedicated Custom URL Tab)
    [RelayCommand]
    public void OpenOnlinePresetModal()
    {
        RefreshRuleFormTargets();
        _selectedOnlinePresetIds.Clear();
        _removedOnlinePresetIds.Clear();
        OnlinePresetSearchQuery = string.Empty;
        OnlineCustomUrl = string.Empty;
        OnlineCustomName = string.Empty;
        OnlineCustomBehavior = "AUTO";
        OnlinePresetFilter = "MetaCubeX .MRS";
        OnlinePresetTargetId = _ws.Settings.DefaultGroupId;
        SelectedOnlinePresetTarget = RuleFormTargets.FirstOrDefault(t => string.Equals(t.Id, OnlinePresetTargetId, StringComparison.OrdinalIgnoreCase))
            ?? RuleFormTargets.FirstOrDefault();
        if (SelectedOnlinePresetTarget is not null)
            OnlinePresetTargetId = SelectedOnlinePresetTarget.Id;
        RebuildOnlinePresetList();
        NotifyOnlinePresetSelectionSummary();
        IsOnlinePresetModalOpen = true;
    }

    [RelayCommand]
    public void SetOnlinePresetFilter(string source)
    {
        SyncVisibleOnlinePresetSelections();
        OnlinePresetFilter = string.IsNullOrWhiteSpace(source) ? "MetaCubeX .MRS" : source;
        RebuildOnlinePresetList();
        NotifyOnlinePresetSelectionSummary();
    }

    [RelayCommand]
    public void ApplyQuickThirdPartyPreset(string key)
    {
        switch ((key ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "anti-ad":
                OnlineCustomUrl = "https://anti-ad.net/clash.yaml";
                OnlineCustomName = "anti-AD 全量广告拦截";
                OnlineCustomBehavior = "DOMAIN";
                break;
            case "anti-ad-gh":
                OnlineCustomUrl = "https://raw.githubusercontent.com/privacy-protection-tools/anti-AD/master/anti-ad-clash.yaml";
                OnlineCustomName = "anti-AD (GitHub 镜像)";
                OnlineCustomBehavior = "DOMAIN";
                break;
            case "clear":
                OnlineCustomUrl = string.Empty;
                OnlineCustomName = string.Empty;
                OnlineCustomBehavior = "AUTO";
                break;
        }
    }

    private void SyncVisibleOnlinePresetSelections()
    {
        foreach (var item in OnlinePresetItems)
        {
            if (item.AlreadyAdded)
            {
                if (!item.IsSelected)
                    _removedOnlinePresetIds.Add(item.Id);
                else
                    _removedOnlinePresetIds.Remove(item.Id);
            }
            else
            {
                if (item.IsSelected)
                    _selectedOnlinePresetIds.Add(item.Id);
                else
                    _selectedOnlinePresetIds.Remove(item.Id);
            }
        }
    }

    private void RebuildOnlinePresetList()
    {
        SyncVisibleOnlinePresetSelections();
        OnlinePresetItems.Clear();
        if (IsOnlineCustomTab)
            return;

        var existingIds = new HashSet<string>(_ws.RuleSets.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var q = (OnlinePresetSearchQuery ?? string.Empty).Trim();

        foreach (var p in RulePresetCatalog.OnlinePresets)
        {
            if (OnlinePresetFilter != "ALL" && !string.Equals(p.SourceGroup, OnlinePresetFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(q) &&
                !p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !p.Description.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !p.SourceGroup.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool alreadyAdded = existingIds.Contains(p.Id);
            var item = new SelectablePickerItem
            {
                Id = p.Id,
                Title = p.DisplayName,
                Subtitle = p.Description,
                Badge = $"{p.Behavior.ToString().ToUpperInvariant()} · {p.Format.ToString().ToUpperInvariant()}",
                Section = p.SourceGroup,
                AlreadyAdded = alreadyAdded,
                IsSelected = alreadyAdded
                    ? !_removedOnlinePresetIds.Contains(p.Id)
                    : _selectedOnlinePresetIds.Contains(p.Id)
            };
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(SelectablePickerItem.IsSelected))
                {
                    if (item.AlreadyAdded)
                    {
                        if (!item.IsSelected)
                            _removedOnlinePresetIds.Add(item.Id);
                        else
                            _removedOnlinePresetIds.Remove(item.Id);
                    }
                    else
                    {
                        if (item.IsSelected)
                            _selectedOnlinePresetIds.Add(item.Id);
                        else
                            _selectedOnlinePresetIds.Remove(item.Id);
                    }
                    NotifyOnlinePresetSelectionSummary();
                }
            };
            OnlinePresetItems.Add(item);
        }
    }

    [RelayCommand]
    public async Task ConfirmOnlinePresetsAsync()
    {
        SyncVisibleOnlinePresetSelections();
        var existingIds = new HashSet<string>(_ws.RuleSets.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var chosenIds = _selectedOnlinePresetIds
            .Where(id => !existingIds.Contains(id))
            .ToList();
        var removedIds = _removedOnlinePresetIds
            .Where(id => existingIds.Contains(id))
            .ToList();
        var customUrl = OnlineCustomUrl.Trim();
        var customName = OnlineCustomName.Trim();
        var customBehaviorKey = OnlineCustomBehavior;
        var fallbackTarget = SelectedOnlinePresetTarget?.Id
            ?? (string.IsNullOrWhiteSpace(OnlinePresetTargetId) ? _ws.Settings.DefaultGroupId : OnlinePresetTargetId);
        IsOnlinePresetModalOpen = false;

        if (chosenIds.Count == 0 && removedIds.Count == 0 && string.IsNullOrWhiteSpace(customUrl)) return;

        PushUndoPoint();
        var addedSources = new List<RuleSetSource>();

        foreach (var rid in removedIds)
        {
            _ws.Rules.RemoveAll(r => r.Kind == RuleKind.RuleSet && string.Equals(r.Value, rid, StringComparison.OrdinalIgnoreCase));
            _ws.RuleSets.RemoveAll(rs => string.Equals(rs.Id, rid, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var presetId in chosenIds)
        {
            var preset = RulePresetCatalog.OnlinePresets.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
            if (preset is null) continue;
            var rs = RulePresetCatalog.ToRuleSetSource(preset);
            _ws.RuleSets.Add(rs);
            addedSources.Add(rs);

            string target = preset.DefaultTargetHint == "@proxy" ? fallbackTarget : preset.DefaultTargetHint;
            _ws.Rules.Add(new RuleChip
            {
                DisplayName = rs.DisplayName,
                Kind = RuleKind.RuleSet,
                Value = rs.Id,
                TargetId = target,
                Priority = NextPriorityInZone(RuleZone.Online)
            });
        }

        if (!string.IsNullOrWhiteSpace(customUrl) && Uri.TryCreate(customUrl, UriKind.Absolute, out var u))
        {
            var fileName = Path.GetFileNameWithoutExtension(u.AbsolutePath);
            var safeInternalName = string.IsNullOrWhiteSpace(fileName)
                ? $"custom-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"
                : fileName;
            var displayName = string.IsNullOrWhiteSpace(customName) ? safeInternalName : customName;

            var format = customUrl.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase) ? RuleSetFormat.Mrs
                : customUrl.EndsWith(".list", StringComparison.OrdinalIgnoreCase) ? RuleSetFormat.Text
                : RuleSetFormat.Yaml;

            var behavior = customBehaviorKey.ToUpperInvariant() switch
            {
                "DOMAIN" => RuleSetBehavior.Domain,
                "IPCIDR" => RuleSetBehavior.IpCidr,
                "CLASSICAL" => RuleSetBehavior.Classical,
                _ => customUrl.EndsWith(".list", StringComparison.OrdinalIgnoreCase)
                    ? RuleSetBehavior.Classical
                    : (fileName.Contains("cidr", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith("ip", StringComparison.OrdinalIgnoreCase))
                        ? RuleSetBehavior.IpCidr
                        : RuleSetBehavior.Domain
            };

            var rs = new RuleSetSource
            {
                Name = safeInternalName,
                DisplayName = displayName,
                Url = customUrl,
                Format = format,
                Behavior = behavior,
                SourceTag = "自定义第三方",
                Description = $"第三方规则集 · {behavior.ToString().ToUpperInvariant()}",
                IsBuiltInPreset = false
            };
            _ws.RuleSets.Add(rs);
            addedSources.Add(rs);
            _ws.Rules.Add(new RuleChip
            {
                DisplayName = rs.DisplayName,
                Kind = RuleKind.RuleSet,
                Value = rs.Id,
                TargetId = fallbackTarget,
                Priority = NextPriorityInZone(RuleZone.Online)
            });
        }

        _selectedOnlinePresetIds.Clear();
        _removedOnlinePresetIds.Clear();

        if (addedSources.Count == 0)
        {
            CommitMutation($"已移除 {removedIds.Count} 个在线规则集");
            return;
        }

        var summary = removedIds.Count > 0
            ? $"已新增 {addedSources.Count} 个、移除 {removedIds.Count} 个在线规则集，正在后台拉取缓存..."
            : $"已导入 {addedSources.Count} 个在线规则集，正在后台拉取缓存...";
        CommitMutation(summary);

        // Kick off online cache fetch right away
        await RefreshRuleSetsAsync(addedSources);
    }

    [RelayCommand]
    public async Task RefreshAllRuleSetsAsync() => await RefreshRuleSetsAsync(_ws.RuleSets.ToList());

    [RelayCommand]
    public async Task RefreshSingleRuleSetAsync(string? ruleSetId)
    {
        if (string.IsNullOrWhiteSpace(ruleSetId)) return;
        var rs = _ws.RuleSets.FirstOrDefault(r => r.Id == ruleSetId);
        if (rs is not null) await RefreshRuleSetsAsync([rs]);
    }

    private async Task RefreshRuleSetsAsync(List<RuleSetSource> targets, bool silent = false)
    {
        if (IsUpdatingRuleSets || targets.Count == 0) return;
        IsUpdatingRuleSets = true;
        int okCount = 0;
        try
        {
            using var sem = new SemaphoreSlim(4);
            var tasks = targets.Select(async rs =>
            {
                await sem.WaitAsync();
                try
                {
                    var (ok, _, _) = await _mihomo.UpdateRuleSetOnlineAsync(rs, _ws.Settings);
                    if (ok) Interlocked.Increment(ref okCount);
                }
                finally { sem.Release(); }
            });
            await Task.WhenAll(tasks);

            _repo.Save(_ws);
            RebuildAllViews(recompile: true);
            if (IsCoreRunning && okCount > 0)
                _ = ReloadCoreSafeAsync();

            if (!silent)
            {
                ShowToast(okCount == targets.Count
                    ? $"在线规则集已更新：{okCount} 个"
                    : $"规则集更新：成功 {okCount} / {targets.Count}");
            }
        }
        finally
        {
            IsUpdatingRuleSets = false;
        }
    }

    // GEO Categorized Importer Modal
    [RelayCommand]
    public void OpenGeoModal()
    {
        RefreshRuleFormTargets();
        _selectedGeoKeys.Clear();
        _removedGeoKeys.Clear();
        GeoTargetId = _ws.Settings.DefaultGroupId;
        GeoCustomCode = string.Empty;
        GeoCategoryFilter = "ALL";
        RebuildGeoPresetList();
        IsGeoModalOpen = true;
    }

    [RelayCommand]
    public void SetGeoCategoryFilter(string cat)
    {
        SyncVisibleGeoSelections();
        GeoCategoryFilter = cat;
        RebuildGeoPresetList();
    }

    private void SyncVisibleGeoSelections()
    {
        foreach (var item in GeoPresetItems)
        {
            if (item.AlreadyAdded)
            {
                if (!item.IsSelected) _removedGeoKeys.Add(item.Id);
                else _removedGeoKeys.Remove(item.Id);
            }
            else
            {
                if (item.IsSelected) _selectedGeoKeys.Add(item.Id);
                else _selectedGeoKeys.Remove(item.Id);
            }
        }
    }

    private void RebuildGeoPresetList()
    {
        SyncVisibleGeoSelections();
        var existing = new HashSet<string>(
            _ws.Rules.Where(r => r.Kind is RuleKind.GeoSite or RuleKind.GeoIp)
                .Select(r => $"{r.Kind}:{r.Value}"),
            StringComparer.OrdinalIgnoreCase);

        GeoPresetItems.Clear();
        foreach (var p in RulePresetCatalog.GeoPresets)
        {
            if (GeoCategoryFilter != "ALL" && !string.Equals(p.Category, GeoCategoryFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            var key = $"{p.Kind}:{p.Code}";
            bool alreadyAdded = existing.Contains(key);
            var item = new SelectablePickerItem
            {
                Id = key,
                Title = p.Label,
                Subtitle = $"{p.Kind.ToString().ToUpperInvariant()},{p.Code} · {p.Description}",
                Badge = p.Category,
                Section = p.Category,
                AlreadyAdded = alreadyAdded,
                IsSelected = alreadyAdded
                    ? !_removedGeoKeys.Contains(key)
                    : _selectedGeoKeys.Contains(key)
            };
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(SelectablePickerItem.IsSelected))
                {
                    if (item.AlreadyAdded)
                    {
                        if (!item.IsSelected) _removedGeoKeys.Add(item.Id);
                        else _removedGeoKeys.Remove(item.Id);
                    }
                    else
                    {
                        if (item.IsSelected) _selectedGeoKeys.Add(item.Id);
                        else _selectedGeoKeys.Remove(item.Id);
                    }
                }
            };
            GeoPresetItems.Add(item);
        }
    }

    [RelayCommand]
    public void ConfirmGeoPresets()
    {
        SyncVisibleGeoSelections();
        var existing = new HashSet<string>(
            _ws.Rules.Where(r => r.Kind is RuleKind.GeoSite or RuleKind.GeoIp)
                .Select(r => $"{r.Kind}:{r.Value}"),
            StringComparer.OrdinalIgnoreCase);
        var chosenKeys = _selectedGeoKeys.Where(k => !existing.Contains(k)).ToList();
        var removedKeys = _removedGeoKeys.Where(k => existing.Contains(k)).ToList();
        var custom = GeoCustomCode.Trim().ToLowerInvariant();
        IsGeoModalOpen = false;
        if (chosenKeys.Count == 0 && removedKeys.Count == 0 && string.IsNullOrWhiteSpace(custom)) return;

        PushUndoPoint();
        var fallbackTarget = string.IsNullOrWhiteSpace(GeoTargetId) ? _ws.Settings.DefaultGroupId : GeoTargetId;
        int added = 0;
        int removed = 0;

        if (removedKeys.Count > 0)
        {
            var removeSet = new HashSet<string>(removedKeys, StringComparer.OrdinalIgnoreCase);
            removed = _ws.Rules.RemoveAll(r =>
                r.Kind is RuleKind.GeoSite or RuleKind.GeoIp &&
                removeSet.Contains($"{r.Kind}:{r.Value}"));
        }

        foreach (var key in chosenKeys)
        {
            var preset = RulePresetCatalog.GeoPresets.FirstOrDefault(p => string.Equals($"{p.Kind}:{p.Code}", key, StringComparison.OrdinalIgnoreCase));
            if (preset is null) continue;
            string target = preset.DefaultTargetHint == "@proxy" ? fallbackTarget : preset.DefaultTargetHint;
            _ws.Rules.Add(new RuleChip
            {
                DisplayName = preset.Label,
                Kind = preset.Kind,
                Value = preset.Code,
                TargetId = target,
                NoResolve = preset.Kind == RuleKind.GeoIp && !string.Equals(preset.Code, "cn", StringComparison.OrdinalIgnoreCase),
                Priority = NextPriorityInZone(RuleZone.Geo)
            });
            added++;
        }

        if (!string.IsNullOrWhiteSpace(custom))
        {
            _ws.Rules.Add(new RuleChip
            {
                DisplayName = $"GEOSITE · {custom}",
                Kind = RuleKind.GeoSite,
                Value = custom,
                TargetId = fallbackTarget,
                Priority = NextPriorityInZone(RuleZone.Geo)
            });
            added++;
        }

        _selectedGeoKeys.Clear();
        _removedGeoKeys.Clear();

        var msg = (added, removed) switch
        {
            (> 0, > 0) => $"已新增 {added} 条、移除 {removed} 条 GEO 离线规则",
            (> 0, 0) => $"已添加 {added} 条 GEO 离线规则",
            _ => $"已移除 {removed} 条 GEO 离线规则"
        };
        CommitMutation(msg);
    }

    [RelayCommand]
    public void RunRouteTrace()
    {
        if (string.IsNullOrWhiteSpace(RouteTraceQuery)) return;
        var res = MihomoConfigCompiler.TraceRoute(_ws, RouteTraceQuery);
        RouteTraceResultText = $"TRACE [{res.Query}]  →  {string.Join("  →  ", res.HopDescriptions)}";
        HasRouteTraceResult = true;
    }

    // ──────────────────────────────────────────────────────────────────
    // System Settings & Subscriptions
    // ──────────────────────────────────────────────────────────────────
    partial void OnSystemProxyEnabledChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.SystemProxyEnabled == value) return;
        _ws.Settings.SystemProxyEnabled = value;
        _repo.Save(_ws);
        if (IsCoreRunning)
        {
            var ok = WindowsSystemProxy.SetSystemProxy(value, _ws.Settings.MixedPort, _ws.Settings.SystemProxyBypass);
            ShowToast(ok ? (value ? $"系统代理已开启 · 127.0.0.1:{_ws.Settings.MixedPort}" : "系统代理已关闭") : "修改系统代理失败");
        }
        else
        {
            ShowToast(value ? $"系统代理已就绪：点击「发射信号」后自动启用 (:{_ws.Settings.MixedPort})" : "已关闭启动时自动设置系统代理");
        }
    }

    partial void OnSystemProxyGuardEnabledChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.SystemProxyGuardEnabled == value) return;
        _ws.Settings.SystemProxyGuardEnabled = value;
        _repo.Save(_ws);
        ShowToast(value
            ? "系统代理守护已开启（防止加速器/其他软件改写系统代理）"
            : "系统代理守护已关闭");
    }

    partial void OnUwpSearchQueryChanged(string value) => ApplyUwpFilter();

    partial void OnProcessSearchQueryChanged(string value) => ApplyProcessFilter();

    partial void OnGameModeProcessSearchQueryChanged(string value) => ApplyGameModeProcessFilter();

    private void StartSystemProxyGuardLoop()
    {
        try { _proxyGuardCts?.Cancel(); } catch { /* ignore */ }
        _proxyGuardCts?.Dispose();
        _proxyGuardCts = new CancellationTokenSource();
        var ct = _proxyGuardCts.Token;

        _ = Task.Run(async () =>
        {
            var lastTickUtc = DateTimeOffset.UtcNow;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                        break;

                    var nowUtc = DateTimeOffset.UtcNow;
                    var elapsed = nowUtc - lastTickUtc;
                    lastTickUtc = nowUtc;

                    // Belt-and-suspenders standby detection: if a 5s timer took >30s wall-clock, Windows slept/froze
                    if (elapsed > TimeSpan.FromSeconds(30) &&
                        (IsCoreRunning || _mihomo.IsRunning) &&
                        !IsCoreBusy &&
                        !_isIntentionalStopOrRestart)
                    {
                        ScheduleSystemNetworkRecovery("检测到系统休眠/挂起恢复", forceRestartTun: true);
                    }

                    if ((IsCoreRunning || _mihomo.IsRunning) &&
                        SystemProxyEnabled &&
                        SystemProxyGuardEnabled &&
                        !IsCoreBusy &&
                        !_isIntentionalStopOrRestart)
                    {
                        int port = _ws.Settings.MixedPort;
                        string bypass = _ws.Settings.SystemProxyBypass;
                        if (WindowsSystemProxy.EnsureSystemProxyActive(port, bypass))
                        {
                            OnCoreLogReceived($"[GUARD] 检测到系统代理被外部程序清空或修改，已自动恢复至 127.0.0.1:{port}");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on Dispose
            }
        }, ct);
    }

    [RelayCommand]
    public void ApplyBypassProcesses()
    {
        var tokens = (BypassProcessesText ?? string.Empty)
            .Split([',', ';', '，', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var normalized = MihomoConfigCompiler.NormalizeBypassProcessList(tokens);

        _ws.Settings.BypassProcessNames = normalized;
        BypassProcessesText = string.Join(", ", normalized);
        CommitMutation(
            normalized.Count > 0
                ? $"已应用 {normalized.Count} 个进程直连白名单（将交由游戏加速器/直连处理）"
                : "已清空进程直连白名单",
            pushUndo: false);
    }

    partial void OnAutoGameModeEnabledChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.AutoGameModeEnabled == value) return;
        _ws.Settings.AutoGameModeEnabled = value;
        _repo.Save(_ws);
        OnPropertyChanged(nameof(GameModeHomePillText));
        OnPropertyChanged(nameof(GameModeStatusText));

        if (!value)
        {
            lock (_gameModeLock)
                _gameModeTracker.Reset();
            _gameModeUserOverrodeTun = false;
            IsGameModeActive = false;
            ActiveGameProcessName = string.Empty;
            _ = ReconcileGameModeTunAsync("已关闭游戏模式自动检测，正在恢复 TUN 虚拟网卡");
            ShowToast("已关闭游戏模式自动检测");
        }
        else
        {
            TriggerImmediateGameModeScan();
            ShowToast("游戏模式自动检测已开启（名单内游戏启动时将自动暂停 TUN）");
        }
    }

    partial void OnGameModePauseTunChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.GameModePauseTun == value) return;
        _ws.Settings.GameModePauseTun = value;
        _repo.Save(_ws);
        OnPropertyChanged(nameof(ShouldSuspendTunForGameMode));
        OnPropertyChanged(nameof(GameModeStatusText));

        if (IsGameModeActive && (IsCoreRunning || _mihomo.IsRunning))
        {
            _ = ReconcileGameModeTunAsync(value
                ? $"游戏模式生效中 ({ActiveGameProcessName})，正在自动暂停 TUN 虚拟网卡"
                : "已取消游戏时自动暂停 TUN，正在恢复 TUN 虚拟网卡");
        }

        ShowToast(value
            ? "游戏模式开启时将自动暂停 TUN 虚拟网卡（保留系统代理）"
            : "游戏模式开启时将保持 TUN 虚拟网卡运行");
    }

    [RelayCommand]
    public void OpenGameModeModal()
    {
        CloseAllModals();
        GameModeManualProcessInput = string.Empty;
        GameModeProcessSearchQuery = string.Empty;
        SyncGameModeProcessChips();
        RefreshGameModeRunningProcesses();
        IsGameModeModalOpen = true;
    }

    [RelayCommand]
    public void RefreshGameModeRunningProcesses()
    {
        var watchedSet = new HashSet<string>(
            GameModeDetector.NormalizeProcessNames(_ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames]),
            StringComparer.OrdinalIgnoreCase);

        _allGameModeRunningProcesses.Clear();
        foreach (var name in EnumerateRunningExeProcessNames())
        {
            _allGameModeRunningProcesses.Add(new RunningProcessItemViewModel
            {
                ProcessName = name,
                IsBypassed = watchedSet.Contains(name)
            });
        }
        ApplyGameModeProcessFilter();
    }

    private void ApplyGameModeProcessFilter()
    {
        var q = (GameModeProcessSearchQuery ?? string.Empty).Trim();
        GameModeRunningProcesses.Clear();
        IEnumerable<RunningProcessItemViewModel> src = _allGameModeRunningProcesses;
        if (!string.IsNullOrEmpty(q))
            src = src.Where(p => p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase));

        foreach (var item in src.OrderByDescending(x => x.IsBypassed).ThenBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase))
            GameModeRunningProcesses.Add(item);
    }

    private void SyncGameModeProcessChips()
    {
        var list = GameModeDetector.NormalizeProcessNames(
            _ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames]);
        _ws.Settings.GameModeProcessNames = list;
        GameModeProcessesText = string.Join(", ", list);

        GameModeProcessChips.Clear();
        foreach (var item in list)
            GameModeProcessChips.Add(item);

        var set = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        foreach (var proc in _allGameModeRunningProcesses)
            proc.IsBypassed = set.Contains(proc.ProcessName);
        if (_allGameModeRunningProcesses.Count > 0)
            ApplyGameModeProcessFilter();

        OnPropertyChanged(nameof(GameModeWatchedCountText));
        OnPropertyChanged(nameof(GameModeStatusText));
        OnPropertyChanged(nameof(GameModeHomePillText));
        OnPropertyChanged(nameof(IsSelectedConnectionInGameMode));
        OnPropertyChanged(nameof(SelectedConnectionGameModeButtonText));
    }

    [RelayCommand]
    public void AddGameModeManualProcess()
    {
        var raw = (GameModeManualProcessInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            ShowToast("请输入游戏进程名（例如 S1Game-Win64-Shipping.exe）", "warn");
            return;
        }

        var tokens = raw.Split([',', ';', '，', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var toAdd = GameModeDetector.NormalizeProcessNames(tokens);
        if (toAdd.Count == 0) return;

        var current = GameModeDetector.NormalizeProcessNames(_ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames]);
        var merged = GameModeDetector.NormalizeProcessNames(current.Concat(toAdd));
        int addedCount = merged.Count - current.Count;

        _ws.Settings.GameModeProcessNames = merged;
        GameModeManualProcessInput = string.Empty;
        _repo.Save(_ws);
        SyncGameModeProcessChips();
        TriggerImmediateGameModeScan();
        ShowToast(
            addedCount > 0
                ? $"已加入游戏模式：{string.Join(", ", toAdd)}（启动时将自动跳过 AsyaWave 虚拟网卡）"
                : "该进程已在游戏模式名单中",
            addedCount > 0 ? "ok" : "info");
    }

    [RelayCommand]
    public void RemoveGameModeProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        var current = GameModeDetector.NormalizeProcessNames(_ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames]);
        int removed = current.RemoveAll(p => string.Equals(p, processName, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;

        _ws.Settings.GameModeProcessNames = current;
        _repo.Save(_ws);
        SyncGameModeProcessChips();
        TriggerImmediateGameModeScan();
        ShowToast($"已从游戏模式移除：{processName}", "info");
    }

    [RelayCommand]
    public void ToggleGameModeRunningProcess(RunningProcessItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.ProcessName)) return;
        var current = GameModeDetector.NormalizeProcessNames(_ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames]);
        bool added;
        if (current.Any(p => string.Equals(p, item.ProcessName, StringComparison.OrdinalIgnoreCase)))
        {
            current.RemoveAll(p => string.Equals(p, item.ProcessName, StringComparison.OrdinalIgnoreCase));
            added = false;
        }
        else
        {
            current.Add(item.ProcessName);
            added = true;
        }

        _ws.Settings.GameModeProcessNames = current;
        _repo.Save(_ws);
        SyncGameModeProcessChips();
        TriggerImmediateGameModeScan();
        ShowToast(
            added
                ? $"已加入游戏模式：{item.ProcessName}（将跳过 AsyaWave 虚拟网卡）"
                : $"已移出游戏模式：{item.ProcessName}",
            added ? "ok" : "info");
    }

    [RelayCommand]
    public void ApplyGameModeProcesses()
    {
        var tokens = (GameModeProcessesText ?? string.Empty)
            .Split([',', ';', '，', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var normalized = GameModeDetector.NormalizeProcessNames(tokens);

        _ws.Settings.GameModeProcessNames = normalized;
        _repo.Save(_ws);
        SyncGameModeProcessChips();
        TriggerImmediateGameModeScan();
        ShowToast(
            normalized.Count > 0
                ? $"已保存 {normalized.Count} 个游戏模式自动检测进程"
                : "已清空游戏模式检测进程列表",
            "ok");
    }

    [RelayCommand]
    public void ResetDefaultGameModeProcesses()
    {
        var defaults = GameModeDetector.DefaultGameProcessNames.ToList();
        _ws.Settings.GameModeProcessNames = defaults;
        _repo.Save(_ws);
        SyncGameModeProcessChips();
        TriggerImmediateGameModeScan();
        ShowToast($"已恢复默认游戏检测列表（共 {defaults.Count} 项，含 LOL / 命运扳机 / Valorant / CS2 等）", "ok");
    }

    [RelayCommand]
    public async Task ExitGameModeManuallyAsync()
    {
        if (!IsGameModeActive) return;
        lock (_gameModeLock)
            _gameModeTracker.SuppressUntilAllExit(DateTimeOffset.UtcNow);
        _gameModeUserOverrodeTun = false;
        IsGameModeActive = false;
        ActiveGameProcessName = string.Empty;
        OnCoreLogReceived("[GAME MODE] 已手动退出当前游戏模式（本次游戏完全关闭前不会重复自动切入）。");
        await ReconcileGameModeTunAsync("已手动退出游戏模式，正在恢复 TUN 虚拟网卡");
        ShowToast("已手动退出游戏模式", "info");
    }

    private void StartGameModeMonitorLoop()
    {
        try { _gameModeCts?.Cancel(); } catch { /* ignore */ }
        _gameModeCts?.Dispose();
        _gameModeCts = new CancellationTokenSource();
        var ct = _gameModeCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1800, ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                        break;

                    if (AutoGameModeEnabled)
                    {
                        var running = GameModeDetector.SnapshotRunningProcessNames();
                        await ProcessGameModeTickAsync(running, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                    }

                    await Task.Delay(4000, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on Dispose
            }
            catch
            {
                // Isolate background game monitor
            }
        }, ct);
    }

    private void TriggerImmediateGameModeScan()
    {
        if (_isTestMode || !AutoGameModeEnabled || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var running = GameModeDetector.SnapshotRunningProcessNames();
                await ProcessGameModeTickAsync(running, DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Isolate manual refresh scan
            }
        });
    }

    internal Task ProcessGameModeTickForTestAsync(IEnumerable<string> runningProcessNames, DateTimeOffset utcNow) =>
        ProcessGameModeTickAsync(runningProcessNames, utcNow, CancellationToken.None);

    private async Task ProcessGameModeTickAsync(
        IEnumerable<string> runningProcessNames,
        DateTimeOffset utcNow,
        CancellationToken ct)
    {
        if (!AutoGameModeEnabled)
            return;

        var watched = _ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames];
        var matched = GameModeDetector.MatchRunningGameProcess(runningProcessNames, watched);
        GameModeEvaluation eval;
        lock (_gameModeLock)
            eval = _gameModeTracker.Evaluate(matched, utcNow);

        await InvokeUiAsync(async () =>
        {
            if (ct.IsCancellationRequested || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                return;

            if (eval.ExitedNow)
                _gameModeUserOverrodeTun = false;

            IsGameModeActive = eval.IsActive;
            ActiveGameProcessName = eval.ActiveProcessName ?? string.Empty;

            if (eval.EnteredNow)
            {
                OnCoreLogReceived($"[GAME MODE] 检测到游戏进程 {eval.ActiveProcessName}，已自动进入游戏模式（暂停后台 3D 渲染与激进超时重建）。");
            }
            else if (eval.ExitedNow)
            {
                OnCoreLogReceived("[GAME MODE] 游戏进程已全部退出，退出游戏模式。");
            }

            if ((IsCoreRunning || _mihomo.IsRunning) &&
                !IsCoreBusy &&
                !_isIntentionalStopOrRestart &&
                ShouldSuspendTunForGameMode != IsGameModeTunSuspended)
            {
                var reason = ShouldSuspendTunForGameMode
                    ? $"检测到游戏 {ActiveGameProcessName}，正在自动暂停 TUN 虚拟网卡（保留系统代理）"
                    : "游戏已退出，正在自动恢复 TUN 虚拟网卡";
                await ReconcileGameModeTunAsync(reason);
            }
        }).ConfigureAwait(false);
    }

    private async Task ReconcileGameModeTunAsync(string logReason)
    {
        bool targetSuspend = ShouldSuspendTunForGameMode;
        if ((!IsCoreRunning && !_mihomo.IsRunning) || targetSuspend == IsGameModeTunSuspended)
            return;
        if (IsCoreBusy || _isIntentionalStopOrRestart)
            return;

        if (_isTestMode)
        {
            IsGameModeTunSuspended = targetSuspend;
            OnCoreLogReceived($"[GAME MODE] {logReason}");
            return;
        }

        IsCoreBusy = true;
        _isIntentionalStopOrRestart = true;
        try
        {
            OnCoreLogReceived($"[GAME MODE] {logReason}...");
            var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, forceRestart: true, suspendTun: targetSuspend);
            if (ok)
            {
                IsGameModeTunSuspended = targetSuspend;
                if (SystemProxyEnabled)
                    await WindowsSystemProxy.SetSystemProxyAsync(true, _ws.Settings.MixedPort, _ws.Settings.SystemProxyBypass);
                await Task.Run(WindowsSystemProxy.FlushDnsCache);

                if (targetSuspend)
                {
                    OnCoreLogReceived($"[GAME MODE] 已暂停 TUN 虚拟网卡，{ActiveGameProcessName} 将直连物理网卡，浏览器继续通过系统代理上网。");
                    ShowToast($"游戏模式已开启 ({ActiveGameProcessName}) · 已自动暂停 TUN", "ok");
                }
                else
                {
                    OnCoreLogReceived($"[GAME MODE] 已自动恢复 TUN ({_ws.Settings.TunStack.ToUpperInvariant()}) 虚拟网卡。");
                    ShowToast($"已退出游戏模式 · 自动恢复 TUN ({_ws.Settings.TunStack.ToUpperInvariant()})", "ok");
                }
            }
            else
            {
                OnCoreLogReceived($"[GAME MODE] 切换 TUN 状态失败：{msg}");
            }
        }
        finally
        {
            _isIntentionalStopOrRestart = false;
            IsCoreBusy = false;
        }
    }

    [RelayCommand]
    public void AddCommonAccelerators()
    {
        var current = MihomoConfigCompiler.NormalizeBypassProcessList(
            (BypassProcessesText ?? string.Empty)
                .Split([',', ';', '，', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var merged = MihomoConfigCompiler.NormalizeBypassProcessList(current.Concat(GameModeDetector.DefaultBypassPresetProcessNames));
        _ws.Settings.BypassProcessNames = merged;
        BypassProcessesText = string.Join(", ", merged);
        CommitMutation($"已添加常见游戏、反作弊与加速器进程直连白名单（共 {merged.Count} 项，含 LOL / WeGame / ACE）", pushUndo: false);
    }

    [RelayCommand]
    public void OpenProcessPickerModal()
    {
        CloseAllModals();
        RefreshRunningProcesses();
        IsProcessPickerModalOpen = true;
    }

    [RelayCommand]
    public void RefreshRunningProcesses()
    {
        var bypassSet = new HashSet<string>(
            MihomoConfigCompiler.NormalizeBypassProcessList(_ws.Settings.BypassProcessNames),
            StringComparer.OrdinalIgnoreCase);

        _allRunningProcesses.Clear();
        foreach (var name in EnumerateRunningExeProcessNames())
        {
            _allRunningProcesses.Add(new RunningProcessItemViewModel
            {
                ProcessName = name,
                IsBypassed = bypassSet.Contains(name)
            });
        }
        ApplyProcessFilter();
    }

    private List<string> EnumerateRunningExeProcessNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var pname = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(pname) ||
                        pname.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("svchost", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("AsyaWave", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("mihomo", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    names.Add(pname.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? pname : $"{pname}.exe");
                }
                catch { /* ignore restricted process */ }
                finally { proc.Dispose(); }
            }
        }
        catch { /* ignore */ }

        foreach (var conn in _activeConnections.Values.Concat(_closedConnections))
        {
            if (conn.IsInner)
                continue;
            var pname = (!string.IsNullOrWhiteSpace(conn.Process)
                ? conn.Process
                : Path.GetFileName(conn.ProcessPath))?.Trim();
            if (string.IsNullOrWhiteSpace(pname) ||
                pname.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                pname.Equals("AsyaWave.exe", StringComparison.OrdinalIgnoreCase) ||
                pname.Equals("mihomo.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            names.Add(pname.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? pname : $"{pname}.exe");
        }

        return [.. names];
    }

    private void ApplyProcessFilter()
    {
        var q = (ProcessSearchQuery ?? string.Empty).Trim();
        RunningProcesses.Clear();
        IEnumerable<RunningProcessItemViewModel> src = _allRunningProcesses;
        if (!string.IsNullOrEmpty(q))
            src = src.Where(p => p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase));

        foreach (var item in src.OrderByDescending(x => x.IsBypassed).ThenBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase))
            RunningProcesses.Add(item);
    }

    [RelayCommand]
    public void ToggleRunningProcessBypass(RunningProcessItemViewModel? item)
    {
        if (item is null) return;
        var list = MihomoConfigCompiler.NormalizeBypassProcessList(_ws.Settings.BypassProcessNames);
        if (list.Any(x => string.Equals(x, item.ProcessName, StringComparison.OrdinalIgnoreCase)))
        {
            list.RemoveAll(x => string.Equals(x, item.ProcessName, StringComparison.OrdinalIgnoreCase));
            item.IsBypassed = false;
        }
        else
        {
            list.Add(item.ProcessName);
            item.IsBypassed = true;
        }

        _ws.Settings.BypassProcessNames = list;
        BypassProcessesText = string.Join(", ", list);
        CommitMutation(
            item.IsBypassed ? $"已加入进程直连白名单：{item.ProcessName}" : $"已移出进程直连白名单：{item.ProcessName}",
            pushUndo: false);
    }

    [RelayCommand]
    public async Task OpenUwpModalAsync()
    {
        CloseAllModals();
        IsUwpModalOpen = true;
        await RefreshUwpAppsAsync();
    }

    [RelayCommand]
    public async Task RefreshUwpAppsAsync()
    {
        var apps = await Task.Run(UwpLoopbackHelper.EnumerateAppContainers);
        _allUwpApps.Clear();
        foreach (var app in apps)
        {
            _allUwpApps.Add(new UwpAppItemViewModel
            {
                Sid = app.Sid,
                PackageFamilyName = app.PackageFamilyName,
                DisplayName = app.DisplayName,
                IsExempt = app.IsExempt
            });
        }

        int exemptCount = _allUwpApps.Count(a => a.IsExempt);
        UwpSummaryText = _allUwpApps.Count > 0
            ? $"已发现 {_allUwpApps.Count} 个 UWP 容器 · 当前已豁免 {exemptCount} 个"
            : "未扫描到可豁免的 UWP 容器";
        ApplyUwpFilter();
    }

    private void ApplyUwpFilter()
    {
        var q = (UwpSearchQuery ?? string.Empty).Trim();
        FilteredUwpApps.Clear();
        IEnumerable<UwpAppItemViewModel> src = _allUwpApps;
        if (!string.IsNullOrEmpty(q))
        {
            src = src.Where(a =>
                a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.PackageFamilyName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in src)
            FilteredUwpApps.Add(item);
    }

    [RelayCommand]
    public void SelectAllUwp()
    {
        foreach (var app in FilteredUwpApps)
            app.IsExempt = true;
    }

    [RelayCommand]
    public void ClearAllUwp()
    {
        foreach (var app in FilteredUwpApps)
            app.IsExempt = false;
    }

    [RelayCommand]
    public async Task SaveUwpExemptionsAsync()
    {
        var selectedSids = _allUwpApps
            .Where(a => a.IsExempt)
            .Select(a => a.Sid)
            .ToList();
        await ApplyUwpSidsInternalAsync(selectedSids);
    }

    [RelayCommand]
    public async Task ExemptAllUwpAsync()
    {
        if (_allUwpApps.Count == 0)
            await RefreshUwpAppsAsync();

        foreach (var app in _allUwpApps)
            app.IsExempt = true;

        var allSids = _allUwpApps.Select(a => a.Sid).ToList();
        await ApplyUwpSidsInternalAsync(allSids);
    }

    private async Task ApplyUwpSidsInternalAsync(IReadOnlyList<string> sids)
    {
        if (IsApplyingUwp) return;
        IsApplyingUwp = true;
        try
        {
            bool ok = false;
            string msg = string.Empty;

            if (IsServiceInstalled || await _mihomo.IsCoreServiceAvailableAsync())
            {
                var resp = await _mihomo.ApplyUwpExemptionsViaServiceAsync(sids);
                if (resp is { Ok: true })
                {
                    ok = true;
                    msg = resp.Message;
                }
            }

            if (!ok && IsAdminElevated)
            {
                (ok, msg) = await Task.Run(() => UwpLoopbackHelper.ApplyExemptSids(sids));
            }

            if (!ok)
            {
                (ok, msg) = await WindowsSystemProxy.ApplyUwpExemptionsElevatedAsync(sids);
            }

            if (ok)
                UwpSummaryText = $"已发现 {_allUwpApps.Count} 个 UWP 容器 · 当前已豁免 {sids.Count} 个";

            ShowToast(msg);
        }
        finally
        {
            IsApplyingUwp = false;
        }
    }

    [RelayCommand]
    public async Task SetCoreChannelAsync(string channel)
    {
        if (IsDownloadingCore || IsCoreBusy) return;
        var normalized = (channel ?? "bundled").Trim().ToLowerInvariant();
        if (normalized is not ("bundled" or "stable" or "alpha"))
            normalized = "bundled";

        if (normalized == "bundled")
        {
            _ws.Settings.CoreChannel = "bundled";
            _ws.Settings.MihomoBinaryPath = string.Empty;
            CoreChannel = "bundled";
            _repo.Save(_ws);
            await SyncSelectedCoreWithServiceAndRestartAsync("已切换为随包内置 Mihomo 内核");
            return;
        }

        var targetPath = normalized == "alpha" ? _mihomo.AlphaCoreBinaryPath : _mihomo.StableCoreBinaryPath;
        if (!File.Exists(targetPath))
        {
            await DownloadCoreForChannelAsync(normalized);
            return;
        }

        _ws.Settings.CoreChannel = normalized;
        _ws.Settings.MihomoBinaryPath = targetPath;
        CoreChannel = normalized;
        _repo.Save(_ws);
        await SyncSelectedCoreWithServiceAndRestartAsync($"已切换为 Mihomo {normalized.ToUpperInvariant()} 内核");
    }

    private async Task SyncSelectedCoreWithServiceAndRestartAsync(string toastPrefix)
    {
        var ver = await _mihomo.ProbeMihomoVersionAsync(_ws.Settings);
        MihomoVersionText = ver == "MISSING" ? "未找到内核" : ver;

        if (IsServiceInstalled)
        {
            var bin = _mihomo.ResolveMihomoBinaryPath(_ws.Settings);
            if (!string.IsNullOrWhiteSpace(bin) && File.Exists(bin))
            {
                var (svcOk, svcMsg) = await WindowsSystemProxy.InstallCoreServiceAsync(bin);
                if (!svcOk)
                    ShowToast($"{toastPrefix}，但同步服务内核失败：{svcMsg}", "warn");
            }
        }

        if (IsCoreRunning || _mihomo.IsRunning)
            await RestartCoreWithFeedbackAsync($"{toastPrefix} ({MihomoVersionText})");
        else
            ShowToast($"{toastPrefix} ({MihomoVersionText})");
    }

    [RelayCommand]
    public void SetUpdateChannel(string channel)
    {
        var normalized = string.Equals(channel?.Trim(), "preview", StringComparison.OrdinalIgnoreCase)
            ? "preview"
            : "release";
        if (string.Equals(_ws.Settings.UpdateChannel, normalized, StringComparison.OrdinalIgnoreCase))
            return;
        _ws.Settings.UpdateChannel = normalized;
        UpdateChannel = normalized;
        HasAvailableUpdate = false;
        _latestReleaseInfo = null;
        UpdateStatusText = string.Empty;
        _repo.Save(_ws);
        ShowToast(normalized == "preview" ? "应用更新通道已切换为 Preview 预览版" : "应用更新通道已切换为正式版");
    }

    [RelayCommand]
    public async Task CheckForUpdateAsync()
    {
        if (IsCheckingUpdate || IsDownloadingUpdate) return;
        IsCheckingUpdate = true;
        UpdateStatusText = "正在检查 GitHub Releases...";
        try
        {
            var (ok, latest, hasUpdate, msg) = await _mihomo.CheckForAppUpdateAsync(CurrentAppVersion, UpdateChannel);
            UpdateStatusText = msg;
            if (!ok)
            {
                ShowToast(msg, "warn");
                return;
            }

            if (hasUpdate && latest is not null)
            {
                _latestReleaseInfo = latest;
                AvailableUpdateVersion = latest.Version;
                AvailableUpdateNotes = string.IsNullOrWhiteSpace(latest.BodySummary)
                    ? $"发布标签：{latest.TagName}"
                    : latest.BodySummary;
                HasAvailableUpdate = true;
                ShowToast($"发现新版本 v{latest.Version}，可点击一键更新");
            }
            else
            {
                _latestReleaseInfo = null;
                AvailableUpdateVersion = string.Empty;
                AvailableUpdateNotes = string.Empty;
                HasAvailableUpdate = false;
                ShowToast(msg);
            }
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    public async Task DownloadAndInstallUpdateAsync()
    {
        if (IsDownloadingUpdate || _latestReleaseInfo is null) return;
        IsDownloadingUpdate = true;
        try
        {
            var progress = new Progress<string>(msg =>
            {
                UpdateStatusText = msg;
                OnCoreLogReceived($"[UPDATE] {msg}");
            });

            var (ok, installerOrErr) = await _mihomo.DownloadAppInstallerAsync(_latestReleaseInfo, progress);
            if (!ok)
            {
                UpdateStatusText = installerOrErr;
                ShowToast(installerOrErr, "error");
                return;
            }

            UpdateStatusText = "安装包校验通过，正在启动安装向导...";
            ShowToast("正在启动新版安装程序...");
            if (WindowsSystemProxy.LaunchInstaller(installerOrErr))
                ExplicitExitRequested?.Invoke();
            else
                ShowToast($"已下载至：{installerOrErr}，请手动运行安装", "warn");
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    partial void OnAllowLanChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.AllowLan == value) return;
        _ws.Settings.AllowLan = value;
        CommitMutation(value ? "局域网共享已开启" : "局域网共享已关闭", pushUndo: false);
    }

    partial void OnIpv6EnabledChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.Ipv6 == value) return;
        _ws.Settings.Ipv6 = value;
        _repo.Save(_ws);
        RebuildAllViews(recompile: true);
        if (IsCoreRunning)
        {
            if (IsTunEnabled)
                _ = RestartCoreWithFeedbackAsync(value ? "IPv6 已开启并重启 TUN" : "IPv6 已关闭并重启 TUN", flushDns: true);
            else
                _ = ReloadCoreSafeAsync();
            return;
        }
        ShowToast(value ? "IPv6 已开启" : "IPv6 已关闭");
    }

    partial void OnTunStrictRouteChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.TunStrictRoute == value) return;
        _ws.Settings.TunStrictRoute = value;
        _repo.Save(_ws);
        RebuildAllViews(recompile: true);

        if (IsCoreRunning && IsTunEnabled)
            _ = RestartCoreWithFeedbackAsync(value ? "TUN 严格路由已开启并重启生效" : "TUN 严格路由已关闭并重启生效", flushDns: true);
        else
            ShowToast(value ? "TUN 严格路由已开启（启用 TUN 后生效）" : "TUN 严格路由已关闭");
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.CloseToTray == value) return;
        _ws.Settings.CloseToTray = value;
        _repo.Save(_ws);
        ShowToast(value ? "关闭窗口时将最小化到系统托盘" : "关闭窗口时将直接退出程序");
    }

    partial void OnAutoStartOnBootChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _isTestMode) return;
        if (WindowsSystemProxy.SetAutoStart(value))
        {
            ShowToast(value ? "已开启开机自启动（静默启动至托盘）" : "已关闭开机自启动");
        }
        else
        {
            _isSyncingSettings = true;
            try { AutoStartOnBoot = !value; }
            finally { _isSyncingSettings = false; }
            ShowToast("修改开机自启动设置失败");
        }
    }

    partial void OnAutoStartProxyChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.AutoStartProxy == value) return;
        _ws.Settings.AutoStartProxy = value;
        _repo.Save(_ws);
        ShowToast(value ? "打开软件时将自动启动代理" : "已关闭启动软件时自动开启代理");
    }

    [RelayCommand]
    public void ToggleSystemProxy() => SystemProxyEnabled = !SystemProxyEnabled;

    [RelayCommand]
    public void ClearCoreLogs()
    {
        lock (_logLock)
            _logLines.Clear();
        CoreLogsText = "日志已清空";
        ShowToast("已清空内核运行日志");
    }

    [RelayCommand]
    public void OpenDataDirectory()
    {
        var dir = Path.GetDirectoryName(_repo.DatabasePath) ?? _mihomo.RuntimeDirectory;
        if (!WindowsSystemProxy.OpenFolderInExplorer(dir))
            ShowToast($"数据目录：{dir}");
    }

    [RelayCommand]
    public Task DownloadOfficialCoreAsync()
    {
        var dlChannel = string.Equals(CoreChannel, "alpha", StringComparison.OrdinalIgnoreCase)
            ? "alpha"
            : "stable";
        return DownloadCoreForChannelAsync(dlChannel);
    }

    private async Task DownloadCoreForChannelAsync(string channel)
    {
        if (IsDownloadingCore || IsCoreBusy) return;
        IsDownloadingCore = true;
        try
        {
            bool wasRunning = IsCoreRunning || _mihomo.IsRunning;
            if (wasRunning)
            {
                _isIntentionalStopOrRestart = true;
                try
                {
                    if (SystemProxyEnabled || WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
                        WindowsSystemProxy.SetSystemProxy(false, _ws.Settings.MixedPort);
                    await _mihomo.StopAsync();
                }
                finally
                {
                    _isIntentionalStopOrRestart = false;
                }
            }

            var progress = new Progress<string>(msg =>
            {
                OnCoreLogReceived($"[DOWNLOAD] {msg}");
                ShowToast(msg);
            });

            var (ok, pathOrError) = await _mihomo.DownloadMihomoCoreAsync(channel, progress);
            if (!ok)
            {
                ShowToast(pathOrError);
                return;
            }

            _ws.Settings.CoreChannel = channel;
            _ws.Settings.MihomoBinaryPath = pathOrError;
            CoreChannel = channel;
            _repo.Save(_ws);

            var ver = await _mihomo.ProbeMihomoVersionAsync(_ws.Settings);
            MihomoVersionText = ver == "MISSING" ? "未找到内核" : ver;

            if (IsServiceInstalled)
            {
                var (svcOk, svcMsg) = await WindowsSystemProxy.InstallCoreServiceAsync(pathOrError);
                if (!svcOk)
                    ShowToast($"内核已下载，但服务同步失败：{svcMsg}", "warn");
            }

            ShowToast($"Mihomo ({channel.ToUpperInvariant()}) 内核已就绪：{MihomoVersionText}");

            if (wasRunning)
                await ToggleTransmitAsync();
        }
        finally
        {
            IsDownloadingCore = false;
        }
    }

    partial void OnRuleAutoUpdateChanged(bool value)
    {
        if (_isSyncingSettings || _ws is null || _ws.Settings.RuleAutoUpdate == value) return;
        _ws.Settings.RuleAutoUpdate = value;
        _repo.Save(_ws);
    }

    [RelayCommand]
    public async Task ApplyMixedPortAsync()
    {
        if (IsCoreBusy) return;
        int port = Math.Clamp(MixedPort, 1024, 65535);
        MixedPort = port;
        _ws.Settings.MixedPort = port;
        _repo.Save(_ws);
        RebuildAllViews(recompile: true);

        if (IsCoreRunning || _mihomo.IsRunning)
        {
            IsCoreBusy = true;
            _isIntentionalStopOrRestart = true;
            try
            {
                bool suspendTun = ShouldSuspendTunForGameMode;
                var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, forceRestart: true, suspendTun: suspendTun);
                if (ok)
                {
                    IsGameModeTunSuspended = suspendTun;
                    int actualPort = _ws.Settings.MixedPort;
                    MixedPort = actualPort;
                    if (SystemProxyEnabled)
                        await WindowsSystemProxy.SetSystemProxyAsync(true, actualPort, _ws.Settings.SystemProxyBypass);
                    TxButtonText = $"停止代理 · {actualPort}";
                    ShowToast(actualPort != port ? msg : $"本地混合端口已切换为 {actualPort}");
                }
                else
                {
                    ShowToast(msg);
                }
            }
            finally
            {
                _isIntentionalStopOrRestart = false;
                IsCoreBusy = false;
            }
        }
        else
        {
            ShowToast($"本地混合端口已设为 {port}");
        }
    }

    [RelayCommand]
    public async Task<bool> InstallCoreServiceAsync()
    {
        if (IsAuthorizingService) return CanUseTunWithoutPrompt;
        IsAuthorizingService = true;
        try
        {
            var bin = _mihomo.ResolveMihomoBinaryPath(_ws.Settings);
            var (ok, msg) = await WindowsSystemProxy.InstallCoreServiceAsync(bin);
            var ping = await _mihomo.PingCoreServiceAsync();
            bool available = ping is { Ok: true };
            IsServiceInstalled = available;
            IsServiceOutdated = available && !string.Equals(ping!.Version, CoreServiceProtocol.ProtocolVersion, StringComparison.OrdinalIgnoreCase);

            if (ok && available)
            {
                ShowToast("TUN 后台服务已授权，后续打开软件无需再手动提权");
                return true;
            }

            ShowToast(ok ? "服务已安装但管道暂未就绪，请稍后重试" : msg);
            return false;
        }
        finally
        {
            IsAuthorizingService = false;
        }
    }

    [RelayCommand]
    public async Task UninstallCoreServiceAsync()
    {
        if (IsAuthorizingService || IsCoreBusy) return;
        IsAuthorizingService = true;
        try
        {
            if ((IsCoreRunning || _mihomo.IsRunning) && _mihomo.IsUsingCoreService)
            {
                bool hadTun = IsTunEnabled || IsTunRuntimeActive;
                _isIntentionalStopOrRestart = true;
                try
                {
                    if (SystemProxyEnabled || WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
                        await WindowsSystemProxy.SetSystemProxyAsync(false, _ws.Settings.MixedPort);
                    await _mihomo.StopAsync();
                    IsGameModeTunSuspended = false;
                    if (hadTun)
                        await Task.Run(WindowsSystemProxy.FlushDnsCache);
                }
                finally
                {
                    _isIntentionalStopOrRestart = false;
                }
            }

            var (ok, msg) = await WindowsSystemProxy.UninstallCoreServiceAsync();
            IsServiceInstalled = await _mihomo.IsCoreServiceAvailableAsync();
            IsServiceOutdated = false;
            ShowToast(ok ? "已卸载 TUN 后台服务" : msg);
        }
        finally
        {
            IsAuthorizingService = false;
        }
    }

    [RelayCommand]
    public async Task SetTunStackAsync(string stack)
    {
        if (IsCoreBusy) return;
        var normalized = (stack ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(normalized))
        {
            if (!CanUseTunWithoutPrompt)
            {
                bool availNow = await _mihomo.IsCoreServiceAvailableAsync();
                if (availNow)
                {
                    IsServiceInstalled = true;
                }
                else
                {
                    // Auto-trigger one-time UAC service authorization on first TUN activation
                    var authorized = await InstallCoreServiceAsync();
                    if (!authorized)
                        return;
                }
            }
            _ws.Settings.LastTunStack = normalized;
        }

        // Manual TUN toggle while Game Mode is active explicitly overrides auto-pause for this game session
        if (IsGameModeActive)
            _gameModeUserOverrodeTun = !string.IsNullOrEmpty(normalized);
        IsGameModeTunSuspended = false;

        _ws.Settings.TunStack = normalized;
        TunStack = normalized;
        _repo.Save(_ws);
        RebuildAllViews(recompile: true);

        if (IsCoreRunning || _mihomo.IsRunning)
        {
            IsCoreBusy = true;
            _isIntentionalStopOrRestart = true;
            try
            {
                var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, forceRestart: true, suspendTun: false);
                if (ok)
                {
                    await Task.Run(WindowsSystemProxy.FlushDnsCache);
                    if (string.IsNullOrEmpty(normalized))
                        ShowToast("已关闭 TUN，切换为仅代理端口模式");
                    else if (!_mihomo.ActualTunActive)
                        ShowToast($"TUN ({normalized.ToUpperInvariant()}) 未成功接管：{_mihomo.LastTunWarning}");
                    else if (!string.IsNullOrEmpty(_mihomo.LastTunWarning))
                        ShowToast($"TUN ({FormatTunStackLabel(normalized)}) 已激活 · {_mihomo.LastTunWarning}");
                    else
                        ShowToast($"TUN ({FormatTunStackLabel(normalized)}) 已重启生效并刷新 DNS 缓存");
                }
                else
                {
                    ShowToast($"切换 TUN 失败：{msg}");
                }
            }
            finally
            {
                _isIntentionalStopOrRestart = false;
                IsCoreBusy = false;
            }
        }
        else
        {
            ShowToast(string.IsNullOrEmpty(normalized)
                ? "已切换为仅代理端口模式"
                : $"TUN 协议栈已设为 {normalized.ToUpperInvariant()}（启动代理后生效）");
        }
    }

    [RelayCommand]
    public Task RetryTunActivationAsync() =>
        SetTunStackAsync(string.IsNullOrWhiteSpace(TunStack) ? "system" : TunStack);

    [RelayCommand]
    public async Task ToggleTunAsync()
    {
        var target = IsTunEnabled
            ? string.Empty
            : (string.IsNullOrWhiteSpace(_ws.Settings.LastTunStack) ? "system" : _ws.Settings.LastTunStack);
        await SetTunStackAsync(target);
    }

    [RelayCommand]
    public async Task RequestElevationAsync()
    {
        bool hadCore = _mihomo.IsRunning || IsCoreRunning;
        bool hadTun = IsTunEnabled || IsTunRuntimeActive;
        if (hadCore)
        {
            _isIntentionalStopOrRestart = true;
            try
            {
                if (SystemProxyEnabled || WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
                    await WindowsSystemProxy.SetSystemProxyAsync(false, _ws.Settings.MixedPort);
                await _mihomo.StopAsync();
                IsGameModeTunSuspended = false;
                if (hadTun)
                    await Task.Run(WindowsSystemProxy.FlushDnsCache);
            }
            finally
            {
                _isIntentionalStopOrRestart = false;
            }
        }

        BeforeElevationRelaunch?.Invoke();
        if (WindowsSystemProxy.RelaunchElevated("--elevated-relaunch"))
            ExplicitExitRequested?.Invoke();
        else
            ShowToast("提权请求被取消");
    }

    [RelayCommand]
    public void RequestExplicitExit() => ExplicitExitRequested?.Invoke();

    [RelayCommand]
    public void ToggleYamlPreview() => YamlExpanded = !YamlExpanded;

    [RelayCommand]
    public Task SyncSubscriptionAsync(string subId) => SyncSubscriptionCoreAsync(subId, silent: false);

    private async Task SyncSubscriptionCoreAsync(string subId, bool silent)
    {
        var sub = _ws.Subscriptions.FirstOrDefault(s => s.Id == subId);
        if (sub is null) return;

        lock (_testStateLock)
        {
            if (!_syncingSubIds.Add(sub.Id))
                return;
        }
        PostUi(() =>
        {
            foreach (var svm in Subscriptions)
            {
                if (string.Equals(svm.Id, sub.Id, StringComparison.OrdinalIgnoreCase))
                    svm.IsSyncing = true;
            }
        });

        try
        {
            if (!silent)
                ShowToast($"正在同步订阅「{sub.Name}」...");
            var fetched = await _mihomo.FetchSubscriptionAsync(sub.Url, sub.Id);
            if (!silent)
                PushUndoPoint();
            int added = 0, updated = 0;
            var newlyCreatedNodeIds = new List<string>();
            foreach (var n in fetched.Nodes)
            {
                var (id, isNew) = UpsertNodeByFingerprint(n);
                if (isNew)
                {
                    added++;
                    newlyCreatedNodeIds.Add(id);
                }
                else
                {
                    updated++;
                }
            }
            var autoGroups = AutoIncludeNodesInEligibleGroups(newlyCreatedNodeIds);
            sub.LastUpdatedAt = DateTimeOffset.UtcNow;
            sub.LastNodeCount = fetched.Nodes.Count;
            sub.LastError = null;
            var autoSuffix = autoGroups.Count > 0 ? $" · 已自动加入「{string.Join("、", autoGroups)}」" : string.Empty;
            CommitMutation(
                silent ? null : $"订阅已同步：新增 {added} · 更新 {updated}（手工编排保留）{autoSuffix}",
                pushUndo: !silent);
            if (newlyCreatedNodeIds.Count > 0)
                ScheduleAutoTestNodes(newlyCreatedNodeIds);
        }
        catch (Exception ex)
        {
            sub.LastError = ex.Message;
            _repo.Save(_ws);
            if (!silent)
                ShowToast($"订阅同步失败：{ex.Message}", "error");
        }
        finally
        {
            lock (_testStateLock)
                _syncingSubIds.Remove(sub.Id);

            PostUi(() =>
            {
                foreach (var svm in Subscriptions)
                {
                    if (string.Equals(svm.Id, sub.Id, StringComparison.OrdinalIgnoreCase))
                        svm.IsSyncing = false;
                }
            });
        }
    }

    [RelayCommand]
    public void DeleteSubscription(string subId)
    {
        var sub = _ws.Subscriptions.FirstOrDefault(s => s.Id == subId);
        if (sub is null) return;
        PushUndoPoint();
        _ws.Subscriptions.Remove(sub);
        CommitMutation($"已移除订阅源 // {sub.Name}");
    }

    // ──────────────────────────────────────────────────────────────────
    // Telemetry & Core Event Handlers
    // ──────────────────────────────────────────────────────────────────
    private void OnTrafficReceived(TrafficSample sample)
    {
        PostUi(() =>
        {
            UpRateText = $"↑ {FormatRate(sample.UpBytesPerSec)}";
            DownRateText = $"↓ {FormatRate(sample.DownBytesPerSec)}";
            TrafficSampleReceived?.Invoke(sample.UpBytesPerSec, sample.DownBytesPerSec);
        });
    }

    private void OnCoreLogReceived(string line)
    {
        bool scheduleFlush = false;
        lock (_logLock)
        {
            _logLines.Enqueue($"[{DateTime.Now:HH:mm:ss}] {line}");
            while (_logLines.Count > 200) _logLines.Dequeue();
            if (!_logFlushScheduled)
            {
                _logFlushScheduled = true;
                scheduleFlush = true;
            }
        }

        if (scheduleFlush)
        {
            _ = Task.Delay(150).ContinueWith(_ => PostUi(FlushLogsToUi));
        }

        if (!_isTestMode &&
            IsCoreRunning &&
            !IsCoreBusy &&
            !_isIntentionalStopOrRestart &&
            NetworkDiagnostics.IsDialTimeoutLogLine(line))
        {
            var relayRisk = MihomoConfigCompiler.MatchRelayHopTimeoutInLog(_ws, line);
            if (relayRisk is not null)
            {
                bool shouldWarn = false;
                lock (_recoveryLock)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (now - _lastRelaySniDiagUtc >= TimeSpan.FromSeconds(60))
                    {
                        _lastRelaySniDiagUtc = now;
                        shouldWarn = true;
                    }
                }
                if (shouldWarn)
                {
                    OnCoreLogReceived(
                        $"[DIAG] 检测到链式组「{relayRisk.GroupName}」落地「{relayRisk.Hop2Name}」({relayRisk.Hop2Endpoint}) 握手超时。" +
                        $"若第一跳「{relayRisk.Hop1Name}」服务端开启了 TLS 嗅探覆盖（destOverride: tls 且未开 routeOnly），会劫持伪装 SNI「{relayRisk.CamouflageSni}」导致必现超时。" +
                        $"请在第一跳服务端勾选 Route Only（sing-box 关闭 sniff_override_destination），或在代理页点击「反转」。");
                }
                // Upstream relay SNI hijack is a remote server config issue — never restart local TUN or drop other sessions for it
                return;
            }

            NetworkDiagnostics.TryExtractDialTimeoutProxy(line, out var timedOutProxy);

            // While Game Mode is active, never kick DIRECT/game sessions or restart TUN on proxy dial timeouts
            if (IsGameModeActive)
                return;

            TimeoutRecoveryAction action;
            List<string> affectedProxies;
            lock (_recoveryLock)
            {
                if (!string.IsNullOrWhiteSpace(timedOutProxy))
                    _recentTimeoutProxies.Add(timedOutProxy);
                action = _timeoutRecovery.RecordTimeout(DateTimeOffset.UtcNow);
                affectedProxies = action != TimeoutRecoveryAction.None ? [.. _recentTimeoutProxies] : [];
                if (action != TimeoutRecoveryAction.None)
                    _recentTimeoutProxies.Clear();
            }

            if (action == TimeoutRecoveryAction.SoftFlush)
            {
                _ = PerformSoftNetworkRecoveryAsync("检测到连续代理连接超时", affectedProxies);
            }
            else if (action == TimeoutRecoveryAction.HardRestart)
            {
                _ = PerformFullNetworkRecoveryAsync("连续代理超时未缓解，自动重建内核与路由", forceRestart: true);
            }
        }
    }

    [RelayCommand]
    public async Task ResetNetworkStackAsync()
    {
        if (!IsCoreRunning && !_mihomo.IsRunning)
        {
            ShowToast("内核尚未启动，请先点击「启动代理」", "info");
            return;
        }
        await PerformFullNetworkRecoveryAsync("手动重置网络与连接栈", forceRestart: true, showUserToast: true);
    }

    private void RegisterSystemPowerAndNetworkHooks()
    {
        if (!OperatingSystem.IsWindows() || _systemNetworkHooksRegistered)
            return;

        try
        {
            _lastPhysicalNetSig = NetworkDiagnostics.GetPhysicalNetworkSignature("AsyaWave");
            _powerResumeWatcher = new WindowsPowerResumeWatcher(() =>
            {
                if (Interlocked.CompareExchange(ref _disposed, 0, 0) == 0)
                    ScheduleSystemNetworkRecovery("系统从休眠/新型待机唤醒", forceRestartTun: true);
            });
            NetworkChange.NetworkAddressChanged += OnNetworkEnvironmentChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            _systemNetworkHooksRegistered = true;
        }
        catch
        {
            // Non-fatal on restricted environments
        }
    }

    private void UnregisterSystemPowerAndNetworkHooks()
    {
        if (!OperatingSystem.IsWindows() || !_systemNetworkHooksRegistered)
            return;

        try
        {
            _powerResumeWatcher?.Dispose();
            _powerResumeWatcher = null;
            NetworkChange.NetworkAddressChanged -= OnNetworkEnvironmentChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _systemNetworkHooksRegistered = false;
        }
        catch
        {
            // Ignore shutdown errors
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return;

        // During Game Mode, only recover if the physical NIC signature actually changed (avoid mid-game TUN resets)
        ScheduleSystemNetworkRecovery("网络连接重新恢复", forceRestartTun: !IsGameModeActive);
    }

    private void OnNetworkEnvironmentChanged(object? sender, EventArgs e)
    {
        if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return;

        ScheduleSystemNetworkRecovery("物理网络接口变化", forceRestartTun: false);
    }

    private void ScheduleSystemNetworkRecovery(string reason, bool forceRestartTun)
    {
        if (!IsCoreRunning || IsCoreBusy || _isIntentionalStopOrRestart)
            return;

        CancellationToken ct;
        lock (_recoveryLock)
        {
            try { _recoveryDebounceCts?.Cancel(); } catch { /* ignore */ }
            _recoveryDebounceCts?.Dispose();
            _recoveryDebounceCts = new CancellationTokenSource();
            ct = _recoveryDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                    return;

                // Wait briefly for a physical NIC with gateway to come up after wake/reconnect
                string newSig = NetworkDiagnostics.GetPhysicalNetworkSignature("AsyaWave");
                for (int i = 0; i < 4 && string.IsNullOrEmpty(newSig); i++)
                {
                    await Task.Delay(1200, ct).ConfigureAwait(false);
                    newSig = NetworkDiagnostics.GetPhysicalNetworkSignature("AsyaWave");
                }

                if (string.IsNullOrEmpty(newSig))
                    return;

                bool sigChanged = !string.Equals(newSig, _lastPhysicalNetSig, StringComparison.Ordinal);
                _lastPhysicalNetSig = newSig;

                // For generic NetworkAddressChanged, ignore no-op/virtual-only events (such as AsyaWave TUN itself)
                if (!forceRestartTun && !sigChanged)
                    return;

                bool shouldRestart = IsTunEnabled && (forceRestartTun || sigChanged);
                await PerformFullNetworkRecoveryAsync(reason, forceRestart: shouldRestart, showUserToast: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer event or disposed
            }
            catch
            {
                // Isolate background OS event recovery
            }
        }, ct);
    }

    private async Task PerformSoftNetworkRecoveryAsync(string reason, IReadOnlyCollection<string>? affectedProxyNames = null)
    {
        if (!IsCoreRunning || IsCoreBusy || _isIntentionalStopOrRestart)
            return;

        try
        {
            OnCoreLogReceived($"[RECOVERY] {reason}，正在刷新 DNS 缓存并仅清理异常代理连接（保留 DIRECT 直连与游戏会话）...");
            await _mihomo.FlushDnsCacheOnlyAsync(_ws.Settings).ConfigureAwait(false);
            int closed = affectedProxyNames is { Count: > 0 }
                ? await _mihomo.CloseConnectionsByProxyNamesAsync(_ws.Settings, affectedProxyNames).ConfigureAwait(false)
                : await _mihomo.CloseNonDirectConnectionsAsync(_ws.Settings).ConfigureAwait(false);
            if (!_isTestMode)
                await Task.Run(WindowsSystemProxy.FlushDnsCache).ConfigureAwait(false);
            OnCoreLogReceived($"[RECOVERY] 轻量恢复完成（已清理 {closed} 条代理连接，未中断直连与 FakeIP 映射）。");
        }
        catch
        {
            // Non-fatal
        }
    }

    private async Task PerformFullNetworkRecoveryAsync(string reason, bool forceRestart, bool showUserToast = false)
    {
        if (IsCoreBusy || _isIntentionalStopOrRestart || (!IsCoreRunning && !_mihomo.IsRunning))
            return;

        await InvokeUiAsync(async () =>
        {
            if (IsCoreBusy || _isIntentionalStopOrRestart || (!IsCoreRunning && !_mihomo.IsRunning))
                return;

            IsCoreBusy = true;
            _isIntentionalStopOrRestart = true;
            try
            {
                OnCoreLogReceived($"[RECOVERY] {reason}，正在重置连接栈与路由...");
                await _mihomo.FlushCachesAsync(_ws.Settings);
                if (showUserToast)
                    await _mihomo.CloseAllConnectionsAsync(_ws.Settings);
                else
                    await _mihomo.CloseNonDirectConnectionsAsync(_ws.Settings);

                bool suspendTun = ShouldSuspendTunForGameMode;
                var (ok, msg) = await _mihomo.ApplyAndStartOrReloadAsync(_ws, forceRestart: forceRestart, suspendTun: suspendTun);
                if (ok)
                {
                    IsGameModeTunSuspended = suspendTun;
                    lock (_recoveryLock)
                    {
                        _timeoutRecovery.Reset();
                        _recentTimeoutProxies.Clear();
                    }

                    if (!_isTestMode)
                    {
                        if (SystemProxyEnabled)
                            await WindowsSystemProxy.SetSystemProxyAsync(true, _ws.Settings.MixedPort, _ws.Settings.SystemProxyBypass);
                        await Task.Run(WindowsSystemProxy.FlushDnsCache);
                        _lastPhysicalNetSig = NetworkDiagnostics.GetPhysicalNetworkSignature("AsyaWave");
                    }

                    OnCoreLogReceived($"[RECOVERY] 自动恢复完成（{(forceRestart ? "已重启内核" : "已热重载")}）。");
                    if (showUserToast)
                        ShowToast("已清理僵死连接并重置网络路由", "ok");
                }
                else
                {
                    OnCoreLogReceived($"[RECOVERY] 恢复失败：{msg}");
                    if (showUserToast)
                        ShowToast($"重置网络失败：{msg}", "error");
                }
            }
            finally
            {
                _isIntentionalStopOrRestart = false;
                IsCoreBusy = false;
            }
        });
    }

    private void FlushLogsToUi()
    {
        string snapshot;
        lock (_logLock)
        {
            _logFlushScheduled = false;
            snapshot = _logLines.Count == 0
                ? "等待内核启动..."
                : string.Join(Environment.NewLine, _logLines);
        }
        CoreLogsText = snapshot;
    }

    private void OnTunRuntimeStateChanged(bool active, string stack, string? warning)
    {
        PostUi(() =>
        {
            IsTunRuntimeActive = active;
            TunRuntimeWarning = warning ?? string.Empty;
        });
    }

    private void OnPortsAutoAdjusted(int newMixedPort, int newApiPort)
    {
        PostUi(() =>
        {
            MixedPort = newMixedPort;
            _repo.Save(_ws);
            CompiledYaml = MihomoConfigCompiler.Compile(_ws).Yaml;

            if (IsCoreRunning)
            {
                TxButtonText = $"停止代理 · {newMixedPort}";
                if (SystemProxyEnabled)
                    WindowsSystemProxy.SetSystemProxy(true, newMixedPort, _ws.Settings.SystemProxyBypass);
            }
        });
    }

    private void OnRunningStateChanged(bool running)
    {
        // Capture intentional flag synchronously before asynchronous UI dispatch
        bool intentionalStop = _isIntentionalStopOrRestart;
        PostUi(() =>
        {
            IsCoreRunning = running;
            TxButtonText = running ? $"停止代理 · {_ws.Settings.MixedPort}" : "启动代理";
            CoreStatusBadge = running ? $"运行中 · PID {_mihomo.ProcessId}" : "待机";
            if (!running)
            {
                IsTunRuntimeActive = false;
                IsGameModeTunSuspended = false;
                TunRuntimeWarning = string.Empty;
                UpRateText = "↑ 0.0 KB/s";
                DownRateText = "↓ 0.0 KB/s";
                TrafficSampleReceived?.Invoke(0, 0);
                ArchiveAllActiveConnectionsOnStop();

                if (!intentionalStop && !_isTestMode)
                {
                    if (SystemProxyEnabled || WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort))
                        WindowsSystemProxy.SetSystemProxy(false, _ws.Settings.MixedPort);
                    _ = Task.Run(WindowsSystemProxy.FlushDnsCache);
                    ShowToast("内核已意外停止，已自动恢复系统代理");
                }
            }
            CoreRunningVisualChanged?.Invoke(running, false);
        });
    }

    // ──────────────────────────────────────────────────────────────────
    // Live Connections Inspector State, Filtering & Actions
    // ──────────────────────────────────────────────────────────────────
    partial void OnShowClosedConnectionsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsShowingActiveConnections));
        OnPropertyChanged(nameof(CloseConnectionsButtonText));
        OnPropertyChanged(nameof(ConnectionsEmptyTitle));
        OnPropertyChanged(nameof(ConnectionsEmptySubtitle));
        RebuildFilteredConnections();
    }

    partial void OnIsConnectionsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseConnectionsLabel));

    partial void OnActiveConnectionCountChanged(int value)
    {
        OnPropertyChanged(nameof(ActiveConnectionsTabText));
        OnPropertyChanged(nameof(HomeConnectionsBadge));
    }

    partial void OnClosedConnectionCountChanged(int value) => OnPropertyChanged(nameof(ClosedConnectionsTabText));

    partial void OnConnectionRegexErrorChanged(string value) => OnPropertyChanged(nameof(HasConnectionRegexError));

    partial void OnConnectionsTruncatedNoteChanged(string value) => OnPropertyChanged(nameof(HasConnectionsTruncatedNote));

    partial void OnSelectedConnectionSortChanged(string value)
    {
        OnPropertyChanged(nameof(ConnectionSortLabel));
        RebuildFilteredConnections();
    }

    private void NotifyConnectionFilterUiChanged()
    {
        OnPropertyChanged(nameof(HasActiveConnectionFilters));
        OnPropertyChanged(nameof(ConnectionsEmptyTitle));
        OnPropertyChanged(nameof(ConnectionsEmptySubtitle));
    }

    partial void OnConnectionSearchTextChanged(string value)
    {
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    partial void OnConnectionFilterScopeKeyChanged(string value)
    {
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    partial void OnConnectionFilterCaseSensitiveChanged(bool value)
    {
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    partial void OnConnectionFilterExactMatchChanged(bool value)
    {
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    partial void OnConnectionFilterUseRegexChanged(bool value)
    {
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    partial void OnSelectedConnectionProcessOptionChanged(ConnectionFilterOption? value)
    {
        if (_isSyncingConnectionOptions) return;
        if (value is null)
        {
            var fallback = FindOrEnsureOption(ConnectionProcessOptions, AllProcessOption, SelectedConnectionProcess);
            _isSyncingConnectionOptions = true;
            try { SelectedConnectionProcessOption = fallback; }
            finally { _isSyncingConnectionOptions = false; }
            return;
        }
        if (!string.Equals(SelectedConnectionProcess, value.Value, StringComparison.OrdinalIgnoreCase))
            SelectedConnectionProcess = value.Value;
    }

    partial void OnSelectedConnectionRuleOptionChanged(ConnectionFilterOption? value)
    {
        if (_isSyncingConnectionOptions) return;
        if (value is null)
        {
            var fallback = FindOrEnsureOption(ConnectionRuleOptions, AllRuleOption, SelectedConnectionRule);
            _isSyncingConnectionOptions = true;
            try { SelectedConnectionRuleOption = fallback; }
            finally { _isSyncingConnectionOptions = false; }
            return;
        }
        if (!string.Equals(SelectedConnectionRule, value.Value, StringComparison.OrdinalIgnoreCase))
            SelectedConnectionRule = value.Value;
    }

    partial void OnSelectedConnectionProcessChanged(string value)
    {
        if (value is null)
        {
            _selectedConnectionProcess = string.Empty;
            value = string.Empty;
        }
        var targetOption = FindOrEnsureOption(ConnectionProcessOptions, AllProcessOption, value);
        if (!ReferenceEquals(SelectedConnectionProcessOption, targetOption))
        {
            _isSyncingConnectionOptions = true;
            try { SelectedConnectionProcessOption = targetOption; }
            finally { _isSyncingConnectionOptions = false; }
        }
        if (_isSyncingConnectionOptions) return;
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    partial void OnSelectedConnectionRuleChanged(string value)
    {
        if (value is null)
        {
            _selectedConnectionRule = string.Empty;
            value = string.Empty;
        }
        var targetOption = FindOrEnsureOption(ConnectionRuleOptions, AllRuleOption, value);
        if (!ReferenceEquals(SelectedConnectionRuleOption, targetOption))
        {
            _isSyncingConnectionOptions = true;
            try { SelectedConnectionRuleOption = targetOption; }
            finally { _isSyncingConnectionOptions = false; }
        }
        if (_isSyncingConnectionOptions) return;
        NotifyConnectionFilterUiChanged();
        RebuildFilteredConnections();
    }

    [RelayCommand]
    public void SetConnectionTab(string tab) => ShowClosedConnections = string.Equals(tab, "closed", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    public void SetConnectionFilterScope(string scope) => ConnectionFilterScopeKey = scope;

    [RelayCommand]
    public void ToggleConnectionCaseSensitive() => ConnectionFilterCaseSensitive = !ConnectionFilterCaseSensitive;

    [RelayCommand]
    public void ToggleConnectionExactMatch() => ConnectionFilterExactMatch = !ConnectionFilterExactMatch;

    [RelayCommand]
    public void ToggleConnectionRegex() => ConnectionFilterUseRegex = !ConnectionFilterUseRegex;

    [RelayCommand]
    public void ToggleConnectionsPaused()
    {
        IsConnectionsPaused = !IsConnectionsPaused;
        if (!IsConnectionsPaused)
            RebuildFilteredConnections();
    }

    [RelayCommand]
    public void CycleConnectionSort()
    {
        SelectedConnectionSort = SelectedConnectionSort switch
        {
            "newest" => "download",
            "download" => "upload",
            "upload" => "speed",
            _ => "newest"
        };
    }

    [RelayCommand]
    public void FilterByConnectionProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        FindOrEnsureOption(ConnectionProcessOptions, AllProcessOption, processName);
        SelectedConnectionProcess = processName;
        ShowToast($"已按进程筛选：{processName}");
    }

    [RelayCommand]
    public void FilterByConnectionRule(string? ruleText)
    {
        if (string.IsNullOrWhiteSpace(ruleText)) return;
        FindOrEnsureOption(ConnectionRuleOptions, AllRuleOption, ruleText);
        SelectedConnectionRule = ruleText;
        ShowToast($"已按规则筛选：{ruleText}");
    }

    [RelayCommand]
    public void ClearConnectionFilters()
    {
        ConnectionSearchText = string.Empty;
        ConnectionFilterScopeKey = "ALL";
        SelectedConnectionProcess = string.Empty;
        SelectedConnectionRule = string.Empty;
        ConnectionFilterCaseSensitive = false;
        ConnectionFilterExactMatch = false;
        ConnectionFilterUseRegex = false;
    }

    [RelayCommand]
    public async Task CloseSingleConnectionAsync(string? connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;
        await _mihomo.CloseConnectionAsync(_ws.Settings, connectionId);

        if (_activeConnections.Remove(connectionId, out var removed))
        {
            _closedConnections.Insert(0, removed with
            {
                IsClosed = true,
                ClosedAt = DateTimeOffset.UtcNow,
                UploadSpeedBytesPerSec = 0,
                DownloadSpeedBytesPerSec = 0
            });
            TrimClosedConnections();
            ActiveConnectionCount = _activeConnections.Count;
            ClosedConnectionCount = _closedConnections.Count;
            RebuildFilteredConnections();
        }

        if (SelectedConnectionDetail is not null &&
            string.Equals(SelectedConnectionDetail.Id, connectionId, StringComparison.OrdinalIgnoreCase))
        {
            IsConnectionDetailOpen = false;
        }
        ShowToast("已断开该连接");
    }

    [RelayCommand]
    public async Task CloseAllOrClearConnectionsAsync()
    {
        if (ShowClosedConnections)
        {
            _closedConnections.Clear();
            ClosedConnectionCount = 0;
            RebuildFilteredConnections();
            ShowToast("已清空已关闭连接记录");
            return;
        }

        if (IsCoreRunning)
            await _mihomo.CloseAllConnectionsAsync(_ws.Settings);

        ArchiveAllActiveConnectionsOnStop();
        ShowToast("已关闭全部活跃连接");
    }

    public void OpenConnectionDetail(ConnectionItemViewModel? item)
    {
        if (item is null) return;
        SelectedConnectionDetail = item;
        IsConnectionDetailOpen = true;
    }

    [RelayCommand]
    public void CreateRuleFromConnectionProcess(ConnectionItemViewModel? item)
    {
        var target = item ?? SelectedConnectionDetail;
        if (target is null) return;
        IsConnectionDetailOpen = false;
        OpenNewRuleModal();
        RuleFormKind = RuleKind.ProcessName;
        RuleFormValue = target.ProcessName;
        RuleFormLabel = target.ProcessName;
    }

    [RelayCommand]
    public void ToggleConnectionProcessInGameMode(ConnectionItemViewModel? item)
    {
        var target = item ?? SelectedConnectionDetail;
        if (target is null || !target.CanCreateProcessRule) return;
        var normalized = GameModeDetector.NormalizeProcessNames([target.ProcessName]).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(normalized)) return;

        var current = GameModeDetector.NormalizeProcessNames(_ws.Settings.GameModeProcessNames ?? [.. GameModeDetector.DefaultGameProcessNames]);
        bool added;
        if (current.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            current.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
            added = false;
        }
        else
        {
            current.Add(normalized);
            added = true;
        }

        _ws.Settings.GameModeProcessNames = current;
        _repo.Save(_ws);
        SyncGameModeProcessChips();
        TriggerImmediateGameModeScan();
        ShowToast(
            added
                ? $"已将 {normalized} 加入游戏模式（启动时将自动跳过 AsyaWave 虚拟网卡）"
                : $"已将 {normalized} 移出游戏模式",
            added ? "ok" : "info");
    }

    [RelayCommand]
    public void CreateRuleFromConnectionHost(ConnectionItemViewModel? item)
    {
        var target = item ?? SelectedConnectionDetail;
        if (target is null || string.IsNullOrWhiteSpace(target.Host)) return;
        IsConnectionDetailOpen = false;
        OpenNewRuleModal();
        RuleFormKind = RuleKind.DomainSuffix;
        RuleFormValue = target.Host;
        RuleFormLabel = target.Host;
    }

    private void OnConnectionsReceived(ConnectionsSnapshot snap)
    {
        PostUi(() =>
        {
            var now = DateTimeOffset.UtcNow;
            double dt = Math.Clamp((now - _lastConnectionsTick).TotalSeconds, 0.5, 5.0);
            _lastConnectionsTick = now;

            var nextActive = new Dictionary<string, ConnectionRecord>(snap.Connections.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var raw in snap.Connections)
            {
                long upSpeed = 0, downSpeed = 0;
                if (_activeConnections.TryGetValue(raw.Id, out var prev))
                {
                    upSpeed = (long)Math.Max(0, (raw.UploadBytes - prev.UploadBytes) / dt);
                    downSpeed = (long)Math.Max(0, (raw.DownloadBytes - prev.DownloadBytes) / dt);
                }

                nextActive[raw.Id] = raw with
                {
                    UploadSpeedBytesPerSec = upSpeed,
                    DownloadSpeedBytesPerSec = downSpeed
                };
            }

            foreach (var kv in _activeConnections)
            {
                if (!nextActive.ContainsKey(kv.Key))
                {
                    _closedConnections.Insert(0, kv.Value with
                    {
                        IsClosed = true,
                        ClosedAt = now,
                        UploadSpeedBytesPerSec = 0,
                        DownloadSpeedBytesPerSec = 0
                    });
                }
            }
            TrimClosedConnections();

            _activeConnections = nextActive;
            ActiveConnectionCount = _activeConnections.Count;
            ClosedConnectionCount = _closedConnections.Count;
            TotalDownloadText = ConnectionFilterEngine.FormatBytes(snap.DownloadTotal);
            TotalUploadText = ConnectionFilterEngine.FormatBytes(snap.UploadTotal);

            if (ActiveTabIndex == 3)
            {
                SyncConnectionFilterOptions();
                if (!IsConnectionsPaused)
                    RebuildFilteredConnections();
            }
        });
    }

    private void ArchiveAllActiveConnectionsOnStop()
    {
        if (_activeConnections.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var conn in _activeConnections.Values)
            {
                _closedConnections.Insert(0, conn with
                {
                    IsClosed = true,
                    ClosedAt = now,
                    UploadSpeedBytesPerSec = 0,
                    DownloadSpeedBytesPerSec = 0
                });
            }
            TrimClosedConnections();
            _activeConnections.Clear();
        }
        ActiveConnectionCount = 0;
        ClosedConnectionCount = _closedConnections.Count;
        SyncConnectionFilterOptions();
        if (ActiveTabIndex == 3)
            RebuildFilteredConnections();
    }

    private void TrimClosedConnections()
    {
        const int maxClosed = 300;
        if (_closedConnections.Count > maxClosed)
            _closedConnections.RemoveRange(maxClosed, _closedConnections.Count - maxClosed);
    }

    internal void ApplyConnectionsSnapshotForTest(ConnectionsSnapshot snap) => OnConnectionsReceived(snap);

    private void SyncConnectionFilterOptions()
    {
        var allConns = _activeConnections.Values.Concat(_closedConnections);

        var processes = allConns
            .Select(c => c.DisplayProcess)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!string.IsNullOrWhiteSpace(SelectedConnectionProcess) &&
            !processes.Contains(SelectedConnectionProcess, StringComparer.OrdinalIgnoreCase))
        {
            processes.Add(SelectedConnectionProcess);
            processes.Sort(StringComparer.OrdinalIgnoreCase);
        }

        if (!processes.SequenceEqual(_lastProcessOptionKeys, StringComparer.OrdinalIgnoreCase))
        {
            _lastProcessOptionKeys = processes;
            _isSyncingConnectionOptions = true;
            try
            {
                SyncFilterOptionsInPlace(ConnectionProcessOptions, AllProcessOption, processes);
                var currentOption = FindOrEnsureOption(ConnectionProcessOptions, AllProcessOption, SelectedConnectionProcess);
                if (!ReferenceEquals(SelectedConnectionProcessOption, currentOption))
                    SelectedConnectionProcessOption = currentOption;
            }
            finally
            {
                _isSyncingConnectionOptions = false;
            }
        }

        var rules = allConns
            .Select(c => c.DisplayRule)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!string.IsNullOrWhiteSpace(SelectedConnectionRule) &&
            !rules.Contains(SelectedConnectionRule, StringComparer.OrdinalIgnoreCase))
        {
            rules.Add(SelectedConnectionRule);
            rules.Sort(StringComparer.OrdinalIgnoreCase);
        }

        if (!rules.SequenceEqual(_lastRuleOptionKeys, StringComparer.OrdinalIgnoreCase))
        {
            _lastRuleOptionKeys = rules;
            _isSyncingConnectionOptions = true;
            try
            {
                SyncFilterOptionsInPlace(ConnectionRuleOptions, AllRuleOption, rules);
                var currentOption = FindOrEnsureOption(ConnectionRuleOptions, AllRuleOption, SelectedConnectionRule);
                if (!ReferenceEquals(SelectedConnectionRuleOption, currentOption))
                    SelectedConnectionRuleOption = currentOption;
            }
            finally
            {
                _isSyncingConnectionOptions = false;
            }
        }
    }

    private static void SyncFilterOptionsInPlace(
        ObservableCollection<ConnectionFilterOption> options,
        ConnectionFilterOption allOption,
        List<string> desiredKeys)
    {
        if (options.Count == 0 || !ReferenceEquals(options[0], allOption))
        {
            options.Remove(allOption);
            options.Insert(0, allOption);
        }

        var desiredSet = new HashSet<string>(desiredKeys, StringComparer.OrdinalIgnoreCase);
        for (int i = options.Count - 1; i >= 1; i--)
        {
            if (!desiredSet.Contains(options[i].Value))
                options.RemoveAt(i);
        }

        for (int idx = 0; idx < desiredKeys.Count; idx++)
        {
            var key = desiredKeys[idx];
            int targetPos = idx + 1;
            int existingIdx = -1;
            for (int j = 1; j < options.Count; j++)
            {
                if (string.Equals(options[j].Value, key, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx == -1)
            {
                options.Insert(Math.Min(targetPos, options.Count), new ConnectionFilterOption { Value = key, Label = key });
            }
            else if (existingIdx != targetPos && targetPos < options.Count)
            {
                options.Move(existingIdx, targetPos);
            }
        }
    }

    private static ConnectionFilterOption FindOrEnsureOption(
        ObservableCollection<ConnectionFilterOption> options,
        ConnectionFilterOption allOption,
        string? value)
    {
        if (options.Count == 0 || !ReferenceEquals(options[0], allOption))
        {
            options.Remove(allOption);
            options.Insert(0, allOption);
        }

        if (string.IsNullOrWhiteSpace(value))
            return allOption;

        foreach (var opt in options)
        {
            if (string.Equals(opt.Value, value, StringComparison.OrdinalIgnoreCase))
                return opt;
        }

        var created = new ConnectionFilterOption { Value = value, Label = value };
        int insertAt = 1;
        while (insertAt < options.Count &&
               StringComparer.OrdinalIgnoreCase.Compare(options[insertAt].Value, value) < 0)
        {
            insertAt++;
        }
        options.Insert(insertAt, created);
        return created;
    }

    private void RebuildFilteredConnections()
    {
        IEnumerable<ConnectionRecord> source = ShowClosedConnections
            ? _closedConnections
            : _activeConnections.Values;

        var scope = ConnectionFilterScopeKey switch
        {
            "PROCESS" => ConnectionFilterScope.Process,
            "RULE" => ConnectionFilterScope.Rule,
            "HOST_IP" => ConnectionFilterScope.HostIp,
            _ => ConnectionFilterScope.All
        };

        var sortMode = SelectedConnectionSort switch
        {
            "download" => ConnectionSortMode.DownloadDesc,
            "upload" => ConnectionSortMode.UploadDesc,
            "speed" => ConnectionSortMode.SpeedDesc,
            _ => ConnectionSortMode.Newest
        };

        var criteria = new ConnectionFilterCriteria(
            ConnectionSearchText,
            scope,
            SelectedConnectionProcess,
            SelectedConnectionRule,
            ConnectionFilterCaseSensitive,
            ConnectionFilterExactMatch,
            ConnectionFilterUseRegex);

        var matched = ConnectionFilterEngine.Apply(source, criteria, sortMode, out var regexError);
        ConnectionRegexError = regexError is null ? string.Empty : $"正则无效：{regexError}";

        const int maxDisplay = 200;
        FilteredConnections.Clear();
        foreach (var item in matched.Take(maxDisplay))
            FilteredConnections.Add(new ConnectionItemViewModel(item));

        HasFilteredConnections = FilteredConnections.Count > 0;
        ConnectionsTruncatedNote = matched.Count > maxDisplay
            ? $"当前匹配 {matched.Count} 条连接，已展示前 {maxDisplay} 条（可使用进程/规则/IP 筛选缩小范围）"
            : string.Empty;
    }

    private static string FormatRate(long bytesPerSec) => bytesPerSec switch
    {
        >= 1024 * 1024 => $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s",
        >= 1024 => $"{bytesPerSec / 1024.0:0.0} KB/s",
        _ => $"{bytesPerSec} B/s"
    };

    // ──────────────────────────────────────────────────────────────────
    // View Projection & Live Compiler Sync
    // ──────────────────────────────────────────────────────────────────
    private void SyncSettingsToProperties()
    {
        _isSyncingSettings = true;
        try
        {
            ActiveMode = _ws.Settings.Mode;
            IsGlobalMode = string.Equals(ActiveMode, "global", StringComparison.OrdinalIgnoreCase);
            SystemProxyEnabled = _ws.Settings.SystemProxyEnabled;
            SystemProxyGuardEnabled = _ws.Settings.SystemProxyGuardEnabled;
            BypassProcessesText = string.Join(", ", MihomoConfigCompiler.NormalizeBypassProcessList(_ws.Settings.BypassProcessNames));
            AutoGameModeEnabled = _ws.Settings.AutoGameModeEnabled;
            GameModePauseTun = _ws.Settings.GameModePauseTun;
            _ws.Settings.GameModeProcessNames ??= [.. GameModeDetector.DefaultGameProcessNames];
            SyncGameModeProcessChips();
            CoreChannel = string.IsNullOrWhiteSpace(_ws.Settings.CoreChannel) ? "bundled" : _ws.Settings.CoreChannel;
            UpdateChannel = string.IsNullOrWhiteSpace(_ws.Settings.UpdateChannel) ? "release" : _ws.Settings.UpdateChannel;
            MixedPort = _ws.Settings.MixedPort;
            AllowLan = _ws.Settings.AllowLan;
            Ipv6Enabled = _ws.Settings.Ipv6;
            TunStack = _ws.Settings.TunStack;
            TunStrictRoute = _ws.Settings.TunStrictRoute;
            CloseToTray = _ws.Settings.CloseToTray;
            AutoStartProxy = _ws.Settings.AutoStartProxy;
            if (!_isTestMode)
                AutoStartOnBoot = WindowsSystemProxy.IsAutoStartEnabled();
            RuleAutoUpdate = _ws.Settings.RuleAutoUpdate;
            RuleUpdateIntervalHours = _ws.Settings.RuleUpdateIntervalHours;
        }
        finally
        {
            _isSyncingSettings = false;
        }
    }

    private void RebuildAllViews(bool recompile)
    {
        if (recompile)
        {
            _lastCompiled = MihomoConfigCompiler.Compile(_ws);
            CompiledYaml = _lastCompiled.Yaml;

            int errs = _lastCompiled.Diagnostics.Count(d => d.Severity == "Error");
            int warns = _lastCompiled.Diagnostics.Count(d => d.Severity == "Warning");
            ValidationHasIssues = errs > 0 || warns > 0;
            ValidationBannerText = errs > 0
                ? $"{errs} 项错误 · {warns} 项警告"
                : warns > 0
                    ? $"{warns} 条提示 · {_lastCompiled.Diagnostics.First(d => d.Severity == "Warning").Message}"
                    : "配置校验通过";
        }

        TotalNodeCount = _ws.Nodes.Count;
        TotalGroupCount = _ws.Groups.Count;

        RebuildHomeTelemetry();
        RebuildNodeList();
        RebuildGroupsBoard();
        RebuildRulesView();
        RebuildSubscriptions();
    }

    private void RebuildHomeTelemetry()
    {
        var route = MihomoConfigCompiler.ResolveActiveRouteInfo(_ws);
        GlobalExitLabel = string.IsNullOrWhiteSpace(_ws.Settings.GlobalExitId)
            ? "跟随默认 (DIRECT)"
            : ResolveEntityName(_ws.Settings.GlobalExitId);

        if (string.Equals(_ws.Settings.Mode, "direct", StringComparison.OrdinalIgnoreCase))
        {
            HomeRouteTitle = "全部直连";
            HomeChainBadge = "DIRECT";
            HasHomeChainBadge = true;
            HomeSummaryLine = "所有流量直接出站，不经过代理规则";
        }
        else if (string.Equals(_ws.Settings.Mode, "global", StringComparison.OrdinalIgnoreCase))
        {
            HomeRouteTitle = GlobalExitLabel;
            HomeChainBadge = route.ChainBadge ?? "GLOBAL";
            HasHomeChainBadge = true;
            HomeSummaryLine = "全局代理模式 · 所有流量走指定出口";
        }
        else
        {
            var defaultGrp = _ws.Groups.FirstOrDefault(g => g.Id == _ws.Settings.DefaultGroupId) ?? _ws.Groups.FirstOrDefault();
            var defaultSel = defaultGrp is not null && !string.IsNullOrEmpty(defaultGrp.SelectedMemberId)
                ? ResolveEntityName(defaultGrp.SelectedMemberId)
                : "DIRECT";
            HomeRouteTitle = "规则分流";
            HomeChainBadge = defaultGrp is not null ? $"{defaultGrp.Name} → {defaultSel}" : string.Empty;
            HasHomeChainBadge = !string.IsNullOrEmpty(HomeChainBadge);
            HomeSummaryLine = $"{_ws.Groups.Count} 策略组 · {_ws.Rules.Count} 分流规则 · {_ws.Nodes.Count} 节点";
        }

        var primaryNode = route.Hops.LastOrDefault() ?? _ws.Nodes.FirstOrDefault();
        if (primaryNode is not null && IsNodeTesting(primaryNode.Id))
        {
            HomeLatencyBig = "测速中";
            HomeLatencyUnit = "";
            HomeLatencyColorHex = "#7EB5C9";
            IsHomeLatencyTesting = true;
        }
        else if (primaryNode is { LatencyMs: < 0 })
        {
            HomeLatencyBig = "超时";
            HomeLatencyUnit = "";
            HomeLatencyColorHex = "#D95852";
            IsHomeLatencyTesting = false;
        }
        else if (primaryNode is { LatencyMs: > 0 })
        {
            HomeLatencyBig = primaryNode.LatencyIsApprox ? $"≈{primaryNode.LatencyMs}" : primaryNode.LatencyMs.Value.ToString();
            HomeLatencyUnit = "ms";
            HomeLatencyColorHex = "#EAEFF7";
            IsHomeLatencyTesting = false;
        }
        else
        {
            HomeLatencyBig = "—";
            HomeLatencyUnit = "";
            HomeLatencyColorHex = "#6F7B8F";
            IsHomeLatencyTesting = false;
        }

        GlobeTopologyChanged?.Invoke(_ws.Nodes, route.Hops);
    }

    private void RebuildNodeList()
    {
        var q = NodeSearchText.Trim();

        FilteredNodes.Clear();
        foreach (var n in _ws.Nodes)
        {
            if (SelectedProtocolFilter != "ALL" && !string.Equals(n.ProtocolBadge, SelectedProtocolFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(q) &&
                !n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.ProtocolBadge.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !n.Server.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;

            FilteredNodes.Add(new NodeItemViewModel(n, IsNodeTesting(n.Id)));
        }
    }

    private void RebuildGroupsBoard()
    {
        var nodeMap = _ws.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var groupMap = _ws.Groups.ToDictionary(g => g.Id, StringComparer.OrdinalIgnoreCase);

        Groups.Clear();
        foreach (var grp in _ws.Groups)
        {
            string currentExit = ComputeGroupCurrentExitLabel(grp, nodeMap, groupMap);
            bool expanded = _groupRulesExpandedMap.GetValueOrDefault(grp.Id, false);
            var gvm = new GroupItemViewModel(this, grp, currentExit, expanded)
            {
                IsTesting = IsGroupTesting(grp)
            };

            if (grp.IsRelay)
            {
                foreach (var mid in grp.MemberIds)
                {
                    if (!nodeMap.TryGetValue(mid, out var node)) continue;
                    var atm = RegionGeoCatalog.ComputeAtmosphere(node, DateTimeOffset.UtcNow);
                    gvm.RelayHops.Add(new RelayHopViewModel
                    {
                        NodeId = node.Id,
                        Name = node.Name,
                        ProtocolBadge = node.ProtocolBadge,
                        LatencyText = FormatChipLatencyText(node),
                        HorizonHex = atm.HorizonHex,
                        IsTesting = IsNodeTesting(node.Id),
                        IsTimeout = node.LatencyMs is < 0
                    });
                }
            }
            else
            {
                var orderedMemberIds = MihomoConfigCompiler.OrderGroupMemberIds(grp, nodeMap, groupMap);
                string? autoWinnerId = null;
                if (grp.Type == ProxyGroupType.UrlTest)
                {
                    autoWinnerId = orderedMemberIds
                        .Select(id => nodeMap.TryGetValue(id, out var n) ? n : null)
                        .Where(n => n is { LatencyMs: > 0 })
                        .OrderBy(n => n!.LatencyMs!.Value)
                        .FirstOrDefault()?.Id ?? orderedMemberIds.FirstOrDefault();
                }
                else if (grp.Type == ProxyGroupType.Fallback)
                {
                    autoWinnerId = orderedMemberIds.FirstOrDefault();
                }

                foreach (var mid in orderedMemberIds)
                {
                    bool selected = grp.Type == ProxyGroupType.Select &&
                                    string.Equals(grp.SelectedMemberId, mid, StringComparison.OrdinalIgnoreCase);
                    bool autoSelected = !selected && !string.IsNullOrEmpty(autoWinnerId) &&
                                        string.Equals(autoWinnerId, mid, StringComparison.OrdinalIgnoreCase);

                    if (nodeMap.TryGetValue(mid, out var node))
                    {
                        var atm = RegionGeoCatalog.ComputeAtmosphere(node, DateTimeOffset.UtcNow);
                        gvm.Members.Add(new GroupMemberChipViewModel
                        {
                            MemberId = node.Id,
                            GroupId = grp.Id,
                            Label = node.Name,
                            Badge = node.ProtocolBadge,
                            LatencyText = FormatChipLatencyText(node),
                            AccentHex = atm.HorizonHex,
                            IsSelected = selected,
                            IsAutoSelected = autoSelected,
                            IsTesting = IsNodeTesting(node.Id),
                            IsLatencyTimeout = node.LatencyMs is < 0
                        });
                    }
                    else if (groupMap.TryGetValue(mid, out var nested))
                    {
                        gvm.Members.Add(new GroupMemberChipViewModel
                        {
                            MemberId = nested.Id,
                            GroupId = grp.Id,
                            Label = nested.Name,
                            Badge = nested.IsRelay ? $"RELAY·{nested.MemberIds.Count}阶" : nested.TypeBadge,
                            LatencyText = "",
                            AccentHex = nested.AccentHex,
                            IsGroup = true,
                            IsSelected = selected,
                            IsAutoSelected = autoSelected
                        });
                    }
                    else if (mid is "DIRECT" or "REJECT")
                    {
                        gvm.Members.Add(new GroupMemberChipViewModel
                        {
                            MemberId = mid,
                            GroupId = grp.Id,
                            Label = mid,
                            Badge = mid == "DIRECT" ? "↗" : "⊘",
                            LatencyText = "",
                            AccentHex = mid == "DIRECT" ? "#86C2A8" : "#FF5E3A",
                            IsBuiltin = true,
                            IsSelected = selected,
                            IsAutoSelected = autoSelected
                        });
                    }
                }
            }

            PopulateGroupRules(gvm.Rules, grp.Id, grp.AccentHex);
            Groups.Add(gvm);
        }

        // System Policy Cards at bottom (DIRECT & REJECT — identical to ClashAndroid!)
        SystemPolicyCards.Clear();
        var directCard = new SystemPolicyCardViewModel(this, "DIRECT", "直连：不经过代理，直接访问目标", "#86C2A8", _groupRulesExpandedMap.GetValueOrDefault("DIRECT", false));
        PopulateGroupRules(directCard.Rules, "DIRECT", "#86C2A8");
        SystemPolicyCards.Add(directCard);

        var rejectCard = new SystemPolicyCardViewModel(this, "REJECT", "拒绝：命中即断开，不发出请求", "#FF5E3A", _groupRulesExpandedMap.GetValueOrDefault("REJECT", false));
        PopulateGroupRules(rejectCard.Rules, "REJECT", "#FF5E3A");
        SystemPolicyCards.Add(rejectCard);
    }

    private void PopulateGroupRules(ObservableCollection<GroupRuleMiniViewModel> dest, string targetId, string accentHex)
    {
        foreach (var r in _ws.Rules.Where(x => string.Equals(x.TargetId, targetId, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(x => (int)x.Zone).ThenBy(x => x.Priority))
        {
            var zoneHex = r.Zone switch
            {
                RuleZone.Local => "#8EC5D6",
                RuleZone.Online => "#F3B87E",
                RuleZone.Geo => "#86C2A8",
                _ => "#A8B1C0"
            };
            dest.Add(new GroupRuleMiniViewModel
            {
                RuleId = r.Id,
                TargetId = r.TargetId,
                Zone = r.Zone.ToString(),
                KindBadge = r.KindBadge,
                Summary = string.IsNullOrWhiteSpace(r.DisplayName) ? r.Value : r.DisplayName,
                AccentHex = accentHex,
                ZoneAccentHex = zoneHex
            });
        }
    }

    private string ComputeGroupCurrentExitLabel(ProxyGroup grp, Dictionary<string, ProxyNode> nodeMap, Dictionary<string, ProxyGroup> groupMap)
    {
        if (grp.IsRelay)
        {
            return _relayChainLatencyByGroupId.TryGetValue(grp.Id, out var chainMs)
                ? FormatRelayChainLatencyLabel(chainMs)
                : string.Empty;
        }
        if (grp.Type == ProxyGroupType.LoadBalance) return grp.MemberIds.Count > 0 ? $"均衡 · {grp.MemberIds.Count} 成员" : string.Empty;
        if (grp.Type == ProxyGroupType.UrlTest)
        {
            var best = grp.MemberIds
                .Select(id => nodeMap.TryGetValue(id, out var n) ? n : null)
                .Where(n => n is { LatencyMs: > 0 })
                .OrderBy(n => n!.LatencyMs!.Value)
                .FirstOrDefault();
            return best is not null ? $"当前 {best.Name} · {best.LatencyMs}ms" : string.Empty;
        }
        if (!string.IsNullOrWhiteSpace(grp.SelectedMemberId) && grp.MemberIds.Contains(grp.SelectedMemberId))
            return $"当前 {ResolveEntityName(grp.SelectedMemberId)}";
        return string.Empty;
    }

    private void RebuildRulesView()
    {
        // Left Target Rail
        RuleTargetRail.Clear();
        RuleTargetRail.Add(new RuleTargetRailItem
        {
            Id = "ALL",
            IndexCode = "00",
            Name = "全部规则",
            Count = _ws.Rules.Count,
            CanDrop = false,
            IsActive = SelectedRuleTargetFilter == "ALL"
        });

        for (int i = 0; i < _ws.Groups.Count; i++)
        {
            var g = _ws.Groups[i];
            RuleTargetRail.Add(new RuleTargetRailItem
            {
                Id = g.Id,
                IndexCode = $"{i + 1:D2}",
                Name = g.Name,
                Count = _ws.Rules.Count(r => string.Equals(r.TargetId, g.Id, StringComparison.OrdinalIgnoreCase)),
                CanDrop = true,
                IsActive = string.Equals(SelectedRuleTargetFilter, g.Id, StringComparison.OrdinalIgnoreCase)
            });
        }

        RuleTargetRail.Add(new RuleTargetRailItem
        {
            Id = "DIRECT",
            IndexCode = "D0",
            Name = "DIRECT 直连",
            Count = _ws.Rules.Count(r => r.TargetId == "DIRECT"),
            CanDrop = true,
            IsActive = SelectedRuleTargetFilter == "DIRECT"
        });
        RuleTargetRail.Add(new RuleTargetRailItem
        {
            Id = "REJECT",
            IndexCode = "R0",
            Name = "REJECT 拦截",
            Count = _ws.Rules.Count(r => r.TargetId == "REJECT"),
            CanDrop = true,
            IsActive = SelectedRuleTargetFilter == "REJECT"
        });

        // 4-Zone Rule Rows
        var rsMap = _ws.RuleSets.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var q = RuleSearchText.Trim();

        LocalRules.Clear();
        OnlineRules.Clear();
        GeoRules.Clear();
        TerminalRules.Clear();

        void FillZone(RuleZone zone, ObservableCollection<RuleRowViewModel> dest)
        {
            var items = _ws.Rules
                .Where(r => r.Zone == zone)
                .Where(r => SelectedRuleTargetFilter == "ALL" || string.Equals(r.TargetId, SelectedRuleTargetFilter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Priority)
                .ToList();

            int ord = 0;
            foreach (var r in items)
            {
                var targetName = ResolveEntityName(r.TargetId);
                var title = string.IsNullOrWhiteSpace(r.DisplayName) ? r.Value : r.DisplayName;
                if (!string.IsNullOrEmpty(q) &&
                    !title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !r.Value.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !targetName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !r.KindBadge.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                ord++;
                string detail = r.Value;
                string cacheStatus = string.Empty;
                if (r.Kind == RuleKind.RuleSet && rsMap.TryGetValue(r.Value, out var rs))
                {
                    detail = rs.EntryCount > 0 ? $"{rs.EntryCount:N0} 条 · .{rs.Format.ToString().ToLowerInvariant()}" : rs.Url;
                    cacheStatus = !string.IsNullOrEmpty(rs.LastError)
                        ? "更新失败"
                        : rs.LastUpdatedAt is { } ts
                            ? $"缓存于 {ts.ToLocalTime():MM/dd HH:mm}"
                            : "云端同步";
                }
                else if (r.Kind == RuleKind.Match)
                {
                    detail = string.Empty;
                }

                dest.Add(new RuleRowViewModel
                {
                    Model = r,
                    OrdinalText = $"{ord:D2}",
                    KindBadge = r.KindBadge,
                    Title = title,
                    DetailText = detail,
                    TargetId = r.TargetId,
                    TargetName = targetName,
                    TargetAccentHex = ResolveTargetAccent(r.TargetId),
                    ZoneKey = zone.ToString(),
                    CacheStatusText = cacheStatus
                });
            }
        }

        FillZone(RuleZone.Local, LocalRules);
        FillZone(RuleZone.Online, OnlineRules);
        FillZone(RuleZone.Geo, GeoRules);
        FillZone(RuleZone.Terminal, TerminalRules);
    }

    private void RebuildSubscriptions()
    {
        Subscriptions.Clear();
        foreach (var s in _ws.Subscriptions)
        {
            bool syncing;
            lock (_testStateLock)
                syncing = _syncingSubIds.Contains(s.Id);
            Subscriptions.Add(new SubscriptionItemViewModel { Model = s, IsSyncing = syncing });
        }
    }

    private void RefreshImportGroupOptions()
    {
        ImportGroupOptions.Clear();
        ImportGroupOptions.Add(new RuleTargetRailItem { Id = "", IndexCode = "00", Name = "仅放入节点池（稍后拖拽编排）", Count = 0, CanDrop = false });
        for (int i = 0; i < _ws.Groups.Count; i++)
        {
            var g = _ws.Groups[i];
            ImportGroupOptions.Add(new RuleTargetRailItem { Id = g.Id, IndexCode = $"{i + 1:D2}", Name = $"同时加入「{g.Name}」", Count = g.MemberIds.Count, CanDrop = false });
        }
    }

    private void RefreshRuleFormTargets()
    {
        RuleFormTargets.Clear();
        for (int i = 0; i < _ws.Groups.Count; i++)
        {
            var g = _ws.Groups[i];
            RuleFormTargets.Add(new RuleTargetRailItem { Id = g.Id, IndexCode = $"{i + 1:D2}", Name = g.Name, Count = g.MemberIds.Count, CanDrop = false });
        }
        RuleFormTargets.Add(new RuleTargetRailItem { Id = "DIRECT", IndexCode = "D0", Name = "DIRECT 直连", Count = 0, CanDrop = false });
        RuleFormTargets.Add(new RuleTargetRailItem { Id = "REJECT", IndexCode = "R0", Name = "REJECT 拦截", Count = 0, CanDrop = false });
    }

    private int NextPriorityInZone(RuleZone zone)
    {
        var peers = _ws.Rules.Where(r => r.Zone == zone).ToList();
        return peers.Count == 0 ? 10 : peers.Max(r => r.Priority) + 10;
    }

    public string ResolveEntityName(string id)
    {
        if (id is "DIRECT" or "REJECT") return id;
        var g = _ws.Groups.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (g is not null) return g.Name;
        var n = _ws.Nodes.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (n is not null) return n.Name;
        return id;
    }

    private string ResolveTargetAccent(string targetId)
    {
        if (targetId == "DIRECT") return "#86C2A8";
        if (targetId == "REJECT") return "#FF5E3A";
        return _ws.Groups.FirstOrDefault(g => string.Equals(g.Id, targetId, StringComparison.OrdinalIgnoreCase))?.AccentHex ?? "#F3B87E";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        lock (_toastLock)
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            _toastCts = null;
        }

        try { _proxyGuardCts?.Cancel(); } catch { /* ignore */ }
        _proxyGuardCts?.Dispose();
        _proxyGuardCts = null;

        try { _gameModeCts?.Cancel(); } catch { /* ignore */ }
        _gameModeCts?.Dispose();
        _gameModeCts = null;

        lock (_recoveryLock)
        {
            try { _recoveryDebounceCts?.Cancel(); } catch { /* ignore */ }
            _recoveryDebounceCts?.Dispose();
            _recoveryDebounceCts = null;
        }
        UnregisterSystemPowerAndNetworkHooks();

        lock (_testStateLock)
        {
            foreach (var cts in _nodeFlashCts.Values)
            {
                try { cts.Cancel(); } catch { /* ignore */ }
                cts.Dispose();
            }
            _nodeFlashCts.Clear();
            _testingNodeIds.Clear();
            _syncingSubIds.Clear();
        }

        _mihomo.TrafficReceived -= OnTrafficReceived;
        _mihomo.ConnectionsReceived -= OnConnectionsReceived;
        _mihomo.LogReceived -= OnCoreLogReceived;
        _mihomo.RunningStateChanged -= OnRunningStateChanged;
        _mihomo.PortsAutoAdjusted -= OnPortsAutoAdjusted;
        _mihomo.TunRuntimeStateChanged -= OnTunRuntimeStateChanged;

        bool wasRunning = _mihomo.IsRunning || IsCoreRunning;
        bool hadTun = wasRunning && (IsTunEnabled || IsTunRuntimeActive);
        if (!_isTestMode && ((SystemProxyEnabled && wasRunning) || WindowsSystemProxy.IsSystemProxyPointingToLocalPort(_ws.Settings.MixedPort)))
            WindowsSystemProxy.SetSystemProxy(false, _ws.Settings.MixedPort);
        _mihomo.Dispose();
        if (!_isTestMode && hadTun)
            WindowsSystemProxy.FlushDnsCache();
    }
}
