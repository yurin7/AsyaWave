using System.Runtime.InteropServices;

namespace AsyaWave.Service;

internal static class WindowsScmHost
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlShutdown = 0x00000005;
    private const uint ServiceControlInterrogate = 0x00000004;
    private const uint ErrorCallNotImplemented = 120;
    private const uint NoError = 0;

    private static string _serviceName = string.Empty;
    private static Func<CancellationToken, Task>? _worker;
    private static IntPtr _statusHandle;
    private static CancellationTokenSource? _cts;
    private static SERVICE_STATUS _status;

    // Keep delegates rooted to prevent GC collection while native SCM holds function pointers
    private static ServiceMainProc? _serviceMainDelegate;
    private static HandlerExProc? _handlerExDelegate;

    public static bool Run(string serviceName, Func<CancellationToken, Task> worker)
    {
        _serviceName = serviceName;
        _worker = worker;
        _serviceMainDelegate = ServiceMain;

        var entries = new SERVICE_TABLE_ENTRY[2];
        entries[0] = new SERVICE_TABLE_ENTRY
        {
            lpServiceName = Marshal.StringToHGlobalUni(serviceName),
            lpServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMainDelegate)
        };
        entries[1] = default;

        try
        {
            return StartServiceCtrlDispatcherW(entries);
        }
        finally
        {
            if (entries[0].lpServiceName != IntPtr.Zero)
                Marshal.FreeHGlobal(entries[0].lpServiceName);
        }
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _handlerExDelegate = HandlerEx;
        _statusHandle = RegisterServiceCtrlHandlerExW(_serviceName, _handlerExDelegate, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;

        _status = new SERVICE_STATUS
        {
            dwServiceType = ServiceWin32OwnProcess,
            dwCurrentState = ServiceStartPending,
            dwControlsAccepted = 0,
            dwWaitHint = 5000
        };
        SetServiceStatus(_statusHandle, ref _status);

        _cts = new CancellationTokenSource();
        var task = _worker?.Invoke(_cts.Token) ?? Task.CompletedTask;

        _status.dwCurrentState = ServiceRunning;
        _status.dwControlsAccepted = ServiceAcceptStop | ServiceAcceptShutdown;
        _status.dwWaitHint = 0;
        SetServiceStatus(_statusHandle, ref _status);

        try
        {
            task.GetAwaiter().GetResult();
        }
        catch
        {
            // Exit cleanly to STOPPED
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }

        _status.dwCurrentState = ServiceStopped;
        _status.dwControlsAccepted = 0;
        _status.dwWaitHint = 0;
        SetServiceStatus(_statusHandle, ref _status);
    }

    private static uint HandlerEx(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext)
    {
        switch (dwControl)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                _status.dwCurrentState = ServiceStopPending;
                _status.dwControlsAccepted = 0;
                _status.dwWaitHint = 5000;
                if (_statusHandle != IntPtr.Zero)
                    SetServiceStatus(_statusHandle, ref _status);
                try { _cts?.Cancel(); } catch { /* ignore */ }
                return NoError;

            case ServiceControlInterrogate:
                return NoError;

            default:
                return ErrorCallNotImplemented;
        }
    }

    private delegate void ServiceMainProc(uint dwArgc, IntPtr lpszArgv);
    private delegate uint HandlerExProc(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRY[] lpServiceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(
        string lpServiceName,
        HandlerExProc lpHandlerProc,
        IntPtr lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_TABLE_ENTRY
    {
        public IntPtr lpServiceName;
        public IntPtr lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }
}
