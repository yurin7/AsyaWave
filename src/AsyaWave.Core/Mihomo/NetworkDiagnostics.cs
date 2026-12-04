using System.Net.NetworkInformation;

namespace AsyaWave.Core.Mihomo;

/// <summary>
/// Inspects Windows network interfaces and Mihomo runtime logs to verify real TUN state
/// and detect competing VPN/TUN adapters (such as sing-box or Clash) that hijack routes.
/// </summary>
public static class NetworkDiagnostics
{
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
        "utun"
    ];

    public static bool IsTunAdapterUp(string deviceName = "AsyaWave")
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains(deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore restricted network enumeration failures
        }
        return false;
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
