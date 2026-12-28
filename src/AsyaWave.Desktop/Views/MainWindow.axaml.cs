#pragma warning disable CS0618
using AsyaWave.Core.Compiler;
using AsyaWave.Core.Models;
using AsyaWave.Core.Utils;
using AsyaWave.Desktop.Controls;
using AsyaWave.Desktop.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AsyaWave.Desktop.Views;

public partial class MainWindow : Window
{
    private enum CapsuleDragKind { NodeFromPool, GroupMember, RuleFromGroup, RuleFromList }
    private enum DropTargetKind { None, GroupCard, RelayChain, NodePool, SystemPolicy, RuleTargetRail, RuleRow }

    private sealed class DragSession
    {
        public required CapsuleDragKind Kind { get; init; }
        public required object SourceVm { get; init; }
        public required string Badge { get; init; }
        public required string Title { get; init; }
        public required string AccentHex { get; init; }

        public string? MemberId { get; init; }
        public string? FromGroupId { get; init; }
        public bool IsGroup { get; init; }
        public bool IsBuiltin { get; init; }
        public bool IsNode => Kind == CapsuleDragKind.NodeFromPool || (!IsGroup && !IsBuiltin);

        public string? RuleId { get; init; }
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    // Registered live drop-target controls
    private readonly HashSet<Border> _groupCardControls = [];
    private readonly HashSet<RelayBlueprintChainControl> _relayControls = [];
    private readonly HashSet<Border> _sysPolicyControls = [];
    private readonly HashSet<Border> _railControls = [];
    private readonly HashSet<Border> _ruleRowControls = [];

    // Unified tactile capsule pickup / drag-and-drop state
    private readonly DispatcherTimer _longPressTimer;
    private readonly DispatcherTimer _dragAutoScrollTimer;
    private DragSession? _pendingSession;
    private Point _pressPos;
    private Point _lastPointerPos;
    private bool _isLifted;
    private ContextMenu? _activeContextMenu;

    // Active hover drop target & verdict
    private DropTargetKind _hoverTargetKind;
    private Control? _hoverTargetControl;
    private object? _hoverTargetVm;
    private DropCheckResult _hoverCheck = new(DropVerdict.Neutral, string.Empty);

    // Single-shot reject shake tracking keyed by logical target ID (prevents double-warning between Relay card & inner canvas!)
    private string? _lastShakenRejectKey;
    private readonly Dictionary<Control, DispatcherTimer> _shakeTimers = [];
    private readonly Dictionary<Border, CancellationTokenSource> _modalCloseCts = [];
    private readonly Dictionary<Button, (object? OriginalContent, CancellationTokenSource Cts)> _confirmedButtonFlashes = [];
    private MainViewModel? _boundVm;
    private int _lastAnimatedTab = -1;
    private bool _allowRealClose;

    private static readonly IBrush TealBrush = new SolidColorBrush(Color.Parse("#6EB596"));
    private static readonly IBrush RejectBrush = new SolidColorBrush(Color.Parse("#D95852"));
    private static readonly IBrush AshBrush = new SolidColorBrush(Color.Parse("#929DAE"));

    public MainWindow()
    {
        InitializeComponent();
        RenderOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);

        // OS File drop onto window -> Universal Import
        AddHandler(DragDrop.DropEvent, OnWindowFileDrop);

        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _longPressTimer.Tick += (_, _) =>
        {
            _longPressTimer.Stop();
            if (_pendingSession is not null && !_isLifted)
                LiftCapsule(_lastPointerPos);
        };

        _dragAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _dragAutoScrollTimer.Tick += OnDragAutoScrollTick;

        AddHandler(PointerWheelChangedEvent, OnWindowPointerWheelChanged, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: false);
        AddHandler(PointerPressedEvent, OnWindowPointerPressedCancelCheck, RoutingStrategies.Tunnel, handledEventsToo: false);

        PointerMoved += OnWindowPointerMoved;
        PointerReleased += OnWindowPointerReleased;
        PointerCaptureLost += OnWindowPointerCaptureLost;
        KeyDown += OnWindowKeyDown;
        DataContextChanged += OnDataContextChanged;
        Activated += (_, _) => UpdateGlobeRenderState();
        Deactivated += (_, _) => UpdateGlobeRenderState();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.GlobeTopologyChanged -= OnGlobeTopologyChanged;
            _boundVm.CoreRunningVisualChanged -= OnCoreRunningVisualChanged;
            _boundVm.ActiveTabChanged -= OnActiveTabChanged;
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.RelayLatencyVisualChanged -= OnRelayLatencyVisualChanged;
            _boundVm.TrafficSampleReceived -= OnTrafficSampleReceived;
            _boundVm = null;
        }

        if (Vm is null) return;

        _boundVm = Vm;
        Vm.GlobeTopologyChanged += OnGlobeTopologyChanged;
        Vm.CoreRunningVisualChanged += OnCoreRunningVisualChanged;
        Vm.ActiveTabChanged += OnActiveTabChanged;
        Vm.PropertyChanged += OnViewModelPropertyChanged;
        Vm.RelayLatencyVisualChanged += OnRelayLatencyVisualChanged;
        Vm.TrafficSampleReceived += OnTrafficSampleReceived;

