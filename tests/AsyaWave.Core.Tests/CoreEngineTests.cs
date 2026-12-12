using System.Diagnostics;
using System.Text;
using AsyaWave.Core.Compiler;
using AsyaWave.Core.Mihomo;
using AsyaWave.Core.Models;
using AsyaWave.Core.Parsers;
using AsyaWave.Core.Storage;
using AsyaWave.Core.Utils;
using AsyaWave.Desktop.Controls;
using AsyaWave.Desktop.ViewModels;
using Xunit;

namespace AsyaWave.Core.Tests;

public class CoreEngineTests
{
    [Fact]
    public void ParseText_MultiProtocolDump_ParsesAllProtocolsAndFingerprints()
    {
        var vmessJson = """{"v":"2","ps":"US-SanJose","add":"us.example.com","port":"443","id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","aid":"0","net":"ws","type":"none","host":"cdn.example.com","path":"/ws","tls":"tls"}""";
        var vmessB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(vmessJson));
        var ssUser = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:secret-pass"));

        var input = $"""
            vless://11111111-2222-3333-4444-555555555555@hk.example.com:443?security=reality&sni=www.microsoft.com&pbk=PUBKEY123&sid=abcd&flow=xtls-rprx-vision#HK-Reality
            vmess://{vmessB64}
            hy2://hy2pass@jp.example.com:8443?sni=jp.example.com&obfs=salamander&obfs-password=obfspw#Tokyo-HY2
            trojan://trpass@sg.example.com:443?sni=sg.example.com#SG-Trojan
            ss://{ssUser}@tw.example.com:8388#TW-SS
            tuic://99999999-8888-7777-6666-555555555555:tuicpass@de.example.com:443?sni=de.example.com&congestion_control=bbr#DE-TUIC
            https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/meta/geo/geosite/openai.mrs
            https://airport.example.com/api/v1/client/subscribe?token=abc
            """;

        var parsed = UniversalImportParser.ParseText(input);

