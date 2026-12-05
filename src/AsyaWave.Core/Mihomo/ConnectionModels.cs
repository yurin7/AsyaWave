using System.Text.Json;
using System.Text.RegularExpressions;

namespace AsyaWave.Core.Mihomo;

public enum ConnectionFilterScope
{
    All,
    Process,
    Rule,
    HostIp
}

public enum ConnectionSortMode
{
    Newest,
    DownloadDesc,
    UploadDesc,
    SpeedDesc
}

public sealed record ConnectionRecord
{
    public string Id { get; init; } = string.Empty;
    public string Process { get; init; } = string.Empty;
    public string ProcessPath { get; init; } = string.Empty;
    public string Network { get; init; } = "TCP";
    public string InboundType { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public string SniffHost { get; init; } = string.Empty;
    public string DestinationIp { get; init; } = string.Empty;
    public string DestinationPort { get; init; } = string.Empty;
    public string SourceIp { get; init; } = string.Empty;
    public string SourcePort { get; init; } = string.Empty;
    public string DnsMode { get; init; } = string.Empty;
    public string Rule { get; init; } = string.Empty;
    public string RulePayload { get; init; } = string.Empty;
    public IReadOnlyList<string> Chains { get; init; } = [];
    public long UploadBytes { get; init; }
    public long DownloadBytes { get; init; }
    public long UploadSpeedBytesPerSec { get; init; }
    public long DownloadSpeedBytesPerSec { get; init; }
    public DateTimeOffset StartTime { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ClosedAt { get; init; }
    public bool IsClosed { get; init; }

    public bool IsInner =>
        string.Equals(InboundType, "Inner", StringComparison.OrdinalIgnoreCase);

    public string DisplayHost =>
        !string.IsNullOrWhiteSpace(Host) ? Host :
        !string.IsNullOrWhiteSpace(SniffHost) ? SniffHost :
        DestinationIp;

    public string TargetEndpoint =>
        string.IsNullOrWhiteSpace(DestinationPort) ? DisplayHost : $"{DisplayHost}:{DestinationPort}";

    public string DisplayProcess =>
        !string.IsNullOrWhiteSpace(Process) ? Process :
        !string.IsNullOrWhiteSpace(ProcessPath) ? Path.GetFileName(ProcessPath) :
        IsInner ? "内核内部 (Mihomo)" :
        "未知进程";

    public string DisplayRule =>
        !string.IsNullOrWhiteSpace(RulePayload) ? $"{Rule} · {RulePayload}" :
        !string.IsNullOrWhiteSpace(Rule) ? Rule :
        IsInner ? "内部连接 (INNER)" :
        "MATCH";

    public string ChainDisplay =>
        Chains.Count > 0 ? string.Join(" → ", Chains) : "DIRECT";
}

public sealed record ConnectionsSnapshot(
    long DownloadTotal,
    long UploadTotal,
    IReadOnlyList<ConnectionRecord> Connections);

public sealed record ConnectionFilterCriteria(
    string Query,
    ConnectionFilterScope Scope = ConnectionFilterScope.All,
    string ProcessFilter = "",
    string RuleFilter = "",
    bool CaseSensitive = false,
    bool ExactMatch = false,
    bool UseRegex = false);

public static class ConnectionFilterEngine
{
    public static ConnectionsSnapshot ParseSnapshotJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ConnectionsSnapshot(0, 0, []);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            long downloadTotal = root.TryGetProperty("downloadTotal", out var dl) && dl.TryGetInt64(out var dlv) ? dlv : 0;
            long uploadTotal = root.TryGetProperty("uploadTotal", out var ul) && ul.TryGetInt64(out var ulv) ? ulv : 0;

            var list = new List<ConnectionRecord>();
            if (root.TryGetProperty("connections", out var connsEl) && connsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in connsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    var id = GetStr(item, "id");
                    long upload = item.TryGetProperty("upload", out var u) && u.TryGetInt64(out var uv) ? uv : 0;
                    long download = item.TryGetProperty("download", out var d) && d.TryGetInt64(out var dv) ? dv : 0;
                    var rule = GetStr(item, "rule");
                    var rulePayload = GetStr(item, "rulePayload");

                    var startTime = DateTimeOffset.UtcNow;
                    if (item.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(st.GetString(), out var parsedStart))
                    {
                        startTime = parsedStart;
                    }

                    var chains = new List<string>();
                    if (item.TryGetProperty("chains", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in chEl.EnumerateArray())
                        {
                            var val = c.GetString();
                            if (!string.IsNullOrWhiteSpace(val))
                                chains.Add(val);
                        }
                        // Mihomo reports chains from exit node -> entry group; reverse so UI shows entry -> exit
                        chains.Reverse();
                    }

                    string network = "TCP", inboundType = string.Empty, sourceIp = string.Empty, destIp = string.Empty;
                    string sourcePort = string.Empty, destPort = string.Empty, host = string.Empty, sniffHost = string.Empty;
                    string dnsMode = string.Empty, process = string.Empty, processPath = string.Empty;

                    if (item.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                    {
                        network = GetStr(meta, "network", "TCP").ToUpperInvariant();
                        inboundType = GetStr(meta, "type");
                        sourceIp = GetStr(meta, "sourceIP");
                        destIp = GetStr(meta, "destinationIP");
                        sourcePort = GetStr(meta, "sourcePort");
                        destPort = GetStr(meta, "destinationPort");
                        host = GetStr(meta, "host");
                        sniffHost = GetStr(meta, "sniffHost");
                        dnsMode = GetStr(meta, "dnsMode");
                        process = GetStr(meta, "process");
                        processPath = GetStr(meta, "processPath");
                    }

                    list.Add(new ConnectionRecord
                    {
                        Id = id,
                        Process = process,
                        ProcessPath = processPath,
                        Network = network,
                        InboundType = inboundType,
                        Host = host,
                        SniffHost = sniffHost,
                        DestinationIp = destIp,
                        DestinationPort = destPort,
                        SourceIp = sourceIp,
                        SourcePort = sourcePort,
                        DnsMode = dnsMode,
                        Rule = rule,
                        RulePayload = rulePayload,
                        Chains = chains,
                        UploadBytes = upload,
                        DownloadBytes = download,
                        StartTime = startTime
                    });
                }
            }

            return new ConnectionsSnapshot(downloadTotal, uploadTotal, list);
        }
        catch (JsonException)
        {
            return new ConnectionsSnapshot(0, 0, []);
        }
    }

