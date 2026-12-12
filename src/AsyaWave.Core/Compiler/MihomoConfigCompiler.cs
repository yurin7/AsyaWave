using System.Net;
using System.Text.RegularExpressions;
using AsyaWave.Core.Models;
using YamlDotNet.Serialization;

namespace AsyaWave.Core.Compiler;

public sealed class CompileDiagnostic
{
    public string Severity { get; init; } = "Info"; // Info | Warning | Error
    public string Message { get; init; } = string.Empty;
    public List<string> InvolvedIds { get; init; } = [];
}

public sealed class CompiledMihomoOutput
{
    public string Yaml { get; init; } = string.Empty;
    public List<CompileDiagnostic> Diagnostics { get; } = [];
    public Dictionary<string, string> EntityIdToMihomoName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> RelayChainProxyNamesByGroupId { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasErrors => Diagnostics.Any(d => d.Severity == "Error");
    public bool HasWarnings => Diagnostics.Any(d => d.Severity == "Warning");
}

public sealed class RouteTraceResult
{
    public string Query { get; init; } = string.Empty;
    public string? MatchedRuleId { get; init; }
    public string MatchedRuleSummary { get; init; } = "MATCH (兜底规则)";
    public List<string> HopDescriptions { get; } = [];
    public List<ProxyNode> ResolvedNodes { get; } = [];
}

public sealed class ActiveRouteInfo
{
    public string RouteTitle { get; init; } = string.Empty;
    public string? ChainBadge { get; init; }
    public List<ProxyNode> Hops { get; } = [];
    public HashSet<string> ActiveGroupIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? DirectExitNodeId { get; init; }
    public bool IsRelayRoute { get; init; }
}

public sealed record RelaySniHijackRisk(
    string GroupId,
    string GroupName,
    string Hop1Name,
    string Hop2Name,
    string Hop2Endpoint,
    string CamouflageSni,
    bool IsReality);

public static class MihomoConfigCompiler
{
    private static readonly ISerializer YamlSerializer = new SerializerBuilder()
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .DisableAliases()
        .Build();

    private static readonly string[] DomesticLiveAndCdnDomains =
    [
        "+.bilibili.com",
        "+.bilivideo.com",
        "+.bilivideo.cn",
        "+.mcdn.bilivideo.cn",
        "+.hdslb.com",
        "+.acgvideo.com",
        "+.biliapi.net",
        "+.biliapi.com",
        "+.szbdyd.com",
        "+.douyu.com",
        "+.douyucdn.cn",
        "+.douyucdn2.cn",
        "+.huya.com",
        "+.msstatic.com",
        "+.douyin.com",
        "+.douyinvod.com",
        "+.douyinpic.com",
        "+.bytecdn.cn",
        "+.snssdk.com",
        "+.kuaishou.com",
        "+.yximgs.com",
        "+.iqiyi.com",
        "+.qy.net",
        "+.v.qq.com",
        "+.video.qq.com",
        "+.gtimg.com",
        "+.myqcloud.com",
        "+.alicdn.com",
        "+.youku.com",
        "+.mgtv.com",
        "+.pcdn.xmcdn.com"
    ];

    private static readonly string[] GameAndAntiCheatDomains =
    [
        "+.qq.com",
        "+.tencent.com",
        "+.tencent-cloud.net",
        "+.qcloud.com",
        "+.qpic.cn",
        "+.qlogo.cn",
        "+.wegame.com",
        "+.anticheatexpert.com",
        "+.riotgames.com",
        "+.riotcdn.net",
        "+.pvp.net",
        "+.leagueoflegends.com",
        "+.lolesports.com",
        "+.battlenet.com.cn",
        "+.blizzard.cn",
        "+.steamcontent.com",
        "+.steamserver.net"
    ];

    /// <summary>
    /// Checks whether adding memberId into targetGroupId would create a circular group reference.
    /// Mirrors ClashAndroid's shouldAcceptGroupDrop cycle guard.
    /// </summary>
    public static bool WouldCreateGroupCycle(WorkspaceSnapshot snapshot, string targetGroupId, string candidateMemberId)
    {
        if (string.Equals(targetGroupId, candidateMemberId, StringComparison.OrdinalIgnoreCase))
            return true;

        var groupMap = ToSafeDict(snapshot.Groups, g => g.Id);
        if (!groupMap.ContainsKey(candidateMemberId))
            return false; // Nodes / DIRECT / REJECT cannot form group cycles

        var stack = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        stack.Push(candidateMemberId);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (string.Equals(cur, targetGroupId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!visited.Add(cur)) continue;
            if (groupMap.TryGetValue(cur, out var g))
            {
                foreach (var m in g.MemberIds)
                    stack.Push(m);
            }
        }
        return false;
    }

