using System.Collections.ObjectModel;
using AsyaWave.Core.Mihomo;
using AsyaWave.Core.Models;
using AsyaWave.Core.Parsers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AsyaWave.Desktop.ViewModels;

/// <summary>
/// Raw node entry in the Left Node Pool.
/// In Clash/Mihomo, traffic is matched by Rules into Strategy Groups — raw nodes in the pool
/// are inventory items to be edited or dragged into Strategy Groups (NOT selected globally like V2Ray).
/// </summary>
public sealed partial class NodeItemViewModel : ObservableObject
{
    public ProxyNode Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string ProtocolBadge => Model.ProtocolBadge;
    public string ProtocolShort => Model.ProtocolShort;
    public string ServerPort => $"{Model.Server}:{Model.Port}";
    public string HorizonHex { get; }

    [ObservableProperty] private int? _latencyMs;
    [ObservableProperty] private bool _isApprox;
    [ObservableProperty] private bool _isDragSource;
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _testFlashState = string.Empty;

    public bool IsTestFlashOk => TestFlashState == "ok";
    public bool IsTestFlashFail => TestFlashState == "fail";
    public string TestButtonToolTip => IsTesting ? "正在测速..." : "测试此节点延迟";

    public string LatencyText => IsTesting
        ? "测速中"
        : LatencyMs switch
        {
            null => "—",
            < 0 => "超时",
            var ms => IsApprox ? $"≈{ms}" : $"{ms}"
        };

    public string LatencyUnit => !IsTesting && LatencyMs is > 0 ? "ms" : "";
    public string LatencyColorHex => IsTesting
        ? "#7EB5C9"
        : LatencyMs switch
        {
            null => "#6F7B8F",
            < 0 => "#D95852",
            < 85 => "#F2EDE4",
            < 180 => "#D9AB73",
            _ => "#E26D53"
        };

    public NodeItemViewModel(ProxyNode model, bool isTesting = false)
    {
        Model = model;
        _latencyMs = model.LatencyMs;
        _isApprox = model.LatencyIsApprox;
        _isTesting = isTesting;
        HorizonHex = RegionGeoCatalog.ComputeAtmosphere(model, DateTimeOffset.UtcNow).HorizonHex;
    }

    partial void OnIsTestingChanged(bool value)
    {
        OnPropertyChanged(nameof(LatencyText));
        OnPropertyChanged(nameof(LatencyUnit));
        OnPropertyChanged(nameof(LatencyColorHex));
        OnPropertyChanged(nameof(TestButtonToolTip));
    }

    partial void OnTestFlashStateChanged(string value)
    {
        OnPropertyChanged(nameof(IsTestFlashOk));
        OnPropertyChanged(nameof(IsTestFlashFail));
    }

    public void RefreshLatency()
    {
        LatencyMs = Model.LatencyMs;
        IsApprox = Model.LatencyIsApprox;
        OnPropertyChanged(nameof(LatencyText));
        OnPropertyChanged(nameof(LatencyUnit));
        OnPropertyChanged(nameof(LatencyColorHex));
    }
}

public sealed class RelayHopViewModel
{
    public required string NodeId { get; init; }
    public required string Name { get; init; }
    public required string ProtocolBadge { get; init; }
    public required string LatencyText { get; set; }
    public required string HorizonHex { get; init; }
    public bool IsTesting { get; set; }
    public bool IsTimeout { get; set; }
}

/// <summary>
/// Member capsule inside a Strategy Group.
/// Clicking highlights it as the active exit for traffic routed to THIS strategy group;
/// long-pressing or dragging lifts it up so it can be dropped into another Strategy Group or removed to the Left Pool.
/// </summary>
public sealed partial class GroupMemberChipViewModel : ObservableObject
{
    public required string MemberId { get; init; }
    public required string GroupId { get; init; }
    public required string Label { get; init; }
    public required string Badge { get; init; }
    [ObservableProperty] private string _latencyText = string.Empty;
    public required string AccentHex { get; init; }
    public bool IsGroup { get; init; }
    public bool IsBuiltin { get; init; }
    public bool IsNode => !IsGroup && !IsBuiltin;
    public string DisplayLatencyText => IsTesting ? "测速中..." : LatencyText;
    public bool HasLatency => IsTesting || !string.IsNullOrEmpty(LatencyText);

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isAutoSelected;
    [ObservableProperty] private bool _isDragSource;
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private bool _isLatencyTimeout;

    partial void OnLatencyTextChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayLatencyText));
        OnPropertyChanged(nameof(HasLatency));
    }

    partial void OnIsTestingChanged(bool value)
    {
        OnPropertyChanged(nameof(DisplayLatencyText));
        OnPropertyChanged(nameof(HasLatency));
    }
}