        OnActiveTabChanged(Vm.ActiveTabIndex);
        Vm.SyncGlobeNow();
    }

    private void OnTrafficSampleReceived(double upBytesPerSec, double downBytesPerSec)
    {
        if (Dispatcher.UIThread.CheckAccess()) HomeTrafficSparkline.PushSample(upBytesPerSec, downBytesPerSec);
        else Dispatcher.UIThread.Post(() => HomeTrafficSparkline.PushSample(upBytesPerSec, downBytesPerSec));
    }

    private void OnRelayLatencyVisualChanged()
    {
        void Refresh()
        {
            foreach (var ctrl in _relayControls)
                ctrl.InvalidateVisual();
        }

        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    private void OnGlobeTopologyChanged(IReadOnlyList<ProxyNode> nodes, IReadOnlyList<ProxyNode> hops)
    {
        if (Dispatcher.UIThread.CheckAccess()) ArcticGlobe.UpdateTopology(nodes, hops);
        else Dispatcher.UIThread.Post(() => ArcticGlobe.UpdateTopology(nodes, hops));
    }

    private void OnCoreRunningVisualChanged(bool running, bool shock)
    {
        void Apply()
        {
            ArcticGlobe.SetConnected(running, shock);
            if (!running) HomeTrafficSparkline.Reset();
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (Vm is null) return;
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsImportModalOpen): SyncModalOpenClass(ModalImportBackdrop, Vm.IsImportModalOpen); break;
            case nameof(MainViewModel.IsNodeModalOpen): SyncModalOpenClass(ModalNodeBackdrop, Vm.IsNodeModalOpen); break;
            case nameof(MainViewModel.IsGroupModalOpen): SyncModalOpenClass(ModalGroupBackdrop, Vm.IsGroupModalOpen); break;
            case nameof(MainViewModel.IsMemberPickerOpen): SyncModalOpenClass(ModalMemberBackdrop, Vm.IsMemberPickerOpen); break;
            case nameof(MainViewModel.IsRuleModalOpen): SyncModalOpenClass(ModalRuleBackdrop, Vm.IsRuleModalOpen); break;
            case nameof(MainViewModel.IsOnlinePresetModalOpen): SyncModalOpenClass(ModalOnlineBackdrop, Vm.IsOnlinePresetModalOpen); break;
            case nameof(MainViewModel.IsGeoModalOpen): SyncModalOpenClass(ModalGeoBackdrop, Vm.IsGeoModalOpen); break;
            case nameof(MainViewModel.IsExistingRulePickerOpen): SyncModalOpenClass(ModalExistingRuleBackdrop, Vm.IsExistingRulePickerOpen); break;
            case nameof(MainViewModel.IsGlobalExitPickerOpen): SyncModalOpenClass(ModalQuickRouteBackdrop, Vm.IsGlobalExitPickerOpen); break;
            case nameof(MainViewModel.IsConnectionDetailOpen): SyncModalOpenClass(ModalConnectionDetailBackdrop, Vm.IsConnectionDetailOpen); break;
            case nameof(MainViewModel.IsUwpModalOpen): SyncModalOpenClass(ModalUwpBackdrop, Vm.IsUwpModalOpen); break;
            case nameof(MainViewModel.IsProcessPickerModalOpen): SyncModalOpenClass(ModalProcessPickerBackdrop, Vm.IsProcessPickerModalOpen); break;
            case nameof(MainViewModel.IsGameModeModalOpen): SyncModalOpenClass(ModalGameModeBackdrop, Vm.IsGameModeModalOpen); break;
            case nameof(MainViewModel.IsGameModeActive): UpdateGlobeRenderState(); break;
        }
    }

    private void UpdateGlobeRenderState()
    {
        bool shouldAnimate = IsVisible &&
                             IsActive &&
                             WindowState != WindowState.Minimized &&
                             Vm is { ActiveTabIndex: 0, IsGameModeActive: false };
        ArcticGlobe.SetViewActive(shouldAnimate);
    }

    public void AllowRealClose() => _allowRealClose = true;

    public void HideToTray()
    {
        CancelActiveDrag();
        ArcticGlobe.SetViewActive(false);
        Hide();
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        UpdateGlobeRenderState();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowRealClose && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            if (Vm?.CloseToTray ?? true)
                HideToTray();
            else
                Vm?.RequestExplicitExit();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelActiveDrag();
        _longPressTimer.Stop();
        _dragAutoScrollTimer.Stop();
        foreach (var t in _shakeTimers.Values)
            t.Stop();
        _shakeTimers.Clear();
        foreach (var cts in _modalCloseCts.Values)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
        _modalCloseCts.Clear();

        foreach (var entry in _confirmedButtonFlashes.Values)
        {
            try { entry.Cts.Cancel(); } catch { /* ignore */ }
            entry.Cts.Dispose();
        }
        _confirmedButtonFlashes.Clear();

        if (_boundVm is not null)
        {
            _boundVm.GlobeTopologyChanged -= OnGlobeTopologyChanged;
            _boundVm.CoreRunningVisualChanged -= OnCoreRunningVisualChanged;
            _boundVm.ActiveTabChanged -= OnActiveTabChanged;
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.RelayLatencyVisualChanged -= OnRelayLatencyVisualChanged;
            _boundVm = null;
        }

        base.OnClosed(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
            UpdateGlobeRenderState();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Vm is not null)
        {
            SyncDockSlider(Vm.ActiveTabIndex);
            UpdateGlobeRenderState();
            SyncViewEnteredClass(Vm.ActiveTabIndex);
            Vm.SyncGlobeNow();
        }
    }

    private void OnActiveTabChanged(int idx)
    {
        CancelActiveDrag();
        SyncDockSlider(idx);
        UpdateGlobeRenderState();

        if (_lastAnimatedTab != idx)
        {
            _lastAnimatedTab = idx;
            SyncViewEnteredClass(idx);
        }
    }

    private void SyncDockSlider(int tabIndex)
    {
        DockSlider.RenderTransform = TransformOperations.Parse($"translateX({tabIndex * 96}px)");
    }

    private void SyncViewEnteredClass(int activeIdx)
    {
        Control[] views = [View0, View1, View2, View3, View4];
        for (int i = 0; i < views.Length; i++)
            views[i].Classes.Set("view-entered", false);

        if (activeIdx >= 0 && activeIdx < views.Length)
        {
            var target = views[activeIdx];
            Dispatcher.UIThread.Post(() => target.Classes.Set("view-entered", true), DispatcherPriority.Render);
        }
    }

    /// <summary>
    /// Smoothly animates modal BOTH on open AND on close (delays IsVisible=false until 220ms fade/scale-out finishes!).
    /// </summary>
    private void SyncModalOpenClass(Border backdrop, bool isOpen)
    {
        if (_modalCloseCts.TryGetValue(backdrop, out var existingCts))
        {
            existingCts.Cancel();
            existingCts.Dispose();
            _modalCloseCts.Remove(backdrop);
        }

        if (isOpen)
        {
            backdrop.IsVisible = true;
            backdrop.IsHitTestVisible = true;
            backdrop.Classes.Set("modal-open", false);
            Dispatcher.UIThread.Post(() => backdrop.Classes.Set("modal-open", true), DispatcherPriority.Render);
        }
        else
        {
            backdrop.IsHitTestVisible = false;
            backdrop.Classes.Set("modal-open", false);
            var cts = new CancellationTokenSource();
            _modalCloseCts[backdrop] = cts;
            var token = cts.Token;
            _ = Task.Delay(275, token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        backdrop.IsVisible = false;
                });
            });
        }
    }

    // ──────────────────────────────────────────────────────────────────
    // Window Chrome & Global Shortcuts
    // ──────────────────────────────────────────────────────────────────
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount == 2)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else
                BeginMoveDrag(e);
        }
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClicked(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;

        if (e.Key == Key.Escape)
        {
            if (_isLifted) { CancelActiveDrag(); e.Handled = true; return; }
            Vm.CloseAllModals();
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.K: Vm.OpenImportModal(); e.Handled = true; break;
                case Key.Z: if (Vm.CanUndo) { Vm.Undo(); e.Handled = true; } break;
                case Key.Y: if (Vm.CanRedo) { Vm.Redo(); e.Handled = true; } break;
                case Key.Q: Vm.RequestExplicitExit(); e.Handled = true; break;
                case Key.D1: Vm.SwitchTab(0); e.Handled = true; break;
                case Key.D2: Vm.SwitchTab(1); e.Handled = true; break;
                case Key.D3: Vm.SwitchTab(2); e.Handled = true; break;
                case Key.D4: Vm.SwitchTab(3); e.Handled = true; break;
                case Key.D5: Vm.SwitchTab(4); e.Handled = true; break;
            }
        }
    }

    private void OnRouteTraceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm is not null) { Vm.RunRouteTrace(); e.Handled = true; }
    }

    private void OnGameModeManualProcessKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm is not null)
        {
            Vm.AddGameModeManualProcess();
            e.Handled = true;
        }
    }

    private async void OnMixedPortKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            if (e.Key == Key.Enter && Vm is not null)
            {
                e.Handled = true;
                await Vm.ApplyMixedPortAsync();
            }
        }
        catch { /* isolate UI handler */ }
    }

    private void OnModalBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Vm?.CloseAllModals();
    }
    private void OnModalCardPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void OnPickerRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFromInnerInteractive(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: SelectablePickerItem item } && item.IsEnabled)
        {
            item.IsSelected = !item.IsSelected;
            e.Handled = true;
        }
    }

    private void OnRuleProcessFlyoutOpening(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        Vm.RuleFormProcessSearchQuery = string.Empty;
        Vm.RefreshRuleFormRunningProcesses();
    }

    private void OnRuleProcessItemClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        if (sender is Button { Tag: string processName } && !string.IsNullOrWhiteSpace(processName))
        {
            Vm.SelectRuleRunningProcess(processName);
            RuleProcessPickerButton.Flyout?.Hide();
        }
    }

    private async void OnCopyYamlClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null || Clipboard is null) return;
            await Clipboard.SetTextAsync(Vm.CompiledYaml);
            FlashButtonConfirmed(sender, "✓ 已复制");
            Vm.ShowToast("已复制 runtime.yaml 到剪贴板", "ok");
        }
        catch { /* isolate UI handler */ }
    }

    private async void OnCopyProxyEnvClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null || Clipboard is null) return;
            await Clipboard.SetTextAsync(Vm.PowerShellProxyCommand);
            FlashButtonConfirmed(sender, "✓ 已复制");
            Vm.ShowToast("已复制 PowerShell 代理环境变量命令", "ok");
        }
        catch { /* isolate UI handler */ }
    }

    private void OnConnectionRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFromInnerButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: ConnectionItemViewModel item })
        {
            Vm?.OpenConnectionDetail(item);
            e.Handled = true;
        }
    }

    private async void OnCopyConnectionTargetClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm?.SelectedConnectionDetail is null || Clipboard is null) return;
            await Clipboard.SetTextAsync(Vm.SelectedConnectionDetail.TargetEndpoint);
            FlashButtonConfirmed(sender, "✓ 已复制");
            Vm.ShowToast("已复制目标地址到剪贴板", "ok");
        }
        catch { /* isolate UI handler */ }
    }

    private void OnRouteTraceConfirmedClicked(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Vm?.RouteTraceQuery))
            FlashButtonConfirmed(sender, "✓ 已探测", 1050);
    }

    private void OnApplyMixedPortConfirmedClicked(object? sender, RoutedEventArgs e) =>
        FlashButtonConfirmed(sender, "✓ 已应用", 1200);

    private void OnClearLogsConfirmedClicked(object? sender, RoutedEventArgs e) =>
        FlashButtonConfirmed(sender, "✓ 已清空", 1200);

    private void OnFillSampleConfirmedClicked(object? sender, RoutedEventArgs e) =>
        FlashButtonConfirmed(sender, "✓ 已填入", 1200);

    private void FlashButtonConfirmed(object? sender, string confirmedText, int durationMs = 1350)
    {
        if (sender is not Button btn) return;

        object? originalContent = btn.Content;
        if (_confirmedButtonFlashes.TryGetValue(btn, out var existing))
        {
            originalContent = existing.OriginalContent;
            existing.Cts.Cancel();
            existing.Cts.Dispose();
            _confirmedButtonFlashes.Remove(btn);
        }

        var cts = new CancellationTokenSource();
        _confirmedButtonFlashes[btn] = (originalContent, cts);

        btn.Content = confirmedText;
        btn.Classes.Set("btn-confirmed", true);

        var token = cts.Token;
        _ = Task.Delay(durationMs, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested) return;
                if (_confirmedButtonFlashes.TryGetValue(btn, out var entry) && entry.Cts == cts)
                {
                    btn.Classes.Set("btn-confirmed", false);
                    btn.Content = entry.OriginalContent;
                    _confirmedButtonFlashes.Remove(btn);
                    cts.Dispose();
                }
            });
        });
    }

    private void OnWindowFileDrop(object? sender, DragEventArgs e)
    {
        if (Vm is null || !e.Data.Contains(DataFormats.Files)) return;
        var files = e.Data.GetFiles();
        var first = files?.FirstOrDefault()?.Path.LocalPath;
        if (!string.IsNullOrEmpty(first) && File.Exists(first))
        {
            Vm.ImportFromDroppedFile(first);
            e.Handled = true;
        }
    }

    // ──────────────────────────────────────────────────────────────────
    // Drop Target Control Registration
    // ──────────────────────────────────────────────────────────────────
    private void OnGroupCardLoaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _groupCardControls.Add(b); }
    private void OnGroupCardUnloaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _groupCardControls.Remove(b); }
    private void OnRelayControlLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is RelayBlueprintChainControl r)
        {
            _relayControls.Add(r);
            r.HopContextRequested -= OnRelayHopContextRequested;
            r.HopContextRequested += OnRelayHopContextRequested;
        }
    }

    private void OnRelayControlUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is RelayBlueprintChainControl r)
        {
            r.HopContextRequested -= OnRelayHopContextRequested;
            _relayControls.Remove(r);
        }
    }
    private void OnSystemPolicyCardLoaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _sysPolicyControls.Add(b); }
    private void OnSystemPolicyCardUnloaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _sysPolicyControls.Remove(b); }
    private void OnRuleTargetRailLoaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _railControls.Add(b); }
    private void OnRuleTargetRailUnloaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _railControls.Remove(b); }
    private void OnRuleRowLoaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _ruleRowControls.Add(b); }
    private void OnRuleRowUnloaded(object? sender, RoutedEventArgs e) { if (sender is Border b) _ruleRowControls.Remove(b); }

    private void OnRuleTargetRailPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: RuleTargetRailItem item })
            Vm?.SelectRuleTargetFilter(item.Id);
    }

    // ──────────────────────────────────────────────────────────────────
    // UNIFIED TACTILE CAPSULE PICKUP & SINGLE-SHOT REJECT-SHAKE ENGINE
    // ──────────────────────────────────────────────────────────────────
    private void OnNodeRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFromInnerButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: NodeItemViewModel node })
        {
            StartPendingDrag(e, new DragSession
            {
                Kind = CapsuleDragKind.NodeFromPool,
                SourceVm = node,
                Badge = node.ProtocolBadge,
                Title = node.Name,
                AccentHex = node.HorizonHex,
                MemberId = node.Id,
                FromGroupId = null
            });
        }
    }

    private void OnMemberChipPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFromInnerButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: GroupMemberChipViewModel chip })
        {
            StartPendingDrag(e, new DragSession
            {
                Kind = CapsuleDragKind.GroupMember,
                SourceVm = chip,
                Badge = chip.Badge,
                Title = chip.Label,
                AccentHex = chip.AccentHex,
                MemberId = chip.MemberId,
                FromGroupId = chip.GroupId,
                IsGroup = chip.IsGroup,
                IsBuiltin = chip.IsBuiltin
            });
        }
    }

    private void OnGroupRuleChipPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFromInnerButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: GroupRuleMiniViewModel rule })
        {
            StartPendingDrag(e, new DragSession
            {
                Kind = CapsuleDragKind.RuleFromGroup,
                SourceVm = rule,
                Badge = rule.KindBadge,
                Title = rule.Summary,
                AccentHex = rule.ZoneAccentHex,
                RuleId = rule.RuleId
            });
        }
    }

    private void OnRuleRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsFromInnerButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender is Border { DataContext: RuleRowViewModel row })
        {
            StartPendingDrag(e, new DragSession
            {
                Kind = CapsuleDragKind.RuleFromList,
                SourceVm = row,
                Badge = row.KindBadge,
                Title = row.Title,
                AccentHex = row.TargetAccentHex,
                RuleId = row.Id
            });
        }
    }

    private void StartPendingDrag(PointerPressedEventArgs e, DragSession session)
    {
        CancelActiveDrag();
        var pos = e.GetPosition(this);
        _pendingSession = session;
        _pressPos = pos;
        _lastPointerPos = pos;
        _isLifted = false;
        _longPressTimer.Start();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void LiftCapsule(Point pos)
    {
        if (_pendingSession is null || _isLifted) return;
        _isLifted = true;
        SetSourceDragState(_pendingSession.SourceVm, true);

        DragGhostBadge.Text = _pendingSession.Badge;
        DragGhostTitle.Text = _pendingSession.Title;
        DragGhostAccentBar.Background = Color.TryParse(_pendingSession.AccentHex, out var col)
            ? new SolidColorBrush(col)
            : new SolidColorBrush(Color.Parse("#FF5E3A"));
        DragGhostStatus.Text = string.Empty;
        DragGhostStatus.IsVisible = false;
        DragGhostCard.Classes.Set("verdict-accept", false);
        DragGhostCard.Classes.Set("verdict-reject", false);

        PositionGhost(pos);
        DragGhostShakeHost.IsVisible = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
        _dragAutoScrollTimer.Start();

        UpdateDropTarget(pos);
    }

    private void OnWindowPointerPressedCancelCheck(object? sender, PointerPressedEventArgs e)
    {
        if (_pendingSession is not null && e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            CancelActiveDrag();
            e.Handled = true;
        }
    }

    private void OnWindowPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_pendingSession is null) return;

        var pos = e.GetPosition(this);
        _lastPointerPos = pos;

        var sv = FindScrollViewerForDrag(pos, allowFallback: true);
        if (sv is null || sv.ScrollBarMaximum.Y <= 0.5) return;

        double newY = DragScrollHelper.ComputeWheelScrollOffset(sv.Offset.Y, sv.ScrollBarMaximum.Y, e.Delta.Y);
        sv.Offset = new Vector(sv.Offset.X, newY);
        e.Handled = true;

        if (_isLifted)
        {
            PositionGhost(pos);
            UpdateDropTarget(pos);
            Dispatcher.UIThread.Post(() =>
            {
                if (_isLifted)
                    UpdateDropTarget(_lastPointerPos);
            }, DispatcherPriority.Render);
        }
    }

    private void OnDragAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_isLifted || _pendingSession is null)
        {
            _dragAutoScrollTimer.Stop();
            return;
        }

        ScrollViewer? targetSv = null;
        double localY = 0;

        foreach (var sv in GetDragCandidateScrollViewers())
        {
            if (sv.ScrollBarMaximum.Y <= 0.5 || !TryGetControlWindowRect(sv, out var rect))
                continue;

            var padded = new Rect(rect.X, rect.Y - 28, rect.Width, rect.Height + 56);
            if (!padded.Contains(_lastPointerPos))
                continue;

            targetSv = sv;
            localY = _lastPointerPos.Y - rect.Y;
            break;
        }

        if (targetSv is null) return;

        double delta = DragScrollHelper.ComputeEdgeAutoScrollDelta(localY, targetSv.Bounds.Height);
        if (Math.Abs(delta) <= 0.01) return;

        double newY = Math.Clamp(targetSv.Offset.Y + delta, 0, targetSv.ScrollBarMaximum.Y);
        if (Math.Abs(newY - targetSv.Offset.Y) <= 0.01) return;

        targetSv.Offset = new Vector(targetSv.Offset.X, newY);
        UpdateDropTarget(_lastPointerPos);
    }

    private IEnumerable<ScrollViewer> GetDragCandidateScrollViewers()
    {
        yield return ProxyGroupsScrollViewer;
        yield return NodePoolScrollViewer;
        yield return RulesListScrollViewer;
        yield return RuleTargetRailScrollViewer;
    }

    private ScrollViewer? FindScrollViewerForDrag(Point winPos, bool allowFallback)
    {
        foreach (var sv in GetDragCandidateScrollViewers())
        {
            if (TryGetControlWindowRect(sv, out var rect) && rect.Contains(winPos))
                return sv;
        }

        if (!allowFallback || _pendingSession is null)
            return null;

        if (View1.IsVisible && _pendingSession.Kind is CapsuleDragKind.NodeFromPool or CapsuleDragKind.GroupMember)
        {
            if (TryGetControlWindowRect(NodePoolDropZone, out var poolRect) && winPos.X < poolRect.Right)
                return NodePoolScrollViewer;
            return ProxyGroupsScrollViewer;
        }

        if (View2.IsVisible && _pendingSession.Kind is CapsuleDragKind.RuleFromList or CapsuleDragKind.RuleFromGroup)
            return RulesListScrollViewer;

        return null;
    }

    private bool TryGetControlWindowRect(Control ctrl, out Rect rect)
    {
        rect = default;
        if (!ctrl.IsEffectivelyVisible || ctrl.Bounds.Width <= 0 || ctrl.Bounds.Height <= 0)
            return false;
        var mat = ctrl.TransformToVisual(this);
        if (mat is null) return false;
        var topLeft = mat.Value.Transform(new Point(0, 0));
        rect = new Rect(topLeft, ctrl.Bounds.Size);
        return true;
    }

    private void PositionGhost(Point pos)
    {
        Canvas.SetLeft(DragGhostShakeHost, pos.X + 14);
        Canvas.SetTop(DragGhostShakeHost, pos.Y - 22);
    }

    private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pendingSession is null) return;
        var pos = e.GetPosition(this);
        _lastPointerPos = pos;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            CancelActiveDrag();
            return;
        }

        if (!_isLifted)
        {
            if (Dist(pos, _pressPos) >= 6)
            {
                _longPressTimer.Stop();
                LiftCapsule(pos);
            }
            return;
        }

        PositionGhost(pos);
        UpdateDropTarget(pos);
    }

    private async void OnWindowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pendingSession is null) return;

        var session = _pendingSession;
        bool wasLifted = _isLifted;
        var targetKind = _hoverTargetKind;
        var targetControl = _hoverTargetControl;
        var targetVm = _hoverTargetVm;
        var verdict = _hoverCheck;

        _longPressTimer.Stop();
        e.Pointer.Capture(null);

        if (!wasLifted)
        {
            CancelActiveDrag();
            try
            {
                await ExecuteShortClickAsync(session);
            }
            catch { /* isolate UI handler */ }
            return;
        }

        int relayInsertGap = -1;
        if (targetKind == DropTargetKind.RelayChain && targetControl is RelayBlueprintChainControl relayCtrl)
            relayInsertGap = relayCtrl.ConsumeExternalInsertGap();

        CancelActiveDrag();

        if (Vm is null) return;

        if (verdict.Verdict == DropVerdict.Reject)
        {
            Vm.ShowToast($"不可放入：{verdict.Message}");
            return;
        }

        if (verdict.Verdict != DropVerdict.Accept)
            return;

        switch (targetKind)
        {
            case DropTargetKind.RelayChain when targetVm is GroupItemViewModel relayGrp && session.MemberId is not null:
                Vm.InsertNodeIntoRelay(relayGrp.Id, session.MemberId, relayInsertGap < 0 ? relayGrp.RelayHops.Count : relayInsertGap);
                break;

            case DropTargetKind.GroupCard when targetVm is GroupItemViewModel grp:
                if (session.Kind is CapsuleDragKind.RuleFromGroup or CapsuleDragKind.RuleFromList && session.RuleId is not null)
                    Vm.RetargetRule(session.RuleId, grp.Id);
                else if (session.MemberId is not null)
                {
                    if (grp.IsRelay)
                        Vm.InsertNodeIntoRelay(grp.Id, session.MemberId, grp.RelayHops.Count);
                    else if (session.IsGroup && session.FromGroupId is not null)
                        Vm.MoveNestedGroupToGroup(grp.Id, session.MemberId, session.FromGroupId);
                    else if (session.IsBuiltin && session.FromGroupId is not null)
                        Vm.MoveBuiltinToGroup(grp.Id, session.MemberId, session.FromGroupId);
                    else
                        Vm.AddNodeToGroup(grp.Id, session.MemberId, session.FromGroupId);
                }
                break;

            case DropTargetKind.NodePool when session.FromGroupId is not null && session.MemberId is not null:
                Vm.RemoveMemberFromGroup(session.FromGroupId, session.MemberId);
                break;

            case DropTargetKind.SystemPolicy when targetVm is SystemPolicyCardViewModel card && session.RuleId is not null:
                Vm.RetargetRule(session.RuleId, card.TargetId);
                break;

            case DropTargetKind.RuleTargetRail when targetVm is RuleTargetRailItem rail && session.RuleId is not null:
                Vm.RetargetRule(session.RuleId, rail.Id);
                break;

            case DropTargetKind.RuleRow when targetVm is RuleRowViewModel row && session.RuleId is not null:
                Vm.ReorderRuleInZone(session.RuleId, row.Id);
                break;
        }
    }

    private void OnWindowPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_pendingSession is not null)
            CancelActiveDrag();
    }

    private async Task ExecuteShortClickAsync(DragSession session)
    {
        if (Vm is null) return;
        switch (session.SourceVm)
        {
            case GroupMemberChipViewModel chip:
                await Vm.SelectGroupMemberAsync(chip);
                break;
            case NodeItemViewModel node:
                Vm.OpenNodeEditor(node.Id);
                break;
            case GroupRuleMiniViewModel rule:
                Vm.OpenEditRuleModal(rule.RuleId);
                break;
            case RuleRowViewModel row:
                Vm.OpenEditRuleModal(row.Id);
                break;
        }
    }

    private void UpdateDropTarget(Point winPos)
    {
        if (_pendingSession is null || Vm is null) return;

        var foundKind = DropTargetKind.None;
        Control? foundControl = null;
        object? foundVm = null;
        Point foundLocal = default;
        var check = new DropCheckResult(DropVerdict.Neutral, string.Empty);

        // 1. Hit-test FIRST without wiping active Relay state (prevents repeated shake on every mouse pixel!)
        if (_pendingSession.Kind is CapsuleDragKind.NodeFromPool or CapsuleDragKind.GroupMember)
        {
            if (_pendingSession.Kind == CapsuleDragKind.GroupMember && HitTestControl(NodePoolDropZone, winPos, out _))
            {
                check = Vm.EvaluateMemberDropOnNodePool(_pendingSession.FromGroupId);
                foundKind = DropTargetKind.NodePool;
                foundControl = NodePoolDropZone;
            }

            if (foundKind == DropTargetKind.None)
            {
                foreach (var relay in _relayControls)
                {
                    if (relay.Group is null || !HitTestControl(relay, winPos, out foundLocal)) continue;
                    foundKind = DropTargetKind.RelayChain;
                    foundControl = relay;
                    foundVm = relay.Group;
                    break;
                }
            }

            if (foundKind == DropTargetKind.None)
            {
                foreach (var card in _groupCardControls)
                {
                    if (card.DataContext is not GroupItemViewModel grp || !HitTestControl(card, winPos, out _)) continue;
                    check = Vm.EvaluateMemberDropOnGroup(
                        _pendingSession.MemberId!, _pendingSession.FromGroupId,
                        _pendingSession.IsGroup, _pendingSession.IsBuiltin, grp.Id);
                    foundKind = DropTargetKind.GroupCard;
                    foundControl = card;
                    foundVm = grp;
                    break;
                }
            }
        }
        else if (_pendingSession.Kind is CapsuleDragKind.RuleFromGroup or CapsuleDragKind.RuleFromList)
        {
            foreach (var railCtrl in _railControls)
            {
                if (railCtrl.DataContext is not RuleTargetRailItem rail || !HitTestControl(railCtrl, winPos, out _)) continue;
                check = Vm.EvaluateRuleDropOnTarget(_pendingSession.RuleId!, rail.Id);
                foundKind = DropTargetKind.RuleTargetRail;
                foundControl = railCtrl;
                foundVm = rail;
                break;
            }

            if (foundKind == DropTargetKind.None)
            {
                foreach (var rowCtrl in _ruleRowControls)
                {
                    if (rowCtrl.DataContext is not RuleRowViewModel row || !HitTestControl(rowCtrl, winPos, out _)) continue;
                    check = Vm.EvaluateRuleReorder(_pendingSession.RuleId!, row.Id);
                    foundKind = DropTargetKind.RuleRow;
                    foundControl = rowCtrl;
                    foundVm = row;
                    break;
                }
            }

            if (foundKind == DropTargetKind.None)
            {
                foreach (var card in _groupCardControls)
                {
                    if (card.DataContext is not GroupItemViewModel grp || !HitTestControl(card, winPos, out _)) continue;
                    check = Vm.EvaluateRuleDropOnTarget(_pendingSession.RuleId!, grp.Id);
                    foundKind = DropTargetKind.GroupCard;
                    foundControl = card;
                    foundVm = grp;
                    break;
                }
            }

            if (foundKind == DropTargetKind.None)
            {
                foreach (var card in _sysPolicyControls)
                {
                    if (card.DataContext is not SystemPolicyCardViewModel sys || !HitTestControl(card, winPos, out _)) continue;
                    check = Vm.EvaluateRuleDropOnTarget(_pendingSession.RuleId!, sys.TargetId);
                    foundKind = DropTargetKind.SystemPolicy;
                    foundControl = card;
                    foundVm = sys;
                    break;
                }
            }
        }

        // 2. Evaluate active Relay drag preview if hovering a RelayBlueprintChainControl
        RelayBlueprintChainControl? activeRelay = foundKind == DropTargetKind.RelayChain ? foundControl as RelayBlueprintChainControl : null;
        if (activeRelay is not null)
        {
            check = activeRelay.UpdateExternalDrag(foundLocal, _pendingSession.MemberId!, _pendingSession.IsNode);
        }

        // 3. DIFF-BASED highlight update (NEVER clear-then-re-enable on the hovered item -> ZERO border flashing!)
        ApplyDropHighlights(foundKind, foundVm, activeRelay, check);

        _hoverTargetKind = foundKind;
        _hoverTargetControl = foundControl;
        _hoverTargetVm = foundVm;
        _hoverCheck = check;

        // 4. Update Floating Ghost Capsule visuals
        DragGhostCard.Classes.Set("verdict-accept", check.Verdict == DropVerdict.Accept);
        DragGhostCard.Classes.Set("verdict-reject", check.Verdict == DropVerdict.Reject);

        if (check.Verdict == DropVerdict.Accept)
        {
            DragGhostStatus.Text = check.Message;
            DragGhostStatus.Foreground = TealBrush;
            DragGhostStatus.IsVisible = true;
        }
        else if (check.Verdict == DropVerdict.Reject)
        {
            DragGhostStatus.Text = check.Message;
            DragGhostStatus.Foreground = RejectBrush;
            DragGhostStatus.IsVisible = true;
        }
        else if (!string.IsNullOrEmpty(check.Message))
        {
            DragGhostStatus.Text = check.Message;
            DragGhostStatus.Foreground = AshBrush;
            DragGhostStatus.IsVisible = true;
        }
        else
        {
            DragGhostStatus.IsVisible = false;
        }

        // 5. SINGLE-SHOT horizontal reject shake keyed by LOGICAL target ID (groupId, sysId, railId, rowId)
        // Moving between a Relay group's outer card header and its inner blueprint canvas shares the SAME key -> shakes ONCE!
        string? rejectKey = foundVm switch
        {
            GroupItemViewModel g => $"group:{g.Id}",
            SystemPolicyCardViewModel s => $"sys:{s.TargetId}",
            RuleTargetRailItem r => $"rail:{r.Id}",
            RuleRowViewModel row => $"row:{row.Id}",
            _ => foundKind == DropTargetKind.NodePool ? "pool" : null
        };

        if (check.Verdict != DropVerdict.Reject)
        {
            _lastShakenRejectKey = null;
        }
        else if (rejectKey is not null && !string.Equals(rejectKey, _lastShakenRejectKey, StringComparison.OrdinalIgnoreCase))
        {
            _lastShakenRejectKey = rejectKey;
            TriggerRejectShake(DragGhostShakeHost);

            // Shake the unified outer card border (including for RelayChain!) once
            Border? targetBorder = foundControl as Border;
            if (targetBorder is null && foundVm is GroupItemViewModel targetGrp)
                targetBorder = _groupCardControls.FirstOrDefault(c => ReferenceEquals(c.DataContext, targetGrp));

            if (targetBorder is not null)
                TriggerRejectShake(targetBorder);
        }
    }

    private void ApplyDropHighlights(
        DropTargetKind activeKind,
        object? activeVm,
        RelayBlueprintChainControl? activeRelay,
        DropCheckResult check)
    {
        bool isAccept = check.Verdict == DropVerdict.Accept;
        bool isReject = check.Verdict == DropVerdict.Reject;
        string feedback = isAccept ? $"✓ {check.Message}" : (isReject ? $"× {check.Message}" : string.Empty);

        // Node pool drop zone
        bool poolAccept = activeKind == DropTargetKind.NodePool && isAccept;
        bool poolReject = activeKind == DropTargetKind.NodePool && isReject;
        NodePoolDropZone.Classes.Set("drop-accept", poolAccept);
        NodePoolDropZone.Classes.Set("drop-reject", poolReject);
        string poolHint = poolAccept ? $"✓ {check.Message}" : "拖入右侧策略组（拖动时可滚轮）· 右键节点更多设置";
        if (NodePoolDropHint.Text != poolHint)
            NodePoolDropHint.Text = poolHint;

        // Clear inactive relay previews only
        foreach (var relay in _relayControls)
        {
            if (relay != activeRelay)
                relay.ClearExternalDrag();
        }

        if (Vm is null) return;

        // Strategy group cards (both GroupCard & RelayChain map to the same GroupItemViewModel -> zero toggle flicker!)
        var activeGroup = activeKind is DropTargetKind.GroupCard or DropTargetKind.RelayChain
            ? activeVm as GroupItemViewModel
            : null;
        foreach (var g in Vm.Groups)
        {
            bool hit = ReferenceEquals(g, activeGroup);
            g.IsDropAccept = hit && isAccept;
            g.IsDropReject = hit && isReject;
            g.DropFeedbackText = hit ? feedback : string.Empty;
        }

        // System policy cards
        var activeSys = activeKind == DropTargetKind.SystemPolicy ? activeVm as SystemPolicyCardViewModel : null;
        foreach (var s in Vm.SystemPolicyCards)
        {
            bool hit = ReferenceEquals(s, activeSys);
            s.IsDropAccept = hit && isAccept;
            s.IsDropReject = hit && isReject;
            s.DropFeedbackText = hit ? feedback : string.Empty;
        }

        // Rule target rail
        var activeRail = activeKind == DropTargetKind.RuleTargetRail ? activeVm as RuleTargetRailItem : null;
        foreach (var r in Vm.RuleTargetRail)
        {
            bool hit = ReferenceEquals(r, activeRail);
            r.IsDropAccept = hit && isAccept;
            r.IsDropReject = hit && isReject;
        }

        // Rule rows
        var activeRow = activeKind == DropTargetKind.RuleRow ? activeVm as RuleRowViewModel : null;
        foreach (var r in Vm.LocalRules.Concat(Vm.OnlineRules).Concat(Vm.GeoRules).Concat(Vm.TerminalRules))
        {
            bool hit = ReferenceEquals(r, activeRow);
            r.IsDropAccept = hit && isAccept;
            r.IsDropReject = hit && isReject;
        }
    }

    private void TriggerRejectShake(Control ctrl)
    {
        if (_shakeTimers.TryGetValue(ctrl, out var existing))
        {
            existing.Stop();
            _shakeTimers.Remove(ctrl);
        }

        int step = 0;
        double[] offsets = [-6, 6, -4, 4, -2, 0];
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(36) };
        timer.Tick += (_, _) =>
        {
            if (step >= offsets.Length)
            {
                timer.Stop();
                _shakeTimers.Remove(ctrl);
                ctrl.RenderTransform = TransformOperations.Parse("translateX(0px)");
                return;
            }
            ctrl.RenderTransform = TransformOperations.Parse($"translateX({offsets[step++]}px)");
        };
        _shakeTimers[ctrl] = timer;
        timer.Start();
    }

    private void ClearAllDropHighlights()
    {
        ApplyDropHighlights(DropTargetKind.None, null, null, new DropCheckResult(DropVerdict.Neutral, string.Empty));
    }

    private void CancelActiveDrag()
    {
        _longPressTimer.Stop();
        _dragAutoScrollTimer.Stop();
        if (_pendingSession is not null)
            SetSourceDragState(_pendingSession.SourceVm, false);

        _pendingSession = null;
        _isLifted = false;
        _hoverTargetKind = DropTargetKind.None;
        _hoverTargetControl = null;
        _hoverTargetVm = null;
        _hoverCheck = new DropCheckResult(DropVerdict.Neutral, string.Empty);
        _lastShakenRejectKey = null;

        DragGhostShakeHost.IsVisible = false;
        DragGhostCard.Classes.Set("verdict-accept", false);
        DragGhostCard.Classes.Set("verdict-reject", false);
        Cursor = Cursor.Default;
        ClearAllDropHighlights();
    }

    private static void SetSourceDragState(object sourceVm, bool isDragging)
    {
        switch (sourceVm)
        {
            case NodeItemViewModel n: n.IsDragSource = isDragging; break;
            case GroupMemberChipViewModel c: c.IsDragSource = isDragging; break;
            case GroupRuleMiniViewModel r: r.IsDragSource = isDragging; break;
            case RuleRowViewModel row: row.IsDragSource = isDragging; break;
        }
    }

    private bool HitTestControl(Control ctrl, Point winPos, out Point localPos)
    {
        localPos = default;
        if (!ctrl.IsEffectivelyVisible || ctrl.Bounds.Width <= 0 || ctrl.Bounds.Height <= 0)
            return false;

        var parentScroll = ctrl.FindAncestorOfType<ScrollViewer>();
        if (parentScroll is not null)
        {
            var svMat = parentScroll.TransformToVisual(this);
            if (svMat is not null)
            {
                var svRect = new Rect(svMat.Value.Transform(new Point(0, 0)), parentScroll.Bounds.Size);
                if (!svRect.Contains(winPos)) return false;
            }
        }

        var mat = ctrl.TransformToVisual(this);
        if (mat is null) return false;
        var topLeft = mat.Value.Transform(new Point(0, 0));
        var rect = new Rect(topLeft, ctrl.Bounds.Size);
        if (!rect.Contains(winPos)) return false;

        localPos = new Point(winPos.X - topLeft.X, winPos.Y - topLeft.Y);
        return true;
    }

    private static double Dist(Point a, Point b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static bool IsFromInnerButton(object? source)
    {
        var cur = source as Visual;
        while (cur is not null)
        {
            if (cur is Button) return true;
            cur = cur.GetVisualParent();
        }
        return false;
    }

    private static bool IsFromInnerInteractive(object? source)
    {
        var cur = source as Visual;
        while (cur is not null)
        {
            if (cur is Button or CheckBox) return true;
            cur = cur.GetVisualParent();
        }
        return false;
    }

    // ──────────────────────────────────────────────────────────────────
    // Unified Node / Member / Hop Right-Click Context Menus
    // ──────────────────────────────────────────────────────────────────
    private void OnNodeRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control anchor || anchor.DataContext is not NodeItemViewModel node)
            return;

        var menu = BuildNodeContextMenu(node.Id);
        if (menu is null) return;

        OpenDynamicContextMenu(anchor, menu);
        e.Handled = true;
    }

    private void OnMemberChipContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null || sender is not Control anchor || anchor.DataContext is not GroupMemberChipViewModel chip)
            return;

        ContextMenu? menu;
        if (chip.IsNode)
        {
            menu = BuildNodeContextMenu(chip.MemberId, inGroupId: chip.GroupId, chip: chip);
        }
        else if (chip.IsGroup)
        {
            menu = BuildNestedGroupChipContextMenu(chip);
        }
        else
        {
            menu = BuildBuiltinChipContextMenu(chip);
        }

        if (menu is null) return;
        OpenDynamicContextMenu(anchor, menu);
        e.Handled = true;
    }

    private void OnRelayHopContextRequested(
        RelayBlueprintChainControl ctrl,
        GroupItemViewModel grp,
        RelayHopViewModel hop,
        int hopIdx)
    {
        var menu = BuildNodeContextMenu(hop.NodeId, inGroupId: grp.Id, relayGroup: grp, relayHopIndex: hopIdx);
        if (menu is null) return;
        OpenDynamicContextMenu(ctrl, menu);
    }

    private void OnPickerNodeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null || sender is not Control anchor || anchor.DataContext is not SelectablePickerItem item)
            return;

        if (Vm.FindNodeById(item.Id) is null)
            return;

        var menu = BuildNodeContextMenu(item.Id);
        if (menu is null) return;

        OpenDynamicContextMenu(anchor, menu);
        e.Handled = true;
    }

    private void OpenDynamicContextMenu(Control anchor, ContextMenu menu)
    {
        if (_activeContextMenu is { IsOpen: true } prev)
            prev.Close();

        menu.Placement = PlacementMode.Pointer;
        anchor.ContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(anchor.ContextMenu, menu))
                anchor.ContextMenu = null;
            if (ReferenceEquals(_activeContextMenu, menu))
                _activeContextMenu = null;
        };

        _activeContextMenu = menu;
        menu.Open(anchor);
    }

    private ContextMenu? BuildNodeContextMenu(
        string nodeId,
        string? inGroupId = null,
        GroupMemberChipViewModel? chip = null,
        GroupItemViewModel? relayGroup = null,
        int relayHopIndex = -1)
    {
        if (Vm is null) return null;
        var node = Vm.FindNodeById(nodeId);
        if (node is null) return null;

        var menu = new ContextMenu();

        if (chip is not null)
        {
            var parentGrp = Vm.FindGroupById(chip.GroupId);
            if (parentGrp?.Type == ProxyGroupType.Select)
            {
                if (chip.IsSelected)
                    menu.Items.Add(MakeMenuItem("✓ 已是当前出口", () => { }, isEnabled: false, cssClass: "menu-accent"));
                else
                    menu.Items.Add(MakeMenuItem("设为当前出口", () => _ = Vm.SelectGroupMemberAsync(chip), cssClass: "menu-accent"));
            }
        }

        menu.Items.Add(MakeMenuItem("编辑节点 / 设置...", () => Vm.OpenNodeEditor(nodeId)));
        menu.Items.Add(MakeMenuItem("测试节点延迟", () => _ = Vm.TestSingleNodeAsync(nodeId)));

        var addGroupMenu = new MenuItem { Header = "加入策略组" };
        var groups = Vm.GetGroupsForNodeQuickAdd(nodeId);
        if (groups.Count == 0)
        {
            addGroupMenu.Items.Add(MakeMenuItem("暂无策略组", () => { }, isEnabled: false));
        }
        else
        {
            foreach (var (groupId, name, typeBadge, _, alreadyMember) in groups)
            {
                var capturedGroupId = groupId;
                var label = alreadyMember ? $"✓ {name}  ({typeBadge})" : $"{name}  ({typeBadge})";
                addGroupMenu.Items.Add(MakeMenuItem(
                    label,
                    () => Vm.AddNodeToAnyGroup(capturedGroupId, nodeId),
                    isEnabled: !alreadyMember));
            }
        }
        menu.Items.Add(addGroupMenu);

        if (relayGroup is not null && relayHopIndex >= 0)
        {
            menu.Items.Add(MakeMenuItem(
                "← 前移一阶",
                () => relayGroup.MoveRelayHop(relayHopIndex, relayHopIndex - 1),
                isEnabled: relayHopIndex > 0));
            menu.Items.Add(MakeMenuItem(
                "→ 后移一阶",
                () => relayGroup.MoveRelayHop(relayHopIndex, relayHopIndex + 1),
                isEnabled: relayHopIndex < relayGroup.RelayHops.Count - 1));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem($"复制节点地址 ({node.Server}:{node.Port})", () =>
            _ = CopyTextToClipboardAsync($"{node.Server}:{node.Port}", "已复制节点地址")));
        menu.Items.Add(MakeMenuItem("复制节点名称", () =>
            _ = CopyTextToClipboardAsync(node.Name, "已复制节点名称")));
        menu.Items.Add(MakeMenuItem("复制节点配置 (YAML)", () =>
        {
            var yaml = Vm.ExportNodeYaml(nodeId);
            if (!string.IsNullOrEmpty(yaml))
                _ = CopyTextToClipboardAsync(yaml, "已复制节点 YAML 配置");
        }));

        menu.Items.Add(new Separator());
        if (!string.IsNullOrEmpty(inGroupId))
        {
            var groupName = Vm.FindGroupById(inGroupId)?.Name ?? "当前组";
            menu.Items.Add(MakeMenuItem($"从「{groupName}」移出", () => Vm.RemoveMemberFromGroup(inGroupId, nodeId)));
        }
        menu.Items.Add(MakeMenuItem("彻底删除节点", () => Vm.DeleteNode(nodeId), cssClass: "menu-danger"));

        return menu;
    }

    private ContextMenu? BuildNestedGroupChipContextMenu(GroupMemberChipViewModel chip)
    {
        if (Vm is null) return null;
        var parentGrp = Vm.FindGroupById(chip.GroupId);
        var childGrp = Vm.FindGroupById(chip.MemberId);
        if (childGrp is null) return null;

        var menu = new ContextMenu();
        if (parentGrp?.Type == ProxyGroupType.Select)
        {
            if (chip.IsSelected)
                menu.Items.Add(MakeMenuItem("✓ 已是当前出口", () => { }, isEnabled: false, cssClass: "menu-accent"));
            else
                menu.Items.Add(MakeMenuItem("设为当前出口", () => _ = Vm.SelectGroupMemberAsync(chip), cssClass: "menu-accent"));
        }

        menu.Items.Add(MakeMenuItem("编辑策略组 / 设置...", () => Vm.OpenEditGroupModal(childGrp.Id)));
        menu.Items.Add(MakeMenuItem("测本组延迟", () => _ = Vm.TestGroupNodesAsync(childGrp.Id)));
        menu.Items.Add(MakeMenuItem("添加成员...", () => Vm.OpenMemberPicker(childGrp.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem($"从「{parentGrp?.Name ?? "当前组"}」移出", () =>
            Vm.RemoveMemberFromGroup(chip.GroupId, chip.MemberId), cssClass: "menu-danger"));

        return menu;
    }

    private ContextMenu? BuildBuiltinChipContextMenu(GroupMemberChipViewModel chip)
    {
        if (Vm is null) return null;
        var parentGrp = Vm.FindGroupById(chip.GroupId);
        var menu = new ContextMenu();

        if (parentGrp?.Type == ProxyGroupType.Select)
        {
            if (chip.IsSelected)
                menu.Items.Add(MakeMenuItem("✓ 已是当前出口", () => { }, isEnabled: false, cssClass: "menu-accent"));
            else
                menu.Items.Add(MakeMenuItem("设为当前出口", () => _ = Vm.SelectGroupMemberAsync(chip), cssClass: "menu-accent"));
        }

        menu.Items.Add(MakeMenuItem($"从「{parentGrp?.Name ?? "当前组"}」移出", () =>
            Vm.RemoveMemberFromGroup(chip.GroupId, chip.MemberId), cssClass: "menu-danger"));

        return menu;
    }

    private static MenuItem MakeMenuItem(string header, Action onClick, bool isEnabled = true, string? cssClass = null)
    {
        var item = new MenuItem
        {
            Header = header,
            IsEnabled = isEnabled
        };
        if (!string.IsNullOrEmpty(cssClass))
            item.Classes.Add(cssClass);
        item.Click += (_, _) => onClick();
        return item;
    }

    private async Task CopyTextToClipboardAsync(string text, string toastMessage)
    {
        if (Clipboard is null) return;
        await Clipboard.SetTextAsync(text);
        Vm?.ShowToast(toastMessage);
    }
}
