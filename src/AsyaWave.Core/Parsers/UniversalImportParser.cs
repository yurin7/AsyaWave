using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using AsyaWave.Core.Models;
using YamlDotNet.Serialization;

namespace AsyaWave.Core.Parsers;

public sealed class ImportParseResult
{
    public List<ProxyNode> Nodes { get; } = [];
    public List<string> DetectedSubscriptionUrls { get; } = [];
    public List<string> DetectedRuleSetUrls { get; } = [];
    public List<string> Warnings { get; } = [];
}

public static class UniversalImportParser
{
    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder().Build();

    public static ImportParseResult ParseText(string rawInput, string? subscriptionId = null)
    {
        var result = new ImportParseResult();
        if (string.IsNullOrWhiteSpace(rawInput))
            return result;

        var trimmed = rawInput.Trim();

        // 1. Check if entire input is Clash/Mihomo YAML with a "proxies:" section
        if (LooksLikeClashYaml(trimmed))
        {
            TryParseClashYaml(trimmed, subscriptionId, result);
            if (result.Nodes.Count > 0)
                return result;
        }

        // 2. Check if entire input is a Base64-encoded subscription blob (single-line or MIME-wrapped multi-line)
        if (!trimmed.Contains("://") && TryDecodeBase64Flexible(trimmed, out var decoded) && decoded.Contains("://"))
        {
            trimmed = decoded;
        }

        // 3. Parse line-by-line (handles mixed multi-protocol dumps, links, and URLs)
        var lines = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            try
            {
                if (line.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseVless(line, subscriptionId), result);
                else if (line.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseVmess(line, subscriptionId), result);
                else if (line.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseTrojan(line, subscriptionId), result);
                else if (line.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseShadowsocks(line, subscriptionId), result);
                else if (line.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseHysteria2(line, subscriptionId), result);
                else if (line.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseTuic(line, subscriptionId), result);
                else if (line.StartsWith("wireguard://", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("wg://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseWireGuard(line, subscriptionId), result);
                else if (line.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("socks://", StringComparison.OrdinalIgnoreCase))
                    AddIfValid(ParseSocks5(line, subscriptionId), result);
                else if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    if (LooksLikeRuleSetUrl(line))
                        result.DetectedRuleSetUrls.Add(line);
                    else
                        result.DetectedSubscriptionUrls.Add(line);
                }
                else
                {
                    result.Warnings.Add($"未识别的条目: {Truncate(line, 48)}");
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"解析失败 ({Truncate(line, 36)}): {ex.Message}");
            }
        }

        return result;
    }

    public static ProxyNode CreateManualNode(
        string name,
        ProxyProtocol protocol,
        string server,
        int port,
        string credential,
        string? sni = null,
        string? cipher = null,
        string? network = null,
        string? wsPath = null,
        bool tls = true,
        bool skipCertVerify = false)
    {
        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = ProtocolToMihomoType(protocol),
            ["server"] = server.Trim(),
            ["port"] = port,
            ["udp"] = true
        };

        switch (protocol)
        {
            case ProxyProtocol.Vless:
                cfg["uuid"] = credential.Trim();
                if (tls) cfg["tls"] = true;
                if (!string.IsNullOrWhiteSpace(sni)) cfg["servername"] = sni.Trim();
                break;
            case ProxyProtocol.Vmess:
                cfg["uuid"] = credential.Trim();
                cfg["alterId"] = 0;
                cfg["cipher"] = string.IsNullOrWhiteSpace(cipher) ? "auto" : cipher.Trim();
                if (tls) cfg["tls"] = true;
                if (!string.IsNullOrWhiteSpace(sni)) cfg["servername"] = sni.Trim();
                break;
            case ProxyProtocol.Trojan:
                cfg["password"] = credential.Trim();
                if (!string.IsNullOrWhiteSpace(sni)) cfg["sni"] = sni.Trim();
                break;
            case ProxyProtocol.Shadowsocks:
                cfg["cipher"] = string.IsNullOrWhiteSpace(cipher) ? "aes-256-gcm" : cipher.Trim();
                cfg["password"] = credential.Trim();
                break;
            case ProxyProtocol.Hysteria2:
                cfg["password"] = credential.Trim();
                if (!string.IsNullOrWhiteSpace(sni)) cfg["sni"] = sni.Trim();
                break;
            case ProxyProtocol.Tuic:
                var split = credential.Split(':', 2);
                cfg["uuid"] = split[0].Trim();
                if (split.Length > 1) cfg["password"] = split[1].Trim();
                if (!string.IsNullOrWhiteSpace(sni)) cfg["sni"] = sni.Trim();
                cfg["congestion-controller"] = "bbr";
                break;
            case ProxyProtocol.WireGuard:
                cfg["private-key"] = credential.Trim();
                break;
            case ProxyProtocol.Socks5:
            case ProxyProtocol.Http:
                if (!string.IsNullOrWhiteSpace(credential))
                {
                    var up = credential.Split(':', 2);
                    cfg["username"] = up[0].Trim();
                    if (up.Length > 1) cfg["password"] = up[1].Trim();
                }
                if (tls) cfg["tls"] = true;
                break;
        }

        if (skipCertVerify) cfg["skip-cert-verify"] = true;

        var net = (network ?? "tcp").Trim().ToLowerInvariant();
        if (net is "ws" or "grpc" or "h2")
        {
            var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(wsPath))
            {
                q["path"] = wsPath.Trim();
                q["serviceName"] = wsPath.Trim();
            }
            if (!string.IsNullOrWhiteSpace(sni)) q["host"] = sni.Trim();
            ApplyTransport(cfg, net, q);
        }