public sealed partial class GroupRuleMiniViewModel : ObservableObject
{
    public required string RuleId { get; init; }
    public required string TargetId { get; init; }
    public required string Zone { get; init; }
    public required string KindBadge { get; init; }
    public required string Summary { get; init; }
    public required string AccentHex { get; init; }
    public required string ZoneAccentHex { get; init; }

    [ObservableProperty] private bool _isDragSource;
}

public sealed partial class GroupItemViewModel : ObservableObject
{
    private readonly MainViewModel _parent;

    public ProxyGroup Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public ProxyGroupType Type => Model.Type;
    public bool IsRelay => Model.Type == ProxyGroupType.Relay;
    public bool IsNotRelay => !IsRelay;
    public bool CanManualSelect => Model.Type == ProxyGroupType.Select;
    public bool AutoIncludeNewNodes => Model.EffectiveAutoIncludeNewNodes;
    public string TypeBadge => Model.TypeBadge;
    public string TypeDisplayName => Model.TypeDisplayName;
    public string AccentHex => Model.AccentHex;

    public string SubtitleText => IsRelay
        ? $"{RelayHops.Count} 阶"
        : $"{Members.Count} 成员";

    [ObservableProperty] private string _currentExitLabel = string.Empty;
    public bool HasCurrentExit => !string.IsNullOrEmpty(CurrentExitLabel);

    public ObservableCollection<GroupMemberChipViewModel> Members { get; } = [];
    public ObservableCollection<RelayHopViewModel> RelayHops { get; } = [];
    public ObservableCollection<GroupRuleMiniViewModel> Rules { get; } = [];

    [ObservableProperty] private bool _rulesExpanded;
    [ObservableProperty] private bool _isDropAccept;
    [ObservableProperty] private bool _isDropReject;
    [ObservableProperty] private string _dropFeedbackText = string.Empty;
    [ObservableProperty] private bool _isTesting;

    public bool HasDropFeedback => !string.IsNullOrEmpty(DropFeedbackText);
    public string RulesHeaderText => $"本组规则 ({Rules.Count})";
    public string RulesChevron => RulesExpanded ? "▾" : "▸";
    public string TestButtonText => IsTesting ? "测速中" : "测速";

    public IRelayCommand AddMemberCommand { get; }
    public IRelayCommand<string> RemoveMemberCommand { get; }
    public IRelayCommand<string> OpenNodeCommand { get; }
    public IRelayCommand ToggleRulesCommand { get; }

    public GroupItemViewModel(
        MainViewModel parent,
        ProxyGroup model,
        string currentExitLabel,
        bool rulesExpanded)
    {
        _parent = parent;
        Model = model;
        _currentExitLabel = currentExitLabel;
        _rulesExpanded = rulesExpanded;

        AddMemberCommand = new RelayCommand(() => _parent.OpenMemberPicker(Id));
        RemoveMemberCommand = new RelayCommand<string>(mid => { if (mid is not null) _parent.RemoveMemberFromGroup(Id, mid); });
        OpenNodeCommand = new RelayCommand<string>(nid => { if (nid is not null) _parent.OpenNodeEditor(nid); });
        ToggleRulesCommand = new RelayCommand(() =>
        {
            RulesExpanded = !RulesExpanded;
            _parent.RememberGroupRulesExpanded(Id, RulesExpanded);
            OnPropertyChanged(nameof(RulesChevron));
        });
    }

    partial void OnCurrentExitLabelChanged(string value) => OnPropertyChanged(nameof(HasCurrentExit));
    partial void OnDropFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasDropFeedback));
    partial void OnIsTestingChanged(bool value) => OnPropertyChanged(nameof(TestButtonText));

    public void MoveRelayHop(int fromIndex, int toIndex) => _parent.ReorderRelayHop(Id, fromIndex, toIndex);
    public void InsertRelayNode(string nodeId, int insertIndex) => _parent.InsertNodeIntoRelay(Id, nodeId, insertIndex);
}

public sealed partial class SystemPolicyCardViewModel : ObservableObject
{
    private readonly MainViewModel _parent;
    public string TargetId { get; }
    public string Subtitle { get; }
    public string AccentHex { get; }

    public ObservableCollection<GroupRuleMiniViewModel> Rules { get; } = [];

    [ObservableProperty] private bool _rulesExpanded;
    [ObservableProperty] private bool _isDropAccept;
    [ObservableProperty] private bool _isDropReject;
    [ObservableProperty] private string _dropFeedbackText = string.Empty;
    [ObservableProperty] private bool _isTesting;