    /// <summary>
    /// Resolves full active route details (traversed groups, final landing exit, and ordered Relay hops)
    /// so the Home 3D Globe, Left Node Pool badges, and Strategy Group cards stay 100% synchronized.
    /// </summary>
    public static ActiveRouteInfo ResolveActiveRouteInfo(WorkspaceSnapshot snapshot)
    {
        var mode = (snapshot.Settings.Mode ?? "rule").Trim().ToLowerInvariant();
        if (mode == "direct")
            return new ActiveRouteInfo { RouteTitle = "DIRECT · 本地直连" };

        var nodeMap = ToSafeDict(snapshot.Nodes, n => n.Id);
        var groupMap = ToSafeDict(snapshot.Groups, g => g.Id);

        string? startId = mode == "global"
            ? snapshot.Settings.GlobalExitId
            : snapshot.Settings.DefaultGroupId;

        if (string.IsNullOrWhiteSpace(startId) ||
            (!groupMap.ContainsKey(startId) && !nodeMap.ContainsKey(startId) && startId is not ("DIRECT" or "REJECT")))
        {
            startId = snapshot.Groups.FirstOrDefault()?.Id ?? snapshot.Nodes.FirstOrDefault()?.Id;
        }

        if (string.IsNullOrWhiteSpace(startId))
            return new ActiveRouteInfo { RouteTitle = "尚未添加节点" };

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? cur = startId;

        while (!string.IsNullOrWhiteSpace(cur) && visited.Add(cur))
        {
            if (cur == "DIRECT")
            {
                var info = new ActiveRouteInfo { RouteTitle = "DIRECT · 直连" };
                foreach (var gid in activeGroups) info.ActiveGroupIds.Add(gid);
                return info;
            }
            if (cur == "REJECT")
            {
                var info = new ActiveRouteInfo { RouteTitle = "REJECT · 拦截" };
                foreach (var gid in activeGroups) info.ActiveGroupIds.Add(gid);
                return info;
            }

            if (nodeMap.TryGetValue(cur, out var directNode))
            {
                var info = new ActiveRouteInfo
                {
                    RouteTitle = directNode.Name,
                    DirectExitNodeId = directNode.Id
                };
                info.Hops.Add(directNode);
                foreach (var gid in activeGroups) info.ActiveGroupIds.Add(gid);
                return info;
            }

            if (groupMap.TryGetValue(cur, out var grp))
            {
                activeGroups.Add(grp.Id);

                if (grp.Type == ProxyGroupType.Relay)
                {
                    var hops = grp.MemberIds
                        .Select(id => nodeMap.TryGetValue(id, out var n) ? n : null)
                        .Where(n => n is not null)
                        .Cast<ProxyNode>()
                        .ToList();

                    if (hops.Count == 0)
                    {
                        var emptyInfo = new ActiveRouteInfo
                        {
                            RouteTitle = $"{grp.Name} (空链)",
                            ChainBadge = "RELAY",
                            IsRelayRoute = true
                        };
                        foreach (var gid in activeGroups) emptyInfo.ActiveGroupIds.Add(gid);
                        return emptyInfo;
                    }

                    var badge = hops.Count >= 2
                        ? $"CHAIN {hops.Count} HOPS · {string.Join(" → ", hops.Select(h => h.RegionCode))}"
                        : "RELAY (1 HOP)";
                    var relayInfo = new ActiveRouteInfo
                    {
                        RouteTitle = hops[^1].Name,
                        ChainBadge = badge,
                        DirectExitNodeId = hops[^1].Id,
                        IsRelayRoute = true
                    };
                    relayInfo.Hops.AddRange(hops);
                    foreach (var gid in activeGroups) relayInfo.ActiveGroupIds.Add(gid);
                    return relayInfo;
                }

                // Select / UrlTest / Fallback / LoadBalance
                string? next = null;
                if (grp.Type == ProxyGroupType.UrlTest)
                {
                    next = grp.MemberIds
                        .OrderBy(id => nodeMap.TryGetValue(id, out var n) && n.LatencyMs is > 0 ? n.LatencyMs.Value : int.MaxValue)
                        .FirstOrDefault();
                }
                else
                {
                    next = !string.IsNullOrWhiteSpace(grp.SelectedMemberId) && grp.MemberIds.Contains(grp.SelectedMemberId)
                        ? grp.SelectedMemberId
                        : grp.MemberIds.FirstOrDefault();
                }
                cur = next;
                continue;
            }
            break;
        }

        var fallbackInfo = new ActiveRouteInfo { RouteTitle = "待选出口" };
        foreach (var gid in activeGroups) fallbackInfo.ActiveGroupIds.Add(gid);
        return fallbackInfo;
    }

    /// <summary>
    /// Returns the sort rank for a strategy group member:
    /// Nodes (0) -> Strategy Groups (1) -> DIRECT (2) -> REJECT (3) -> Others (4).
    /// </summary>
    public static int GetGroupMemberOrderRank(
        string memberId,
        IReadOnlyDictionary<string, ProxyNode> nodeById,
        IReadOnlyDictionary<string, ProxyGroup> groupById)
    {
        if (nodeById.ContainsKey(memberId)) return 0;
        if (groupById.ContainsKey(memberId)) return 1;
        if (string.Equals(memberId, "DIRECT", StringComparison.OrdinalIgnoreCase)) return 2;
        if (string.Equals(memberId, "REJECT", StringComparison.OrdinalIgnoreCase)) return 3;
        return 4;
    }

    /// <summary>
    /// Stably orders member IDs for non-Relay groups as Nodes -> Strategy Groups -> DIRECT -> REJECT.
    /// Relay chains keep their exact user-defined hop sequence untouched.
    /// </summary>
    public static List<string> OrderGroupMemberIds(
        ProxyGroup group,
        IReadOnlyDictionary<string, ProxyNode> nodeById,
        IReadOnlyDictionary<string, ProxyGroup> groupById)
    {
        if (group.IsRelay)
            return [.. group.MemberIds];

        return group.MemberIds
            .OrderBy(id => GetGroupMemberOrderRank(id, nodeById, groupById))
            .ToList();
    }

    /// <summary>
    /// Normalizes member ordering in-place across all non-Relay strategy groups in <paramref name="snapshot"/>.
    /// </summary>
    public static void NormalizeNonRelayGroupMemberOrders(WorkspaceSnapshot snapshot)
    {
        var nodeById = ToSafeDict(snapshot.Nodes, n => n.Id);
        var groupById = ToSafeDict(snapshot.Groups, g => g.Id);

        foreach (var group in snapshot.Groups)
        {
            if (group.IsRelay) continue;
            group.MemberIds = OrderGroupMemberIds(group, nodeById, groupById);
        }
    }

    /// <summary>
    /// Resolves the ordered list of geographic nodes that traffic currently traverses for the home 3D Arctic Globe.
    /// If the active route hits a Relay strategy group [A -> B -> C], returns [A, B, C] so the globe draws every hop!
    /// </summary>
    public static (string RouteTitle, string? ChainBadge, List<ProxyNode> Hops) ResolveActiveGlobeRoute(WorkspaceSnapshot snapshot)
    {
        var info = ResolveActiveRouteInfo(snapshot);
        return (info.RouteTitle, info.ChainBadge, info.Hops);
    }