        var node = new ProxyNode
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"{protocol}-{server.Trim()}" : name.Trim(),
            Protocol = protocol,
            Server = server.Trim(),
            Port = Math.Clamp(port, 1, 65535),
            Fingerprint = ComputeFingerprint(protocol, server, port, credential),
            RawConfig = cfg
        };
        ApplyGeoMetadata(node);
        return node;
    }

    /// <summary>
    /// Updates editable basic fields on an existing node while preserving advanced YAML fields
    /// (such as reality-opts, flow, client-fingerprint, alpn, obfs, plugin-opts, and custom ws-opts headers)
    /// when the protocol stays unchanged.
    /// </summary>
    public static void UpdateNodePreservingAdvancedConfig(
        ProxyNode existing,
        string name,
        ProxyProtocol protocol,
        string server,
        int port,
        string credential,
        string? sni = null,
        string? cipher = null,
        string? network = null,
        string? wsPath = null,
        bool tls = true,
        bool skipCertVerify = false)
    {
        var trimmedServer = server.Trim();
        int clampedPort = Math.Clamp(port, 1, 65535);
        var trimmedName = string.IsNullOrWhiteSpace(name) ? $"{protocol}-{trimmedServer}" : name.Trim();

        if (existing.Protocol != protocol)
        {
            var rebuilt = CreateManualNode(
                trimmedName, protocol, trimmedServer, clampedPort, credential,
                sni, cipher, network, wsPath, tls, skipCertVerify);
            existing.Name = rebuilt.Name;
            existing.Protocol = rebuilt.Protocol;
            existing.Server = rebuilt.Server;
            existing.Port = rebuilt.Port;
            existing.Fingerprint = rebuilt.Fingerprint;
            existing.RawConfig = rebuilt.RawConfig;
            existing.IsSample = false;
            ApplyGeoMetadata(existing);
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            return;
        }

        var cfg = new Dictionary<string, object?>(existing.RawConfig, StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = ProtocolToMihomoType(protocol),
            ["server"] = trimmedServer,
            ["port"] = clampedPort
        };
        if (!cfg.ContainsKey("udp"))
            cfg["udp"] = true;

        var trimmedCred = credential.Trim();
        var trimmedSni = sni?.Trim();

        switch (protocol)
        {
            case ProxyProtocol.Vless:
                cfg["uuid"] = trimmedCred;
                if (tls) cfg["tls"] = true; else cfg.Remove("tls");
                if (!string.IsNullOrEmpty(trimmedSni)) cfg["servername"] = trimmedSni;
                else { cfg.Remove("servername"); cfg.Remove("sni"); }
                break;

            case ProxyProtocol.Vmess:
                cfg["uuid"] = trimmedCred;
                cfg["cipher"] = string.IsNullOrWhiteSpace(cipher) ? "auto" : cipher.Trim();
                if (tls) cfg["tls"] = true; else cfg.Remove("tls");
                if (!string.IsNullOrEmpty(trimmedSni)) cfg["servername"] = trimmedSni;
                else { cfg.Remove("servername"); cfg.Remove("sni"); }
                break;

            case ProxyProtocol.Trojan:
            case ProxyProtocol.Hysteria2:
                cfg["password"] = trimmedCred;
                if (!string.IsNullOrEmpty(trimmedSni)) cfg["sni"] = trimmedSni;
                else cfg.Remove("sni");
                break;

            case ProxyProtocol.Shadowsocks:
                cfg["cipher"] = string.IsNullOrWhiteSpace(cipher) ? "aes-256-gcm" : cipher.Trim();
                cfg["password"] = trimmedCred;
                break;

            case ProxyProtocol.Tuic:
            {
                var split = trimmedCred.Split(':', 2);
                cfg["uuid"] = split[0].Trim();
                if (split.Length > 1 && !string.IsNullOrEmpty(split[1].Trim())) cfg["password"] = split[1].Trim();
                else cfg.Remove("password");
                if (!string.IsNullOrEmpty(trimmedSni)) cfg["sni"] = trimmedSni;
                else cfg.Remove("sni");
                break;
            }

            case ProxyProtocol.WireGuard:
                cfg["private-key"] = trimmedCred;
                break;

            case ProxyProtocol.Socks5:
            case ProxyProtocol.Http:
                if (!string.IsNullOrEmpty(trimmedCred))
                {
                    var up = trimmedCred.Split(':', 2);
                    cfg["username"] = up[0].Trim();
                    if (up.Length > 1) cfg["password"] = up[1].Trim();
                    else cfg.Remove("password");
                }
                else
                {
                    cfg.Remove("username");
                    cfg.Remove("password");
                }
                if (tls) cfg["tls"] = true; else cfg.Remove("tls");
                break;
        }

        if (skipCertVerify) cfg["skip-cert-verify"] = true;
        else cfg.Remove("skip-cert-verify");

        var net = (network ?? "tcp").Trim().ToLowerInvariant();
        var trimmedPath = wsPath?.Trim();
        if (net is "" or "tcp")
        {
            cfg.Remove("network");
            cfg.Remove("ws-opts");
            cfg.Remove("grpc-opts");
            cfg.Remove("h2-opts");
        }
        else if (net == "ws")
        {
            cfg["network"] = "ws";
            cfg.Remove("grpc-opts");
            cfg.Remove("h2-opts");
            var wsOpts = cfg.GetValueOrDefault("ws-opts") is IDictionary<string, object?> existingWs
                ? new Dictionary<string, object?>(existingWs, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(trimmedPath)) wsOpts["path"] = trimmedPath;
            else wsOpts.Remove("path");
            if (wsOpts.Count > 0) cfg["ws-opts"] = wsOpts;
            else cfg.Remove("ws-opts");
        }
        else if (net == "grpc")
        {
            cfg["network"] = "grpc";
            cfg.Remove("ws-opts");
            cfg.Remove("h2-opts");
            var grpcOpts = cfg.GetValueOrDefault("grpc-opts") is IDictionary<string, object?> existingGrpc
                ? new Dictionary<string, object?>(existingGrpc, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(trimmedPath)) grpcOpts["grpc-service-name"] = trimmedPath;
            else grpcOpts.Remove("grpc-service-name");
            if (grpcOpts.Count > 0) cfg["grpc-opts"] = grpcOpts;
            else cfg.Remove("grpc-opts");
        }
        else if (net == "h2")
        {
            cfg["network"] = "h2";
            cfg.Remove("ws-opts");
            cfg.Remove("grpc-opts");
            var h2Opts = cfg.GetValueOrDefault("h2-opts") is IDictionary<string, object?> existingH2
                ? new Dictionary<string, object?>(existingH2, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(trimmedPath)) h2Opts["path"] = trimmedPath;
            else h2Opts.Remove("path");
            if (h2Opts.Count > 0) cfg["h2-opts"] = h2Opts;
            else cfg.Remove("h2-opts");
        }

        string fpInput = trimmedCred;
        if (protocol == ProxyProtocol.Vless)
        {
            var pbk = cfg.GetValueOrDefault("reality-opts") is IDictionary<string, object?> rOpts &&
                      rOpts.TryGetValue("public-key", out var pbkVal)
                ? pbkVal?.ToString()
                : null;
            fpInput = $"{trimmedCred}|{pbk}";
        }
        else if (protocol == ProxyProtocol.Shadowsocks)
        {
            fpInput = $"{cfg.GetValueOrDefault("cipher")}:{trimmedCred}";
        }
        else if (protocol == ProxyProtocol.Tuic)
        {
            var split = trimmedCred.Split(':', 2);
            fpInput = $"{split[0].Trim()}:{(split.Length > 1 ? split[1].Trim() : string.Empty)}";
        }

        existing.Name = trimmedName;
        existing.Server = trimmedServer;
        existing.Port = clampedPort;
        existing.Fingerprint = ComputeFingerprint(protocol, trimmedServer, clampedPort, fpInput);
        existing.RawConfig = cfg;
        existing.IsSample = false;
        ApplyGeoMetadata(existing);
        existing.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public static string ProtocolToMihomoType(ProxyProtocol protocol) => protocol switch
    {
        ProxyProtocol.Vless => "vless",
        ProxyProtocol.Vmess => "vmess",
        ProxyProtocol.Trojan => "trojan",
        ProxyProtocol.Shadowsocks => "ss",
        ProxyProtocol.Hysteria2 => "hysteria2",
        ProxyProtocol.Tuic => "tuic",
        ProxyProtocol.WireGuard => "wireguard",
        ProxyProtocol.Socks5 => "socks5",
        ProxyProtocol.Http => "http",
        _ => "vless"
    };

    public static string ComputeFingerprint(ProxyProtocol protocol, string server, int port, string credential)
    {
        var canonical = $"{protocol}|{server.Trim().ToLowerInvariant()}|{port}|{credential.Trim()}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public static void ApplyGeoMetadata(ProxyNode node)
    {
        var geo = RegionGeoCatalog.Resolve(node.Name, node.Server);
        node.RegionCode = geo.RegionCode;
        node.CityLabel = geo.CityLabel;
        node.UtcOffsetHours = geo.UtcOffsetHours;
        node.Latitude = geo.Latitude;
        node.Longitude = geo.Longitude;
    }

    private static void AddIfValid(ProxyNode? node, ImportParseResult result)
    {
        if (node is null) return;
        ApplyGeoMetadata(node);
        result.Nodes.Add(node);
    }

    private static ProxyNode ParseVless(string line, string? subscriptionId)
    {
        var uri = new Uri(line);
        var q = ParseQuery(uri.Query);
        var uuid = Uri.UnescapeDataString(uri.UserInfo);
        var host = uri.IdnHost;
        var port = uri.Port > 0 ? uri.Port : 443;
        var name = DecodeFragment(uri.Fragment, $"VLESS-{host}");

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "vless",
            ["server"] = host,
            ["port"] = port,
            ["uuid"] = uuid,
            ["udp"] = true
        };

        var security = GetQ(q, "security");
        if (security is "tls" or "reality")
            cfg["tls"] = true;

        var sni = GetQ(q, "sni") ?? GetQ(q, "servername");
        if (!string.IsNullOrEmpty(sni)) cfg["servername"] = sni;
        if (GetQ(q, "flow") is { Length: > 0 } flow) cfg["flow"] = flow;
        if (GetQ(q, "fp") is { Length: > 0 } fp) cfg["client-fingerprint"] = fp;
        else if (string.Equals(security, "reality", StringComparison.OrdinalIgnoreCase)) cfg["client-fingerprint"] = "chrome";
        if (GetBoolQ(q, "allowInsecure") || GetBoolQ(q, "insecure")) cfg["skip-cert-verify"] = true;
        if (GetQ(q, "alpn") is { Length: > 0 } alpn)
            cfg["alpn"] = alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        if (string.Equals(security, "reality", StringComparison.OrdinalIgnoreCase))
        {
            var reality = new Dictionary<string, object?>();
            if (GetQ(q, "pbk") is { Length: > 0 } pbk) reality["public-key"] = pbk;
            if (GetQ(q, "sid") is { Length: > 0 } sid) reality["short-id"] = sid;
            if (reality.Count > 0) cfg["reality-opts"] = reality;
        }

        ApplyTransport(cfg, GetQ(q, "type") ?? "tcp", q);

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Vless,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Vless, host, port, $"{uuid}|{GetQ(q, "pbk")}"),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseVmess(string line, string? subscriptionId)
    {
        var payload = line["vmess://".Length..].Trim();
        if (!TryDecodeBase64Flexible(payload, out var json))
            throw new FormatException("无效的 VMess Base64 载荷");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var host = GetJsonString(root, "add") ?? throw new FormatException("缺少 server(add)");
        var port = GetJsonInt(root, "port", 443);
        var uuid = GetJsonString(root, "id") ?? string.Empty;
        var alterId = GetJsonInt(root, "aid", 0);
        var cipher = GetJsonString(root, "scy") ?? "auto";
        var name = GetJsonString(root, "ps");
        if (string.IsNullOrWhiteSpace(name)) name = $"VMess-{host}";

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "vmess",
            ["server"] = host,
            ["port"] = port,
            ["uuid"] = uuid,
            ["alterId"] = alterId,
            ["cipher"] = cipher,
            ["udp"] = true
        };

        var tls = GetJsonString(root, "tls");
        if (string.Equals(tls, "tls", StringComparison.OrdinalIgnoreCase))
            cfg["tls"] = true;

        if (GetJsonString(root, "sni") is { Length: > 0 } sni) cfg["servername"] = sni;
        if (GetJsonString(root, "fp") is { Length: > 0 } fp) cfg["client-fingerprint"] = fp;
        var allowIns = GetJsonString(root, "allowInsecure");
        if (allowIns == "1" || string.Equals(allowIns, "true", StringComparison.OrdinalIgnoreCase))
            cfg["skip-cert-verify"] = true;
        if (GetJsonString(root, "alpn") is { Length: > 0 } vmessAlpn)
            cfg["alpn"] = vmessAlpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        var net = GetJsonString(root, "net") ?? "tcp";
        var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (GetJsonString(root, "host") is { Length: > 0 } wsHost) q["host"] = wsHost;
        if (GetJsonString(root, "path") is { Length: > 0 } wsPath)
        {
            q["path"] = wsPath;
            q["serviceName"] = wsPath;
        }
        ApplyTransport(cfg, net, q);

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Vmess,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Vmess, host, port, uuid),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseTrojan(string line, string? subscriptionId)
    {
        var uri = new Uri(line);
        var q = ParseQuery(uri.Query);
        var password = Uri.UnescapeDataString(uri.UserInfo);
        var host = uri.IdnHost;
        var port = uri.Port > 0 ? uri.Port : 443;
        var name = DecodeFragment(uri.Fragment, $"Trojan-{host}");

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "trojan",
            ["server"] = host,
            ["port"] = port,
            ["password"] = password,
            ["udp"] = true
        };

        if (GetQ(q, "sni") is { Length: > 0 } sni) cfg["sni"] = sni;
        if (GetQ(q, "fp") is { Length: > 0 } fp) cfg["client-fingerprint"] = fp;
        if (GetBoolQ(q, "allowInsecure") || GetBoolQ(q, "insecure")) cfg["skip-cert-verify"] = true;
        if (GetQ(q, "alpn") is { Length: > 0 } alpn)
            cfg["alpn"] = alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        ApplyTransport(cfg, GetQ(q, "type") ?? "tcp", q);

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Trojan,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Trojan, host, port, password),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseShadowsocks(string line, string? subscriptionId)
    {
        string rest = line["ss://".Length..];
        string name = string.Empty;
        int hashIdx = rest.IndexOf('#');
        if (hashIdx >= 0)
        {
            name = DecodeFragment(rest[hashIdx..], string.Empty);
            rest = rest[..hashIdx];
        }

        string queryStr = string.Empty;
        int qIdx = rest.IndexOf('?');
        if (qIdx >= 0)
        {
            queryStr = rest[qIdx..];
            rest = rest[..qIdx];
        }

        string method, password, host;
        int port;

        if (rest.Contains('@'))
        {
            var atIdx = rest.LastIndexOf('@');
            var userPart = rest[..atIdx];
            var hostPort = rest[(atIdx + 1)..];
            userPart = !userPart.Contains(':') && TryDecodeBase64Flexible(userPart, out var decodedUser)
                ? decodedUser
                : Uri.UnescapeDataString(userPart);

            var colonIdx = userPart.IndexOf(':');
            if (colonIdx < 0) throw new FormatException("SS 认证信息缺少冒号");
            method = userPart[..colonIdx];
            password = userPart[(colonIdx + 1)..];
            (host, port) = SplitHostPort(hostPort, 8388);
        }
        else
        {
            if (!TryDecodeBase64Flexible(rest, out var fullDecoded))
                throw new FormatException("无效的 SS Base64 链接");
            var atIdx = fullDecoded.LastIndexOf('@');
            if (atIdx < 0) throw new FormatException("SS 链接缺少 @");
            var userPart = fullDecoded[..atIdx];
            var hostPort = fullDecoded[(atIdx + 1)..];
            var colonIdx = userPart.IndexOf(':');
            if (colonIdx < 0) throw new FormatException("SS 认证信息缺少冒号");
            method = userPart[..colonIdx];
            password = userPart[(colonIdx + 1)..];
            (host, port) = SplitHostPort(hostPort, 8388);
        }

        if (string.IsNullOrWhiteSpace(name)) name = $"SS-{host}";

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "ss",
            ["server"] = host,
            ["port"] = port,
            ["cipher"] = method,
            ["password"] = password,
            ["udp"] = true
        };

        if (!string.IsNullOrEmpty(queryStr))
        {
            var q = ParseQuery(queryStr);
            if (GetQ(q, "plugin") is { Length: > 0 } pluginRaw)
            {
                var parts = pluginRaw.Split(';', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    var pName = parts[0].Equals("obfs-local", StringComparison.OrdinalIgnoreCase) ? "obfs" : parts[0];
                    cfg["plugin"] = pName;
                    var opts = new Dictionary<string, object?>();
                    foreach (var kv in parts.Skip(1))
                    {
                        var eq = kv.IndexOf('=');
                        if (eq > 0)
                        {
                            var k = kv[..eq] == "obfs" ? "mode" : (kv[..eq] == "obfs-host" ? "host" : kv[..eq]);
                            opts[k] = kv[(eq + 1)..];
                        }
                    }
                    if (opts.Count > 0) cfg["plugin-opts"] = opts;
                }
            }
        }

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Shadowsocks,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Shadowsocks, host, port, $"{method}:{password}"),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseHysteria2(string line, string? subscriptionId)
    {
        var normalized = line.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
            ? "hysteria2://" + line["hy2://".Length..]
            : line;
        var uri = new Uri(normalized);
        var q = ParseQuery(uri.Query);
        var password = Uri.UnescapeDataString(uri.UserInfo);
        var host = uri.IdnHost;
        var port = uri.Port > 0 ? uri.Port : 443;
        var name = DecodeFragment(uri.Fragment, $"HY2-{host}");

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "hysteria2",
            ["server"] = host,
            ["port"] = port,
            ["password"] = password
        };

        if (GetQ(q, "sni") is { Length: > 0 } sni) cfg["sni"] = sni;
        if (GetBoolQ(q, "insecure") || GetBoolQ(q, "allowInsecure")) cfg["skip-cert-verify"] = true;
        if (GetQ(q, "obfs") is { Length: > 0 } obfs && !obfs.Equals("none", StringComparison.OrdinalIgnoreCase))
            cfg["obfs"] = obfs;
        if (GetQ(q, "obfs-password") is { Length: > 0 } obfsPass) cfg["obfs-password"] = obfsPass;
        if (GetQ(q, "alpn") is { Length: > 0 } alpn)
            cfg["alpn"] = alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (GetQ(q, "upmbps") is { Length: > 0 } up) cfg["up"] = $"{up} Mbps";
        if (GetQ(q, "downmbps") is { Length: > 0 } down) cfg["down"] = $"{down} Mbps";

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Hysteria2,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Hysteria2, host, port, password),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseTuic(string line, string? subscriptionId)
    {
        var uri = new Uri(line);
        var q = ParseQuery(uri.Query);
        var userInfo = Uri.UnescapeDataString(uri.UserInfo);
        var split = userInfo.Split(':', 2);
        var uuid = split[0];
        var password = split.Length > 1 ? split[1] : string.Empty;
        var host = uri.IdnHost;
        var port = uri.Port > 0 ? uri.Port : 443;
        var name = DecodeFragment(uri.Fragment, $"TUIC-{host}");

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "tuic",
            ["server"] = host,
            ["port"] = port,
            ["uuid"] = uuid,
            ["password"] = password,
            ["udp"] = true
        };

        if (GetQ(q, "sni") is { Length: > 0 } sni) cfg["sni"] = sni;
        if (GetQ(q, "congestion_control") is { Length: > 0 } cc) cfg["congestion-controller"] = cc;
        if (GetQ(q, "udp_relay_mode") is { Length: > 0 } urm) cfg["udp-relay-mode"] = urm;
        if (GetBoolQ(q, "allow_insecure") || GetBoolQ(q, "insecure")) cfg["skip-cert-verify"] = true;
        if (GetQ(q, "alpn") is { Length: > 0 } alpn)
            cfg["alpn"] = alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Tuic,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Tuic, host, port, $"{uuid}:{password}"),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseWireGuard(string line, string? subscriptionId)
    {
        var normalized = line.StartsWith("wg://", StringComparison.OrdinalIgnoreCase)
            ? "wireguard://" + line["wg://".Length..]
            : line;
        var uri = new Uri(normalized);
        var q = ParseQuery(uri.Query);
        var privateKey = Uri.UnescapeDataString(uri.UserInfo);
        var host = uri.IdnHost;
        var port = uri.Port > 0 ? uri.Port : 51820;
        var name = DecodeFragment(uri.Fragment, $"WG-{host}");

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "wireguard",
            ["server"] = host,
            ["port"] = port,
            ["private-key"] = privateKey,
            ["udp"] = true
        };

        if (GetQ(q, "publickey") is { Length: > 0 } pk) cfg["public-key"] = pk;
        if (GetQ(q, "address") is { Length: > 0 } addr)
        {
            foreach (var ip in addr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cleanIp = ip.Split('/')[0];
                if (cleanIp.Contains(':')) cfg["ipv6"] = cleanIp;
                else cfg["ip"] = cleanIp;
            }
        }
        if (int.TryParse(GetQ(q, "mtu"), out var mtu) && mtu > 0) cfg["mtu"] = mtu;

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.WireGuard,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.WireGuard, host, port, privateKey),
            RawConfig = cfg
        };
    }

    private static ProxyNode ParseSocks5(string line, string? subscriptionId)
    {
        var uri = new Uri(line);
        var host = uri.IdnHost;
        var port = uri.Port > 0 ? uri.Port : 1080;
        var name = DecodeFragment(uri.Fragment, $"SOCKS5-{host}");

        var cfg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "socks5",
            ["server"] = host,
            ["port"] = port,
            ["udp"] = true
        };

        string cred = string.Empty;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var decoded = Uri.UnescapeDataString(uri.UserInfo);
            var parts = decoded.Split(':', 2);
            cfg["username"] = parts[0];
            if (parts.Length > 1) cfg["password"] = parts[1];
            cred = decoded;
        }

        return new ProxyNode
        {
            Name = name,
            Protocol = ProxyProtocol.Socks5,
            Server = host,
            Port = port,
            SubscriptionId = subscriptionId,
            Fingerprint = ComputeFingerprint(ProxyProtocol.Socks5, host, port, cred),
            RawConfig = cfg
        };
    }

    private static void TryParseClashYaml(string yaml, string? subscriptionId, ImportParseResult result)
    {
        try
        {
            var obj = YamlDeserializer.Deserialize<Dictionary<object, object?>>(yaml);
            if (obj is null) return;

            object? proxiesObj = null;
            foreach (var kv in obj)
            {
                if (string.Equals(kv.Key?.ToString(), "proxies", StringComparison.OrdinalIgnoreCase))
                {
                    proxiesObj = kv.Value;
                    break;
                }
            }

            if (proxiesObj is not IList<object> proxyList) return;

            foreach (var item in proxyList)
            {
                if (item is not IDictionary<object, object?> map) continue;
                var cfg = NormalizeYamlDictionary(map);
                var name = cfg.GetValueOrDefault("name")?.ToString() ?? "YAML-Node";
                var typeStr = cfg.GetValueOrDefault("type")?.ToString()?.ToLowerInvariant() ?? "vless";
                var server = cfg.GetValueOrDefault("server")?.ToString() ?? string.Empty;
                int port = int.TryParse(cfg.GetValueOrDefault("port")?.ToString(), out var p) ? p : 443;
                if (string.IsNullOrWhiteSpace(server)) continue;

                ProxyProtocol? protocol = typeStr switch
                {
                    "vless" => ProxyProtocol.Vless,
                    "vmess" => ProxyProtocol.Vmess,
                    "trojan" => ProxyProtocol.Trojan,
                    "ss" => ProxyProtocol.Shadowsocks,
                    "hysteria2" or "hy2" => ProxyProtocol.Hysteria2,
                    "tuic" => ProxyProtocol.Tuic,
                    "wireguard" => ProxyProtocol.WireGuard,
                    "socks5" => ProxyProtocol.Socks5,
                    "http" => ProxyProtocol.Http,
                    _ => null
                };
                if (protocol is null)
                {
                    result.Warnings.Add($"已跳过暂不支持的协议节点 ({name}: {typeStr})");
                    continue;
                }

                var cred = cfg.GetValueOrDefault("uuid")?.ToString()
                           ?? cfg.GetValueOrDefault("password")?.ToString()
                           ?? cfg.GetValueOrDefault("private-key")?.ToString()
                           ?? string.Empty;

                cfg.Remove("name");
                var node = new ProxyNode
                {
                    Name = name,
                    Protocol = protocol.Value,
                    Server = server,
                    Port = port,
                    SubscriptionId = subscriptionId,
                    Fingerprint = ComputeFingerprint(protocol.Value, server, port, cred),
                    RawConfig = cfg
                };
                AddIfValid(node, result);
            }
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"Clash YAML 解析异常: {ex.Message}");
        }
    }

    private static readonly HashSet<string> StringOnlyYamlKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "type", "server", "uuid", "password", "cipher", "sni", "servername",
        "network", "flow", "client-fingerprint", "private-key", "public-key", "pre-shared-key",
        "short-id", "obfs", "obfs-password", "username", "path", "host", "grpc-service-name",
        "service-name", "mode", "fingerprint", "pinSHA256", "plugin",
        "congestion-controller", "udp-relay-mode", "dialer-proxy", "ip", "ipv6"
    };

    private static Dictionary<string, object?> NormalizeYamlDictionary(IDictionary<object, object?> source)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in source)
        {
            var key = kv.Key?.ToString();
            if (string.IsNullOrEmpty(key)) continue;
            dict[key] = NormalizeYamlValue(kv.Value, key);
        }
        return dict;
    }

    private static object? NormalizeYamlValue(object? val, string? key = null) => val switch
    {
        IDictionary<object, object?> subMap => NormalizeYamlDictionary(subMap),
        IList<object> list => list.Select(item => NormalizeYamlValue(item)).ToList(),
        string s when key is not null && StringOnlyYamlKeys.Contains(key) => s,
        string s when int.TryParse(s, out var i) && s.Length < 10 && !(s.Length > 1 && s[0] == '0') => i,
        string s when bool.TryParse(s, out var b) => b,
        _ => val
    };

    private static void ApplyTransport(Dictionary<string, object?> cfg, string network, Dictionary<string, string> q)
    {
        var net = network.ToLowerInvariant();
        if (net is "tcp" or "") return;

        cfg["network"] = net;
        if (net == "ws")
        {
            var ws = new Dictionary<string, object?>();
            if (GetQ(q, "path") is { Length: > 0 } path) ws["path"] = path;
            if (GetQ(q, "host") is { Length: > 0 } h)
                ws["headers"] = new Dictionary<string, object?> { ["Host"] = h };
            if (ws.Count > 0) cfg["ws-opts"] = ws;
        }
        else if (net == "grpc")
        {
            var grpc = new Dictionary<string, object?>();
            if (GetQ(q, "serviceName") is { Length: > 0 } sn) grpc["grpc-service-name"] = sn;
            if (grpc.Count > 0) cfg["grpc-opts"] = grpc;
        }
        else if (net == "h2")
        {
            var h2 = new Dictionary<string, object?>();
            if (GetQ(q, "path") is { Length: > 0 } path) h2["path"] = path;
            if (GetQ(q, "host") is { Length: > 0 } h) h2["host"] = new List<string> { h };
            if (h2.Count > 0) cfg["h2-opts"] = h2;
        }
    }

    private static bool LooksLikeClashYaml(string text) =>
        text.Contains("proxies:", StringComparison.OrdinalIgnoreCase) &&
        (text.Contains("server:", StringComparison.OrdinalIgnoreCase) || text.Contains("proxy-groups:", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeRuleSetUrl(string url)
    {
        var lower = url.ToLowerInvariant();
        return lower.EndsWith(".mrs") || lower.EndsWith(".list") || lower.Contains("/rules/") || lower.Contains("rule-set") || lower.Contains("ruleset");
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parsed = HttpUtility.ParseQueryString(query);
        foreach (string? key in parsed.AllKeys)
        {
            if (key is not null && parsed[key] is { } val)
                dict[key] = val;
        }
        return dict;
    }

    private static string? GetQ(Dictionary<string, string> q, string key) =>
        q.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

    private static bool GetBoolQ(Dictionary<string, string> q, string key) =>
        q.TryGetValue(key, out var val) && (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase));

    private static string DecodeFragment(string fragment, string fallback)
    {
        if (string.IsNullOrWhiteSpace(fragment)) return fallback;
        var clean = fragment.TrimStart('#');
        try { clean = Uri.UnescapeDataString(clean); } catch { /* keep raw */ }
        return string.IsNullOrWhiteSpace(clean) ? fallback : clean.Trim();
    }

    private static (string Host, int Port) SplitHostPort(string hostPort, int defaultPort)
    {
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']');
            if (close <= 1)
                throw new FormatException("无效的 IPv6 地址格式");

            var host = hostPort[1..close];
            var portPart = close + 2 <= hostPort.Length && hostPort[close + 1] == ':'
                ? hostPort[(close + 2)..]
                : "";
            return (host, int.TryParse(portPart, out var p) ? p : defaultPort);
        }
        var colon = hostPort.LastIndexOf(':');
        if (colon < 0) return (hostPort, defaultPort);
        return (hostPort[..colon], int.TryParse(hostPort[(colon + 1)..], out var port) ? port : defaultPort);
    }

    private static bool TryDecodeBase64Flexible(string input, out string decoded)
    {
        decoded = string.Empty;
        try
        {
            var compact = new string(input.Where(c => !char.IsWhiteSpace(c)).ToArray());
            var s = compact.Replace('-', '+').Replace('_', '/');
            int mod = s.Length % 4;
            if (mod > 0) s = s.PadRight(s.Length + (4 - mod), '=');
            var bytes = Convert.FromBase64String(s);
            decoded = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? GetJsonString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return null;
        return val.ValueKind == JsonValueKind.String ? val.GetString() : val.ToString();
    }

    private static int GetJsonInt(JsonElement el, string prop, int fallback)
    {
        if (!el.TryGetProperty(prop, out var val)) return fallback;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)) return n;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var p)) return p;
        return fallback;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
