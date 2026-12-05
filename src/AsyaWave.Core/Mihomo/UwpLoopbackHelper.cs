using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AsyaWave.Core.Mihomo;

public sealed record UwpAppContainerInfo(
    string Sid,
    string PackageFamilyName,
    string DisplayName,
    bool IsExempt);

/// <summary>
/// Enumerates Windows UWP AppContainers and manages Loopback Exemption rules
/// via FirewallAPI.dll (with CheckNetIsolation.exe fallback for reading exempt SIDs).
/// </summary>
public static partial class UwpLoopbackHelper
{
    private static readonly Regex SidRegex = MySidRegex();

    [GeneratedRegex(@"^S-1-15-2(?:-\d+)+$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MySidRegex();

    public static bool IsValidAppContainerSid(string? sid) =>
        !string.IsNullOrWhiteSpace(sid) && SidRegex.IsMatch(sid.Trim());

    public static HashSet<string> ParseCheckNetIsolationSids(string output)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(output))
            return result;

        foreach (Match m in Regex.Matches(output, @"S-1-15-2(?:-\d+)+", RegexOptions.IgnoreCase))
        {
            if (IsValidAppContainerSid(m.Value))
                result.Add(m.Value.Trim());
        }
        return result;
    }

    public static List<UwpAppContainerInfo> EnumerateAppContainers()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var exemptSids = QueryCurrentExemptSids();
        var list = new List<UwpAppContainerInfo>();
        var seenSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IntPtr arrayPtr = IntPtr.Zero;
        uint count = 0;
        try
        {
            uint ret = NetworkIsolationEnumAppContainers(0, out count, out arrayPtr);
            if (ret != 0 || arrayPtr == IntPtr.Zero || count == 0)
                return list;

            int structSize = Marshal.SizeOf<INET_FIREWALL_APP_CONTAINER>();
            for (uint i = 0; i < count; i++)
            {
                IntPtr itemPtr = IntPtr.Add(arrayPtr, (int)i * structSize);
                var item = Marshal.PtrToStructure<INET_FIREWALL_APP_CONTAINER>(itemPtr);
                if (item.appContainerSid == IntPtr.Zero)
                    continue;

                if (!ConvertSidToStringSidW(item.appContainerSid, out IntPtr sidStrPtr) || sidStrPtr == IntPtr.Zero)
                    continue;

                string? sid;
                try
                {
                    sid = Marshal.PtrToStringUni(sidStrPtr);
                }
                finally
                {
                    LocalFree(sidStrPtr);
                }

                if (!IsValidAppContainerSid(sid) || !seenSids.Add(sid!))
                    continue;

                string pkg = !string.IsNullOrWhiteSpace(item.appContainerName)
                    ? item.appContainerName.Trim()
                    : sid!;
                string display = ResolveDisplayName(item.displayName, pkg);

                list.Add(new UwpAppContainerInfo(
                    Sid: sid!,
                    PackageFamilyName: pkg,
                    DisplayName: display,
                    IsExempt: exemptSids.Contains(sid!)));
            }
        }
        catch
        {
            // Return partial or empty list on restricted hosts
        }
        finally
        {
            if (arrayPtr != IntPtr.Zero)
            {
                try { _ = NetworkIsolationFreeAppContainers(arrayPtr); }
                catch { /* ignore */ }
            }
        }

        return list
            .OrderByDescending(x => x.IsExempt)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static (bool Success, string Message) ApplyExemptSids(IEnumerable<string> sids)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "UWP 回环豁免仅支持 Windows 系统");

        var validSids = sids
            .Where(IsValidAppContainerSid)
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var nativeSids = new List<IntPtr>(validSids.Count);
        try
        {
            foreach (var sidStr in validSids)
            {
                if (!ConvertStringSidToSidW(sidStr, out IntPtr sidPtr) || sidPtr == IntPtr.Zero)
                    continue;
                nativeSids.Add(sidPtr);
            }

            var arr = new SID_AND_ATTRIBUTES[nativeSids.Count];
            for (int i = 0; i < nativeSids.Count; i++)
            {
                arr[i] = new SID_AND_ATTRIBUTES
                {
                    Sid = nativeSids[i],
                    Attributes = 0
                };
            }

            uint ret = NetworkIsolationSetAppContainerConfig((uint)arr.Length, arr);
            if (ret == 0)
                return (true, $"已应用 {arr.Length} 个 UWP 应用回环豁免");

            return (false, $"应用 UWP 回环豁免失败 (Win32 错误码 {ret}，可能需要管理员权限)");
        }
        catch (Exception ex)
        {
            return (false, $"应用 UWP 回环豁免异常: {ex.Message}");
        }
        finally
        {
            foreach (var ptr in nativeSids)
            {
                if (ptr != IntPtr.Zero)
                    LocalFree(ptr);
            }
        }
    }

    private static HashSet<string> QueryCurrentExemptSids()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "CheckNetIsolation.exe",
                Arguments = "LoopbackExempt -s",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is null)
                return [];

            var stdout = proc.StandardOutput.ReadToEnd();
            _ = proc.WaitForExit(3500);
            return ParseCheckNetIsolationSids(stdout);
        }
        catch
        {
            return [];
        }
    }

    private static string ResolveDisplayName(string? rawDisplayName, string packageFamilyName)
    {
        if (!string.IsNullOrWhiteSpace(rawDisplayName))
        {
            var trimmed = rawDisplayName.Trim();
            if (trimmed.StartsWith("@{", StringComparison.Ordinal))
            {
                var sb = new StringBuilder(256);
                if (SHLoadIndirectString(trimmed, sb, (uint)sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                    return sb.ToString().Trim();
            }
            else if (!trimmed.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }

        int underscoreIdx = packageFamilyName.IndexOf('_');
        return underscoreIdx > 0 ? packageFamilyName[..underscoreIdx] : packageFamilyName;
    }

    [DllImport("FirewallAPI.dll", SetLastError = false)]
    private static extern uint NetworkIsolationEnumAppContainers(
        uint Flags,
        out uint pdwNumPublicAppCs,
        out IntPtr ppPublicAppCs);

    [DllImport("FirewallAPI.dll", SetLastError = false)]
    private static extern uint NetworkIsolationFreeAppContainers(IntPtr pPublicAppCs);

    [DllImport("FirewallAPI.dll", SetLastError = false)]
    private static extern uint NetworkIsolationSetAppContainerConfig(
        uint dwNumPublicAppCs,
        [In] SID_AND_ATTRIBUTES[] appContainerSids);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr strSid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr pSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int SHLoadIndirectString(
        string pszSource,
        StringBuilder pszOutBuf,
        uint cchOutBuf,
        IntPtr ppvReserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INET_FIREWALL_AC_CAPABILITIES
    {
        public uint count;
        public IntPtr capabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INET_FIREWALL_AC_BINARIES
    {
        public uint count;
        public IntPtr binaries;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INET_FIREWALL_APP_CONTAINER
    {
        public IntPtr appContainerSid;
        public IntPtr userSid;
        [MarshalAs(UnmanagedType.LPWStr)] public string? appContainerName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? displayName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? description;
        public INET_FIREWALL_AC_CAPABILITIES capabilities;
        public INET_FIREWALL_AC_BINARIES binaries;
        [MarshalAs(UnmanagedType.LPWStr)] public string? workingDirectory;
        [MarshalAs(UnmanagedType.LPWStr)] public string? packageFullName;
    }
}
