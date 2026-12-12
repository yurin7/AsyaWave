using System.ComponentModel;
using AsyaWave.Desktop.Services;
using AsyaWave.Desktop.ViewModels;
using AsyaWave.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AsyaWave.Desktop;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _toggleTxMenuItem;
    private NativeMenuItem? _sysProxyMenuItem;
    private NativeMenuItem? _tunMenuItem;
    private NativeMenuItem? _modeRuleMenuItem;
    private NativeMenuItem? _modeGlobalMenuItem;
    private NativeMenuItem? _modeDirectMenuItem;
    private bool _isSyncingTray;
    private bool _isShuttingDown;
    private long _lastSpeedTooltipTickMs;
    private string _lastTrayToolTip = string.Empty;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var dataDirOverride = Program.ResolveDataDirOverride(desktop.Args);
            _mainViewModel = new MainViewModel(dataDirOverride);
            var tabArg = desktop.Args?.FirstOrDefault(a => a.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase));
            if (tabArg is not null && int.TryParse(tabArg["--tab=".Length..], out int tabIdx))
                _mainViewModel.SwitchTab(tabIdx);

            bool startMinimized = desktop.Args?.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)) == true;

            _mainWindow = new MainWindow { DataContext = _mainViewModel };
            if (!startMinimized)
                desktop.MainWindow = _mainWindow;

            _mainViewModel.ExplicitExitRequested += () => Dispatcher.UIThread.Post(() => ShutdownApp(desktop));
            _mainViewModel.BeforeElevationRelaunch += SingleInstanceGuard.Release;
            _mainViewModel.PropertyChanged += OnViewModelPropertyChanged;

            SetupTrayIcon(desktop);
            SingleInstanceGuard.StartListening(
                onActivateRequested: () => Dispatcher.UIThread.Post(() => ShowMainWindow(desktop)),
                onQuitRequested: () => Dispatcher.UIThread.Post(() => ShutdownApp(desktop)));

            desktop.ShutdownRequested += (_, _) => CleanupOnExit();
            desktop.Exit += (_, _) => CleanupOnExit();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void ShowMainWindow(IClassicDesktopStyleApplicationLifetime? desktop = null)
    {
        if (_mainWindow is null) return;
        desktop ??= ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        if (desktop is not null && desktop.MainWindow is null)
            desktop.MainWindow = _mainWindow;
        _mainWindow.RestoreFromTray();
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_mainViewModel is null || _mainWindow is null) return;

        WindowIcon? icon = null;
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://AsyaWave/Assets/asyawave.ico"));
            icon = new WindowIcon(iconStream);
        }
        catch
        {
            // Continue without custom tray icon if asset fails to load
        }

        var showItem = new NativeMenuItem("显示主窗口");
        showItem.Click += (_, _) => ShowMainWindow(desktop);

        var openConnItem = new NativeMenuItem("打开连接监控");
        openConnItem.Click += (_, _) =>
        {
            _mainViewModel?.SwitchTab(3);
            ShowMainWindow(desktop);
        };

        _toggleTxMenuItem = new NativeMenuItem("启动代理");
        _toggleTxMenuItem.Click += async (_, _) =>
        {
            try
            {
                if (_mainViewModel is not null)
                    await _mainViewModel.ToggleTransmitAsync();
            }
            catch { /* isolate tray async exceptions */ }
        };

        _sysProxyMenuItem = new NativeMenuItem("系统代理")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox
        };
        _sysProxyMenuItem.Click += (_, _) =>
        {
            if (_isSyncingTray || _mainViewModel is null) return;
            _mainViewModel.SystemProxyEnabled = !_mainViewModel.SystemProxyEnabled;
        };

        _tunMenuItem = new NativeMenuItem("TUN 虚拟网卡接管")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox
        };
        _tunMenuItem.Click += async (_, _) =>
        {
            try
            {
                if (_isSyncingTray || _mainViewModel is null) return;
                await _mainViewModel.ToggleTunAsync();
                SyncTrayState();
            }
            catch { /* isolate tray async exceptions */ }
        };

        _modeRuleMenuItem = new NativeMenuItem("RULE · 规则分流") { ToggleType = NativeMenuItemToggleType.Radio };
        _modeRuleMenuItem.Click += async (_, _) =>
        {
            try
            {
                if (!_isSyncingTray && _mainViewModel is not null)
                    await _mainViewModel.SetModeAsync("rule");
            }
            catch { /* isolate tray async exceptions */ }
        };

        _modeGlobalMenuItem = new NativeMenuItem("GLOBAL · 全局代理") { ToggleType = NativeMenuItemToggleType.Radio };
        _modeGlobalMenuItem.Click += async (_, _) =>
        {
            try
            {
                if (!_isSyncingTray && _mainViewModel is not null)
                    await _mainViewModel.SetModeAsync("global");
            }
            catch { /* isolate tray async exceptions */ }
        };

        _modeDirectMenuItem = new NativeMenuItem("DIRECT · 全部直连") { ToggleType = NativeMenuItemToggleType.Radio };
        _modeDirectMenuItem.Click += async (_, _) =>
        {
            try
            {
                if (!_isSyncingTray && _mainViewModel is not null)
                    await _mainViewModel.SetModeAsync("direct");
            }
            catch { /* isolate tray async exceptions */ }
        };

        var modeMenu = new NativeMenuItem("分流模式")
        {
            Menu = new NativeMenu
            {
                Items =
                {
                    _modeRuleMenuItem,
                    _modeGlobalMenuItem,
                    _modeDirectMenuItem
                }
            }
        };

        var copyEnvItem = new NativeMenuItem("复制终端代理命令");
        copyEnvItem.Click += async (_, _) =>
        {
            try
            {
                if (_mainViewModel is null) return;
                var clipboard = _mainWindow?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(_mainViewModel.PowerShellProxyCommand);
                    _mainViewModel.ShowToast("已复制 PowerShell 代理环境变量命令");
                }
            }
            catch { /* isolate tray async exceptions */ }
        };

        var exitItem = new NativeMenuItem("退出 AsyaWave");
        exitItem.Click += (_, _) => ShutdownApp(desktop);

        var menu = new NativeMenu
        {
            Items =
            {
                showItem,
                openConnItem,
                new NativeMenuItemSeparator(),
                _toggleTxMenuItem,
                _sysProxyMenuItem,
                _tunMenuItem,
                modeMenu,
                copyEnvItem,
                new NativeMenuItemSeparator(),
                exitItem
            }
        };

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "AsyaWave · 待机",
            IsVisible = true,
            Menu = menu
        };
        _trayIcon.Clicked += (_, _) => ShowMainWindow(desktop);

        TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
        SyncTrayState();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.UpRateText) or nameof(MainViewModel.DownRateText))
        {
            // Avoid spamming Shell_NotifyIconW IPC while a fullscreen game is active
            if (_mainViewModel?.IsGameModeActive == true)
                return;

            long now = Environment.TickCount64;
            if (now - _lastSpeedTooltipTickMs >= 2500)
            {
                _lastSpeedTooltipTickMs = now;
                Dispatcher.UIThread.Post(UpdateTrayToolTipOnly);
            }
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.IsCoreRunning)
            or nameof(MainViewModel.IsCoreBusy)
            or nameof(MainViewModel.SystemProxyEnabled)
            or nameof(MainViewModel.TunStack)
            or nameof(MainViewModel.IsTunEnabled)
            or nameof(MainViewModel.IsTunRuntimeActive)
            or nameof(MainViewModel.IsGameModeActive)
            or nameof(MainViewModel.IsGameModeTunSuspended)
            or nameof(MainViewModel.ActiveGameProcessName)
            or nameof(MainViewModel.ActiveMode)
            or nameof(MainViewModel.MixedPort))
        {
            Dispatcher.UIThread.Post(SyncTrayState);
        }
    }

    public static string BuildTrayToolTip(
        bool isCoreRunning,
        bool isTunEnabled,
        bool isTunRuntimeActive,
        int mixedPort,
        string? upRateText,
        string? downRateText) =>
        BuildTrayToolTip(
            isCoreRunning,
            isTunEnabled,
            isTunRuntimeActive,
            mixedPort,
            upRateText,
            downRateText,
            isGameModeActive: false,
            isGameModeTunSuspended: false);

    public static string BuildTrayToolTip(
        bool isCoreRunning,
        bool isTunEnabled,
        bool isTunRuntimeActive,
        int mixedPort,
        string? upRateText,
        string? downRateText,
        bool isGameModeActive,
        bool isGameModeTunSuspended)
    {
        if (!isCoreRunning)
            return isGameModeActive ? "AsyaWave · 待机 (游戏模式)" : "AsyaWave · 待机";

        string header = isGameModeTunSuspended
            ? $"AsyaWave · 游戏模式 (TUN 已暂停 · :{mixedPort})"
            : isTunRuntimeActive
                ? (isGameModeActive
                    ? $"AsyaWave · 游戏模式 (TUN · :{mixedPort})"
                    : $"AsyaWave · 运行中 (TUN 已激活 · :{mixedPort})")
                : (isTunEnabled
                    ? $"AsyaWave · 运行中 (TUN 未生效 · :{mixedPort})"
                    : (isGameModeActive
                        ? $"AsyaWave · 游戏模式 (:{mixedPort})"
                        : $"AsyaWave · 运行中 (:{mixedPort})"));

        string up = string.IsNullOrWhiteSpace(upRateText) ? "↑ 0.0 KB/s" : upRateText.Trim();
        string down = string.IsNullOrWhiteSpace(downRateText) ? "↓ 0.0 KB/s" : downRateText.Trim();
        string tip = $"{header}\n{up}  {down}";
        return tip.Length <= 127 ? tip : tip[..127];
    }

    private void SetTrayToolTipIfChanged(string tip)
    {
        if (_trayIcon is null || string.Equals(_lastTrayToolTip, tip, StringComparison.Ordinal))
            return;
        _lastTrayToolTip = tip;
        _trayIcon.ToolTipText = tip;
    }

    private void UpdateTrayToolTipOnly()
    {
        if (_mainViewModel is null || _trayIcon is null) return;
        SetTrayToolTipIfChanged(BuildTrayToolTip(
            _mainViewModel.IsCoreRunning,
            _mainViewModel.IsTunEnabled,
            _mainViewModel.IsTunRuntimeActive,
            _mainViewModel.MixedPort,
            _mainViewModel.UpRateText,
            _mainViewModel.DownRateText,
            _mainViewModel.IsGameModeActive,
            _mainViewModel.IsGameModeTunSuspended));
    }

    private void SyncTrayState()
    {
        if (_mainViewModel is null || _trayIcon is null) return;

        _isSyncingTray = true;
        try
        {
            if (_toggleTxMenuItem is not null)
                _toggleTxMenuItem.Header = _mainViewModel.IsCoreBusy
                    ? _mainViewModel.TxButtonText
                    : (_mainViewModel.IsCoreRunning
                        ? $"停止代理 · :{_mainViewModel.MixedPort}"
                        : "启动代理");

            if (_sysProxyMenuItem is not null)
                _sysProxyMenuItem.IsChecked = _mainViewModel.SystemProxyEnabled;

            if (_tunMenuItem is not null)
            {
                _tunMenuItem.IsChecked = _mainViewModel.IsCoreRunning
                    ? (_mainViewModel.IsTunRuntimeActive && !_mainViewModel.IsGameModeTunSuspended)
                    : _mainViewModel.IsTunEnabled;
                _tunMenuItem.Header = _mainViewModel.IsGameModeTunSuspended
                    ? "TUN 虚拟网卡接管 (游戏模式已暂停)"
                    : (_mainViewModel.IsCoreRunning && _mainViewModel.IsTunEnabled
                        ? (_mainViewModel.IsTunRuntimeActive ? "TUN 虚拟网卡接管 (已激活)" : "TUN 虚拟网卡接管 (未生效)")
                        : "TUN 虚拟网卡接管");
            }

            var mode = (_mainViewModel.ActiveMode ?? "rule").ToLowerInvariant();
            if (_modeRuleMenuItem is not null) _modeRuleMenuItem.IsChecked = mode == "rule";
            if (_modeGlobalMenuItem is not null) _modeGlobalMenuItem.IsChecked = mode == "global";
            if (_modeDirectMenuItem is not null) _modeDirectMenuItem.IsChecked = mode == "direct";

            SetTrayToolTipIfChanged(BuildTrayToolTip(
                _mainViewModel.IsCoreRunning,
                _mainViewModel.IsTunEnabled,
                _mainViewModel.IsTunRuntimeActive,
                _mainViewModel.MixedPort,
                _mainViewModel.UpRateText,
                _mainViewModel.DownRateText,
                _mainViewModel.IsGameModeActive,
                _mainViewModel.IsGameModeTunSuspended));
        }
        finally
        {
            _isSyncingTray = false;
        }
    }

    private void ShutdownApp(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        _mainWindow?.AllowRealClose();
        CleanupOnExit();
        desktop.Shutdown();
    }

    private void CleanupOnExit()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _mainViewModel?.Dispose();
        SingleInstanceGuard.Release();
    }
}