        Assert.Equal(6, parsed.Nodes.Count);
        Assert.Single(parsed.DetectedRuleSetUrls);
        Assert.Single(parsed.DetectedSubscriptionUrls);
        Assert.Contains(parsed.Nodes, n => n.Protocol == ProxyProtocol.Vless && n.RegionCode == "HK");
        Assert.Contains(parsed.Nodes, n => n.Protocol == ProxyProtocol.Vmess && n.RegionCode == "US");
        Assert.Contains(parsed.Nodes, n => n.Protocol == ProxyProtocol.Hysteria2 && n.RegionCode == "JP");
        Assert.Contains(parsed.Nodes, n => n.Protocol == ProxyProtocol.Trojan && n.RegionCode == "SG");
        Assert.Contains(parsed.Nodes, n => n.Protocol == ProxyProtocol.Shadowsocks && n.RegionCode == "TW");
        Assert.Contains(parsed.Nodes, n => n.Protocol == ProxyProtocol.Tuic && n.RegionCode == "DE");
        Assert.All(parsed.Nodes, n => Assert.False(string.IsNullOrWhiteSpace(n.Fingerprint)));
    }

    [Fact]
    public void ParseText_ClashYaml_PreservesNumericStringCredentials()
    {
        const string yaml = """
            proxies:
              - name: Numeric-Pass-Node
                type: trojan
                server: is-aurora.example.net
                port: 443
                password: "00123456"
                sni: is-aurora.example.net
            """;

        var parsed = UniversalImportParser.ParseText(yaml);
        var node = Assert.Single(parsed.Nodes);
        Assert.Equal("IS", node.RegionCode);
        Assert.IsType<string>(node.RawConfig["password"]);
        Assert.Equal("00123456", node.RawConfig["password"]);
        Assert.Equal(443, node.Port);
    }

    [Fact]
    public void Compile_RelayStrategyGroup_ExpandsToDialerProxyChainWithoutMutatingStandaloneNodes()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        var compiled = MihomoConfigCompiler.Compile(snapshot);

        Assert.False(compiled.HasErrors);
        Assert.True(compiled.RelayChainProxyNamesByGroupId.TryGetValue("g-relay", out var chainNames));
        Assert.Equal(3, chainNames.Count);

        Assert.DoesNotContain("type: relay", compiled.Yaml);
        Assert.Contains($"dialer-proxy: {chainNames[0]}", compiled.Yaml);
        Assert.Contains($"dialer-proxy: {chainNames[1]}", compiled.Yaml);
        Assert.Contains("name: 香港 · 维多利亚港", compiled.Yaml);
        Assert.Contains("name: 东京 · 涉谷夜色", compiled.Yaml);
        Assert.Contains(chainNames[2], compiled.Yaml);
    }

    [Fact]
    public void Compile_FourZoneRuleOrdering_AlwaysKeepsMatchLast()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        var matchRule = snapshot.Rules.First(r => r.Kind == RuleKind.Match);
        matchRule.Priority = 0;

        var compiled = MihomoConfigCompiler.Compile(snapshot);
        var lines = compiled.Yaml.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ruleLines = lines.SkipWhile(l => l != "rules:").Skip(1).ToList();

        Assert.NotEmpty(ruleLines);
        Assert.StartsWith("- MATCH,", ruleLines[^1]);
        int localIdx = ruleLines.FindIndex(l => l.Contains("DOMAIN-SUFFIX,openai.com"));
        int onlineIdx = ruleLines.FindIndex(l => l.Contains("RULE-SET,"));
        int geoIdx = ruleLines.FindIndex(l => l.Contains("GEOIP,cn"));
        Assert.True(localIdx >= 0 && onlineIdx > localIdx && geoIdx > onlineIdx);
    }

    [Fact]
    public void DragDropRules_EnforcesDuplicateRelayTypeCycleAndZoneConstraints()
    {
        var ws = WorkspaceRepository.CreateStarterWorkspace();

        // 1. Duplicate node in standard group -> Reject
        var dupDefault = DragDropRules.EvaluateMemberDropOnGroup(ws, "n-hk", null, false, false, "g-default");
        Assert.Equal(DropVerdict.Reject, dupDefault.Verdict);
        Assert.Contains("已有", dupDefault.Message);

        // 2. Non-duplicate node into standard group -> Accept
        var validDefault = DragDropRules.EvaluateMemberDropOnGroup(ws, "n-sg", null, false, false, "g-default");
        Assert.Equal(DropVerdict.Accept, validDefault.Verdict);

        // 3. Duplicate node in Relay group -> Reject
        var dupRelay = DragDropRules.EvaluateMemberDropOnGroup(ws, "n-jp", null, false, false, "g-relay");
        Assert.Equal(DropVerdict.Reject, dupRelay.Verdict);

        // 4. Non-node (nested group or DIRECT) into Relay group -> Reject
        var groupIntoRelay = DragDropRules.EvaluateMemberDropOnGroup(ws, "g-auto", "g-default", true, false, "g-relay");
        Assert.Equal(DropVerdict.Reject, groupIntoRelay.Verdict);
        Assert.Contains("仅支持代理节点", groupIntoRelay.Message);

        var directIntoRelay = DragDropRules.EvaluateMemberDropOnGroup(ws, "DIRECT", "g-default", false, true, "g-relay");
        Assert.Equal(DropVerdict.Reject, directIntoRelay.Verdict);

        // 5. Nested group into URL-TEST -> Reject
        var groupIntoUrlTest = DragDropRules.EvaluateMemberDropOnGroup(ws, "g-relay", "g-default", true, false, "g-auto");
        Assert.Equal(DropVerdict.Reject, groupIntoUrlTest.Verdict);
        Assert.Contains("SELECT", groupIntoUrlTest.Message);

        // 6. Drag back to own source group -> Neutral (harmless cancel)
        var selfDrop = DragDropRules.EvaluateMemberDropOnGroup(ws, "n-hk", "g-default", false, false, "g-default");
        Assert.Equal(DropVerdict.Neutral, selfDrop.Verdict);

        // 7. Drag member chip back to Node Pool -> Accept (remove from group)
        var toPool = DragDropRules.EvaluateMemberDropOnNodePool(ws, "g-default");
        Assert.Equal(DropVerdict.Accept, toPool.Verdict);

        // 8. Rule drop validation: own current target is Neutral (no warning/shake!), ALL rejected, different target accepted
        Assert.Equal(DropVerdict.Neutral, DragDropRules.EvaluateRuleDropOnTarget(ws, "r-local-ai", "g-relay").Verdict);
        Assert.Equal(DropVerdict.Reject, DragDropRules.EvaluateRuleDropOnTarget(ws, "r-local-ai", "ALL").Verdict);
        Assert.Equal(DropVerdict.Accept, DragDropRules.EvaluateRuleDropOnTarget(ws, "r-local-ai", "DIRECT").Verdict);

        // 9. Rule reorder: same zone accepted, cross-zone & MATCH rejected
        Assert.Equal(DropVerdict.Accept, DragDropRules.EvaluateRuleReorder(ws, "r-local-ai", "r-local-lan").Verdict);
        Assert.Equal(DropVerdict.Reject, DragDropRules.EvaluateRuleReorder(ws, "r-local-ai", "r-rs-ai").Verdict);
        Assert.Equal(DropVerdict.Reject, DragDropRules.EvaluateRuleReorder(ws, "r-local-ai", "r-match").Verdict);
    }

    [Fact]
    public void WouldCreateGroupCycle_BlocksDirectAndTransitiveCycles()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        Assert.True(MihomoConfigCompiler.WouldCreateGroupCycle(snapshot, "g-auto", "g-default"));
        Assert.True(MihomoConfigCompiler.WouldCreateGroupCycle(snapshot, "g-default", "g-default"));
        Assert.False(MihomoConfigCompiler.WouldCreateGroupCycle(snapshot, "g-default", "n-sg"));
    }

    [Fact]
    public void TraceRoute_And_ResolveActiveGlobeRoute_FollowsAllRelayHops()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();

        var trace = MihomoConfigCompiler.TraceRoute(snapshot, "https://api.openai.com/v1/chat");
        Assert.Equal(3, trace.ResolvedNodes.Count);
        Assert.Equal("n-hk", trace.ResolvedNodes[0].Id);
        Assert.Equal("n-jp", trace.ResolvedNodes[1].Id);
        Assert.Equal("n-us", trace.ResolvedNodes[2].Id);

        var info = MihomoConfigCompiler.ResolveActiveRouteInfo(snapshot);
        Assert.True(info.IsRelayRoute);
        Assert.Equal(3, info.Hops.Count);
        Assert.Contains("3 HOPS", info.ChainBadge ?? "");
    }

    [Fact]
    public void ArcticGlobe_MouseDragRotation_FollowsMouseDirectionOnBothAxes()
    {
        float rotLon = 0f;
        float rotLat = 0f;
        var before = ArcticGlobeControl.ProjectPointForTest(0, 0, rotLon, rotLat);
        Assert.True(before.Z > 0.9f);

        var (dLon, dLat) = ArcticGlobeControl.ComputeMouseDragRotationDelta(dx: +40, dy: +30);
        var afterRight = ArcticGlobeControl.ProjectPointForTest(0, 0, rotLon + dLon, rotLat);
        var afterDown = ArcticGlobeControl.ProjectPointForTest(0, 0, rotLon, rotLat + dLat);

        Assert.True(afterRight.X > before.X);
        Assert.True(afterDown.Y > before.Y);
        Assert.InRange(ArcticGlobeControl.NormalizeAngleDelta(MathF.PI * 3.5f), -MathF.PI, MathF.PI);
    }

    [Fact]
    public void ArcticGlobe_EastAsiaRelativePositions_TokyoIsTopRightOfHongKongAndSingaporeIsBottomLeft()
    {
        float rotLon = -(float)(126.9 * Math.PI / 180.0);
        float rotLat = 0.40f;

        var hk = ArcticGlobeControl.ProjectPointForTest(22.31, 114.17, rotLon, rotLat);
        var tokyo = ArcticGlobeControl.ProjectPointForTest(35.68, 139.65, rotLon, rotLat);
        var sg = ArcticGlobeControl.ProjectPointForTest(1.35, 103.82, rotLon, rotLat);

        Assert.True(hk.Z > 0f && tokyo.Z > 0f && sg.Z > 0f);
        Assert.True(tokyo.X > hk.X, $"Expected Tokyo East/Right of HK: tokyo.X={tokyo.X}, hk.X={hk.X}");
        Assert.True(tokyo.Y < hk.Y, $"Expected Tokyo North/Up of HK: tokyo.Y={tokyo.Y}, hk.Y={hk.Y}");
        Assert.True(sg.X < hk.X, $"Expected Singapore West/Left of HK: sg.X={sg.X}, hk.X={hk.X}");
        Assert.True(sg.Y > hk.Y, $"Expected Singapore South/Down of HK: sg.Y={sg.Y}, hk.Y={hk.Y}");
    }

    [Fact]
    public void BundledMihomoBinary_ValidatesCompiledRuntimeYamlSchema()
    {
        var mihomoExe = Path.Combine(AppContext.BaseDirectory, "core", "mihomo.exe");
        Assert.True(File.Exists(mihomoExe), $"Bundled mihomo.exe missing at {mihomoExe}");

        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        snapshot.RuleSets.Clear();
        snapshot.Rules.RemoveAll(r => r.Kind is RuleKind.RuleSet or RuleKind.GeoIp or RuleKind.GeoSite);
        var compiled = MihomoConfigCompiler.Compile(snapshot);
        Assert.False(compiled.HasErrors);

        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_mihomo_t_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "runtime.yaml");
            File.WriteAllText(cfgPath, compiled.Yaml, new UTF8Encoding(false));

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = mihomoExe,
                Arguments = $"-t -d \"{tempDir}\" -f \"{cfgPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            Assert.NotNull(proc);
            string stdout = proc!.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(15000), "mihomo -t timed out");
            Assert.True(proc.ExitCode == 0, $"mihomo -t failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task MainViewModel_GroupSelection_RelayReorder_UndoRedo_And_RuleSetCleanup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_vm_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);

            // 1. In RULE mode, Home shows rule-based routing summary (NOT V2Ray single node!)
            Assert.Equal("规则分流", vm.HomeRouteTitle);
            Assert.Contains("链式代理", vm.HomeChainBadge);

            // 2. Strategy group member selection highlights ONLY inside that SELECT strategy group!
            var defaultGrp = vm.Groups.First(g => g.Id == "g-default");
            var jpChip = defaultGrp.Members.First(m => m.MemberId == "n-jp");
            Assert.False(jpChip.IsSelected);
            await vm.SelectGroupMemberAsync(jpChip);

            var updatedDefault = vm.Groups.First(g => g.Id == "g-default");
            Assert.True(updatedDefault.Members.First(m => m.MemberId == "n-jp").IsSelected);
            Assert.False(updatedDefault.Members.First(m => m.MemberId == "g-relay").IsSelected);
            Assert.Contains("东京 · 涉谷夜色", vm.HomeChainBadge);

            // URL-TEST group marks auto-winning member cleanly
            var autoGrp = vm.Groups.First(g => g.Id == "g-auto");
            Assert.Contains(autoGrp.Members, m => m.MemberId == "n-hk" && m.IsAutoSelected);

            // 3. Reorder Relay hops + Undo / Redo
            vm.ReorderRelayHop("g-relay", 0, 2);
            Assert.Equal("n-hk", vm.Groups.First(g => g.Id == "g-relay").RelayHops[2].NodeId);
            Assert.True(vm.CanUndo);
            vm.Undo();
            Assert.Equal("n-hk", vm.Groups.First(g => g.Id == "g-relay").RelayHops[0].NodeId);
            Assert.True(vm.CanRedo);
            vm.Redo();
            Assert.Equal("n-hk", vm.Groups.First(g => g.Id == "g-relay").RelayHops[2].NodeId);

            // 4. Editing MATCH rule hides editable matcher fields
            vm.OpenEditRuleModal("r-match");
            Assert.False(vm.CanEditRuleMatcher);
            vm.CloseAllModals();

            // 5. Deleting an online RuleSet rule cleans up orphaned RuleSetSource
            Assert.Contains(vm.CurrentSnapshotForTest.RuleSets, rs => rs.Id == "rs-meta-ads");
            vm.DeleteRule("r-rs-ads");
            Assert.DoesNotContain(vm.CurrentSnapshotForTest.RuleSets, rs => rs.Id == "rs-meta-ads");
            vm.OpenOnlinePresetModal();
            Assert.Contains(vm.OnlinePresetItems, p => p.Id == "rs-meta-ads" && !p.AlreadyAdded);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void SqliteRepository_PersistsAndRestoresRelayWorkspace()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asyawave_test_{Guid.NewGuid():N}.db");
        try
        {
            var repo = new WorkspaceRepository(dbPath);
            var ws = repo.LoadOrCreateDefault();
            Assert.Equal(5, ws.Nodes.Count);
            Assert.Contains(ws.Groups, g => g.Type == ProxyGroupType.Relay && g.MemberIds.Count == 3);

            var relay = ws.Groups.First(g => g.Type == ProxyGroupType.Relay);
            (relay.MemberIds[0], relay.MemberIds[1]) = (relay.MemberIds[1], relay.MemberIds[0]);
            repo.Save(ws);

            var reloaded = repo.LoadOrCreateDefault();
            var reloadedRelay = reloaded.Groups.First(g => g.Type == ProxyGroupType.Relay);
            Assert.Equal("n-jp", reloadedRelay.MemberIds[0]);
            Assert.Equal("n-hk", reloadedRelay.MemberIds[1]);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void Compile_TunAndSnifferAndDns_EmitsStrictRouteSnifferAndSafeFakeIpFilters()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        snapshot.Settings.TunStack = "mixed";
        snapshot.Settings.TunStrictRoute = true;
        snapshot.Settings.Ipv6 = true;

        var compiled = MihomoConfigCompiler.Compile(snapshot);

        Assert.False(compiled.HasErrors);
        Assert.Contains("strict-route: true", compiled.Yaml);
        Assert.Contains("mtu: 1500", compiled.Yaml);
        Assert.Contains("endpoint-independent-nat: true", compiled.Yaml);
        Assert.DoesNotContain("route-exclude-address:", compiled.Yaml);
        Assert.DoesNotContain("fc00::/7", compiled.Yaml);
        Assert.Contains("fake-ip-range6: fc00::/18", compiled.Yaml);
        Assert.Contains("IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", compiled.Yaml);
        Assert.Contains("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve", compiled.Yaml);
        Assert.Contains("IP-CIDR,172.16.0.0/12,DIRECT,no-resolve", compiled.Yaml);
        Assert.Contains("IP-CIDR,169.254.0.0/16,DIRECT,no-resolve", compiled.Yaml);
        Assert.Contains("IP-CIDR,192.168.0.0/16,DIRECT,no-resolve", compiled.Yaml);
        Assert.Contains("IP-CIDR6,fe80::/10,DIRECT,no-resolve", compiled.Yaml);

        var lines = compiled.Yaml.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int privateCidrCount = lines.Count(l => l.Contains("IP-CIDR,192.168.0.0/16,", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, privateCidrCount);
        int guardIdx = Array.FindIndex(lines, l => l.Contains("IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", StringComparison.OrdinalIgnoreCase));
        int matchIdx = Array.FindIndex(lines, l => l.StartsWith("- MATCH,", StringComparison.OrdinalIgnoreCase));
        Assert.True(guardIdx >= 0 && matchIdx > guardIdx);

        Assert.Contains("sniffer:", compiled.Yaml);
        Assert.Contains("force-dns-mapping: true", compiled.Yaml);
        Assert.Contains("parse-pure-ip: true", compiled.Yaml);
        Assert.Contains("override-destination: true", compiled.Yaml);
        Assert.Contains("QUIC:", compiled.Yaml);
        Assert.DoesNotContain("respect-rules: true", compiled.Yaml);
        Assert.Contains("proxy-server-nameserver:", compiled.Yaml);
        Assert.Contains("direct-nameserver:", compiled.Yaml);
        Assert.Contains("- 223.5.5.5", compiled.Yaml);
        Assert.Contains("- 119.29.29.29", compiled.Yaml);
        Assert.Contains("fake-ip-filter:", compiled.Yaml);
        Assert.Contains("- localhost", compiled.Yaml);
        Assert.Contains("+.msftncsi.com", compiled.Yaml);
        Assert.Contains("+.cn", compiled.Yaml);
        Assert.Contains("+.bilivideo.com", compiled.Yaml);
        Assert.Contains("+.bilivideo.cn", compiled.Yaml);
        Assert.Contains("+.mcdn.bilivideo.cn", compiled.Yaml);
        Assert.Contains("+.qq.com", compiled.Yaml);
        Assert.Contains("+.tencent.com", compiled.Yaml);
        Assert.Contains("+.riotgames.com", compiled.Yaml);
        Assert.Contains("+.anticheatexpert.com", compiled.Yaml);
        Assert.Contains("- GEOIP,cn,DIRECT", compiled.Yaml);
        Assert.DoesNotContain("- GEOIP,cn,DIRECT,no-resolve", compiled.Yaml);
        Assert.Contains("hk-edge.example.net", compiled.Yaml);
    }

    [Theory]
    [InlineData("mixed", false, false)]
    [InlineData("gvisor", false, false)]
    [InlineData("system", false, false)]
    [InlineData("mixed", true, true)]
    [InlineData("system", true, true)]
    [InlineData("gvisor", true, true)]
    public void BundledMihomoBinary_ValidatesCompiledTunAndSnifferYamlSchema(string stack, bool ipv6, bool strictRoute)
    {
        var mihomoExe = Path.Combine(AppContext.BaseDirectory, "core", "mihomo.exe");
        Assert.True(File.Exists(mihomoExe), $"Bundled mihomo.exe missing at {mihomoExe}");

        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        snapshot.RuleSets.Clear();
        snapshot.Rules.RemoveAll(r => r.Kind is RuleKind.RuleSet or RuleKind.GeoIp or RuleKind.GeoSite);
        snapshot.Settings.TunStack = stack;
        snapshot.Settings.TunStrictRoute = strictRoute;
        snapshot.Settings.Ipv6 = ipv6;

        var compiled = MihomoConfigCompiler.Compile(snapshot);
        Assert.False(compiled.HasErrors);

        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_mihomo_tun_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "runtime.yaml");
            File.WriteAllText(cfgPath, compiled.Yaml, new UTF8Encoding(false));

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = mihomoExe,
                Arguments = $"-t -d \"{tempDir}\" -f \"{cfgPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            Assert.NotNull(proc);
            string stdout = proc!.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(15000), "mihomo -t timed out");
            Assert.True(proc.ExitCode == 0, $"mihomo -t failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void MainViewModel_CloseToTrayAndTunStrictRouteDefaults_And_IdempotentDispose()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_tray_{Guid.NewGuid():N}");
        try
        {
            using (var vm = new MainViewModel(tempDir))
            {
                Assert.True(vm.CloseToTray);
                Assert.False(vm.TunStrictRoute);
                Assert.False(vm.Ipv6Enabled);

                vm.CloseToTray = false;
                vm.Dispose();
                vm.Dispose(); // Must be idempotent
            }

            using var vmReloaded = new MainViewModel(tempDir);
            Assert.False(vmReloaded.CloseToTray);
            Assert.False(vmReloaded.TunStrictRoute);
            Assert.False(vmReloaded.Ipv6Enabled);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ConnectionFilterEngine_ParsesMihomoSnapshotAndFiltersByProcessRuleHostIpAndModes()
    {
        const string json = """
            {
              "downloadTotal": 1048576,
              "uploadTotal": 2048,
              "connections": [
                {
                  "id": "c1",
                  "metadata": {
                    "network": "tcp",
                    "type": "TUN",
                    "sourceIP": "198.18.0.1",
                    "destinationIP": "142.250.190.46",
                    "sourcePort": "51234",
                    "destinationPort": "443",
                    "host": "generativelanguage.googleapis.com",
                    "sniffHost": "generativelanguage.googleapis.com",
                    "dnsMode": "fake-ip",
                    "process": "",
                    "processPath": "C:\\Program Files\\Antigravity\\Antigravity.exe"
                  },
                  "upload": 1500,
                  "download": 524288,
                  "start": "2026-12-01T10:00:00Z",
                  "chains": ["VLESS-HK", "DEFAULT"],
                  "rule": "RuleSet",
                  "rulePayload": "meta-ai"
                },
                {
                  "id": "c2",
                  "metadata": {
                    "network": "udp",
                    "type": "TUN",
                    "sourceIP": "198.18.0.1",
                    "destinationIP": "114.114.114.114",
                    "sourcePort": "53001",
                    "destinationPort": "53",
                    "host": "",
                    "sniffHost": "baidu.com",
                    "dnsMode": "normal",
                    "process": "chrome.exe",
                    "processPath": "C:\\Program Files\\Google\\Chrome\\chrome.exe"
                  },
                  "upload": 548,
                  "download": 1024,
                  "start": "2026-12-01T10:01:00Z",
                  "chains": ["DIRECT"],
                  "rule": "GeoIP",
                  "rulePayload": "cn"
                }
              ]
            }
            """;

        var snap = ConnectionFilterEngine.ParseSnapshotJson(json);
        Assert.Equal(1048576, snap.DownloadTotal);
        Assert.Equal(2048, snap.UploadTotal);
        Assert.Equal(2, snap.Connections.Count);
        Assert.Equal("Antigravity.exe", snap.Connections[0].DisplayProcess);
        Assert.Equal("DEFAULT → VLESS-HK", snap.Connections[0].ChainDisplay);
        Assert.Equal("baidu.com:53", snap.Connections[1].TargetEndpoint);

        // Process filter
        var byProc = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("", ProcessFilter: "Antigravity.exe"),
            ConnectionSortMode.Newest,
            out var err1);
        Assert.Null(err1);
        Assert.Single(byProc);
        Assert.Equal("c1", byProc[0].Id);

        // Rule filter
        var byRule = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("", RuleFilter: "GeoIP · cn"),
            ConnectionSortMode.Newest,
            out _);
        Assert.Single(byRule);
        Assert.Equal("c2", byRule[0].Id);

        // Host / IP scope
        var byIp = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("142.250.", Scope: ConnectionFilterScope.HostIp),
            ConnectionSortMode.Newest,
            out _);
        Assert.Single(byIp);
        Assert.Equal("c1", byIp[0].Id);

        // Case-sensitive (Aa)
        var caseFail = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("antigravity", Scope: ConnectionFilterScope.Process, CaseSensitive: true),
            ConnectionSortMode.Newest,
            out _);
        Assert.Empty(caseFail);

        // Exact match (ab)
        var exactHit = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("chrome.exe", Scope: ConnectionFilterScope.Process, ExactMatch: true),
            ConnectionSortMode.Newest,
            out _);
        Assert.Single(exactHit);
        var exactMiss = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("chrome", Scope: ConnectionFilterScope.Process, ExactMatch: true),
            ConnectionSortMode.Newest,
            out _);
        Assert.Empty(exactMiss);

        // Regex (.*) and invalid regex safety
        var regexHit = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria(@"^142\.250\.\d+\.\d+$", Scope: ConnectionFilterScope.HostIp, UseRegex: true),
            ConnectionSortMode.Newest,
            out var err2);
        Assert.Null(err2);
        Assert.Single(regexHit);

        var regexBad = ConnectionFilterEngine.Apply(
            snap.Connections,
            new ConnectionFilterCriteria("[unclosed", UseRegex: true),
            ConnectionSortMode.Newest,
            out var err3);
        Assert.NotNull(err3);
        Assert.Empty(regexBad);

        // Null connections handling & FormatBytes
        var nullSnap = ConnectionFilterEngine.ParseSnapshotJson("""{"downloadTotal":0,"uploadTotal":0,"connections":null}""");
        Assert.Empty(nullSnap.Connections);
        Assert.Equal("1.00 MB", ConnectionFilterEngine.FormatBytes(1048576));
    }

    [Fact]
    public void CoreServiceValidator_RejectsTraversalAndNonRuntimeConfig_AcceptsValidRuntimeDir()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_svc_val_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var runtimeYaml = Path.Combine(tempDir, "runtime.yaml");
            File.WriteAllText(runtimeYaml, "mixed-port: 7890\n");

            Assert.False(CoreServiceValidator.TryValidateStartRequest(tempDir, "../evil.yaml", out _, out _, out _));
            Assert.False(CoreServiceValidator.TryValidateStartRequest(tempDir, "other.yaml", out _, out _, out _));
            Assert.False(CoreServiceValidator.TryValidateStartRequest(Path.Combine(tempDir, "missing"), "runtime.yaml", out _, out _, out _));
            Assert.True(CoreServiceValidator.TryValidateStartRequest(tempDir, "runtime.yaml", out var fullDir, out var fullCfg, out var err));
            Assert.Equal(string.Empty, err);
            Assert.Equal(Path.GetFullPath(tempDir), fullDir);
            Assert.Equal(Path.GetFullPath(runtimeYaml), fullCfg);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task CoreServiceClient_RoundTripPingAndStartValidationOverNamedPipe()
    {
        var pipeName = $"AsyaWave.TestPipe.{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using var server = new System.IO.Pipes.NamedPipeServerStream(
                    pipeName,
                    System.IO.Pipes.PipeDirection.InOut,
                    1,
                    System.IO.Pipes.PipeTransmissionMode.Byte,
                    System.IO.Pipes.PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(cts.Token);
                using var reader = new StreamReader(server, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

                var reqJson = await reader.ReadLineAsync(cts.Token);
                Assert.False(string.IsNullOrWhiteSpace(reqJson));
                var req = System.Text.Json.JsonSerializer.Deserialize<CoreServiceRequest>(reqJson!,
                    new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });

                CoreServiceResponse resp;
                if (req?.Action == "ping")
                {
                    resp = new CoreServiceResponse { Ok = true, Message = "PONG", Version = CoreServiceProtocol.ProtocolVersion };
                }
                else
                {
                    bool valid = CoreServiceValidator.TryValidateStartRequest(req?.RuntimeDir, req?.ConfigFile, out _, out _, out var err);
                    resp = new CoreServiceResponse { Ok = valid, Message = err };
                }

                var respJson = System.Text.Json.JsonSerializer.Serialize(resp,
                    new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
                await writer.WriteLineAsync(respJson);
            }
        }, cts.Token);

        var client = new CoreServiceClient(pipeName);
        var ping = await client.PingAsync(cts.Token);
        Assert.NotNull(ping);
        Assert.True(ping!.Ok);
        Assert.Equal(CoreServiceProtocol.ProtocolVersion, ping.Version);

        var badStart = await client.StartCoreAsync(Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}"), 1234, cts.Token);
        Assert.NotNull(badStart);
        Assert.False(badStart!.Ok);

        await serverTask;
    }

    [Fact]
    public void MihomoService_FindAvailablePort_AutomaticallySkipsOccupiedAndExcludedPorts()
    {
        using var occupied = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        occupied.Start();
        int busyPort = ((System.Net.IPEndPoint)occupied.LocalEndpoint).Port;
        int excludedPort = busyPort < 65535 ? busyPort + 1 : busyPort - 1;

        int chosen = MihomoService.FindAvailablePort(busyPort, checkAnyAddress: false, excludePort: excludedPort);

        Assert.InRange(chosen, 1024, 65535);
        Assert.NotEqual(busyPort, chosen);
        Assert.NotEqual(excludedPort, chosen);
        Assert.True(MihomoService.IsPortAvailable(chosen));
    }

    [Fact]
    public void PowerShellProxyCommand_And_AutoStartProxyPersistence_WorkAsExpected()
    {
        var cmd = AsyaWave.Desktop.Services.WindowsSystemProxy.BuildPowerShellProxyCommand(7899);
        Assert.Contains("$env:HTTP_PROXY=\"http://127.0.0.1:7899\"", cmd);
        Assert.Contains("$env:HTTPS_PROXY=\"http://127.0.0.1:7899\"", cmd);
        Assert.Contains("$env:ALL_PROXY=\"socks5://127.0.0.1:7899\"", cmd);

        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_polish_{Guid.NewGuid():N}");
        try
        {
            using (var vm = new MainViewModel(tempDir))
            {
                Assert.False(vm.AutoStartProxy);
                vm.AutoStartProxy = true;
                vm.ClearCoreLogs();
                Assert.Equal("日志已清空", vm.CoreLogsText);
            }

            using var reloaded = new MainViewModel(tempDir);
            Assert.True(reloaded.AutoStartProxy);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task AutoSelectGroup_AutomaticallyIncludesNewlyAddedAndImportedNodes_AndRespectsOptOut()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_autoinclude_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);

            // Legacy null compatibility: UrlTest defaults EffectiveAutoIncludeNewNodes to true
            var autoGroup = vm.CurrentSnapshotForTest.Groups.First(g => g.Id == "g-auto");
            autoGroup.AutoIncludeNewNodes = null;
            Assert.True(autoGroup.EffectiveAutoIncludeNewNodes);

            // 1. Manual node add via SaveNodeForm -> auto-added to g-auto
            vm.OpenNewNodeModal();
            vm.NodeFormName = "Manual-TW";
            vm.NodeFormProtocol = ProxyProtocol.Vless;
            vm.NodeFormServer = "tw.example.com";
            vm.NodeFormPort = "443";
            vm.NodeFormCredential = "11111111-2222-3333-4444-555555555555";
            vm.SaveNodeForm();

            var manualNode = vm.CurrentSnapshotForTest.Nodes.First(n => n.Name == "Manual-TW");
            Assert.Contains(manualNode.Id, autoGroup.MemberIds);

            // 2. Import new node via ExecuteImportAsync (with ImportTargetGroupId empty) -> auto-added to g-auto
            vm.OpenImportModal();
            vm.ImportText = "trojan://pass123@de.example.com:443?sni=de.example.com#Imported-DE";
            await vm.ExecuteImportAsync();

            var importedNode = vm.CurrentSnapshotForTest.Nodes.First(n => n.Name == "Imported-DE");
            Assert.Contains(importedNode.Id, autoGroup.MemberIds);
            Assert.Equal(1, autoGroup.MemberIds.Count(id => id == importedNode.Id));

            // 3. Opt-out via group modal stops subsequent auto-inclusion
            vm.OpenEditGroupModal("g-auto");
            Assert.True(vm.GroupFormAutoIncludeNewNodes);
            vm.GroupFormAutoIncludeNewNodes = false;
            vm.SaveGroupForm();
            Assert.False(autoGroup.EffectiveAutoIncludeNewNodes);

            vm.OpenNewNodeModal();
            vm.NodeFormName = "After-OptOut";
            vm.NodeFormServer = "fr.example.com";
            vm.SaveNodeForm();
            var optOutNode = vm.CurrentSnapshotForTest.Nodes.First(n => n.Name == "After-OptOut");
            Assert.DoesNotContain(optOutNode.Id, autoGroup.MemberIds);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void DragScrollHelper_WheelAndEdgeAutoScroll_ComputeAndClampAccurately()
    {
        Assert.Equal(0.0, DragScrollHelper.ComputeWheelScrollOffset(50, 0, -1));
        Assert.Equal(84.0, DragScrollHelper.ComputeWheelScrollOffset(0, 500, -1, 84));
        Assert.Equal(500.0, DragScrollHelper.ComputeWheelScrollOffset(470, 500, -1, 84));
        Assert.Equal(0.0, DragScrollHelper.ComputeWheelScrollOffset(30, 500, 1, 84));

        // Middle of viewport -> no edge auto-scroll
        Assert.Equal(0.0, DragScrollHelper.ComputeEdgeAutoScrollDelta(300, 600));

        // Top edge -> negative delta, faster closer to 0
        double topGentle = DragScrollHelper.ComputeEdgeAutoScrollDelta(45, 600, edgeZonePx: 64, minSpeedPx: 3, maxSpeedPx: 18);
        double topStrong = DragScrollHelper.ComputeEdgeAutoScrollDelta(5, 600, edgeZonePx: 64, minSpeedPx: 3, maxSpeedPx: 18);
        Assert.True(topGentle < 0);
        Assert.True(topStrong < topGentle);

        // Bottom edge -> positive delta, faster closer to bottom
        double botGentle = DragScrollHelper.ComputeEdgeAutoScrollDelta(555, 600, edgeZonePx: 64, minSpeedPx: 3, maxSpeedPx: 18);
        double botStrong = DragScrollHelper.ComputeEdgeAutoScrollDelta(595, 600, edgeZonePx: 64, minSpeedPx: 3, maxSpeedPx: 18);
        Assert.True(botGentle > 0);
        Assert.True(botStrong > botGentle);
    }

    [Fact]
    public void SerializeNodeYaml_OutputsSingleNodeSnippetWithoutDialerProxy()
    {
        var node = UniversalImportParser.CreateManualNode(
            "JP-Edge",
            ProxyProtocol.Vless,
            "jp.example.com",
            8443,
            "11111111-2222-3333-4444-555555555555",
            "jp.example.com",
            "auto",
            "ws",
            "/ws",
            tls: true,
            skipCertVerify: false);

        var yaml = MihomoConfigCompiler.SerializeNodeYaml(node);
        Assert.Contains("name: JP-Edge", yaml);
        Assert.Contains("type: vless", yaml);
        Assert.Contains("server: jp.example.com", yaml);
        Assert.Contains("port: 8443", yaml);
        Assert.DoesNotContain("dialer-proxy", yaml);
    }

    [Fact]
    public async Task CoreServiceClient_StopCoreAsync_DoesNotDeadlockWhenCalledSyncOverAsyncOnSingleThreadedSyncContext()
    {
        var pipeName = $"AsyaWave.DeadlockTest.{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            using var server = new System.IO.Pipes.NamedPipeServerStream(
                pipeName,
                System.IO.Pipes.PipeDirection.InOut,
                1,
                System.IO.Pipes.PipeTransmissionMode.Byte,
                System.IO.Pipes.PipeOptions.Asynchronous);

            await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(server, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            await writer.WriteLineAsync("""{"ok":true,"message":"stopped","running":false,"version":"1.1"}""").ConfigureAwait(false);
        }, cts.Token);

        // Simulate a blocked single-threaded UI SynchronizationContext (like Avalonia UI thread during Shutdown/Dispose)
        using var syncCtx = new BlockingSingleThreadSyncContext();
        var client = new CoreServiceClient(pipeName);
        CoreServiceResponse? resp = null;
        var uiThreadDone = new ManualResetEventSlim(false);

        syncCtx.Post(() =>
        {
            try
            {
                // This used to deadlock before ConfigureAwait(false) when waiting on the blocked UI context!
                resp = client.StopCoreAsync(cts.Token).GetAwaiter().GetResult();
            }
            finally
            {
                uiThreadDone.Set();
            }
        });

        Assert.True(uiThreadDone.Wait(TimeSpan.FromSeconds(4)), "CoreServiceClient.StopCoreAsync deadlocked on single-threaded SynchronizationContext");
        Assert.NotNull(resp);
        Assert.True(resp!.Ok);
        await serverTask;
    }

    [Fact]
    public void UpdateNodePreservingAdvancedConfig_PreservesRealityFlowAndWsHeadersOnEdit()
    {
        const string url = "vless://11111111-2222-3333-4444-555555555555@orig.example.com:443?security=reality&sni=www.apple.com&pbk=PUBKEY123&sid=abcd&flow=xtls-rprx-vision&fp=chrome&alpn=h2,http/1.1&type=ws&path=/ws-v2&host=cdn.example.com#OrigName";
        var node = UniversalImportParser.ParseText(url).Nodes.Single();

        UniversalImportParser.UpdateNodePreservingAdvancedConfig(
            node,
            name: "Renamed-Edge",
            protocol: ProxyProtocol.Vless,
            server: "new.example.com",
            port: 8443,
            credential: "11111111-2222-3333-4444-555555555555",
            sni: "www.apple.com",
            cipher: "auto",
            network: "ws",
            wsPath: "/ws-v3",
            tls: true,
            skipCertVerify: false);

        Assert.Equal("Renamed-Edge", node.Name);
        Assert.Equal("new.example.com", node.Server);
        Assert.Equal(8443, node.Port);
        Assert.Equal("xtls-rprx-vision", node.RawConfig["flow"]?.ToString());
        Assert.Equal("chrome", node.RawConfig["client-fingerprint"]?.ToString());
        Assert.True(node.RawConfig.ContainsKey("reality-opts"));
        var reality = Assert.IsType<Dictionary<string, object?>>(node.RawConfig["reality-opts"]);
        Assert.Equal("PUBKEY123", reality["public-key"]?.ToString());
        Assert.Equal("abcd", reality["short-id"]?.ToString());

        var wsOpts = Assert.IsType<Dictionary<string, object?>>(node.RawConfig["ws-opts"]);
        Assert.Equal("/ws-v3", wsOpts["path"]?.ToString());
        var headers = Assert.IsType<Dictionary<string, object?>>(wsOpts["headers"]);
        Assert.Equal("cdn.example.com", headers["Host"]?.ToString());
    }

    [Fact]
    public void NetworkDiagnostics_DetectsTunErrorInLogs()
    {
        var okLogs = new[] { "time=12:00 level=info msg=\"Start initial configuration\"", "[CORE] Ready" };
        Assert.False(NetworkDiagnostics.DetectTunErrorInLogs(okLogs, out _));

        var errLogs = new[] { "time=12:00 level=info msg=\"Start\"", "time=12:00 level=error msg=\"Start TUN listening error: Access is denied.\"" };
        Assert.True(NetworkDiagnostics.DetectTunErrorInLogs(errLogs, out var summary));
        Assert.Contains("Start TUN listening error", summary);
    }

    [Fact]
    public void UniversalImportParser_HandlesMultilineBase64_MalformedLinks_RealityDefaultFp_AndUnknownYamlTypes()
    {
        // 1. Multi-line MIME-wrapped Base64 subscription
        var rawLinks = "vless://11111111-2222-3333-4444-555555555555@a.example.com:443?security=reality&pbk=PK1#R-Node\n" +
                       "trojan://pw123@b.example.com:443#T-Node";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawLinks));
        var wrappedB64 = b64[..24] + "\r\n" + b64[24..48] + "\n  " + b64[48..];
        var parsedB64 = UniversalImportParser.ParseText(wrappedB64);
        Assert.Equal(2, parsedB64.Nodes.Count);
        Assert.Equal("chrome", parsedB64.Nodes[0].RawConfig["client-fingerprint"]?.ToString());

        // 2. Malformed IPv6 bracket & SS legacy missing colon produce warnings instead of unhandled crashes
        var bad = UniversalImportParser.ParseText("ss://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("nocolon@1.2.3.4:8388")) + "#BadSS\nss://YWVzLTI1Ni1nY206cGFzcw==@[::1#BadV6");
        Assert.Empty(bad.Nodes);
        Assert.Equal(2, bad.Warnings.Count);

        // 3. Unsupported Clash YAML protocols are skipped with warning instead of emitting broken VLESS
        const string yaml = """
            proxies:
              - { name: UnknownSnell, type: snell, server: s.example.com, port: 443, psk: secret }
              - { name: ValidTrojan, type: trojan, server: t.example.com, port: 443, password: pw }
            """;
        var parsedYaml = UniversalImportParser.ParseText(yaml);
        Assert.Single(parsedYaml.Nodes);
        Assert.Equal("ValidTrojan", parsedYaml.Nodes[0].Name);
        Assert.Contains(parsedYaml.Warnings, w => w.Contains("snell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MihomoConfigCompiler_DeduplicatesRuleProviders_SanitizesRuleValues_AndTraceRouteStripsPort()
    {
        var ws = WorkspaceRepository.CreateStarterWorkspace();
        ws.RuleSets.Add(new RuleSetSource { Id = "rs-dup-1", Name = "Custom List", DisplayName = "Custom 1", Url = "https://example.com/1.yaml" });
        ws.RuleSets.Add(new RuleSetSource { Id = "rs-dup-2", Name = "Custom List", DisplayName = "Custom 2", Url = "https://example.com/2.yaml" });
        ws.Rules.Insert(0, new RuleChip { Id = "r-rs-d1", DisplayName = "D1", Kind = RuleKind.RuleSet, Value = "rs-dup-1", TargetId = "DIRECT", Priority = 1 });
        ws.Rules.Insert(1, new RuleChip { Id = "r-rs-d2", DisplayName = "D2", Kind = RuleKind.RuleSet, Value = "rs-dup-2", TargetId = "REJECT", Priority = 2 });
        ws.Rules.Insert(2, new RuleChip { Id = "r-bad-comma", DisplayName = "SanitizeTest", Kind = RuleKind.DomainSuffix, Value = "evil.com,\nextra", TargetId = "DIRECT", Priority = 3 });

        var compiled = MihomoConfigCompiler.Compile(ws);
        Assert.False(compiled.HasErrors);
        Assert.Contains("custom-list:", compiled.Yaml);
        Assert.Contains("custom-list-2:", compiled.Yaml);
        Assert.Contains("RULE-SET,custom-list,DIRECT", compiled.Yaml);
        Assert.Contains("RULE-SET,custom-list-2,REJECT", compiled.Yaml);
        Assert.Contains("DOMAIN-SUFFIX,evil.com,DIRECT", compiled.Yaml);
        Assert.DoesNotContain("evil.com, extra", compiled.Yaml);

        var trace = MihomoConfigCompiler.TraceRoute(ws, "https://api.openai.com:443/v1/chat?model=gpt");
        Assert.Equal("api.openai.com", trace.Query);
        Assert.Contains("r-local-ai", trace.MatchedRuleId);
    }

    [Fact]
    public void MainViewModel_SelectGroupAutoSelectsFirstProxy_DeleteGroupCleansFilter_InvalidPortRejected_AndRulePrefixSanitized()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_round3_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);

            // 1. Select group created with DIRECT should auto-switch SelectedMemberId to first added real node
            vm.OpenNewGroupModal();
            vm.GroupFormName = "SmartSelect";
            vm.GroupFormType = ProxyGroupType.Select;
            vm.GroupFormWithDirect = true;
            vm.SaveGroupForm();

            var grp = vm.CurrentSnapshotForTest.Groups.First(g => g.Name == "SmartSelect");
            Assert.Equal("DIRECT", grp.SelectedMemberId);
            var firstNode = vm.CurrentSnapshotForTest.Nodes.First();
            vm.AddNodeToGroup(grp.Id, firstNode.Id);
            Assert.Equal(firstNode.Id, grp.SelectedMemberId);

            // 2. DeleteGroup clears SelectedRuleTargetFilter and GlobalExitId
            vm.SelectRuleTargetFilter(grp.Id);
            vm.CurrentSnapshotForTest.Settings.GlobalExitId = grp.Id;
            vm.DeleteGroup(grp.Id);
            Assert.Equal("ALL", vm.SelectedRuleTargetFilter);
            Assert.Null(vm.CurrentSnapshotForTest.Settings.GlobalExitId);

            // 3. SaveNodeForm rejects out-of-range port instead of silently substituting 443
            int nodeCountBefore = vm.CurrentSnapshotForTest.Nodes.Count;
            vm.OpenNewNodeModal();
            vm.NodeFormName = "BadPort";
            vm.NodeFormServer = "bad.example.com";
            vm.NodeFormPort = "99999";
            vm.SaveNodeForm();
            Assert.Equal(nodeCountBefore, vm.CurrentSnapshotForTest.Nodes.Count);
            Assert.True(vm.IsNodeModalOpen);
            vm.CloseAllModals();

            // 4. SaveRuleForm strips accidental prefix and rejects commas
            int ruleCountBefore = vm.CurrentSnapshotForTest.Rules.Count;
            vm.OpenNewRuleModal();
            vm.RuleFormKind = RuleKind.DomainSuffix;
            vm.RuleFormValue = "DOMAIN-SUFFIX,bad.example.com,DIRECT";
            vm.SaveRuleForm();
            Assert.Equal(ruleCountBefore, vm.CurrentSnapshotForTest.Rules.Count);
            Assert.True(vm.IsRuleModalOpen);

            vm.RuleFormValue = "DOMAIN-SUFFIX,clean.example.com";
            vm.SaveRuleForm();
            Assert.False(vm.IsRuleModalOpen);
            Assert.Contains(vm.CurrentSnapshotForTest.Rules, r => r.Value == "clean.example.com");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ConnectionFilterEngine_ParseSnapshotJson_SurvivesMalformedJsonGracefully()
    {
        var malformed = ConnectionFilterEngine.ParseSnapshotJson("{not-valid-json");
        Assert.Equal(0, malformed.DownloadTotal);
        Assert.Equal(0, malformed.UploadTotal);
        Assert.Empty(malformed.Connections);
    }

    [Fact]
    public async Task MihomoService_HydrateCachedRuleSetPaths_And_ConcurrentPipeClientsWorkCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_round1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "ruleset"));
        try
        {
            var svc = new MihomoService(tempDir, allowCoreService: false);
            var cachedFile = Path.Combine(tempDir, "ruleset", "meta-cn.mrs");
            await File.WriteAllBytesAsync(cachedFile, new byte[] { 1, 2, 3, 4 });

            var ws = WorkspaceRepository.CreateStarterWorkspace();
            var cn = ws.RuleSets.First(r => r.Name == "meta-cn");
            cn.LocalCachePath = null;

            svc.HydrateCachedRuleSetPaths(ws);
            Assert.Equal(cachedFile, cn.LocalCachePath);
            svc.Dispose();

            // Concurrent CoreServiceClient calls over multi-client pipe server
            var pipeName = $"AsyaWave.ConcurrentPipe.{Guid.NewGuid():N}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = Task.Run(async () =>
            {
                var tasks = new List<Task>();
                for (int i = 0; i < 4; i++)
                {
                    var srv = new System.IO.Pipes.NamedPipeServerStream(
                        pipeName,
                        System.IO.Pipes.PipeDirection.InOut,
                        4,
                        System.IO.Pipes.PipeTransmissionMode.Byte,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await srv.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                    tasks.Add(Task.Run(async () =>
                    {
                        using (srv)
                        {
                            using var r = new StreamReader(srv, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                            using var w = new StreamWriter(srv, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                            await r.ReadLineAsync(cts.Token).ConfigureAwait(false);
                            await w.WriteLineAsync("""{"ok":true,"message":"PONG","running":false,"version":"1.1"}""").ConfigureAwait(false);
                        }
                    }, cts.Token));
                }
                await Task.WhenAll(tasks);
            }, cts.Token);

            var client = new CoreServiceClient(pipeName);
            var pings = await Task.WhenAll(
                client.PingAsync(cts.Token),
                client.PingAsync(cts.Token),
                client.PingAsync(cts.Token),
                client.PingAsync(cts.Token));

            Assert.All(pings, p => Assert.True(p is { Ok: true, Version: "1.1" }));
            await serverTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task MihomoService_ProbeViaMihomoApiAsync_ReturnsTimeoutWithoutTcpFallbackOn504_AndParsesSuccessDelay()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var serverTask = Task.Run(async () =>
        {
            string[] responses =
            [
                "HTTP/1.1 504 Gateway Timeout\r\nContent-Type: application/json\r\nContent-Length: 21\r\nConnection: close\r\n\r\n{\"message\":\"Timeout\"}",
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 12\r\nConnection: close\r\n\r\n{\"delay\":92}"
            ];

            foreach (var resp in responses)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                using var stream = client.GetStream();
                var buf = new byte[1024];
                _ = await stream.ReadAsync(buf, cts.Token);
                var bytes = Encoding.ASCII.GetBytes(resp);
                await stream.WriteAsync(bytes, cts.Token);
                await stream.FlushAsync(cts.Token);
            }
        }, cts.Token);

        using var apiHttp = new HttpClient(new HttpClientHandler { UseProxy = false });
        var settings = new AppSettings { ApiHost = "127.0.0.1", ApiPort = port };

        var timeoutRes = await MihomoService.ProbeViaMihomoApiAsync(apiHttp, settings, "JP-54211", cts.Token);
        Assert.Equal((-1, false), timeoutRes);

        var okRes = await MihomoService.ProbeViaMihomoApiAsync(apiHttp, settings, "HK-38723", cts.Token);
        Assert.Equal((92, false), okRes);

        await serverTask;
    }

    [Fact]
    public async Task MainViewModel_NodeLatencyTesting_TracksPerNodeAndGroupTestingStatesConcurrently_AndFormatsTimeout()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_teststate_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);
            var hkGate = new TaskCompletionSource<(int, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var jpGate = new TaskCompletionSource<(int, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);

            vm.NodeLatencyTesterOverride = (_, node, _, _) => node.Id switch
            {
                "n-hk" => hkGate.Task,
                "n-jp" => jpGate.Task,
                _ => Task.FromResult((64, false))
            };

            var hkTask = vm.TestSingleNodeAsync("n-hk");
            var hkNodeVm = vm.FilteredNodes.First(n => n.Id == "n-hk");
            var autoGrpVm = vm.Groups.First(g => g.Id == "g-auto");
            var defaultGrpVm = vm.Groups.First(g => g.Id == "g-default");
            var hkChipInAuto = autoGrpVm.Members.First(m => m.MemberId == "n-hk");

            Assert.True(hkNodeVm.IsTesting);
            Assert.Equal("测速中", hkNodeVm.LatencyText);
            Assert.True(autoGrpVm.IsTesting);
            Assert.True(defaultGrpVm.IsTesting);
            Assert.True(hkChipInAuto.IsTesting);
            Assert.Equal("测速中...", hkChipInAuto.DisplayLatencyText);
            Assert.True(vm.IsTestingDelays);

            // Second independent node can start testing concurrently without blocking
            var jpTask = vm.TestSingleNodeAsync("n-jp");
            var jpNodeVm = vm.FilteredNodes.First(n => n.Id == "n-jp");
            Assert.True(jpNodeVm.IsTesting);

            // Finish n-hk with timeout (-1)
            hkGate.SetResult((-1, false));
            await hkTask;

            Assert.False(hkNodeVm.IsTesting);
            Assert.Equal("超时", hkNodeVm.LatencyText);
            Assert.Equal("", hkNodeVm.LatencyUnit);
            Assert.True(hkNodeVm.IsTestFlashFail);
            Assert.True(jpNodeVm.IsTesting);
            Assert.True(vm.Groups.First(g => g.Id == "g-auto").IsTesting); // n-jp is still in g-auto

            // Finish n-jp with real proxy latency
            jpGate.SetResult((77, false));
            await jpTask;

            Assert.False(jpNodeVm.IsTesting);
            Assert.Equal("77", jpNodeVm.LatencyText);
            Assert.Equal("MS", jpNodeVm.LatencyUnit);
            Assert.True(jpNodeVm.IsTestFlashOk);
            Assert.False(vm.IsTestingDelays);

            var refreshedAuto = vm.Groups.First(g => g.Id == "g-auto");
            Assert.False(refreshedAuto.IsTesting);
            Assert.Equal("超时", refreshedAuto.Members.First(m => m.MemberId == "n-hk").DisplayLatencyText);
            Assert.True(refreshedAuto.Members.First(m => m.MemberId == "n-hk").IsLatencyTimeout);
            Assert.Equal("77ms", refreshedAuto.Members.First(m => m.MemberId == "n-jp").DisplayLatencyText);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task MainViewModel_AddingOrImportingNodes_AutomaticallyTestsNewNodeLatency()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_autotest_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);
            var testedServers = new List<string>();
            vm.AutoTestNewNodesEnabled = true;
            vm.NodeLatencyTesterOverride = (_, node, _, _) =>
            {
                lock (testedServers)
                    testedServers.Add(node.Server);
                return Task.FromResult(node.Server == "imported-bad.example.com" ? (-1, false) : (48, false));
            };

            // 1. Manual node creation automatically triggers latency test
            vm.OpenNewNodeModal();
            vm.NodeFormName = "Auto-Manual";
            vm.NodeFormProtocol = ProxyProtocol.Vless;
            vm.NodeFormServer = "manual-new.example.com";
            vm.NodeFormPort = "443";
            vm.NodeFormCredential = "11111111-2222-3333-4444-555555555555";
            vm.SaveNodeForm();
            await vm.LastAutoTestTask;

            var manualNode = vm.CurrentSnapshotForTest.Nodes.First(n => n.Name == "Auto-Manual");
            Assert.Equal(48, manualNode.LatencyMs);
            Assert.Contains("manual-new.example.com", testedServers);

            // 2. Editing connection endpoint clears stale latency and automatically re-tests
            vm.OpenNodeEditor(manualNode.Id);
            vm.NodeFormServer = "manual-edited.example.com";
            vm.SaveNodeForm();
            await vm.LastAutoTestTask;

            Assert.Equal(48, manualNode.LatencyMs);
            Assert.Contains("manual-edited.example.com", testedServers);

            // 3. Importing nodes automatically tests every imported node
            vm.OpenImportModal();
            vm.ImportText = "trojan://pw123@imported-bad.example.com:443?sni=imported-bad.example.com#Imported-Timeout";
            await vm.ExecuteImportAsync();
            await vm.LastAutoTestTask;

            var importedNode = vm.CurrentSnapshotForTest.Nodes.First(n => n.Name == "Imported-Timeout");
            Assert.Equal(-1, importedNode.LatencyMs);
            Assert.Contains("imported-bad.example.com", testedServers);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void SkiaTextHelper_ResolvesValidGlyphsForRelaySlotAndChineseLabels()
    {
        string[] samples =
        [
            "插入第 01 阶",
            "移至第 02 阶",
            "测速中...",
            "超时",
            "+ 加一阶",
            "香港 HK-38723"
        ];

        foreach (var text in samples)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                if (Rune.IsWhiteSpace(rune)) continue;

                var resolvedFromMono = SkiaTextHelper.ResolveTypeface(rune.Value, SkiaTextHelper.MonoFont, SkiaTextHelper.UiFont);
                Assert.NotEqual((ushort)0, resolvedFromMono.GetGlyph(rune.Value));

                var resolvedFromUi = SkiaTextHelper.ResolveTypeface(rune.Value, SkiaTextHelper.UiFont, SkiaTextHelper.UiFont);
                Assert.NotEqual((ushort)0, resolvedFromUi.GetGlyph(rune.Value));
            }
        }
    }

    [Fact]
    public void StrategyGroupMembers_AreOrderedNodesThenGroupsThenDirectThenReject_WhileRelayPreservesHopOrder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"AsyaWave_OrderTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var vm = new MainViewModel(tempDir);

            // Starter DEFAULT group is normalized on load: Nodes -> Groups -> DIRECT
            var defaultGrp = vm.Groups.First(g => g.Id == "g-default");
            Assert.Equal(
                ["n-jp", "n-hk", "n-is", "g-relay", "g-auto", "DIRECT"],
                defaultGrp.Members.Select(m => m.MemberId).ToArray());

            // Scrambled additions via AddNodeToGroup always land in Nodes -> Groups -> DIRECT -> REJECT order
            vm.AddNodeToGroup("g-default", "REJECT");
            vm.AddNodeToGroup("g-default", "n-sg");

            var updatedDefault = vm.Groups.First(g => g.Id == "g-default");
            Assert.Equal(
                ["n-jp", "n-hk", "n-is", "n-sg", "g-relay", "g-auto", "DIRECT", "REJECT"],
                updatedDefault.Members.Select(m => m.MemberId).ToArray());

            // Compiled YAML emits proxies in the exact same order
            Assert.Contains("name: DEFAULT", vm.CompiledYaml);
            var rawDefaultBlock = vm.CompiledYaml.Split("rules:")[0].Split("name: DEFAULT")[1];
            var nextGroupIdx = rawDefaultBlock.IndexOf("\n  - name:", StringComparison.Ordinal);
            if (nextGroupIdx >= 0) rawDefaultBlock = rawDefaultBlock[..nextGroupIdx];
            var idxSg = rawDefaultBlock.IndexOf("新加坡 · 滨海湾", StringComparison.Ordinal);
            var idxAuto = rawDefaultBlock.IndexOf("自动选择", StringComparison.Ordinal);
            var idxDirect = rawDefaultBlock.IndexOf("DIRECT", StringComparison.Ordinal);
            var idxReject = rawDefaultBlock.IndexOf("REJECT", StringComparison.Ordinal);
            Assert.True(idxSg >= 0 && idxSg < idxAuto && idxAuto < idxDirect && idxDirect < idxReject);

            // OpenMemberPicker sections follow 节点 -> 策略组 -> 系统策略 (DIRECT, REJECT)
            vm.OpenMemberPicker("g-default");
            var sectionsInOrder = vm.MemberPickerItems.Select(x => x.Section).Distinct().ToArray();
            Assert.Equal(["节点", "策略组", "系统策略"], sectionsInOrder);
            Assert.Equal(["DIRECT", "REJECT"], vm.MemberPickerItems.Where(x => x.Section == "系统策略").Select(x => x.Id).ToArray());

            // Relay chains preserve exact user-defined hop sequence untouched
            var relayGrp = vm.Groups.First(g => g.Id == "g-relay");
            Assert.Equal(["n-hk", "n-jp", "n-us"], relayGrp.RelayHops.Select(h => h.NodeId).ToArray());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void WorkspaceRepository_MigratesLegacyGeoIpCnNoResolveAndMetaRulesetMirror()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"AsyaWave_Migrate_{Guid.NewGuid():N}.db");
        try
        {
            var repo = new WorkspaceRepository(dbPath);
            var legacy = WorkspaceRepository.CreateStarterWorkspace();
            var cnGeoIp = legacy.Rules.First(r => r.Id == "r-geo-cnip");
            cnGeoIp.NoResolve = true;
            var rsCn = legacy.RuleSets.First(r => r.Id == "rs-meta-cn");
            rsCn.Url = "https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/meta/geo/geosite/cn.mrs";
            repo.Save(legacy);

            var reloaded = new WorkspaceRepository(dbPath).LoadOrCreateDefault();
            var healedGeo = reloaded.Rules.First(r => r.Id == "r-geo-cnip");
            Assert.False(healedGeo.NoResolve);

            var healedRs = reloaded.RuleSets.First(r => r.Id == "rs-meta-cn");
            Assert.Equal("https://fastly.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@meta/geo/geosite/cn.mrs", healedRs.Url);

            var compiled = MihomoConfigCompiler.Compile(reloaded);
            Assert.Contains("- GEOIP,cn,DIRECT", compiled.Yaml);
            Assert.DoesNotContain("- GEOIP,cn,DIRECT,no-resolve", compiled.Yaml);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task MihomoService_VerifyRuntimeTunState_RetriesTransientTunEnableFalseUntilActive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"AsyaWave_TunVerify_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        int httpCallCount = 0;
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && Volatile.Read(ref httpCallCount) < 4)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token);
                    using var stream = client.GetStream();
                    var buf = new byte[1024];
                    _ = await stream.ReadAsync(buf, cts.Token);
                    int n = Interlocked.Increment(ref httpCallCount);
                    var body = n <= 2
                        ? "{\"tun\":{\"enable\":false,\"stack\":\"System\"}}"
                        : "{\"tun\":{\"enable\":true,\"stack\":\"System\"}}";
                    var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    var bytes = Encoding.UTF8.GetBytes(resp);
                    await stream.WriteAsync(bytes, cts.Token);
                    await stream.FlushAsync(cts.Token);
                }
                catch (OperationCanceledException) { break; }
            }
        }, cts.Token);

        try
        {
            using var svc = new MihomoService(tempDir, allowCoreService: false);
            var settings = new AppSettings { ApiHost = "127.0.0.1", ApiPort = port, TunStack = "system" };
            int adapterCalls = 0;

            await svc.VerifyRuntimeTunStateForTestAsync(
                settings,
                [],
                [],
                adapterUpCheck: _ => Interlocked.Increment(ref adapterCalls) >= 3,
                maxAttempts: 6,
                retryDelayMs: 30,
                ct: cts.Token);

            cts.Cancel();
            Assert.True(svc.ActualTunActive);
            Assert.Equal("System", svc.ActualTunStack);
            Assert.Null(svc.LastTunWarning);
            Assert.True(httpCallCount >= 3);
            try { await serverTask; } catch { /* ignore */ }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void NetworkDiagnostics_HasIpv4TakeoverRoute_DetectsDefaultAndSplitDefaultRoutes()
    {
        const uint tunIf = 42;
        const uint wlanIf = 4;

        Assert.True(NetworkDiagnostics.HasIpv4TakeoverRoute(
            [(0u, 0u, tunIf), (0u, 0u, wlanIf)],
            tunIf));

        Assert.True(NetworkDiagnostics.HasIpv4TakeoverRoute(
            [(0u, 0x00000080u, tunIf), (0x00000080u, 0x00000080u, tunIf)],
            tunIf));

        Assert.False(NetworkDiagnostics.HasIpv4TakeoverRoute(
            [(0u, 0x00000080u, tunIf)],
            tunIf));

        Assert.False(NetworkDiagnostics.HasIpv4TakeoverRoute(
            [(0u, 0u, wlanIf), (0x0100000Au, 0x00FFFFFFu, tunIf)],
            tunIf));
    }

    [Fact]
    public async Task MihomoService_VerifyRuntimeTunState_MarksInactiveWhenAdapterHasNoTakeoverRoute()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"AsyaWave_TunNoRoute_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token);
                    using var stream = client.GetStream();
                    var buf = new byte[1024];
                    _ = await stream.ReadAsync(buf, cts.Token);

                    const string body = "{\"tun\":{\"enable\":true,\"stack\":\"Mixed\"}}";
                    var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    var bytes = Encoding.UTF8.GetBytes(resp);
                    await stream.WriteAsync(bytes, cts.Token);
                    await stream.FlushAsync(cts.Token);
                }
                catch (OperationCanceledException) { break; }
            }
        }, cts.Token);

        try
        {
            using var svc = new MihomoService(tempDir, allowCoreService: false);
            var settings = new AppSettings { ApiHost = "127.0.0.1", ApiPort = port, TunStack = "mixed" };

            await svc.VerifyRuntimeTunStateForTestAsync(
                settings,
                [],
                [],
                adapterUpCheck: _ => true,
                maxAttempts: 2,
                retryDelayMs: 10,
                ct: cts.Token,
                routeTakeoverCheck: _ => false);

            cts.Cancel();
            Assert.False(svc.ActualTunActive);
            Assert.Equal(string.Empty, svc.ActualTunStack);
            Assert.NotNull(svc.LastTunWarning);
            Assert.Contains("未接管系统路由", svc.LastTunWarning);
            try { await serverTask; } catch { /* ignore */ }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Compile_BypassProcessNames_EmitsTopPriorityDirectRules_AndValidatesWithMihomo()
    {
        var mihomoExe = Path.Combine(AppContext.BaseDirectory, "core", "mihomo.exe");
        Assert.True(File.Exists(mihomoExe), $"Bundled mihomo.exe missing at {mihomoExe}");

        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        snapshot.RuleSets.Clear();
        snapshot.Rules.RemoveAll(r => r.Kind is RuleKind.RuleSet or RuleKind.GeoIp or RuleKind.GeoSite);
        snapshot.Settings.TunStack = "mixed";
        snapshot.Settings.BypassProcessNames = ["cs2.exe", "CS2.EXE", "VALORANT-Win64-Shipping.exe,extra"];

        var compiled = MihomoConfigCompiler.Compile(snapshot);
        Assert.False(compiled.HasErrors);

        var lines = compiled.Yaml.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int cs2Idx = Array.FindIndex(lines, l => l.Equals("- PROCESS-NAME,cs2.exe,DIRECT", StringComparison.Ordinal));
        int valIdx = Array.FindIndex(lines, l => l.Equals("- PROCESS-NAME,VALORANT-Win64-Shipping.exe,DIRECT", StringComparison.Ordinal));
        int matchIdx = Array.FindIndex(lines, l => l.StartsWith("- MATCH,", StringComparison.Ordinal));
        Assert.Equal(1, lines.Count(l => l.Equals("- PROCESS-NAME,cs2.exe,DIRECT", StringComparison.OrdinalIgnoreCase)));
        Assert.True(cs2Idx >= 0 && valIdx > cs2Idx && matchIdx > valIdx);

        var trace = MihomoConfigCompiler.TraceRoute(snapshot, "cs2.exe");
        Assert.Contains("DIRECT 直连", trace.HopDescriptions);

        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_bypass_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "runtime.yaml");
            File.WriteAllText(cfgPath, compiled.Yaml, new UTF8Encoding(false));
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = mihomoExe,
                Arguments = $"-t -d \"{tempDir}\" -f \"{cfgPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            Assert.NotNull(proc);
            string stdout = proc!.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(15000));
            Assert.True(proc.ExitCode == 0, $"mihomo -t failed:\n{stdout}\n{stderr}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Compile_TunExcludeInterfaces_OmitsSelfAndValidatesWithMihomo()
    {
        var mihomoExe = Path.Combine(AppContext.BaseDirectory, "core", "mihomo.exe");
        Assert.True(File.Exists(mihomoExe), $"Bundled mihomo.exe missing at {mihomoExe}");

        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        snapshot.RuleSets.Clear();
        snapshot.Rules.RemoveAll(r => r.Kind is RuleKind.RuleSet or RuleKind.GeoIp or RuleKind.GeoSite);
        snapshot.Settings.TunStack = "mixed";
        snapshot.Settings.TunExcludeInterfaces = ["AsyaWave", "UU-TAP", "uu-tap", "  "];

        var compiled = MihomoConfigCompiler.Compile(snapshot);
        Assert.False(compiled.HasErrors);
        Assert.Contains("exclude-interface:", compiled.Yaml);
        Assert.Contains("- UU-TAP", compiled.Yaml);
        Assert.DoesNotContain("- AsyaWave", compiled.Yaml);

        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_exif_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "runtime.yaml");
            File.WriteAllText(cfgPath, compiled.Yaml, new UTF8Encoding(false));
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = mihomoExe,
                Arguments = $"-t -d \"{tempDir}\" -f \"{cfgPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            Assert.NotNull(proc);
            string stdout = proc!.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(15000));
            Assert.True(proc.ExitCode == 0, $"mihomo -t failed:\n{stdout}\n{stderr}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void AppUpdateService_VersionComparison_AndSha256Parsing()
    {
        Assert.True(AppUpdateService.IsNewerVersion("1.0.0", "1.1.0"));
        Assert.True(AppUpdateService.IsNewerVersion("1.0.0-preview.3", "1.0.0-preview.10"));
        Assert.True(AppUpdateService.IsNewerVersion("1.0.0-preview.10", "1.0.0"));
        Assert.True(AppUpdateService.IsNewerVersion("1.0.0-preview.10+abc1234", "1.1.0"));
        Assert.False(AppUpdateService.IsNewerVersion("1.1.0", "1.1.0"));
        Assert.False(AppUpdateService.IsNewerVersion("1.1.0", "1.0.9"));
        Assert.False(AppUpdateService.IsNewerVersion("1.1.0", "1.1.0-preview.5"));
        Assert.True(AppUpdateService.IsNewerVersion("ASYAWAVE v1.1.4", "1.1.5"));
        Assert.True(AppUpdateService.IsNewerVersion("ASYAWAVE v1.1.4", "1.1.5-preview.11"));
        Assert.True(AppUpdateService.IsNewerVersion("ASYAWAVE v1.1.5-preview.11 (f025fbe)", "1.1.5"));
        Assert.True(AppUpdateService.IsNewerVersion("ASYAWAVE v1.1.5-preview.11 (f025fbe)", "1.1.5-preview.12"));
        Assert.Equal("1.1.5-preview.11", AppUpdateService.NormalizeVersion("ASYAWAVE v1.1.5-preview.11 (f025fbe)"));

        const string sums = """
            0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  AsyaWave-Setup-1.1.0-win-x64.exe
            fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210 *AsyaWave-1.1.0-win-x64.zip
            """;
        Assert.Equal(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            AppUpdateService.ParseExpectedSha256(sums, "AsyaWave-Setup-1.1.0-win-x64.exe"));
        Assert.Null(AppUpdateService.ParseExpectedSha256(sums, "nonexistent.exe"));
    }

    [Fact]
    public async Task AppUpdateService_CheckForUpdateAsync_ResolvesLatestAndRollingPreviewTag()
    {
        using var handler = new StubReleaseHttpHandler();
        using var http = new System.Net.Http.HttpClient(handler);

        var stableCheck = await AppUpdateService.CheckForUpdateAsync(
            http,
            "ASYAWAVE v1.1.4",
            "release",
            repoApiBaseUrl: "https://api.github.test/repos/yurin7/AsyaWave");
        Assert.True(stableCheck.Success);
        Assert.True(stableCheck.HasUpdate);
        Assert.Equal("1.1.5", stableCheck.Latest?.Version);

        var previewCheck = await AppUpdateService.CheckForUpdateAsync(
            http,
            "ASYAWAVE v1.1.4",
            "preview",
            repoApiBaseUrl: "https://api.github.test/repos/yurin7/AsyaWave");
        Assert.True(previewCheck.Success);
        Assert.True(previewCheck.HasUpdate);
        Assert.Equal("1.1.5-preview.11", previewCheck.Latest?.Version);

        var upToDateStable = await AppUpdateService.CheckForUpdateAsync(
            http,
            "1.1.5",
            "release",
            repoApiBaseUrl: "https://api.github.test/repos/yurin7/AsyaWave");
        Assert.True(upToDateStable.Success);
        Assert.False(upToDateStable.HasUpdate);
    }

    private sealed class StubReleaseHttpHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            string json = path.EndsWith("/releases/latest", StringComparison.Ordinal)
                ? """
                {
                  "tag_name": "v1.1.5",
                  "name": "AsyaWave v1.1.5",
                  "draft": false,
                  "prerelease": false,
                  "html_url": "https://github.com/yurin7/AsyaWave/releases/tag/v1.1.5",
                  "body": "Stable v1.1.5",
                  "assets": [
                    { "name": "AsyaWave-Setup-1.1.5-win-x64.exe", "browser_download_url": "https://github.test/v1.1.5/AsyaWave-Setup-1.1.5-win-x64.exe" }
                  ]
                }
                """
                : """
                {
                  "tag_name": "preview",
                  "name": "AsyaWave Preview (1.1.5-preview.11)",
                  "draft": false,
                  "prerelease": true,
                  "html_url": "https://github.com/yurin7/AsyaWave/releases/tag/preview",
                  "body": "Rolling preview",
                  "assets": [
                    { "name": "AsyaWave-Setup-1.1.5-preview.11-win-x64.exe", "browser_download_url": "https://github.test/preview/AsyaWave-Setup-1.1.5-preview.11-win-x64.exe" }
                  ]
                }
                """;

            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void UwpLoopbackHelper_SidValidation_AndCheckNetIsolationParsing()
    {
        Assert.True(UwpLoopbackHelper.IsValidAppContainerSid("S-1-15-2-1609473798-1231923017-684268153-4268514328"));
        Assert.False(UwpLoopbackHelper.IsValidAppContainerSid("S-1-5-18"));
        Assert.False(UwpLoopbackHelper.IsValidAppContainerSid("not-a-sid"));

        const string output = """
            列出环回免除的 AppContainer

            [1] -----------------------------------------------------------------
                名称: microsoft.windowsstore_8wekyb3d8bbwe
                SID:  S-1-15-2-1609473798-1231923017-684268153-4268514328-882773646-2760585773-1760938157
            """;
        var sids = UwpLoopbackHelper.ParseCheckNetIsolationSids(output);
        Assert.Single(sids);
        Assert.Contains("S-1-15-2-1609473798-1231923017-684268153-4268514328-882773646-2760585773-1760938157", sids);
    }

    [Fact]
    public void App_BuildTrayToolTip_IncludesLiveSpeedsAndStaysUnderWindowsLimit()
    {
        var standby = AsyaWave.Desktop.App.BuildTrayToolTip(false, false, false, 7890, "↑ 1.0 KB/s", "↓ 2.0 KB/s");
        Assert.Equal("AsyaWave · 待机", standby);

        var runningTun = AsyaWave.Desktop.App.BuildTrayToolTip(true, true, true, 7890, "↑ 128.5 KB/s", "↓ 12.4 MB/s");
        Assert.Contains("AsyaWave · 运行中 (TUN 已激活 · :7890)", runningTun);
        Assert.Contains("↑ 128.5 KB/s", runningTun);
        Assert.Contains("↓ 12.4 MB/s", runningTun);
        Assert.True(runningTun.Length <= 127);

        var longRate = AsyaWave.Desktop.App.BuildTrayToolTip(true, true, false, 7890, new string('A', 100), new string('B', 100));
        Assert.True(longRate.Length <= 127);
    }

    [Fact]
    public void DesktopXaml_AllStaticResourceKeys_AreDefined()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AsyaWave.sln")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        string[] xamlFiles =
        [
            Path.Combine(dir!.FullName, "src", "AsyaWave.Desktop", "Views", "MainWindow.axaml"),
            Path.Combine(dir.FullName, "src", "AsyaWave.Desktop", "App.axaml"),
            Path.Combine(dir.FullName, "src", "AsyaWave.Desktop", "Theme", "AsyaTheme.axaml")
        ];

        var defined = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var keyRegex = new System.Text.RegularExpressions.Regex("x:Key=\"([^\"]+)\"");
        var useRegex = new System.Text.RegularExpressions.Regex(@"\{StaticResource\s+([A-Za-z0-9_\.]+)\}");

        foreach (var path in xamlFiles)
        {
            Assert.True(File.Exists(path), $"Missing XAML file: {path}");
            var text = File.ReadAllText(path);
            foreach (System.Text.RegularExpressions.Match m in keyRegex.Matches(text))
                defined.Add(m.Groups[1].Value);
            foreach (System.Text.RegularExpressions.Match m in useRegex.Matches(text))
                used.Add(m.Groups[1].Value);
        }

        var missing = used.Where(k => !defined.Contains(k)).OrderBy(k => k).ToList();
        Assert.True(missing.Count == 0, $"Undefined StaticResource key(s): {string.Join(", ", missing)}");
    }

    [Fact]
    public void MainViewModel_RuleFormProcessName_PopulatesRunningProcessesAndAllowsManualEntry()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_rule_proc_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);
            vm.OpenNewRuleModal();
            Assert.False(vm.IsRuleFormProcessName);

            vm.RuleFormKind = RuleKind.ProcessName;
            Assert.True(vm.IsRuleFormProcessName);
            Assert.NotEmpty(vm.RuleFormRunningProcesses);
            Assert.All(vm.RuleFormRunningProcesses, p => Assert.EndsWith(".exe", p, StringComparison.OrdinalIgnoreCase));

            int fullCount = vm.RuleFormRunningProcesses.Count;
            var sampleProcess = vm.RuleFormRunningProcesses[0];
            vm.RuleFormProcessSearchQuery = Path.GetFileNameWithoutExtension(sampleProcess);
            Assert.Contains(sampleProcess, vm.RuleFormRunningProcesses);
            vm.RuleFormProcessSearchQuery = "__no_such_proc_xyz__";
            Assert.Empty(vm.RuleFormRunningProcesses);
            vm.RuleFormProcessSearchQuery = string.Empty;
            Assert.Equal(fullCount, vm.RuleFormRunningProcesses.Count);

            vm.SelectRuleRunningProcess("Rat Game.exe");
            Assert.Equal("Rat Game.exe", vm.RuleFormValue);

            vm.SelectedRuleRunningProcess = "Another Game.exe";
            Assert.Equal("Another Game.exe", vm.RuleFormValue);

            vm.RuleFormValue = "custom_app.exe";
            vm.SaveRuleFormCommand.Execute(null);

            var saved = vm.CurrentSnapshotForTest.Rules.FirstOrDefault(r =>
                r.Kind == RuleKind.ProcessName &&
                string.Equals(r.Value, "custom_app.exe", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(saved);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ConnectionRecord_InnerConnection_DisplaysMihomoInternalLabelsAndDisablesProcessRule()
    {
        const string json = """
        {
          "downloadTotal": 0,
          "uploadTotal": 569,
          "connections": [
            {
              "id": "inner-1",
              "upload": 569,
              "download": 0,
              "start": "2026-12-05T13:30:28Z",
              "chains": ["__chain_jp-jp_1"],
              "rule": "",
              "rulePayload": "",
              "metadata": {
                "network": "tcp",
                "type": "Inner",
                "sourceIP": "",
                "destinationIP": "45.192.242.44",
                "sourcePort": "",
                "destinationPort": "54211",
                "host": "",
                "dnsMode": "normal",
                "process": "",
                "processPath": ""
              }
            }
          ]
        }
        """;

        var snap = ConnectionFilterEngine.ParseSnapshotJson(json);
        var conn = Assert.Single(snap.Connections);
        Assert.True(conn.IsInner);
        Assert.Equal("内核内部 (Mihomo)", conn.DisplayProcess);
        Assert.Equal("内部连接 (INNER)", conn.DisplayRule);

        var vmItem = new ConnectionItemViewModel(conn);
        Assert.False(vmItem.CanCreateProcessRule);
        Assert.Contains("Mihomo", vmItem.ProcessPathDisplay);
    }

    [Fact]
    public void MainViewModel_ConnectionFilterOptions_StayPopulatedAndNeverBlankAcrossLiveSnapshots()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_conn_filter_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);
            vm.SwitchTab(3);

            var snap1 = new ConnectionsSnapshot(100, 50, [
                new ConnectionRecord { Id = "c1", Process = "alpha.exe", Rule = "Match", Host = "a.com", DestinationPort = "443" },
                new ConnectionRecord { Id = "c2", Process = "beta.exe", Rule = "RuleSet", RulePayload = "meta-google", Host = "b.com", DestinationPort = "443" }
            ]);
            vm.ApplyConnectionsSnapshotForTest(snap1);

            Assert.Equal("全部进程", vm.ConnectionProcessOptions[0].Label);
            Assert.Equal("全部规则", vm.ConnectionRuleOptions[0].Label);
            Assert.Equal(string.Empty, vm.SelectedConnectionProcessOption?.Value);
            Assert.Equal(string.Empty, vm.SelectedConnectionRuleOption?.Value);

            vm.FilterByConnectionProcess("alpha.exe");
            Assert.Equal("alpha.exe", vm.SelectedConnectionProcess);
            Assert.Equal("alpha.exe", vm.SelectedConnectionProcessOption?.Value);
            Assert.Single(vm.FilteredConnections);

            // Next live snapshot replaces active processes: alpha.exe disappears from active list
            var snap2 = new ConnectionsSnapshot(200, 100, [
                new ConnectionRecord { Id = "c3", Process = "gamma.exe", Rule = "GeoIP", RulePayload = "cn", Host = "c.cn", DestinationPort = "443" }
            ]);
            vm.ApplyConnectionsSnapshotForTest(snap2);

            Assert.Equal("全部进程", vm.ConnectionProcessOptions[0].Label);
            Assert.Equal("全部规则", vm.ConnectionRuleOptions[0].Label);
            Assert.Equal("alpha.exe", vm.SelectedConnectionProcess);
            Assert.Equal("alpha.exe", vm.SelectedConnectionProcessOption?.Value);
            Assert.Equal(string.Empty, vm.SelectedConnectionRuleOption?.Value);
            Assert.Empty(vm.FilteredConnections);
            Assert.Equal("当前筛选条件下暂无连接", vm.ConnectionsEmptyTitle);

            vm.ClearConnectionFiltersCommand.Execute(null);
            Assert.Equal("全部进程", vm.SelectedConnectionProcessOption?.Label);
            Assert.Equal("全部规则", vm.SelectedConnectionRuleOption?.Label);
            Assert.Single(vm.FilteredConnections);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Compile_EmitsKeepAliveWithoutYamlAliasesAndStripsSmuxFromRelayHops()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        var sharedRealityOpts = new Dictionary<string, object?>
        {
            ["public-key"] = "test-public-key",
            ["short-id"] = "abcd"
        };
        var relay = snapshot.Groups.First(g => g.Type == ProxyGroupType.Relay);
        var hop0 = snapshot.Nodes.First(n => n.Id == relay.MemberIds[0]);
        var hop1 = snapshot.Nodes.First(n => n.Id == relay.MemberIds[1]);
        hop0.RawConfig["reality-opts"] = sharedRealityOpts;
        hop1.RawConfig["reality-opts"] = sharedRealityOpts;
        hop1.RawConfig["smux"] = new Dictionary<string, object?> { ["enabled"] = true };

        var compiled = MihomoConfigCompiler.Compile(snapshot);

        Assert.False(compiled.HasErrors);
        Assert.Contains("disable-keep-alive: false", compiled.Yaml);
        Assert.Contains("keep-alive-idle: 60", compiled.Yaml);
        Assert.Contains("keep-alive-interval: 15", compiled.Yaml);
        Assert.Contains("store-fake-ip: false", compiled.Yaml);
        Assert.DoesNotContain("*o0", compiled.Yaml);
        Assert.DoesNotContain("&o0", compiled.Yaml);

        Assert.True(compiled.RelayChainProxyNamesByGroupId.TryGetValue(relay.Id, out var chainNames));
        var tailIdx = compiled.Yaml.IndexOf($"name: {chainNames[1]}", StringComparison.Ordinal);
        Assert.True(tailIdx >= 0);
        var tailSection = compiled.Yaml[tailIdx..Math.Min(compiled.Yaml.Length, tailIdx + 400)];
        Assert.DoesNotContain("smux:", tailSection);
    }

    [Fact]
    public async Task OnlinePresetModal_SeparatesBuiltInSourcesPreservesCrossTabSelectionsAndSupportsCustomUrl()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"asyawave_online_preset_{Guid.NewGuid():N}");
        try
        {
            var presets = AsyaWave.Core.Presets.RulePresetCatalog.OnlinePresets;
            Assert.True(presets.Count(p => p.SourceGroup == "MetaCubeX .MRS") >= 35);
            Assert.True(presets.Count(p => p.SourceGroup == "BlackMatrix7") >= 35);
            Assert.True(presets.Count(p => p.SourceGroup == "DustinWin .MRS") >= 25);
            Assert.True(presets.Count(p => p.SourceGroup == "ACL4SSR") >= 30);
            Assert.True(presets.Count(p => p.SourceGroup == "SukkaW") >= 20);
            Assert.Equal(14, presets.Count(p => p.SourceGroup == "Loyalsoldier"));
            Assert.Equal(presets.Count, presets.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(presets, p => Assert.StartsWith("https://", p.Url, StringComparison.OrdinalIgnoreCase));

            using var vm = new MainViewModel(tempDir);
            vm.OpenOnlinePresetModal();

            Assert.Equal("MetaCubeX .MRS", vm.OnlinePresetFilter);
            Assert.True(vm.IsOnlineBuiltInTab);
            Assert.False(vm.IsOnlineCustomTab);
            Assert.NotNull(vm.SelectedOnlinePresetTarget);
            Assert.NotEmpty(vm.OnlinePresetItems);
            Assert.All(vm.OnlinePresetItems, item => Assert.Equal("MetaCubeX .MRS", item.Section));

            // Already-added rules must be visibly checked AND directly interactive (clicking unchecks to remove!)
            var alreadyAddedAds = vm.OnlinePresetItems.First(p => p.Id == "rs-meta-ads");
            Assert.True(alreadyAddedAds.AlreadyAdded);
            Assert.True(alreadyAddedAds.IsSelected);
            Assert.True(alreadyAddedAds.IsEnabled);
            Assert.True(alreadyAddedAds.IsActiveAlreadyAdded);
            Assert.False(alreadyAddedAds.IsNewlySelected);
            Assert.False(alreadyAddedAds.IsPendingRemoval);
            Assert.Equal("✓ 已添加", alreadyAddedAds.StatusTag);

            // Unchecking an already-added rule marks it for removal and persists across tab switches
            alreadyAddedAds.IsSelected = false;
            Assert.True(alreadyAddedAds.IsPendingRemoval);
            Assert.False(alreadyAddedAds.IsActiveAlreadyAdded);
            Assert.Equal("待移除", alreadyAddedAds.StatusTag);
            Assert.Equal("保存移除", vm.OnlineConfirmButtonText);

            var netflixMeta = vm.OnlinePresetItems.First(p => p.Id == "rs-meta-netflix" && !p.AlreadyAdded);
            Assert.False(netflixMeta.IsSelected);
            netflixMeta.IsSelected = true;
            Assert.True(netflixMeta.IsNewlySelected);
            Assert.Equal("+ 待添加", netflixMeta.StatusTag);
            Assert.Equal("应用并拉取缓存", vm.OnlineConfirmButtonText);

            vm.SetOnlinePresetFilter("BlackMatrix7");
            Assert.All(vm.OnlinePresetItems, item => Assert.Equal("BlackMatrix7", item.Section));
            vm.OnlinePresetItems.First(p => p.Id == "rs-bm7-bahamut").IsSelected = true;

            vm.SetOnlinePresetFilter("DustinWin .MRS");
            Assert.All(vm.OnlinePresetItems, item => Assert.Equal("DustinWin .MRS", item.Section));
            Assert.Contains(vm.OnlinePresetItems, p => p.Id == "rs-dustin-games");

            vm.SetOnlinePresetFilter("SukkaW");
            Assert.All(vm.OnlinePresetItems, item => Assert.Equal("SukkaW", item.Section));
            Assert.Contains(vm.OnlinePresetItems, p => p.Id == "rs-sukka-ai");

            vm.SetOnlinePresetFilter("Loyalsoldier");
            Assert.All(vm.OnlinePresetItems, item => Assert.Equal("Loyalsoldier", item.Section));
            var icloud = vm.OnlinePresetItems.First(p => p.Id == "rs-loyal-icloud");
            icloud.IsSelected = true;

            vm.SetOnlinePresetFilter("ACL4SSR");
            Assert.All(vm.OnlinePresetItems, item => Assert.Equal("ACL4SSR", item.Section));
            vm.OnlinePresetSearchQuery = "Steam";
            Assert.NotEmpty(vm.OnlinePresetItems);
            Assert.Contains(vm.OnlinePresetItems, p => p.Id == "rs-acl-steam");
            vm.OnlinePresetSearchQuery = string.Empty;

            // Dedicated Custom URL tab preserves built-in selections and supports quick-fill
            vm.SetOnlinePresetFilter("CUSTOM");
            Assert.True(vm.IsOnlineCustomTab);
            Assert.False(vm.IsOnlineBuiltInTab);
            vm.ApplyQuickThirdPartyPreset("anti-ad");
            Assert.Equal("https://anti-ad.net/clash.yaml", vm.OnlineCustomUrl);
            Assert.Equal("DOMAIN", vm.OnlineCustomBehavior);
            Assert.Contains("自定义", vm.OnlineImportSelectionSummary);
            Assert.Contains("已填", vm.OnlineCustomTabLabel);

            vm.SetOnlinePresetFilter("MetaCubeX .MRS");
            Assert.True(vm.OnlinePresetItems.First(p => p.Id == "rs-meta-netflix").IsSelected);
            Assert.False(vm.OnlinePresetItems.First(p => p.Id == "rs-meta-ads").IsSelected);

            // Re-open clean modal and test pure removal on confirm (no network fetch needed)
            vm.OpenOnlinePresetModal();
            var adsToRemove = vm.OnlinePresetItems.First(p => p.Id == "rs-meta-ads");
            adsToRemove.IsSelected = false;
            await vm.ConfirmOnlinePresetsAsync();
            Assert.DoesNotContain(vm.CurrentSnapshotForTest.RuleSets, rs => rs.Id == "rs-meta-ads");
            Assert.DoesNotContain(vm.CurrentSnapshotForTest.Rules, r => r.Kind == RuleKind.RuleSet && r.Value == "rs-meta-ads");

            // Geo picker: already-added items are checked & interactive; unchecking removes them on confirm
            vm.OpenGeoModal();
            var geoAdded = vm.GeoPresetItems.First(i => i.AlreadyAdded);
            Assert.True(geoAdded.IsSelected);
            Assert.True(geoAdded.IsEnabled);
            Assert.True(geoAdded.IsActiveAlreadyAdded);
            geoAdded.IsSelected = false;
            Assert.True(geoAdded.IsPendingRemoval);
            vm.SetGeoCategoryFilter("AI");
            vm.SetGeoCategoryFilter("ALL");
            Assert.False(vm.GeoPresetItems.First(i => i.Id == geoAdded.Id).IsSelected);
            vm.ConfirmGeoPresets();
            Assert.DoesNotContain(vm.CurrentSnapshotForTest.Rules, r => $"{r.Kind}:{r.Value}" == geoAdded.Id);

            // Member picker: already-added items are checked & interactive; unchecking removes them on confirm
            vm.OpenMemberPicker("g-default");
            var memberAdded = vm.MemberPickerItems.First(i => i.AlreadyAdded);
            Assert.True(memberAdded.IsSelected);
            Assert.True(memberAdded.IsEnabled);
            memberAdded.IsSelected = false;
            Assert.True(memberAdded.IsPendingRemoval);
            vm.ConfirmMemberPicker();
            var updatedDefault = vm.CurrentSnapshotForTest.Groups.First(g => g.Id == "g-default");
            Assert.DoesNotContain(memberAdded.Id, updatedDefault.MemberIds);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void DialTimeoutRecoveryTracker_DetectsTimeoutBurstsRespectsCooldownAndEscalatesToHardRestart()
    {
        Assert.True(NetworkDiagnostics.IsDialTimeoutLogLine(
            "time=\"2026-12-07T00:01:28+08:00\" level=warning msg=\"[TCP] dial JP (match RuleSet/meta-google) 127.0.0.1:63559(zen.exe) --> www.google.com:443 error: 45.192.242.44:54211 connect error: context deadline exceeded\""));
        Assert.True(NetworkDiagnostics.IsDialTimeoutLogLine(
            "level=warning msg=\"[TCP] dial HK --> example.com:443 error: read tcp: i/o timeout\""));
        Assert.False(NetworkDiagnostics.IsDialTimeoutLogLine(
            "level=info msg=\"[TCP] 127.0.0.1:57802 --> www.google.com:443 match RuleSet/meta-google using JP\""));

        var tracker = new DialTimeoutRecoveryTracker(
            burstThreshold: 4,
            burstWindow: TimeSpan.FromSeconds(25),
            cooldown: TimeSpan.FromSeconds(90),
            escalationWindow: TimeSpan.FromMinutes(5));

        var t0 = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

        // First 3 timeouts stay below threshold
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t0));
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t0.AddSeconds(3)));
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t0.AddSeconds(6)));
        // 4th timeout within 25s triggers SoftFlush
        Assert.Equal(TimeoutRecoveryAction.SoftFlush, tracker.RecordTimeout(t0.AddSeconds(9)));

        // Inside 90s cooldown, another burst does NOT re-trigger
        for (int i = 0; i < 6; i++)
            Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t0.AddSeconds(20 + i)));

        // After cooldown (still within 5m escalation window), a new burst escalates to HardRestart
        var t2 = t0.AddSeconds(110);
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t2));
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t2.AddSeconds(1)));
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t2.AddSeconds(2)));
        Assert.Equal(TimeoutRecoveryAction.HardRestart, tracker.RecordTimeout(t2.AddSeconds(3)));

        // Reset clears escalation memory
        tracker.Reset();
        var t3 = t2.AddSeconds(120);
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t3));
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t3.AddSeconds(1)));
        Assert.Equal(TimeoutRecoveryAction.None, tracker.RecordTimeout(t3.AddSeconds(2)));
        Assert.Equal(TimeoutRecoveryAction.SoftFlush, tracker.RecordTimeout(t3.AddSeconds(3)));
    }

    [Fact]
    public async Task RelaySniHijackDiagnostic_DetectsRealityHopMismatchEmitsSkipDstAddressAndReversesHops()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"AsyaWave_RelaySni_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var snapshot = WorkspaceRepository.CreateStarterWorkspace();
            var relay = snapshot.Groups.First(g => g.Type == ProxyGroupType.Relay);
            var hop1 = snapshot.Nodes.First(n => n.Id == relay.MemberIds[0]);
            var hop2 = snapshot.Nodes.First(n => n.Id == relay.MemberIds[1]);
            hop1.Name = "ASY-JP";
            hop1.Server = "wall-jp.yurin.cc";
            hop1.Port = 46911;
            hop2.Name = "JP-54211";
            hop2.Server = "45.192.242.44";
            hop2.Port = 54211;
            hop2.RawConfig["servername"] = "lovelive-anime.jp";
            hop2.RawConfig["reality-opts"] = new Dictionary<string, object?>
            {
                ["public-key"] = "test-pub",
                ["short-id"] = "abcd"
            };

            var compiled = MihomoConfigCompiler.Compile(snapshot);
            Assert.False(compiled.HasErrors);
            Assert.Contains("skip-dst-address:", compiled.Yaml);
            Assert.Contains("45.192.242.44/32", compiled.Yaml);

            var risk = MihomoConfigCompiler.InspectRelaySniHijackRisk(snapshot, relay.Id);
            Assert.NotNull(risk);
            Assert.Equal("ASY-JP", risk!.Hop1Name);
            Assert.Equal("JP-54211", risk.Hop2Name);
            Assert.Equal("45.192.242.44:54211", risk.Hop2Endpoint);
            Assert.Equal("lovelive-anime.jp", risk.CamouflageSni);
            Assert.True(risk.IsReality);

            var matched = MihomoConfigCompiler.MatchRelayHopTimeoutInLog(
                snapshot,
                "time=\"2026-12-07T23:27:50+08:00\" level=warning msg=\"[TCP] dial JP 127.0.0.1:53592(zen.exe) --> gemini.google.com:443 error: 45.192.242.44:54211 connect error: context deadline exceeded\"");
            Assert.NotNull(matched);
            Assert.Equal(relay.Id, matched!.GroupId);

            using var vm = new MainViewModel(tempDir);
            var starterRelay = vm.CurrentSnapshotForTest.Groups.First(g => g.Type == ProxyGroupType.Relay);
            var originalOrder = starterRelay.MemberIds.ToArray();
            Assert.True(originalOrder.Length >= 2);

            await vm.ReverseRelayGroupHopsAsync(starterRelay.Id);
            Assert.Equal(originalOrder.Reverse().ToArray(), starterRelay.MemberIds.ToArray());

            vm.Undo();
            var restoredRelay = vm.CurrentSnapshotForTest.Groups.First(g => g.Type == ProxyGroupType.Relay);
            Assert.Equal(originalOrder, restoredRelay.MemberIds.ToArray());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void CoreServiceValidator_ValidatesSidLoopbackAndPortForCrashCleanup()
    {
        Assert.True(CoreServiceValidator.IsValidWindowsSid("S-1-5-21-59685085-2545589691-1849132005-1001"));
        Assert.False(CoreServiceValidator.IsValidWindowsSid("S-1-5-21-123\\..\\Software"));
        Assert.False(CoreServiceValidator.IsValidWindowsSid("not-a-sid"));
        Assert.False(CoreServiceValidator.IsValidWindowsSid(""));

        Assert.True(CoreServiceValidator.IsLoopbackHost("127.0.0.1"));
        Assert.True(CoreServiceValidator.IsLoopbackHost("localhost"));
        Assert.True(CoreServiceValidator.IsLoopbackHost("::1"));
        Assert.False(CoreServiceValidator.IsLoopbackHost("192.168.1.1"));
        Assert.False(CoreServiceValidator.IsLoopbackHost("example.com"));

        Assert.True(CoreServiceValidator.IsValidPort(7890));
        Assert.False(CoreServiceValidator.IsValidPort(80));
        Assert.False(CoreServiceValidator.IsValidPort(70000));
        Assert.False(CoreServiceValidator.IsValidPort(null));
    }

    [Fact]
    public void NetworkDiagnostics_DialTimeoutFilter_IgnoresDirectRejectAndUdpTimeouts()
    {
        // DIRECT and REJECT timeouts must never trigger proxy/TUN recovery or kick games
        Assert.False(NetworkDiagnostics.IsDialTimeoutLogLine(
            "level=warning msg=\"[TCP] dial DIRECT (match RuleSet/meta-cn) 198.18.0.1:51234(League of Legends.exe) --> 113.96.1.1:443 error: i/o timeout\""));
        Assert.False(NetworkDiagnostics.IsDialTimeoutLogLine(
            "level=warning msg=\"[TCP] dial REJECT 198.18.0.1:51235 --> ads.example.com:443 error: context deadline exceeded\""));

        // UDP game/STUN/QUIC timeouts must never trigger global recovery
        Assert.False(NetworkDiagnostics.IsDialTimeoutLogLine(
            "level=warning msg=\"[UDP] dial HK 198.18.0.1:51236(League of Legends.exe) --> 1.2.3.4:5000 error: i/o timeout\""));

        // Real TCP proxy timeouts still match and extract the failing outbound name
        var proxyTimeout = "time=\"2026-12-12T02:01:28+08:00\" level=warning msg=\"[TCP] dial JP (match RuleSet/meta-google) 127.0.0.1:63559(zen.exe) --> www.google.com:443 error: context deadline exceeded\"";
        Assert.True(NetworkDiagnostics.IsDialTimeoutLogLine(proxyTimeout));
        Assert.True(NetworkDiagnostics.TryExtractDialTimeoutProxy(proxyTimeout, out var proxyName));
        Assert.Equal("JP", proxyName);
    }

    [Fact]
    public void Compile_SuspendTunForGameMode_DisablesTunWithoutMutatingPersistedStack()
    {
        var snapshot = WorkspaceRepository.CreateStarterWorkspace();
        snapshot.Settings.TunStack = "mixed";
        snapshot.Settings.TunStrictRoute = true;

        var suspended = MihomoConfigCompiler.Compile(snapshot, suspendTun: true);
        Assert.False(suspended.HasErrors);
        Assert.Contains("tun:\n  enable: false", suspended.Yaml.Replace("\r\n", "\n"));
        Assert.Equal("mixed", snapshot.Settings.TunStack);
        Assert.True(snapshot.Settings.TunStrictRoute);

        var restored = MihomoConfigCompiler.Compile(snapshot, suspendTun: false);
        Assert.False(restored.HasErrors);
        Assert.Contains("tun:\n  enable: true", restored.Yaml.Replace("\r\n", "\n"));
        Assert.Contains("stack: mixed", restored.Yaml);
    }

    [Fact]
    public void GameModeDetector_And_StateTracker_HandlesLolDetectionHysteresisAndManualSuppress()
    {
        // Always-on launchers/trays must NOT trigger Game Mode by default
        Assert.Null(GameModeDetector.MatchRunningGameProcess(
            ["wegame", "ACE-Tray", "QQ", "zen"],
            GameModeDetector.DefaultGameProcessNames));

        // Matches LOL client/game regardless of .exe suffix or casing
        Assert.Equal(
            "LeagueClient.exe",
            GameModeDetector.MatchRunningGameProcess(["wegame", "leagueclient", "ACE-Tray"], GameModeDetector.DefaultGameProcessNames));
        Assert.Equal(
            "League of Legends.exe",
            GameModeDetector.MatchRunningGameProcess(["League of Legends"], GameModeDetector.DefaultGameProcessNames));

        var tracker = new GameModeStateTracker(exitGracePeriod: TimeSpan.FromSeconds(15));
        var t0 = new DateTimeOffset(2026, 12, 12, 2, 0, 0, TimeSpan.Zero);

        // Enters immediately on LOL lobby launch
        var e1 = tracker.Evaluate("LeagueClient.exe", t0);
        Assert.True(e1.IsActive);
        Assert.True(e1.EnteredNow);
        Assert.False(e1.ExitedNow);
        Assert.Equal("LeagueClient.exe", e1.ActiveProcessName);

        // Seamless handoff to in-game executable without exiting
        var e2 = tracker.Evaluate("League of Legends.exe", t0.AddSeconds(10));
        Assert.True(e2.IsActive);
        Assert.False(e2.EnteredNow);
        Assert.False(e2.ExitedNow);
        Assert.Equal("League of Legends.exe", e2.ActiveProcessName);

        // Brief 10s absence stays inside 15s grace period (no TUN flapping between matches)
        var e3 = tracker.Evaluate(null, t0.AddSeconds(20));
        Assert.True(e3.IsActive);
        Assert.False(e3.ExitedNow);

        // After 15s continuous absence, exits cleanly
        var e4 = tracker.Evaluate(null, t0.AddSeconds(26));
        Assert.False(e4.IsActive);
        Assert.True(e4.ExitedNow);

        // Re-enter then manually suppress: stays suppressed while game still runs
        var e5 = tracker.Evaluate("LeagueClient.exe", t0.AddSeconds(40));
        Assert.True(e5.EnteredNow);
        tracker.SuppressUntilAllExit(t0.AddSeconds(42));
        var e6 = tracker.Evaluate("LeagueClient.exe", t0.AddSeconds(46));
        Assert.False(e6.IsActive);

        // Once game closes past grace period, auto-detection arms again for next session
        tracker.Evaluate(null, t0.AddSeconds(65));
        var e7 = tracker.Evaluate("LeagueClient.exe", t0.AddSeconds(70));
        Assert.True(e7.IsActive);
        Assert.True(e7.EnteredNow);
    }

    [Fact]
    public async Task MainViewModel_AutoGameMode_AndLolBypassPreset_AndTrayTooltip_WorkCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"AsyaWave_GameMode_{Guid.NewGuid():N}");
        try
        {
            using var vm = new MainViewModel(tempDir);
            Assert.True(vm.AutoGameModeEnabled);
            Assert.True(vm.GameModePauseTun);
            Assert.Contains("LeagueClient.exe", vm.GameModeProcessesText, StringComparison.OrdinalIgnoreCase);

            // Built-in game bypass preset includes LOL, WeGame, and ACE anti-cheat processes
            vm.AddCommonAccelerators();
            Assert.Contains("League of Legends.exe", vm.BypassProcessesText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("LeagueClient.exe", vm.BypassProcessesText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SGuard64.exe", vm.BypassProcessesText, StringComparison.OrdinalIgnoreCase);

            // Simulate configured TUN + running core, then detect LOL
            vm.CurrentSnapshotForTest.Settings.TunStack = "mixed";
            vm.TunStack = "mixed";
            vm.IsCoreRunning = true;

            var t0 = new DateTimeOffset(2026, 12, 12, 2, 10, 0, TimeSpan.Zero);
            await vm.ProcessGameModeTickForTestAsync(["wegame", "LeagueClient"], t0);
            Assert.True(vm.IsGameModeActive);
            Assert.Equal("LeagueClient.exe", vm.ActiveGameProcessName);
            Assert.True(vm.IsGameModeTunSuspended);
            Assert.Equal("mixed", vm.CurrentSnapshotForTest.Settings.TunStack);
            Assert.Equal("TUN 游戏暂停", vm.HomeTunPillText);

            var gameTip = AsyaWave.Desktop.App.BuildTrayToolTip(true, true, false, 7890, "↑ 1.0 KB/s", "↓ 2.0 KB/s", isGameModeActive: true, isGameModeTunSuspended: true);
            Assert.Contains("游戏模式", gameTip);
            Assert.Contains("TUN 已暂停", gameTip);
            Assert.True(gameTip.Length <= 127);

            // Exit game and wait past 15s grace period -> restores TUN cleanly
            await vm.ProcessGameModeTickForTestAsync(["wegame"], t0.AddSeconds(20));
            Assert.False(vm.IsGameModeActive);
            Assert.False(vm.IsGameModeTunSuspended);
            Assert.Equal("mixed", vm.CurrentSnapshotForTest.Settings.TunStack);

            // Manual exit suppresses re-entry during same session
            await vm.ProcessGameModeTickForTestAsync(["League of Legends"], t0.AddSeconds(30));
            Assert.True(vm.IsGameModeActive);
            Assert.True(vm.IsGameModeTunSuspended);
            await vm.ExitGameModeManuallyAsync();
            Assert.False(vm.IsGameModeActive);
            Assert.False(vm.IsGameModeTunSuspended);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task FateTrigger_S1GameProcessDetection_BypassPreset_AndWorkspaceMigration_Work()
    {
        // Prefer the actual UE5 game binary when both launcher and game client are running
        Assert.Equal(
            "S1Game-Win64-Shipping.exe",
            GameModeDetector.MatchRunningGameProcess(
                ["wegame", "FateTrigger", "S1Game-Win64-Shipping"],
                GameModeDetector.DefaultGameProcessNames));
        Assert.Contains("S1Game-Win64-Shipping.exe", GameModeDetector.DefaultBypassPresetProcessNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("FateTrigger.exe", GameModeDetector.DefaultBypassPresetProcessNames, StringComparer.OrdinalIgnoreCase);

        var tempDir = Path.Combine(Path.GetTempPath(), $"AsyaWave_FateTrigger_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "workspace_v2.db");
            var repo = new WorkspaceRepository(dbPath);
            var legacy = WorkspaceRepository.CreateStarterWorkspace();
            // Simulate an earlier 1.1.11 workspace that only stored FateTrigger.exe
            legacy.Settings.GameModeProcessNames = ["LeagueClient.exe", "FateTrigger.exe"];
            repo.Save(legacy);

            var migrated = repo.LoadOrCreateDefault();
            Assert.NotNull(migrated.Settings.GameModeProcessNames);
            Assert.Contains("S1Game-Win64-Shipping.exe", migrated.Settings.GameModeProcessNames, StringComparer.OrdinalIgnoreCase);
            Assert.True(
                migrated.Settings.GameModeProcessNames.IndexOf("S1Game-Win64-Shipping.exe") <
                migrated.Settings.GameModeProcessNames.IndexOf("FateTrigger.exe"));

            var compiled = MihomoConfigCompiler.Compile(migrated);
            Assert.Contains("+.anticheatexpert.com:", compiled.Yaml);
            Assert.Contains("+.wegame.com:", compiled.Yaml);

            using var vm = new MainViewModel(tempDir);
            vm.CurrentSnapshotForTest.Settings.TunStack = "mixed";
            vm.TunStack = "mixed";
            vm.IsCoreRunning = true;

            var t0 = new DateTimeOffset(2026, 12, 12, 11, 30, 0, TimeSpan.Zero);
            await vm.ProcessGameModeTickForTestAsync(["S1Game-Win64-Shipping"], t0);
            Assert.True(vm.IsGameModeActive);
            Assert.Equal("S1Game-Win64-Shipping.exe", vm.ActiveGameProcessName);
            Assert.True(vm.IsGameModeTunSuspended);
            Assert.Equal("游戏模式 · S1Game-Win64-Shipping", vm.GameModeHomePillText);

            // Game Mode modal: open, add/remove manual process, toggle running process, and close
            vm.OpenGameModeModal();
            Assert.True(vm.IsGameModeModalOpen);
            Assert.Contains("S1Game-Win64-Shipping.exe", vm.GameModeProcessChips, StringComparer.OrdinalIgnoreCase);

            vm.GameModeManualProcessInput = "CustomShooter";
            vm.AddGameModeManualProcess();
            Assert.Equal(string.Empty, vm.GameModeManualProcessInput);
            Assert.Contains("CustomShooter.exe", vm.GameModeProcessChips, StringComparer.OrdinalIgnoreCase);

            vm.RemoveGameModeProcess("CustomShooter.exe");
            Assert.DoesNotContain("CustomShooter.exe", vm.GameModeProcessChips, StringComparer.OrdinalIgnoreCase);

            var sampleProc = new RunningProcessItemViewModel { ProcessName = "DeltaTest.exe", IsBypassed = false };
            vm.ToggleGameModeRunningProcess(sampleProc);
            Assert.Contains("DeltaTest.exe", vm.GameModeProcessChips, StringComparer.OrdinalIgnoreCase);
            vm.ToggleGameModeRunningProcess(sampleProc);
            Assert.DoesNotContain("DeltaTest.exe", vm.GameModeProcessChips, StringComparer.OrdinalIgnoreCase);

            // Connection detail one-click add/remove for Game Mode
            var connVm = new ConnectionItemViewModel(new ConnectionRecord
            {
                Id = "conn-game-1",
                Process = "NewFpsGame.exe",
                Host = "match.example.com",
                DestinationPort = "17819",
                Network = "udp",
                InboundType = "Tun"
            });
            vm.SelectedConnectionDetail = connVm;
            Assert.False(vm.IsSelectedConnectionInGameMode);
            Assert.Equal("+ 加入游戏模式", vm.SelectedConnectionGameModeButtonText);
            vm.ToggleConnectionProcessInGameMode(connVm);
            Assert.True(vm.IsSelectedConnectionInGameMode);
            Assert.Equal("✓ 已在游戏模式", vm.SelectedConnectionGameModeButtonText);
            Assert.Contains("NewFpsGame.exe", vm.GameModeProcessChips, StringComparer.OrdinalIgnoreCase);
            vm.ToggleConnectionProcessInGameMode(connVm);
            Assert.False(vm.IsSelectedConnectionInGameMode);

            vm.CloseAllModals();
            Assert.False(vm.IsGameModeModalOpen);

            vm.AutoGameModeEnabled = false;
            Assert.Equal("游戏模式 关", vm.GameModeHomePillText);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class BlockingSingleThreadSyncContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public BlockingSingleThreadSyncContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (cb, state) in _queue.GetConsumingEnumerable())
                    cb(state);
            })
            {
                IsBackground = true
            };
            _thread.Start();
        }

        public void Post(Action action) => Post(_ => action(), null);
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        public override void Send(SendOrPostCallback d, object? state)
        {
            using var ev = new ManualResetEventSlim(false);
            Post(_ => { try { d(state); } finally { ev.Set(); } }, null);
            ev.Wait();
        }
        public void Dispose() => _queue.CompleteAdding();
    }
}
