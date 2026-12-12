using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace AsyaWave.Core.Mihomo;

/// <summary>
/// Inspects Windows network interfaces and Mihomo runtime logs to verify real TUN state
/// and detect competing VPN/TUN adapters (such as sing-box or Clash) that hijack routes.
/// </summary>
public static class NetworkDiagnostics
{
    private const int ErrorInsufficientBuffer = 122;

    private static readonly string[] CompetingTunKeywords =
    [
        "wintun",
        "sing-tun",
        "singbox",
        "mihomo",
        "clash",
        "flclash",
        "v2ray",
        "nekobox",
        "hiddify",
        "utun",
        "uu-tun",
        "uunet",
        "leigod",
        "xunyou",
        "qiyou"
    ];

    public static bool IsTunAdapterUp(string deviceName = "AsyaWave")
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (IsMatchingTunAdapter(ni, deviceName))
                    return true;
            }
        }
        catch
        {
            // Ignore restricted network enumeration failures
        }
        return false;
    }

    public static bool HasIpv4TakeoverRoute(
        IEnumerable<(uint Destination, uint Mask, uint InterfaceIndex)> routes,
        uint targetInterfaceIndex)
    {
        const uint halfDefaultMask = 0x00000080u; // 128.0.0.0 in network byte order
        bool hasLowHalf = false;
        bool hasHighHalf = false;

        foreach (var (dest, mask, ifIndex) in routes)
        {
            if (ifIndex != targetInterfaceIndex)
                continue;

            if (dest == 0u && mask == 0u)
                return true;

            if (dest == 0u && mask == halfDefaultMask)
                hasLowHalf = true;
            else if (dest == halfDefaultMask && mask == halfDefaultMask)
                hasHighHalf = true;

            if (hasLowHalf && hasHighHalf)
                return true;
        }

        return false;
    }

    public static bool HasTunTakeoverRoute(string deviceName = "AsyaWave")
    {
        List<uint> matchingIndices = [];
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (!IsMatchingTunAdapter(ni, deviceName)) continue;

                try
                {
                    int ifIndex = ni.GetIPProperties().GetIPv4Properties().Index;
                    if (ifIndex > 0)
                        matchingIndices.Add((uint)ifIndex);
                }
                catch
                {
                    // Adapter may be initializing IPv4 properties
                }
            }
        }
        catch
        {
            return false;
        }

        if (matchingIndices.Count == 0)
            return false;

        if (!OperatingSystem.IsWindows())
            return true;

        if (!TryGetWindowsIpv4Routes(out var routes))
            return IsTunAdapterUp(deviceName);

        foreach (var ifIndex in matchingIndices)
        {
            if (HasIpv4TakeoverRoute(routes, ifIndex))
                return true;
        }

        return false;
    }

    private static bool IsMatchingTunAdapter(NetworkInterface ni, string deviceName) =>
        ni.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase) ||
        ni.Description.Contains(deviceName, StringComparison.OrdinalIgnoreCase);

    private static bool TryGetWindowsIpv4Routes(out List<(uint Destination, uint Mask, uint InterfaceIndex)> routes)
    {
        routes = [];
        int size = 0;
        int ret = GetIpForwardTable(IntPtr.Zero, ref size, bOrder: false);
        if (ret != ErrorInsufficientBuffer && ret != 0)
            return false;
        if (size < sizeof(int))
            return false;

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            ret = GetIpForwardTable(buffer, ref size, bOrder: false);
            if (ret != 0)
                return false;

            int count = Marshal.ReadInt32(buffer);
            if (count < 0)
                return false;

            int rowSize = Marshal.SizeOf<MIB_IPFORWARDROW>();
            long requiredBytes = sizeof(int) + (long)count * rowSize;
            if (requiredBytes > size)
                return false;

            IntPtr rowPtr = IntPtr.Add(buffer, sizeof(int));
            routes.Capacity = count;
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MIB_IPFORWARDROW>(rowPtr);
                routes.Add((row.dwForwardDest, row.dwForwardMask, row.dwForwardIfIndex));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern int GetIpForwardTable(
        IntPtr pIpForwardTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPFORWARDROW
    {
        public uint dwForwardDest;
        public uint dwForwardMask;
        public uint dwForwardPolicy;
        public uint dwForwardNextHop;
        public uint dwForwardIfIndex;
        public uint dwForwardType;
        public uint dwForwardProto;
        public uint dwForwardAge;
        public uint dwForwardNextHopAS;
        public uint dwForwardMetric1;
        public uint dwForwardMetric2;
        public uint dwForwardMetric3;
        public uint dwForwardMetric4;
        public uint dwForwardMetric5;
    }

    public static List<string> DetectCompetingTunAdapters(string ownDeviceName = "AsyaWave")
    {
        var results = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.Name.Equals(ownDeviceName, StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains(ownDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool matches = CompetingTunKeywords.Any(kw =>
                    ni.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains(kw, StringComparison.OrdinalIgnoreCase));

                if (matches)
                    results.Add(ni.Name);
            }
        }
        catch
        {
            // Ignore enumeration failure
        }
        return results;
    }

    public static bool DetectTunErrorInLogs(IEnumerable<string> logLines, out string errorSummary)
    {
        foreach (var line in logLines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            bool isErrLevel = line.Contains("level=error", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("level=fatal", StringComparison.OrdinalIgnoreCase) ||
                              line.Contains("[ERR]", StringComparison.OrdinalIgnoreCase);

            if (line.Contains("start tun listening error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("tun listening error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("create wintun", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed to create tun", StringComparison.OrdinalIgnoreCase) ||
                (isErrLevel && line.Contains("tun", StringComparison.OrdinalIgnoreCase) &&
                 line.Contains("error", StringComparison.OrdinalIgnoreCase)))
            {
                errorSummary = line.Trim();
                return true;
            }
        }

        errorSummary = string.Empty;
        return false;
    }

    private static readonly string[] VirtualAdapterIgnoreKeywords =
    [
        "meta tunnel",
        "wintun",
        "vmware",
        "virtualbox",
        "vethernet",
        "hyper-v",
        "bluetooth",
        "loopback",
        "teredo",
        "isatap",
        "tailscale",
        "wireguard",
        "zerotier",
        "tap-windows"
    ];

    /// <summary>
    /// Builds a deterministic signature of currently UP physical IPv4 adapters (interface ID + IPv4 + default gateway).
    /// Excludes AsyaWave TUN and virtual/loopback adapters so TUN startup/teardown never triggers false network-change reloads.
    /// </summary>
    public static string GetPhysicalNetworkSignature(string ownDeviceName = "AsyaWave")
    {
        var entries = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (IsMatchingTunAdapter(ni, ownDeviceName)) continue;

                bool isVirtual = VirtualAdapterIgnoreKeywords.Any(kw =>
                    ni.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains(kw, StringComparison.OrdinalIgnoreCase));
                if (isVirtual) continue;

                var props = ni.GetIPProperties();
                var gateways = props.GatewayAddresses
                    .Select(g => g.Address)
                    .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.Any.Equals(a))
                    .Select(a => a.ToString())
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToList();
                if (gateways.Count == 0) continue;

                var ips = props.UnicastAddresses
                    .Select(u => u.Address)
                    .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a))
                    .Select(a => a.ToString())
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToList();
                if (ips.Count == 0) continue;

                entries.Add($"{ni.Id}:{string.Join(",", ips)}->{string.Join(",", gateways)}");
            }
        }
        catch
        {
            return string.Empty;
        }

        entries.Sort(StringComparer.Ordinal);
        return string.Join("|", entries);
    }

    public static bool TryExtractDialTimeoutProxy(string? line, out string proxyName)
    {
        proxyName = string.Empty;
        if (string.IsNullOrWhiteSpace(line)) return false;

        int idx = line.IndexOf("dial ", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        bool isTimeout =
            line.Contains("context deadline exceeded", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("connectex: A connection attempt failed", StringComparison.OrdinalIgnoreCase);
        if (!isTimeout) return false;

        var afterDial = line[(idx + 5)..].TrimStart();
        if (afterDial.Length == 0) return false;

        int end = 0;
        while (end < afterDial.Length && !char.IsWhiteSpace(afterDial[end]) && afterDial[end] != '(')
            end++;

        if (end <= 0) return false;
        proxyName = afterDial[..end].Trim();
        return proxyName.Length > 0;
    }

    public static bool IsDialTimeoutLogLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;

        // UDP probe / game / STUN timeouts are expected and must never trigger proxy connection resets
        if (line.Contains("[UDP]", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryExtractDialTimeoutProxy(line, out var proxyName))
            return false;

        // DIRECT / REJECT timeouts indicate an unreachable target host or ISP endpoint, not a stalled proxy tunnel
        if (proxyName.Equals("DIRECT", StringComparison.OrdinalIgnoreCase) ||
            proxyName.Equals("REJECT", StringComparison.OrdinalIgnoreCase) ||
            proxyName.Equals("REJECT-DROP", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }
}

public enum TimeoutRecoveryAction
{
    None,
    SoftFlush,
    HardRestart
}

/// <summary>
/// Sliding-window watchdog that detects bursts of proxy dial timeouts (e.g. after long idle/standby/NAT drop)
/// and escalates from a lightweight cache+socket flush to a full TUN/core restart with strict cooldown protection.
/// </summary>
public sealed class DialTimeoutRecoveryTracker
{
    private readonly Queue<DateTimeOffset> _recentTimeouts = new();
    private readonly int _burstThreshold;
    private readonly TimeSpan _burstWindow;
    private readonly TimeSpan _cooldown;
    private readonly TimeSpan _escalationWindow;
    private DateTimeOffset _lastRecoveryUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSoftFlushUtc = DateTimeOffset.MinValue;

    public DialTimeoutRecoveryTracker(
        int burstThreshold = 6,
        TimeSpan? burstWindow = null,
        TimeSpan? cooldown = null,
        TimeSpan? escalationWindow = null)
    {
        _burstThreshold = Math.Max(2, burstThreshold);
        _burstWindow = burstWindow ?? TimeSpan.FromSeconds(25);
        _cooldown = cooldown ?? TimeSpan.FromSeconds(90);
        _escalationWindow = escalationWindow ?? TimeSpan.FromMinutes(5);
    }

    public TimeoutRecoveryAction RecordTimeout(DateTimeOffset utcNow)
    {
        while (_recentTimeouts.Count > 0 && utcNow - _recentTimeouts.Peek() > _burstWindow)
            _recentTimeouts.Dequeue();

        _recentTimeouts.Enqueue(utcNow);

        if (_recentTimeouts.Count < _burstThreshold)
            return TimeoutRecoveryAction.None;

        if (_lastRecoveryUtc != DateTimeOffset.MinValue && utcNow - _lastRecoveryUtc < _cooldown)
            return TimeoutRecoveryAction.None;

        _recentTimeouts.Clear();
        _lastRecoveryUtc = utcNow;

        if (_lastSoftFlushUtc != DateTimeOffset.MinValue && utcNow - _lastSoftFlushUtc <= _escalationWindow)
        {
            _lastSoftFlushUtc = DateTimeOffset.MinValue;
            return TimeoutRecoveryAction.HardRestart;
        }

        _lastSoftFlushUtc = utcNow;
        return TimeoutRecoveryAction.SoftFlush;
    }

    public void Reset()
    {
        _recentTimeouts.Clear();
        _lastRecoveryUtc = DateTimeOffset.MinValue;
        _lastSoftFlushUtc = DateTimeOffset.MinValue;
    }
}
