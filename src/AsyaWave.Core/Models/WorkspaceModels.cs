using System.Text.Json.Serialization;

namespace AsyaWave.Core.Models;

public enum ProxyProtocol
{
    Vless,
    Vmess,
    Trojan,
    Shadowsocks,
    Hysteria2,
    Tuic,
    WireGuard,
    Socks5,
    Http
}

public enum ProxyGroupType
{
    Select,
    UrlTest,
    Fallback,
    LoadBalance,
    Relay
}

public enum RuleKind
{
    Domain,
    DomainSuffix,
    DomainKeyword,
    DomainRegex,
    IpCidr,
    IpCidr6,
    ProcessName,
    GeoSite,
    GeoIp,
    RuleSet,
    Match
}

public enum RuleZone
{
    Local,
    Online,
    Geo,
    Terminal
}

public enum RuleSetFormat
{
    Mrs,
    Yaml,
    Text
}

public enum RuleSetBehavior
{
    Domain,
    IpCidr,
    Classical
}

public sealed class ProxyNode
{
    public string Id { get; set; } = "n-" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = string.Empty;
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.Vless;
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; } = 443;
    public string Fingerprint { get; set; } = string.Empty;

    public string RegionCode { get; set; } = "UN";
    public string CityLabel { get; set; } = "远方中继站";
    public double UtcOffsetHours { get; set; } = 0;
    public double Latitude { get; set; } = 0;
    public double Longitude { get; set; } = 0;

    public string? SubscriptionId { get; set; }
    public bool IsSample { get; set; }

    /// <summary>
    /// Lossless Mihomo outbound config dictionary (uuid, password, tls, reality-opts, ws-opts, etc.).
    /// </summary>
    public Dictionary<string, object?> RawConfig { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int? LatencyMs { get; set; }
    public bool LatencyIsApprox { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string ProtocolBadge => Protocol switch
    {
        ProxyProtocol.Vless => "VLESS",
        ProxyProtocol.Vmess => "VMESS",
        ProxyProtocol.Trojan => "TROJAN",
        ProxyProtocol.Shadowsocks => "SS",
        ProxyProtocol.Hysteria2 => "HY2",
        ProxyProtocol.Tuic => "TUIC",
        ProxyProtocol.WireGuard => "WG",
        ProxyProtocol.Socks5 => "SOCKS5",
        ProxyProtocol.Http => "HTTP",
        _ => "PROXY"
    };

    [JsonIgnore]
    public string ProtocolShort => Protocol switch
    {
        ProxyProtocol.Vless => "V",
        ProxyProtocol.Vmess => "M",
        ProxyProtocol.Trojan => "T",
        ProxyProtocol.Shadowsocks => "S",
        ProxyProtocol.Hysteria2 => "H2",
        ProxyProtocol.Tuic => "U",
        ProxyProtocol.WireGuard => "WG",
        ProxyProtocol.Socks5 => "5",
        ProxyProtocol.Http => "H",
        _ => "?"
    };
}

public sealed class SubscriptionSource
{
    public string Id { get; set; } = "sub-" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "未命名订阅";
    public string Url { get; set; } = string.Empty;
    public int AutoUpdateIntervalHours { get; set; } = 24;
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public int LastNodeCount { get; set; }
    public string? LastError { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class ProxyGroup
{
    public string Id { get; set; } = "g-" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "新建策略组";
    public ProxyGroupType Type { get; set; } = ProxyGroupType.Select;
    public string AccentHex { get; set; } = "#F3B87E";

    /// <summary>
    /// Ordered member IDs:
    /// - For normal groups: ProxyNode.Id, nested ProxyGroup.Id, or built-ins ("DIRECT", "REJECT").
    /// - For Relay groups: ordered ProxyNode.Id hops [hop1, hop2, hop3...] rendered as a UE-Blueprint node chain!
    /// </summary>
    public List<string> MemberIds { get; set; } = [];

    public string TestUrl { get; set; } = "https://www.gstatic.com/generate_204";
    public int IntervalSeconds { get; set; } = 300;
    public int ToleranceMs { get; set; } = 50;

    /// <summary>
    /// Persisted active selection for Select (or fallback) groups. Unused for Relay (entire chain is one hop path).
    /// </summary>
    public string? SelectedMemberId { get; set; }

    /// <summary>
    /// When true (or null on UrlTest groups for backward compatibility), newly added/imported nodes
    /// are automatically appended to this strategy group.
    /// </summary>
    public bool? AutoIncludeNewNodes { get; set; }

    [JsonIgnore]
    public bool EffectiveAutoIncludeNewNodes => !IsRelay && (AutoIncludeNewNodes ?? (Type == ProxyGroupType.UrlTest));

    [JsonIgnore]
    public bool IsRelay => Type == ProxyGroupType.Relay;

    [JsonIgnore]
    public string TypeBadge => Type switch
    {
        ProxyGroupType.Select => "SELECT",
        ProxyGroupType.UrlTest => "URL-TEST",
        ProxyGroupType.Fallback => "FALLBACK",
        ProxyGroupType.LoadBalance => "BALANCE",
        ProxyGroupType.Relay => "RELAY",
        _ => "GROUP"
    };

    [JsonIgnore]
    public string TypeDisplayName => Type switch
    {
        ProxyGroupType.Select => "手动选择",
        ProxyGroupType.UrlTest => "自动测速",
        ProxyGroupType.Fallback => "故障转移",
        ProxyGroupType.LoadBalance => "负载均衡",
        ProxyGroupType.Relay => "链式代理",
        _ => "策略组"
    };
}

public sealed class RuleSetSource
{
    public string Id { get; set; } = "rs-" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "custom-rules";
    public string DisplayName { get; set; } = "自定义规则集";
    public string Url { get; set; } = string.Empty;
    public RuleSetBehavior Behavior { get; set; } = RuleSetBehavior.Domain;
    public RuleSetFormat Format { get; set; } = RuleSetFormat.Mrs;
    public int IntervalSeconds { get; set; } = 86400;
    public string SourceTag { get; set; } = "Custom";
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public string? LocalCachePath { get; set; }
    public int EntryCount { get; set; }
    public bool IsBuiltInPreset { get; set; }
    public string? LastError { get; set; }
    public List<string> SamplePatterns { get; set; } = [];
}

public sealed class RuleChip
{
    public string Id { get; set; } = "r-" + Guid.NewGuid().ToString("N")[..10];
    public string DisplayName { get; set; } = string.Empty;
    public RuleKind Kind { get; set; } = RuleKind.DomainSuffix;

    /// <summary>
    /// For RuleKind.RuleSet, holds RuleSetSource.Id. Otherwise holds rule payload (e.g. "openai.com", "cn", "192.168.0.0/16").
    /// </summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// Target ProxyGroup.Id, "DIRECT", or "REJECT".
    /// </summary>
    public string TargetId { get; set; } = "DIRECT";

    public bool NoResolve { get; set; }
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public RuleZone Zone => Kind switch
    {
        RuleKind.Match => RuleZone.Terminal,
        RuleKind.RuleSet => RuleZone.Online,
        RuleKind.GeoSite or RuleKind.GeoIp => RuleZone.Geo,
        _ => RuleZone.Local
    };

    [JsonIgnore]
    public string KindBadge => Kind switch
    {
        RuleKind.Domain => "DOMAIN",
        RuleKind.DomainSuffix => "DOMAIN-SUFFIX",
        RuleKind.DomainKeyword => "DOMAIN-KEYWORD",
        RuleKind.DomainRegex => "DOMAIN-REGEX",
        RuleKind.IpCidr => "IP-CIDR",
        RuleKind.IpCidr6 => "IP-CIDR6",
        RuleKind.ProcessName => "PROCESS-NAME",
        RuleKind.GeoSite => "GEOSITE",
        RuleKind.GeoIp => "GEOIP",
        RuleKind.RuleSet => "RULE-SET",
        RuleKind.Match => "MATCH",
        _ => "RULE"
    };
}

public sealed class AppSettings
{
    public int MixedPort { get; set; } = 7890;
    public string ApiHost { get; set; } = "127.0.0.1";
    public int ApiPort { get; set; } = 9097;
    public string ApiSecret { get; set; } = string.Empty;
    public bool AllowLan { get; set; } = false;
    public bool Ipv6 { get; set; } = false;
    public string Mode { get; set; } = "rule"; // rule | global | direct
    public string LogLevel { get; set; } = "info";
    public string MihomoBinaryPath { get; set; } = string.Empty;
    public bool SystemProxyEnabled { get; set; } = true;
    public bool SystemProxyGuardEnabled { get; set; } = true;
    public string SystemProxyBypass { get; set; } = string.Empty;
    public List<string> BypassProcessNames { get; set; } = [];
    public List<string> TunExcludeInterfaces { get; set; } = [];
    public bool AutoGameModeEnabled { get; set; } = true;
    public bool GameModePauseTun { get; set; } = true;
    public List<string>? GameModeProcessNames { get; set; }
    public string CoreChannel { get; set; } = "bundled"; // bundled | stable | alpha | custom
    public string UpdateChannel { get; set; } = "release"; // release | preview
    public string TunStack { get; set; } = ""; // "" (disabled) | "mixed" | "system" | "gvisor"
    public bool TunStrictRoute { get; set; } = false;
    public bool CloseToTray { get; set; } = true;
    public bool AutoStartProxy { get; set; } = false;
    public string LastTunStack { get; set; } = "mixed";
    public string DefaultGroupId { get; set; } = "g-default";
    public string? GlobalExitId { get; set; }
    public bool RuleAutoUpdate { get; set; } = true;
    public int RuleUpdateIntervalHours { get; set; } = 24;
}

public sealed class WorkspaceSnapshot
{
    public List<ProxyNode> Nodes { get; set; } = [];
    public List<SubscriptionSource> Subscriptions { get; set; } = [];
    public List<ProxyGroup> Groups { get; set; } = [];
    public List<RuleSetSource> RuleSets { get; set; } = [];
    public List<RuleChip> Rules { get; set; } = [];
    public AppSettings Settings { get; set; } = new();
}