    public bool HasDropFeedback => !string.IsNullOrEmpty(DropFeedbackText);
    public string RulesHeaderText => $"本组规则 ({Rules.Count})";
    public string RulesChevron => RulesExpanded ? "▾" : "▸";
    public string TestButtonText => IsTesting ? "测速中" : "测速";
    public IRelayCommand ToggleRulesCommand { get; }

    public SystemPolicyCardViewModel(MainViewModel parent, string targetId, string subtitle, string accentHex, bool rulesExpanded)
    {
        _parent = parent;
        TargetId = targetId;
        Subtitle = subtitle;
        AccentHex = accentHex;
        _rulesExpanded = rulesExpanded;
        ToggleRulesCommand = new RelayCommand(() =>
        {
            RulesExpanded = !RulesExpanded;
            _parent.RememberGroupRulesExpanded(TargetId, RulesExpanded);
            OnPropertyChanged(nameof(RulesChevron));
        });
    }

    partial void OnDropFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasDropFeedback));
}

public sealed partial class RuleTargetRailItem : ObservableObject
{
    public required string Id { get; init; }
    public required string IndexCode { get; init; }
    public required string Name { get; init; }
    public required int Count { get; init; }
    public required bool CanDrop { get; init; }
    public string CountText => $"{Count:D2}";

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDropAccept;
    [ObservableProperty] private bool _isDropReject;
}

public sealed partial class RuleRowViewModel : ObservableObject
{
    public required RuleChip Model { get; init; }
    public string Id => Model.Id;
    public required string OrdinalText { get; init; }
    public required string KindBadge { get; init; }
    public required string Title { get; init; }
    public required string DetailText { get; init; }
    public required string TargetId { get; init; }
    public required string TargetName { get; init; }
    public required string TargetAccentHex { get; init; }
    public required string ZoneKey { get; init; }
    public bool IsTerminal => Model.Kind == RuleKind.Match;
    public bool CanEditOrDelete => !IsTerminal;
    public bool IsOnlineRuleSet => Model.Kind == RuleKind.RuleSet;
    public string? RuleSetId => IsOnlineRuleSet ? Model.Value : null;
    public string CacheStatusText { get; init; } = string.Empty;
    public bool HasCacheStatus => !string.IsNullOrEmpty(CacheStatusText);
    public bool IsCacheWarning => CacheStatusText.Contains("失败") || CacheStatusText.Contains("过期") || CacheStatusText.Contains("未缓存");
    public bool NoResolve => Model.NoResolve;

    [ObservableProperty] private bool _isDragSource;
    [ObservableProperty] private bool _isDropAccept;
    [ObservableProperty] private bool _isDropReject;
}

public sealed partial class SelectablePickerItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required string Badge { get; init; }
    public required string Section { get; init; }
    public bool AlreadyAdded { get; init; }
    public bool IsEnabled => true;
    public bool IsNewlySelected => IsSelected && !AlreadyAdded;
    public bool IsActiveAlreadyAdded => AlreadyAdded && IsSelected;
    public bool IsPendingRemoval => AlreadyAdded && !IsSelected;
    public string StatusTag =>
        IsPendingRemoval ? "待移除" :
        IsActiveAlreadyAdded ? "已添加" :
        IsNewlySelected ? "待添加" :
        Badge;

    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNewlySelected));
        OnPropertyChanged(nameof(IsActiveAlreadyAdded));
        OnPropertyChanged(nameof(IsPendingRemoval));
        OnPropertyChanged(nameof(StatusTag));
    }
}

public sealed partial class SubscriptionItemViewModel : ObservableObject
{
    public required SubscriptionSource Model { get; init; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Url => Model.Url;
    public string MetaText => Model.LastUpdatedAt is { } ts
        ? $"{Model.LastNodeCount} 节点 · 更新于 {ts.ToLocalTime():MM/dd HH:mm}"
        : $"{Model.LastNodeCount} 节点 · 尚未同步";

    [ObservableProperty] private bool _isSyncing;
    public string SyncButtonText => IsSyncing ? "同步中" : "同步";

    partial void OnIsSyncingChanged(bool value) => OnPropertyChanged(nameof(SyncButtonText));
}

public sealed class ConnectionFilterOption : IEquatable<ConnectionFilterOption>
{
    public required string Value { get; init; }
    public required string Label { get; init; }

    public bool Equals(ConnectionFilterOption? other) =>
        other is not null && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is ConnectionFilterOption other && Equals(other);
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Value ?? string.Empty);
    public override string ToString() => Label;
}