    public static CompiledMihomoOutput Compile(WorkspaceSnapshot snapshot, bool suspendTun = false)
    {
        var output = new CompiledMihomoOutput();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL" };

        string AllocateUniqueName(string rawName, string fallbackPrefix)
        {
            var baseName = string.IsNullOrWhiteSpace(rawName) ? fallbackPrefix : rawName.Trim();
            baseName = baseName.Replace('\r', ' ').Replace('\n', ' ');
            var candidate = baseName;
            int idx = 2;
            while (!usedNames.Add(candidate))
                candidate = $"{baseName} #{idx++}";
            return candidate;
        }

        var nodeById = ToSafeDict(snapshot.Nodes, n => n.Id);
        var groupById = ToSafeDict(snapshot.Groups, g => g.Id);

        // 1. Allocate unique Mihomo names for every node and group
        foreach (var node in snapshot.Nodes)
            output.EntityIdToMihomoName[node.Id] = AllocateUniqueName(node.Name, node.ProtocolBadge);

        foreach (var group in snapshot.Groups)
            output.EntityIdToMihomoName[group.Id] = AllocateUniqueName(group.Name, "Group");

        output.EntityIdToMihomoName["DIRECT"] = "DIRECT";
        output.EntityIdToMihomoName["REJECT"] = "REJECT";

        // 2. Emit all standalone proxies first (never mutated by Relay groups!)
        var compiledProxies = new List<Dictionary<string, object?>>();
        foreach (var node in snapshot.Nodes)
        {
            var mihomoName = output.EntityIdToMihomoName[node.Id];
            compiledProxies.Add(BuildProxyDictionary(node, mihomoName, null));
        }

        // 3. Emit proxy-groups, expanding `type: relay` into Mihomo 1.10+ compatible `dialer-proxy` chains!
        //    Exact semantics verified in ClashAndroid's RuntimeConfig._expandRelayGroups:
        //    Relay [N1, N2, N3] -> hidden chain proxies __chain_<grp>_1, __chain_<grp>_2 (dialer-proxy: _1),
        //    __chain_<grp>_3 (dialer-proxy: _2), and group <grp> emitted as `select` referencing [__chain_<grp>_3].
        var compiledGroups = new List<Dictionary<string, object?>>();
        foreach (var group in snapshot.Groups)
        {
            var groupMihomoName = output.EntityIdToMihomoName[group.Id];

            if (group.Type == ProxyGroupType.Relay)
            {
                var hopNodes = group.MemberIds
                    .Select(id => nodeById.TryGetValue(id, out var n) ? n : null)
                    .Where(n => n is not null)
                    .Cast<ProxyNode>()
                    .ToList();

                if (hopNodes.Count == 0)
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Warning",
                        Message = $"链式策略组「{group.Name}」还没有节点，已临时回退到 DIRECT。",
                        InvolvedIds = [group.Id]
                    });
                    compiledGroups.Add(new Dictionary<string, object?>
                    {
                        ["name"] = groupMihomoName,
                        ["type"] = "select",
                        ["proxies"] = new List<string> { "DIRECT" }
                    });
                    continue;
                }

