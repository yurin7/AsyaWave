using System.Text.Json;
using System.Text.Json.Serialization;
using AsyaWave.Core.Mihomo;
using AsyaWave.Core.Models;
using AsyaWave.Core.Parsers;
using AsyaWave.Core.Presets;
using Microsoft.Data.Sqlite;

namespace AsyaWave.Core.Storage;

public sealed class WorkspaceRepository
{
    private readonly string _dbPath;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public WorkspaceRepository(string dbPath)
    {
        _dbPath = dbPath;
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        EnsureSchema();
    }

    public string DatabasePath => _dbPath;

    public static WorkspaceSnapshot DeepClone(WorkspaceSnapshot snapshot)
    {
        var json = JsonSerializer.Serialize(snapshot, JsonOpts);
        var cloned = JsonSerializer.Deserialize<WorkspaceSnapshot>(json, JsonOpts) ?? new WorkspaceSnapshot();
        NormalizeDeserializedConfig(cloned);
        return cloned;
    }

    private void EnsureSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS workspace_state (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                payload_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS history_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                event_type TEXT NOT NULL,
                summary TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public WorkspaceSnapshot LoadOrCreateDefault()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM workspace_state WHERE id = 1;";
        var json = cmd.ExecuteScalar() as string;

        if (string.IsNullOrWhiteSpace(json))
        {
            var starter = CreateStarterWorkspace();
            Save(starter);
            return starter;
        }

        try
        {
            var snapshot = JsonSerializer.Deserialize<WorkspaceSnapshot>(json, JsonOpts) ?? CreateStarterWorkspace();
            NormalizeDeserializedConfig(snapshot);
            MigrateLegacyWorkspaceDefaults(snapshot);
            EnsureTerminalMatchRule(snapshot);
            return snapshot;
        }
        catch
        {
            var fallback = CreateStarterWorkspace();
            Save(fallback);
            return fallback;
        }
    }

    public void Save(WorkspaceSnapshot snapshot)
    {
        var json = JsonSerializer.Serialize(snapshot, JsonOpts);
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO workspace_state (id, payload_json, updated_at)
            VALUES (1, $json, $now)
            ON CONFLICT(id) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        return conn;
    }

    private static void EnsureTerminalMatchRule(WorkspaceSnapshot snapshot)
    {
        if (!snapshot.Rules.Any(r => r.Kind == RuleKind.Match))
        {
            snapshot.Rules.Add(new RuleChip
            {
                Id = "r-match",
                DisplayName = "所有未匹配流量",
                Kind = RuleKind.Match,
                Value = string.Empty,
                TargetId = snapshot.Settings.DefaultGroupId,
                Priority = 9999
            });
        }
    }

