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
}