                if (hopNodes.Count == 1)
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Warning",
                        Message = $"链式策略组「{group.Name}」目前只有 1 个节点，至少需要 2 阶才能构成链式代理。",
                        InvolvedIds = [group.Id]
                    });
                    compiledGroups.Add(new Dictionary<string, object?>
                    {
                        ["name"] = groupMihomoName,
                        ["type"] = "select",
                        ["proxies"] = new List<string> { output.EntityIdToMihomoName[hopNodes[0].Id] }
                    });
                    continue;
                }

                var safePrefix = SanitizeIdentifier(groupMihomoName, group.Id);
                var chainNames = new List<string>(hopNodes.Count);
                for (int i = 0; i < hopNodes.Count; i++)
                {
                    var chainProxyName = AllocateUniqueName($"__chain_{safePrefix}_{i + 1}", "chain");
                    var dialer = i > 0 ? chainNames[i - 1] : null;
                    compiledProxies.Add(BuildProxyDictionary(hopNodes[i], chainProxyName, dialer, isRelayChainHop: true));
                    chainNames.Add(chainProxyName);
                }

                output.RelayChainProxyNamesByGroupId[group.Id] = chainNames;
                compiledGroups.Add(new Dictionary<string, object?>
                {
                    ["name"] = groupMihomoName,
                    ["type"] = "select",
                    ["proxies"] = new List<string> { chainNames[^1] }
                });
                continue;
            }

            // Standard groups: Select / UrlTest / Fallback / LoadBalance
            var members = new List<string>();
            var seenMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var memberId in OrderGroupMemberIds(group, nodeById, groupById))
            {
                if (string.Equals(memberId, group.Id, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (groupById.ContainsKey(memberId) && WouldCreateGroupCycle(snapshot, group.Id, memberId))
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Error",
                        Message = $"检测到策略组循环引用：「{group.Name}」→「{groupById[memberId].Name}」，已自动阻断。",
                        InvolvedIds = [group.Id, memberId]
                    });
                    continue;
                }

                if (output.EntityIdToMihomoName.TryGetValue(memberId, out var mName) && seenMembers.Add(mName))
                    members.Add(mName);
            }

            if (members.Count == 0)
            {
                members.Add("DIRECT");
                output.Diagnostics.Add(new CompileDiagnostic
                {
                    Severity = "Info",
                    Message = $"策略组「{group.Name}」暂未放入成员，已自动填充 DIRECT。",
                    InvolvedIds = [group.Id]
                });
            }

            var groupDict = new Dictionary<string, object?>
            {
                ["name"] = groupMihomoName,
                ["type"] = group.Type switch
                {
                    ProxyGroupType.Select => "select",
                    ProxyGroupType.UrlTest => "url-test",
                    ProxyGroupType.Fallback => "fallback",
                    ProxyGroupType.LoadBalance => "load-balance",
                    _ => "select"
                },
                ["proxies"] = members
            };

            if (group.Type is ProxyGroupType.UrlTest or ProxyGroupType.Fallback or ProxyGroupType.LoadBalance)
            {
                groupDict["url"] = string.IsNullOrWhiteSpace(group.TestUrl) ? "https://www.gstatic.com/generate_204" : group.TestUrl;
                groupDict["interval"] = Math.Max(30, group.IntervalSeconds);
                if (group.Type == ProxyGroupType.UrlTest)
                    groupDict["tolerance"] = Math.Max(10, group.ToleranceMs);
            }

            compiledGroups.Add(groupDict);
        }

        // 4. Emit rule-providers (only for RuleSets referenced by enabled rules, or all configured rulesets)
        var ruleProviders = new Dictionary<string, object?>();
        var providerNameById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedProviderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rs in snapshot.RuleSets)
        {
            var baseProviderName = SanitizeIdentifier(rs.Name, rs.Id);
            var safeProviderName = baseProviderName;
            int provIdx = 2;
            while (!usedProviderNames.Add(safeProviderName))
                safeProviderName = $"{baseProviderName}-{provIdx++}";
            providerNameById[rs.Id] = safeProviderName;

            var ext = rs.Format switch
            {
                RuleSetFormat.Mrs => "mrs",
                RuleSetFormat.Text => "list",
                _ => "yaml"
            };

            // If we already fetched a local cache file, point Mihomo to type: file or http+path
            var providerDict = new Dictionary<string, object?>
            {
                ["type"] = !string.IsNullOrWhiteSpace(rs.LocalCachePath) && File.Exists(rs.LocalCachePath) ? "file" : "http",
                ["behavior"] = rs.Behavior switch
                {
                    RuleSetBehavior.Domain => "domain",
                    RuleSetBehavior.IpCidr => "ipcidr",
                    _ => "classical"
                },
                ["format"] = rs.Format switch
                {
                    RuleSetFormat.Mrs => "mrs",
                    RuleSetFormat.Text => "text",
                    _ => "yaml"
                },
                ["path"] = !string.IsNullOrWhiteSpace(rs.LocalCachePath) && File.Exists(rs.LocalCachePath)
                    ? rs.LocalCachePath
                    : $"./ruleset/{safeProviderName}.{ext}"
            };

            if (providerDict["type"]?.ToString() == "http")
            {
                providerDict["url"] = rs.Url;
                providerDict["interval"] = Math.Max(600, rs.IntervalSeconds);
            }

            ruleProviders[safeProviderName] = providerDict;
        }

        // 5. Emit 4-zone ordered rules: Local -> Online -> Geo -> Terminal (MATCH always last!)
        var compiledRules = new List<string>();
        bool hasExplicitMatch = false;

        var orderedRules = snapshot.Rules
            .Where(r => r.Enabled)
            .OrderBy(r => (int)r.Zone)
            .ThenBy(r => r.Priority)
            .ToList();

        foreach (var chip in orderedRules)
        {
            var targetName = ResolveTargetName(chip.TargetId, output.EntityIdToMihomoName, snapshot.Settings.DefaultGroupId, output);
            if (chip.Kind == RuleKind.Match)
            {
                if (!hasExplicitMatch)
                {
                    compiledRules.Add($"MATCH,{targetName}");
                    hasExplicitMatch = true;
                }
                continue;
            }

            if (chip.Kind == RuleKind.RuleSet)
            {
                if (string.IsNullOrWhiteSpace(chip.Value) || !providerNameById.TryGetValue(chip.Value, out var provName))
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Warning",
                        Message = $"规则「{chip.DisplayName}」指向的在线规则集不存在，已跳过。",
                        InvolvedIds = [chip.Id]
                    });
                    continue;
                }
                var suffix = chip.NoResolve ? ",no-resolve" : string.Empty;
                compiledRules.Add($"RULE-SET,{provName},{targetName}{suffix}");
                continue;
            }

            var directive = chip.KindBadge;
            var rawVal = (chip.Value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (string.IsNullOrWhiteSpace(rawVal)) continue;
            if (chip.Kind != RuleKind.DomainRegex && rawVal.Contains(','))
            {
                rawVal = rawVal.Split(',')[0].Trim();
                if (string.IsNullOrWhiteSpace(rawVal))
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Warning",
                        Message = $"规则「{chip.DisplayName}」内容无效，已跳过。",
                        InvolvedIds = [chip.Id]
                    });
                    continue;
                }
            }
            var omitNoResolveForDirectCnGeoIp =
                chip.Kind == RuleKind.GeoIp &&
                string.Equals(rawVal, "cn", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(targetName, "DIRECT", StringComparison.OrdinalIgnoreCase);

            var noRes = !omitNoResolveForDirectCnGeoIp &&
                        chip.NoResolve &&
                        chip.Kind is RuleKind.IpCidr or RuleKind.IpCidr6 or RuleKind.GeoIp
                ? ",no-resolve"
                : string.Empty;
            compiledRules.Add($"{directive},{rawVal},{targetName}{noRes}");
        }

        var bypassProcesses = NormalizeBypassProcessList(snapshot.Settings.BypassProcessNames);
        if (bypassProcesses.Count > 0)
        {
            var bypassRules = bypassProcesses
                .Select(p => $"PROCESS-NAME,{p},DIRECT")
                .ToList();
            compiledRules.InsertRange(0, bypassRules);
        }

        if (!hasExplicitMatch)
        {
            var fallback = ResolveTargetName(snapshot.Settings.DefaultGroupId, output.EntityIdToMihomoName, "DIRECT", output);
            compiledRules.Add($"MATCH,{fallback}");
        }

        var tunStack = suspendTun
            ? string.Empty
            : (snapshot.Settings.TunStack ?? string.Empty).Trim().ToLowerInvariant();
        var tunEnabled = tunStack is "mixed" or "system" or "gvisor";
        if (tunEnabled)
        {
            var existingCidrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in compiledRules)
            {
                if (r.StartsWith("IP-CIDR,", StringComparison.OrdinalIgnoreCase) ||
                    r.StartsWith("IP-CIDR6,", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = r.Split(',');
                    if (parts.Length >= 2)
                        existingCidrs.Add(parts[1].Trim());
                }
            }

            var tunDirectGuards = new List<(string Directive, string Cidr)>
            {
                ("IP-CIDR", "127.0.0.0/8"),
                ("IP-CIDR", "10.0.0.0/8"),
                ("IP-CIDR", "172.16.0.0/12"),
                ("IP-CIDR", "169.254.0.0/16"),
                ("IP-CIDR", "192.168.0.0/16")
            };
            if (snapshot.Settings.Ipv6)
                tunDirectGuards.Add(("IP-CIDR6", "fe80::/10"));

            var missingGuards = tunDirectGuards
                .Where(g => existingCidrs.Add(g.Cidr))
                .Select(g => $"{g.Directive},{g.Cidr},DIRECT,no-resolve")
                .ToList();

            if (missingGuards.Count > 0)
            {
                int insertAt = compiledRules.FindIndex(r => r.StartsWith("MATCH,", StringComparison.OrdinalIgnoreCase));
                if (insertAt < 0) insertAt = compiledRules.Count;
                compiledRules.InsertRange(insertAt, missingGuards);
            }
        }

        // 6. Assemble Mihomo configuration
        var fakeIpFilters = new List<string>
        {
            "localhost",
            "+.localhost",
            "+.lan",
            "+.local",
            "+.localdomain",
            "+.home.arpa",
            "+.msftconnecttest.com",
            "+.msftncsi.com",
            "dns.msftncsi.com",
            "localhost.ptlogin2.qq.com",
            "localhost.sec.qq.com",
            "time.*.com",
            "time.*.gov",
            "time.*.edu.cn",
            "time.*.apple.com",
            "ntp.*.com",
            "+.ntp.org",
            "stun.*.*",
            "stun.*.*.*",
            "+.stun.*.*",
            "+.stun.*.*.*",
            "+.stun.*.*.*.*",
            "+.cn"
        };
        fakeIpFilters.AddRange(DomesticLiveAndCdnDomains);
        fakeIpFilters.AddRange(GameAndAntiCheatDomains);

        var seenServers = new HashSet<string>(fakeIpFilters, StringComparer.OrdinalIgnoreCase);
        var snifferSkipDstIps = new List<string>();
        var seenSkipDstIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in snapshot.Nodes)
        {
            var server = node.Server?.Trim();
            if (string.IsNullOrWhiteSpace(server))
                continue;
            if (IPAddress.TryParse(server, out var parsedIp))
            {
                var cidr = parsedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? $"{parsedIp}/128"
                    : $"{parsedIp}/32";
                if (seenSkipDstIps.Add(cidr))
                    snifferSkipDstIps.Add(cidr);
                continue;
            }
            if (seenServers.Add(server))
                fakeIpFilters.Add(server);
        }

        var snifferDict = new Dictionary<string, object?>
        {
            ["enable"] = true,
            ["force-dns-mapping"] = true,
            ["parse-pure-ip"] = true,
            ["override-destination"] = true,
            ["sniff"] = new Dictionary<string, object?>
            {
                ["HTTP"] = new Dictionary<string, object?>
                {
                    ["ports"] = new List<object> { 80, "8080-8880" },
                    ["override-destination"] = true
                },
                ["TLS"] = new Dictionary<string, object?>
                {
                    ["ports"] = new List<object> { 443, 8443 }
                },
                ["QUIC"] = new Dictionary<string, object?>
                {
                    ["ports"] = new List<object> { 443, 8443 }
                }
            },
            ["skip-domain"] = new[] { "Mijia Cloud", "+.push.apple.com", "+.cn" }
                .Concat(DomesticLiveAndCdnDomains)
                .Concat(GameAndAntiCheatDomains)
                .ToList()
        };
        if (snifferSkipDstIps.Count > 0)
            snifferDict["skip-dst-address"] = snifferSkipDstIps;

        var root = new Dictionary<string, object?>
        {
            ["mixed-port"] = snapshot.Settings.MixedPort,
            ["allow-lan"] = snapshot.Settings.AllowLan,
            ["bind-address"] = snapshot.Settings.AllowLan ? "*" : "127.0.0.1",
            ["mode"] = string.IsNullOrWhiteSpace(snapshot.Settings.Mode) ? "rule" : snapshot.Settings.Mode.ToLowerInvariant(),
            ["log-level"] = string.IsNullOrWhiteSpace(snapshot.Settings.LogLevel) ? "info" : snapshot.Settings.LogLevel,
            ["ipv6"] = snapshot.Settings.Ipv6,
            ["unified-delay"] = true,
            ["tcp-concurrent"] = true,
            ["disable-keep-alive"] = false,
            ["keep-alive-idle"] = 60,
            ["keep-alive-interval"] = 15,
            ["find-process-mode"] = "always",
            ["external-controller"] = $"{snapshot.Settings.ApiHost}:{snapshot.Settings.ApiPort}",
            ["secret"] = snapshot.Settings.ApiSecret,
            ["profile"] = new Dictionary<string, object?>
            {
                ["store-selected"] = true,
                ["store-fake-ip"] = false
            },
            ["geodata-mode"] = false,
            ["geox-url"] = new Dictionary<string, object?>
            {
                ["geoip"] = "https://fastly.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/geoip.dat",
                ["geosite"] = "https://fastly.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/geosite.dat",
                ["mmdb"] = "https://fastly.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/country.mmdb"
            },
            ["dns"] = BuildDnsDictionary(snapshot.Settings, fakeIpFilters),
            ["sniffer"] = snifferDict
        };

        if (tunEnabled)
        {
            var tunDict = new Dictionary<string, object?>
            {
                ["enable"] = true,
                ["stack"] = tunStack,
                ["device"] = "AsyaWave",
                ["mtu"] = 1500,
                ["auto-route"] = true,
                ["strict-route"] = snapshot.Settings.TunStrictRoute,
                ["auto-detect-interface"] = true,
                ["endpoint-independent-nat"] = true,
                ["dns-hijack"] = new List<string> { "any:53", "tcp://any:53" }
            };

            var excludeIfs = NormalizeTunExcludeInterfaces(snapshot.Settings.TunExcludeInterfaces);
            if (excludeIfs.Count > 0)
                tunDict["exclude-interface"] = excludeIfs;

            root["tun"] = tunDict;
        }
        else
        {
            root["tun"] = new Dictionary<string, object?> { ["enable"] = false };
        }

        root["proxies"] = compiledProxies;
        root["proxy-groups"] = compiledGroups;
        if (ruleProviders.Count > 0)
            root["rule-providers"] = ruleProviders;
        root["rules"] = compiledRules;

        AuditCompiledConfig(root, snapshot, output, suspendTun);

        var header =
            "# ───────────────────────────────────────────────────────────\n" +
            "# AsyaWave // 4625 kHz · Compiled Mihomo Runtime Config\n" +
            "# Managed visually — Relay groups auto-expanded to dialer-proxy\n" +
            "# ───────────────────────────────────────────────────────────\n";

        var yamlBody = YamlSerializer.Serialize(root);
        return new CompiledMihomoOutput { Yaml = header + yamlBody }.WithCopiedMetadata(output);
    }

    public static RouteTraceResult TraceRoute(WorkspaceSnapshot snapshot, string rawQuery)
    {
        var query = rawQuery.Trim().ToLowerInvariant();
        if (query.StartsWith("http://")) query = query["http://".Length..];
        if (query.StartsWith("https://")) query = query["https://".Length..];
        var slash = query.IndexOf('/');
        if (slash > 0) query = query[..slash];
        var qMark = query.IndexOf('?');
        if (qMark > 0) query = query[..qMark];
        if (query.StartsWith('['))
        {
            var closeBracket = query.IndexOf(']');
            if (closeBracket > 1)
                query = query[1..closeBracket];
        }
        else
        {
            var colon = query.IndexOf(':');
            if (colon > 0 && colon == query.LastIndexOf(':') && int.TryParse(query[(colon + 1)..], out _))
                query = query[..colon];
        }

        var result = new RouteTraceResult { Query = query };
        var bypassProcesses = NormalizeBypassProcessList(snapshot.Settings.BypassProcessNames);
        var matchedBypass = bypassProcesses.FirstOrDefault(p =>
            string.Equals(p, query, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, query + ".exe", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(matchedBypass))
        {
            result = new RouteTraceResult
            {
                Query = query,
                MatchedRuleSummary = $"PROCESS-NAME: {matchedBypass} (进程直连白名单)"
            };
            result.HopDescriptions.Add($"规则命中 [{result.MatchedRuleSummary}]");
            result.HopDescriptions.Add("DIRECT 直连");
            return result;
        }

        var ruleSetById = ToSafeDict(snapshot.RuleSets, r => r.Id);

        var orderedRules = snapshot.Rules
            .Where(r => r.Enabled)
            .OrderBy(r => (int)r.Zone)
            .ThenBy(r => r.Priority)
            .ToList();

        RuleChip? matched = null;
        foreach (var rule in orderedRules)
        {
            if (MatchesRule(rule, query, ruleSetById))
            {
                matched = rule;
                break;
            }
        }

        string targetId = matched?.TargetId ?? snapshot.Settings.DefaultGroupId;
        if (matched is not null)
        {
            result = new RouteTraceResult
            {
                Query = query,
                MatchedRuleId = matched.Id,
                MatchedRuleSummary = $"{matched.KindBadge}: {(string.IsNullOrWhiteSpace(matched.DisplayName) ? matched.Value : matched.DisplayName)}"
            };
            result.HopDescriptions.Add($"规则命中 [{result.MatchedRuleSummary}]");
        }
        else
        {
            result.HopDescriptions.Add("兜底规则 [MATCH]");
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupById = ToSafeDict(snapshot.Groups, g => g.Id);
        var nodeById = ToSafeDict(snapshot.Nodes, n => n.Id);

        void FollowTarget(string? curId)
        {
            if (string.IsNullOrWhiteSpace(curId) || !visited.Add(curId)) return;

            if (curId is "DIRECT" or "REJECT")
            {
                result.HopDescriptions.Add(curId == "DIRECT" ? "DIRECT 直连" : "REJECT 拦截");
                return;
            }

            if (groupById.TryGetValue(curId, out var grp))
            {
                if (grp.Type == ProxyGroupType.Relay)
                {
                    var hops = grp.MemberIds
                        .Select(id => nodeById.TryGetValue(id, out var n) ? n : null)
                        .Where(n => n is not null)
                        .Cast<ProxyNode>()
                        .ToList();
                    result.ResolvedNodes.AddRange(hops);
                    var chainText = hops.Count > 0
                        ? string.Join(" → ", hops.Select((n, i) => $"({i + 1}) {n.Name}"))
                        : "空链 → DIRECT";
                    result.HopDescriptions.Add($"链式策略组 [{grp.Name}]: {chainText}");
                    return;
                }

                result.HopDescriptions.Add($"策略组 [{grp.Name} · {grp.TypeBadge}]");
                string? chosen = grp.Type == ProxyGroupType.UrlTest
                    ? grp.MemberIds
                        .OrderBy(id => nodeById.TryGetValue(id, out var n) && n.LatencyMs is > 0 ? n.LatencyMs.Value : int.MaxValue)
                        .FirstOrDefault()
                    : (!string.IsNullOrWhiteSpace(grp.SelectedMemberId) && grp.MemberIds.Contains(grp.SelectedMemberId)
                        ? grp.SelectedMemberId
                        : grp.MemberIds.FirstOrDefault());

                FollowTarget(chosen);
                return;
            }

            if (nodeById.TryGetValue(curId, out var node))
            {
                result.ResolvedNodes.Add(node);
                result.HopDescriptions.Add($"节点 [{node.Name} · {node.ProtocolBadge}]");
            }
        }

        FollowTarget(targetId);
        return result;
    }

    private static bool MatchesRule(RuleChip rule, string query, Dictionary<string, RuleSetSource> ruleSets)
    {
        if (rule.Kind == RuleKind.Match) return true;
        if (string.IsNullOrWhiteSpace(query)) return false;
        var val = rule.Value.Trim().ToLowerInvariant();

        return rule.Kind switch
        {
            RuleKind.Domain => query == val,
            RuleKind.DomainSuffix => query == val || query.EndsWith("." + val, StringComparison.OrdinalIgnoreCase),
            RuleKind.DomainKeyword => query.Contains(val, StringComparison.OrdinalIgnoreCase),
            RuleKind.DomainRegex => SafeRegexMatch(val, query),
            RuleKind.ProcessName => query.Equals(val, StringComparison.OrdinalIgnoreCase),
            RuleKind.IpCidr or RuleKind.IpCidr6 => query.StartsWith(val.Split('/')[0], StringComparison.OrdinalIgnoreCase),
            RuleKind.GeoSite => val switch
            {
                "cn" => query.EndsWith(".cn") || query.Contains("baidu") || query.Contains("bilibili") || query.Contains("qq.com"),
                "openai" => query.Contains("openai") || query.Contains("chatgpt"),
                "anthropic" => query.Contains("claude") || query.Contains("anthropic"),
                "github" => query.Contains("github"),
                "google" => query.Contains("google") || query.Contains("gmail"),
                "youtube" => query.Contains("youtube") || query.Contains("youtu.be"),
                _ => query.Contains(val)
            },
            RuleKind.GeoIp => val == "cn" && (query.StartsWith("114.") || query.StartsWith("223.")),
            RuleKind.RuleSet when ruleSets.TryGetValue(rule.Value, out var rs) =>
                rs.SamplePatterns.Any(p =>
                {
                    var pat = p.Trim().TrimStart('+', '.').ToLowerInvariant();
                    if (string.IsNullOrEmpty(pat)) return false;
                    if (pat.EndsWith('.'))
                        return query.StartsWith(pat, StringComparison.OrdinalIgnoreCase);
                    return query.Equals(pat, StringComparison.OrdinalIgnoreCase) ||
                           query.EndsWith("." + pat, StringComparison.OrdinalIgnoreCase);
                }),
            _ => false
        };
    }

    private static bool SafeRegexMatch(string pattern, string input)
    {
        try { return Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150)); }
        catch { return false; }
    }

    private static Dictionary<string, T> ToSafeDict<T>(IEnumerable<T> items, Func<T, string> keySelector)
    {
        var dict = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var key = keySelector(item);
            if (!string.IsNullOrWhiteSpace(key))
                dict.TryAdd(key, item);
        }
        return dict;
    }

    public static List<string> NormalizeBypassProcessList(IEnumerable<string>? rawNames)
    {
        var results = new List<string>();
        if (rawNames is null) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawNames)
        {
            var clean = (raw ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Contains(','))
                clean = clean.Split(',')[0].Trim();
            if (string.IsNullOrWhiteSpace(clean))
                continue;
            if (seen.Add(clean))
                results.Add(clean);
        }
        return results;
    }

    public static List<string> NormalizeTunExcludeInterfaces(IEnumerable<string>? rawInterfaces)
    {
        var results = new List<string>();
        if (rawInterfaces is null) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawInterfaces)
        {
            var clean = (raw ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (string.IsNullOrWhiteSpace(clean) ||
                string.Equals(clean, "AsyaWave", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (seen.Add(clean))
                results.Add(clean);
        }
        return results;
    }

    private static void AuditCompiledConfig(
        Dictionary<string, object?> root,
        WorkspaceSnapshot snapshot,
        CompiledMihomoOutput output,
        bool suspendTun = false)
    {
        var tunStack = suspendTun
            ? string.Empty
            : (snapshot.Settings.TunStack ?? string.Empty).Trim().ToLowerInvariant();
        if (tunStack is "mixed" or "system" or "gvisor")
        {
            if (root.TryGetValue("tun", out var tunObj) && tunObj is Dictionary<string, object?> tunDict)
            {
                if (tunDict.TryGetValue("mtu", out var mtuObj) is false || mtuObj is not int mtu || mtu is < 1280 or > 1500)
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Error",
                        Message = "内部校验异常：TUN MTU 缺失或超出安全范围 (1280-1500)。"
                    });
                }

                if (!tunDict.TryGetValue("auto-route", out var arObj) || arObj is not true)
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Error",
                        Message = "内部校验异常：TUN auto-route 未启用。"
                    });
                }

                if (!tunDict.TryGetValue("dns-hijack", out var dhObj) ||
                    dhObj is not IEnumerable<string> dhList ||
                    !dhList.Any(x => string.Equals(x, "any:53", StringComparison.OrdinalIgnoreCase)))
                {
                    output.Diagnostics.Add(new CompileDiagnostic
                    {
                        Severity = "Error",
                        Message = "内部校验异常：TUN dns-hijack 缺少 any:53。"
                    });
                }

                if (tunDict.TryGetValue("route-exclude-address", out var reaObj) && reaObj is IEnumerable<string> reaList)
                {
                    var forbidden = reaList.FirstOrDefault(x =>
                        string.Equals(x, "fc00::/7", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(x, "198.18.0.0/16", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(forbidden))
                    {
                        output.Diagnostics.Add(new CompileDiagnostic
                        {
                            Severity = "Error",
                            Message = $"内部校验异常：TUN route-exclude-address 包含禁用网段 {forbidden}。"
                        });
                    }
                }
            }
        }

        if (snapshot.Settings.Ipv6 &&
            root.TryGetValue("dns", out var dnsObj) &&
            dnsObj is Dictionary<string, object?> dnsDict)
        {
            if (!dnsDict.TryGetValue("fake-ip-range6", out var range6) ||
                !string.Equals(range6?.ToString(), "fc00::/18", StringComparison.OrdinalIgnoreCase))
            {
                output.Diagnostics.Add(new CompileDiagnostic
                {
                    Severity = "Error",
                    Message = "内部校验异常：开启 IPv6 时缺少 fake-ip-range6: fc00::/18。"
                });
            }
        }

        if (NormalizeBypassProcessList(snapshot.Settings.BypassProcessNames).Count > 0 &&
            (!root.TryGetValue("find-process-mode", out var fpm) ||
             !string.Equals(fpm?.ToString(), "always", StringComparison.OrdinalIgnoreCase)))
        {
            output.Diagnostics.Add(new CompileDiagnostic
            {
                Severity = "Error",
                Message = "内部校验异常：存在进程直连白名单时 find-process-mode 必须为 always。"
            });
        }
    }

    private static Dictionary<string, object?> BuildDnsDictionary(AppSettings settings, List<string> fakeIpFilters)
    {
        var dns = new Dictionary<string, object?>
        {
            ["enable"] = true,
            ["ipv6"] = settings.Ipv6,
            ["use-hosts"] = true,
            ["use-system-hosts"] = true,
            ["enhanced-mode"] = "fake-ip",
            ["fake-ip-range"] = "198.18.0.1/16"
        };

        if (settings.Ipv6)
            dns["fake-ip-range6"] = "fc00::/18";

        dns["fake-ip-filter"] = fakeIpFilters;
        dns["default-nameserver"] = new List<string> { "223.5.5.5", "119.29.29.29" };
        dns["proxy-server-nameserver"] = new List<string> { "223.5.5.5", "119.29.29.29", "https://dns.alidns.com/dns-query" };
        dns["direct-nameserver"] = new List<string> { "223.5.5.5", "119.29.29.29" };
        dns["nameserver"] = new List<string> { "223.5.5.5", "119.29.29.29", "https://dns.alidns.com/dns-query", "https://doh.pub/dns-query" };
        dns["nameserver-policy"] = new Dictionary<string, object?>
        {
            ["+.lan"] = "system",
            ["+.local"] = "system",
            ["+.msftconnecttest.com"] = new List<string> { "223.5.5.5", "119.29.29.29" },
            ["+.msftncsi.com"] = new List<string> { "223.5.5.5", "119.29.29.29" },
            ["+.cn"] = new List<string> { "223.5.5.5", "119.29.29.29" },
            ["+.qq.com"] = new List<string> { "223.5.5.5", "119.29.29.29" },
            ["+.tencent.com"] = new List<string> { "223.5.5.5", "119.29.29.29" },
            ["+.anticheatexpert.com"] = new List<string> { "223.5.5.5", "119.29.29.29" },
            ["+.wegame.com"] = new List<string> { "223.5.5.5", "119.29.29.29" }
        };
        return dns;
    }

    private static Dictionary<string, object?> BuildProxyDictionary(
        ProxyNode node,
        string mihomoName,
        string? dialerProxy,
        bool isRelayChainHop = false)
    {
        var dict = new Dictionary<string, object?>
        {
            ["name"] = mihomoName,
            ["type"] = Parsers.UniversalImportParser.ProtocolToMihomoType(node.Protocol),
            ["server"] = node.Server,
            ["port"] = node.Port
        };

        foreach (var kv in node.RawConfig)
        {
            if (kv.Key.Equals("name", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("dialer-proxy", StringComparison.OrdinalIgnoreCase))
                continue;
            if (isRelayChainHop && kv.Key.Equals("smux", StringComparison.OrdinalIgnoreCase))
                continue;
            if (kv.Value is not null)
                dict[kv.Key] = DeepCloneYamlValue(kv.Value);
        }

        if (!string.IsNullOrWhiteSpace(dialerProxy))
            dict["dialer-proxy"] = dialerProxy;

        return dict;
    }

    private static object? DeepCloneYamlValue(object? value)
    {
        if (value is IDictionary<string, object?> strDict)
        {
            var copy = new Dictionary<string, object?>(strDict.Count, StringComparer.Ordinal);
            foreach (var kv in strDict)
                copy[kv.Key] = DeepCloneYamlValue(kv.Value);
            return copy;
        }
        if (value is System.Collections.IDictionary rawDict)
        {
            var copy = new Dictionary<object, object?>(rawDict.Count);
            foreach (System.Collections.DictionaryEntry entry in rawDict)
                copy[entry.Key] = DeepCloneYamlValue(entry.Value);
            return copy;
        }
        if (value is IList<object?> list)
        {
            var copy = new List<object?>(list.Count);
            foreach (var item in list)
                copy.Add(DeepCloneYamlValue(item));
            return copy;
        }
        if (value is System.Collections.IList rawList && value is not string)
        {
            var copy = new List<object?>(rawList.Count);
            foreach (var item in rawList)
                copy.Add(DeepCloneYamlValue(item));
            return copy;
        }
        return value;
    }

    private static string ResolveTargetName(string targetId, Dictionary<string, string> nameMap, string fallbackId, CompiledMihomoOutput output)
    {
        if (nameMap.TryGetValue(targetId, out var name)) return name;
        if (!string.IsNullOrWhiteSpace(targetId) && targetId is not ("DIRECT" or "REJECT"))
        {
            output.Diagnostics.Add(new CompileDiagnostic
            {
                Severity = "Warning",
                Message = $"存在规则指向已删除的目标 ({targetId})，已安全回退。"
            });
        }
        if (nameMap.TryGetValue(fallbackId, out var fb)) return fb;
        return "DIRECT";
    }

    private static string SanitizeIdentifier(string name, string fallbackId)
    {
        var clean = Regex.Replace(name.Trim().ToLowerInvariant(), @"[^a-z0-9_\-]+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(clean) ? $"id-{fallbackId}" : clean;
    }

    /// <summary>
    /// Inspects a Relay strategy group to detect when a downstream hop uses REALITY or TLS with a camouflage SNI
    /// different from its server address — which fails with `context deadline exceeded` if the upstream hop server
    /// has TLS Sniffing `destOverride` enabled without `routeOnly: true`.
    /// </summary>
    public static RelaySniHijackRisk? InspectRelaySniHijackRisk(WorkspaceSnapshot snapshot, string groupId)
    {
        var grp = snapshot.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
        if (grp is null || grp.Type != ProxyGroupType.Relay || grp.MemberIds.Count < 2)
            return null;

        var nodeById = ToSafeDict(snapshot.Nodes, n => n.Id);
        var hops = grp.MemberIds
            .Select(id => nodeById.TryGetValue(id, out var n) ? n : null)
            .Where(n => n is not null)
            .Cast<ProxyNode>()
            .ToList();
        if (hops.Count < 2)
            return null;

        for (int i = 1; i < hops.Count; i++)
        {
            var prev = hops[i - 1];
            var cur = hops[i];
            bool isReality = cur.RawConfig.ContainsKey("reality-opts");
            var sni = cur.RawConfig.GetValueOrDefault("servername")?.ToString()?.Trim()
                ?? cur.RawConfig.GetValueOrDefault("sni")?.ToString()?.Trim()
                ?? string.Empty;

            if (isReality ||
                (!string.IsNullOrWhiteSpace(sni) &&
                 !string.Equals(sni, cur.Server?.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return new RelaySniHijackRisk(
                    grp.Id,
                    grp.Name,
                    prev.Name,
                    cur.Name,
                    $"{cur.Server}:{cur.Port}",
                    string.IsNullOrWhiteSpace(sni) ? "(REALITY SNI)" : sni,
                    isReality);
            }
        }

        return null;
    }

    public static RelaySniHijackRisk? MatchRelayHopTimeoutInLog(WorkspaceSnapshot snapshot, string? logLine)
    {
        if (string.IsNullOrWhiteSpace(logLine))
            return null;

        foreach (var grp in snapshot.Groups.Where(g => g.Type == ProxyGroupType.Relay && g.MemberIds.Count >= 2))
        {
            var risk = InspectRelaySniHijackRisk(snapshot, grp.Id);
            if (risk is not null &&
                !string.IsNullOrWhiteSpace(risk.Hop2Endpoint) &&
                logLine.Contains(risk.Hop2Endpoint, StringComparison.OrdinalIgnoreCase))
            {
                return risk;
            }
        }
        return null;
    }

    /// <summary>
    /// Serializes a single proxy node into clean Mihomo YAML snippet for clipboard export.
    /// </summary>
    public static string SerializeNodeYaml(ProxyNode node)
    {
        var dict = BuildProxyDictionary(node, node.Name, dialerProxy: null);
        return YamlSerializer.Serialize(new[] { dict }).TrimEnd();
    }

    private static CompiledMihomoOutput WithCopiedMetadata(this CompiledMihomoOutput target, CompiledMihomoOutput source)
    {
        target.Diagnostics.AddRange(source.Diagnostics);
        foreach (var kv in source.EntityIdToMihomoName) target.EntityIdToMihomoName[kv.Key] = kv.Value;
        foreach (var kv in source.RelayChainProxyNamesByGroupId) target.RelayChainProxyNamesByGroupId[kv.Key] = kv.Value;
        return target;
    }
}