    private static void NormalizeDeserializedConfig(WorkspaceSnapshot snapshot)
    {
        foreach (var node in snapshot.Nodes)
        {
            var clean = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in node.RawConfig)
                clean[kv.Key] = UnwrapJsonElement(kv.Value);
            node.RawConfig = clean;
        }
    }

    private static void MigrateLegacyWorkspaceDefaults(WorkspaceSnapshot snapshot)
    {
        // Legacy configs defaulted `GEOIP,cn,DIRECT` to `no-resolve`, which lets Fake-IP/unmatched CN CDN domains
        // bypass GeoIP and fall through into proxy `MATCH,DEFAULT`. Clearing it keeps domestic video/live streams direct.
        foreach (var rule in snapshot.Rules)
        {
            if (rule.Kind == RuleKind.GeoIp &&
                string.Equals(rule.Value?.Trim(), "cn", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rule.TargetId?.Trim(), "DIRECT", StringComparison.OrdinalIgnoreCase))
            {
                rule.NoResolve = false;
            }
        }

        const string rawMetaPrefix = "https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/meta/geo/geosite/";
        const string fastlyMetaPrefix = "https://fastly.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@meta/geo/geosite/";
        foreach (var rs in snapshot.RuleSets)
        {
            if (!string.IsNullOrWhiteSpace(rs.Url) &&
                rs.Url.StartsWith(rawMetaPrefix, StringComparison.OrdinalIgnoreCase))
            {
                rs.Url = fastlyMetaPrefix + rs.Url[rawMetaPrefix.Length..];
            }
        }

        // Initialize default game-mode watch list once for upgraded workspaces where the property did not exist
        snapshot.Settings.GameModeProcessNames ??= [.. GameModeDetector.DefaultGameProcessNames];

        // Earlier 1.1.11 builds watched FateTrigger.exe without the actual UE5 game binary S1Game-Win64-Shipping.exe
        if (snapshot.Settings.GameModeProcessNames.Any(p =>
                string.Equals(p, "FateTrigger.exe", StringComparison.OrdinalIgnoreCase)) &&
            !snapshot.Settings.GameModeProcessNames.Any(p =>
                string.Equals(p, "S1Game-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)))
        {
            int idx = snapshot.Settings.GameModeProcessNames.FindIndex(p =>
                string.Equals(p, "FateTrigger.exe", StringComparison.OrdinalIgnoreCase));
            snapshot.Settings.GameModeProcessNames.Insert(idx, "S1Game-Win64-Shipping.exe");
        }
    }

    private static object? UnwrapJsonElement(object? val)
    {
        if (val is not JsonElement el) return val;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Number => el.TryGetInt64(out var l) ? (l is >= int.MinValue and <= int.MaxValue ? (int)l : l) : el.GetDouble(),
            JsonValueKind.Array => el.EnumerateArray().Select(e => UnwrapJsonElement(e)).ToList(),
            JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => UnwrapJsonElement(p.Value), StringComparer.OrdinalIgnoreCase),
            _ => el.ToString()
        };
    }

    public static WorkspaceSnapshot CreateStarterWorkspace()
    {
        ProxyNode MakeSampleNode(string id, string name, ProxyProtocol proto, string server, int port, int latency, Dictionary<string, object?> extra)
        {
            var geo = RegionGeoCatalog.Resolve(name, server);
            var cfg = new Dictionary<string, object?>(extra, StringComparer.OrdinalIgnoreCase)
            {
                ["server"] = server,
                ["port"] = port,
                ["udp"] = true
            };
            return new ProxyNode
            {
                Id = id,
                Name = name,
                Protocol = proto,
                Server = server,
                Port = port,
                Fingerprint = UniversalImportParser.ComputeFingerprint(proto, server, port, id),
                RegionCode = geo.RegionCode,
                CityLabel = geo.CityLabel,
                UtcOffsetHours = geo.UtcOffsetHours,
                Latitude = geo.Latitude,
                Longitude = geo.Longitude,
                LatencyMs = latency,
                IsSample = true,
                RawConfig = cfg
            };
        }

        var nHk = MakeSampleNode("n-hk", "香港 · 维多利亚港", ProxyProtocol.Vless, "hk-edge.example.net", 443, 28,
            new() { ["uuid"] = "11111111-2222-3333-4444-555555555555", ["tls"] = true, ["flow"] = "xtls-rprx-vision", ["servername"] = "www.cloudflare.com", ["client-fingerprint"] = "chrome" });

        var nJp = MakeSampleNode("n-jp", "东京 · 涉谷夜色", ProxyProtocol.Hysteria2, "jp-shibuya.example.net", 8443, 54,
            new() { ["password"] = "asya-signal-1986", ["sni"] = "jp.example.net" });

        var nSg = MakeSampleNode("n-sg", "新加坡 · 滨海湾", ProxyProtocol.Tuic, "sg-bay.example.net", 443, 46,
            new() { ["uuid"] = "22222222-3333-4444-5555-666666666666", ["password"] = "signal-sg", ["congestion-controller"] = "bbr" });

        var nUs = MakeSampleNode("n-us", "旧金山 · 金门雾岸", ProxyProtocol.Vmess, "us-sfo.example.net", 443, 148,
            new() { ["uuid"] = "33333333-4444-5555-6666-777777777777", ["alterId"] = 0, ["cipher"] = "auto", ["tls"] = true, ["network"] = "ws" });

        var nIs = MakeSampleNode("n-is", "雷克雅未克 · 极光海岸", ProxyProtocol.Trojan, "is-aurora.example.net", 443, 132,
            new() { ["password"] = "i-love-the-world", ["sni"] = "is-aurora.example.net" });

        // Starter strategy groups mirroring ClashAndroid's intuitive structure + UE Blueprint Relay group!
        var gRelay = new ProxyGroup
        {
            Id = "g-relay",
            Name = "链式代理",
            Type = ProxyGroupType.Relay,
            AccentHex = "#FF5E3A",
            // Ordered hops rendered as UE Blueprint connected nodes: ① 香港 → ② 东京 → ③ 旧金山
            MemberIds = [nHk.Id, nJp.Id, nUs.Id]
        };

        var gAuto = new ProxyGroup
        {
            Id = "g-auto",
            Name = "自动选择",
            Type = ProxyGroupType.UrlTest,
            AccentHex = "#F3B87E",
            AutoIncludeNewNodes = true,
            MemberIds = [nHk.Id, nSg.Id, nJp.Id]
        };

        var gDefault = new ProxyGroup
        {
            Id = "g-default",
            Name = "DEFAULT",
            Type = ProxyGroupType.Select,
            AccentHex = "#F2EDE4",
            MemberIds = [nJp.Id, nHk.Id, nIs.Id, gRelay.Id, gAuto.Id, "DIRECT"],
            SelectedMemberId = gRelay.Id
        };

        // Built-in starter online rule-sets (resolved by stable preset ID)
        static RuleSetSource StarterPreset(string id, int entryCount)
        {
            var rs = RulePresetCatalog.ToRuleSetSource(RulePresetCatalog.OnlinePresets.First(p => p.Id == id));
            rs.EntryCount = entryCount;
            return rs;
        }
        var rsAds = StarterPreset("rs-meta-ads", 114200);
        var rsAi = StarterPreset("rs-meta-ai", 482);
        var rsGh = StarterPreset("rs-meta-github", 216);
        var rsCn = StarterPreset("rs-meta-cn", 92840);

        // Clean 4-zone starter rules
        var rules = new List<RuleChip>
        {
            // Zone 1: Local exact rules
            new() { Id = "r-local-ai", DisplayName = "OpenAI API", Kind = RuleKind.DomainSuffix, Value = "openai.com", TargetId = gRelay.Id, Priority = 10 },
            new() { Id = "r-local-lan", DisplayName = "局域网段", Kind = RuleKind.IpCidr, Value = "192.168.0.0/16", TargetId = "DIRECT", NoResolve = true, Priority = 20 },

            // Zone 2: Online rule-sets (.mrs)
            new() { Id = "r-rs-ads", DisplayName = rsAds.DisplayName, Kind = RuleKind.RuleSet, Value = rsAds.Id, TargetId = "REJECT", Priority = 10 },
            new() { Id = "r-rs-ai", DisplayName = rsAi.DisplayName, Kind = RuleKind.RuleSet, Value = rsAi.Id, TargetId = gRelay.Id, Priority = 20 },
            new() { Id = "r-rs-gh", DisplayName = rsGh.DisplayName, Kind = RuleKind.RuleSet, Value = rsGh.Id, TargetId = gAuto.Id, Priority = 30 },
            new() { Id = "r-rs-cn", DisplayName = rsCn.DisplayName, Kind = RuleKind.RuleSet, Value = rsCn.Id, TargetId = "DIRECT", Priority = 40 },

            // Zone 3: GEO offline rules
            new() { Id = "r-geo-cnip", DisplayName = "中国大陆 IP", Kind = RuleKind.GeoIp, Value = "cn", TargetId = "DIRECT", NoResolve = false, Priority = 10 },

            // Zone 4: Terminal MATCH (always pinned last)
            new() { Id = "r-match", DisplayName = "所有未匹配流量", Kind = RuleKind.Match, Value = string.Empty, TargetId = gDefault.Id, Priority = 9999 }
        };

        return new WorkspaceSnapshot
        {
            Nodes = [nHk, nJp, nSg, nUs, nIs],
            Groups = [gDefault, gRelay, gAuto],
            RuleSets = [rsAds, rsAi, rsGh, rsCn],
            Rules = rules,
            Settings = new AppSettings
            {
                DefaultGroupId = gDefault.Id,
                GameModeProcessNames = [.. GameModeDetector.DefaultGameProcessNames]
            }
        };
    }
}