    public static List<ConnectionRecord> Apply(
        IEnumerable<ConnectionRecord> source,
        ConnectionFilterCriteria criteria,
        ConnectionSortMode sortMode,
        out string? regexError)
    {
        regexError = null;
        var query = (criteria.Query ?? string.Empty).Trim();
        Regex? regex = null;

        if (!string.IsNullOrEmpty(query) && criteria.UseRegex)
        {
            try
            {
                var pattern = criteria.ExactMatch ? $"^(?:{query})$" : query;
                var opts = RegexOptions.CultureInvariant | (criteria.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                regex = new Regex(pattern, opts, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex)
            {
                regexError = ex.Message;
                return [];
            }
        }

        var cmp = criteria.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var results = new List<ConnectionRecord>();

        foreach (var conn in source)
        {
            if (!string.IsNullOrWhiteSpace(criteria.ProcessFilter) &&
                !string.Equals(conn.DisplayProcess, criteria.ProcessFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(criteria.RuleFilter) &&
                !string.Equals(conn.DisplayRule, criteria.RuleFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(query) && !MatchesQuery(conn, query, criteria.Scope, criteria.ExactMatch, regex, cmp))
                continue;

            results.Add(conn);
        }

        return sortMode switch
        {
            ConnectionSortMode.DownloadDesc => results.OrderByDescending(c => c.DownloadBytes).ThenByDescending(c => c.StartTime).ToList(),
            ConnectionSortMode.UploadDesc => results.OrderByDescending(c => c.UploadBytes).ThenByDescending(c => c.StartTime).ToList(),
            ConnectionSortMode.SpeedDesc => results.OrderByDescending(c => c.DownloadSpeedBytesPerSec + c.UploadSpeedBytesPerSec).ThenByDescending(c => c.StartTime).ToList(),
            _ => results.OrderByDescending(c => c.StartTime).ToList()
        };
    }

    private static bool MatchesQuery(
        ConnectionRecord conn,
        string query,
        ConnectionFilterScope scope,
        bool exact,
        Regex? regex,
        StringComparison cmp)
    {
        bool MatchField(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (regex is not null) return regex.IsMatch(value);
            return exact ? string.Equals(value, query, cmp) : value.Contains(query, cmp);
        }

        bool matchProcess = scope is ConnectionFilterScope.All or ConnectionFilterScope.Process &&
            (MatchField(conn.DisplayProcess) || MatchField(conn.Process) || MatchField(conn.ProcessPath));
        if (matchProcess) return true;

        bool matchRule = scope is ConnectionFilterScope.All or ConnectionFilterScope.Rule &&
            (MatchField(conn.DisplayRule) || MatchField(conn.Rule) || MatchField(conn.RulePayload) || MatchField(conn.ChainDisplay));
        if (matchRule) return true;

        bool matchHostIp = scope is ConnectionFilterScope.All or ConnectionFilterScope.HostIp &&
            (MatchField(conn.Host) || MatchField(conn.SniffHost) || MatchField(conn.DestinationIp) ||
             MatchField(conn.SourceIp) || MatchField(conn.TargetEndpoint) || MatchField(conn.DestinationPort));
        return matchHostIp;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0.00 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int idx = 0;
        while (value >= 1024.0 && idx < units.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{value:0.00} B" : $"{value:0.00} {units[idx]}";
    }

    private static string GetStr(JsonElement obj, string prop, string fallback = "")
    {
        if (!obj.TryGetProperty(prop, out var el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? fallback,
            JsonValueKind.Number => el.ToString(),
            _ => fallback
        };
    }
}