public sealed class ConnectionItemViewModel
{
    public ConnectionRecord Model { get; }
    public string Id => Model.Id;
    public string ProcessName => Model.DisplayProcess;
    public string ProcessPath => Model.ProcessPath;
    public bool HasProcessPath => !string.IsNullOrWhiteSpace(Model.ProcessPath);
    public bool IsInner => Model.IsInner;
    public bool CanCreateProcessRule =>
        !Model.IsInner && (!string.IsNullOrWhiteSpace(Model.Process) || !string.IsNullOrWhiteSpace(Model.ProcessPath));
    public string ProcessPathDisplay =>
        !string.IsNullOrWhiteSpace(Model.ProcessPath)
            ? Model.ProcessPath
            : Model.IsInner
                ? "Mihomo 内核发起的内部连接（链式代理拨号 / 测速 / DNS / 规则更新）"
                : "无进程路径（系统内核连接或短连接已退出）";
    public string TargetEndpoint => Model.TargetEndpoint;
    public string Host => Model.Host;
    public bool HasHost => !string.IsNullOrWhiteSpace(Model.Host);
    public string SniffHost => Model.SniffHost;
    public bool HasSniffHost => !string.IsNullOrWhiteSpace(Model.SniffHost);
    public string DestinationIp => Model.DestinationIp;
    public string DestinationIpSubtitle =>
        !string.IsNullOrWhiteSpace(Model.DestinationIp) &&
        !string.Equals(Model.DestinationIp, Model.DisplayHost, StringComparison.OrdinalIgnoreCase)
            ? Model.DestinationIp
            : string.Empty;
    public bool HasDestinationIpSubtitle => !string.IsNullOrEmpty(DestinationIpSubtitle);
    public string SourceEndpoint =>
        string.IsNullOrWhiteSpace(Model.SourceIp) ? "—" :
        string.IsNullOrWhiteSpace(Model.SourcePort) ? Model.SourceIp : $"{Model.SourceIp}:{Model.SourcePort}";
    public string NetworkBadge =>
        string.IsNullOrWhiteSpace(Model.InboundType) ? Model.Network : $"{Model.Network} · {Model.InboundType.ToUpperInvariant()}";
    public string DnsMode => string.IsNullOrWhiteSpace(Model.DnsMode) ? "normal" : Model.DnsMode;
    public string RuleText => Model.DisplayRule;
    public string ChainText => Model.ChainDisplay;
    public string UploadText => ConnectionFilterEngine.FormatBytes(Model.UploadBytes);
    public string DownloadText => ConnectionFilterEngine.FormatBytes(Model.DownloadBytes);
    public string SpeedText { get; }
    public bool HasSpeed => !string.IsNullOrEmpty(SpeedText);
    public string DurationText { get; }
    public string StartTimeText => Model.StartTime.ToLocalTime().ToString("HH:mm:ss");
    public bool IsClosed => Model.IsClosed;
    public bool IsActive => !Model.IsClosed;
    public string AccentHex { get; }

    public ConnectionItemViewModel(ConnectionRecord model)
    {
        Model = model;

        if (!model.IsClosed && (model.DownloadSpeedBytesPerSec > 0 || model.UploadSpeedBytesPerSec > 0))
            SpeedText = $"↓{ConnectionFilterEngine.FormatBytes(model.DownloadSpeedBytesPerSec)}/s  ↑{ConnectionFilterEngine.FormatBytes(model.UploadSpeedBytesPerSec)}/s";
        else
            SpeedText = string.Empty;

        var end = model.ClosedAt ?? DateTimeOffset.UtcNow;
        var span = end - model.StartTime;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        DurationText = span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h {span.Minutes}m"
            : span.TotalMinutes >= 1
                ? $"{(int)span.TotalMinutes}m {span.Seconds}s"
                : $"{Math.Max(0, (int)span.TotalSeconds)}s";

        if (model.IsClosed)
            AccentHex = "#6F7B8F";
        else if (model.Chains.Any(c => string.Equals(c, "REJECT", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(c, "REJECT-DROP", StringComparison.OrdinalIgnoreCase)))
            AccentHex = "#D95852";
        else if (model.Chains.Any(c => string.Equals(c, "DIRECT", StringComparison.OrdinalIgnoreCase)))
            AccentHex = "#6EB596";
        else
            AccentHex = "#E26D53";
    }
}

public sealed partial class UwpAppItemViewModel : ObservableObject
{
    public string Sid { get; init; } = string.Empty;
    public string PackageFamilyName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isExempt;
}

public sealed partial class RunningProcessItemViewModel : ObservableObject
{
    public string ProcessName { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isBypassed;
}
