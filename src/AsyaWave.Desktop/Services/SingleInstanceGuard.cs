using System.Security.Cryptography;
using System.Text;

namespace AsyaWave.Desktop.Services;

internal static class SingleInstanceGuard
{
    private const string DefaultMutexName = @"Local\AsyaWave.SingleInstance.Mutex";
    private const string DefaultEventName = @"Local\AsyaWave.SingleInstance.ShowEvent";

    private static Mutex? _mutex;
    private static EventWaitHandle? _showEvent;
    private static Thread? _listenerThread;
    private static volatile bool _stopping;

    private static (string MutexName, string EventName) ResolveNames(string? scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
            return (DefaultMutexName, DefaultEventName);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopeKey)))[..12];
        return ($"{DefaultMutexName}.{hash}", $"{DefaultEventName}.{hash}");
    }

    public static bool AcquireOrSignalExisting(bool waitForExit, string? scopeKey = null)
    {
        var (mutexName, eventName) = ResolveNames(scopeKey);
        bool createdNew = false;
        var deadline = waitForExit ? DateTime.UtcNow.AddSeconds(3) : DateTime.UtcNow;

        while (true)
        {
            _mutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
            if (createdNew)
                break;

            if (DateTime.UtcNow < deadline)
            {
                _mutex.Dispose();
                _mutex = null;
                Thread.Sleep(150);
                continue;
            }

            try
            {
                if (EventWaitHandle.TryOpenExisting(eventName, out var existingEvent))
                {
                    using (existingEvent)
                        existingEvent.Set();
                }
            }
            catch
            {
                // Best effort wake-up
            }

            _mutex.Dispose();
            _mutex = null;
            return false;
        }

        _stopping = false;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        return true;
    }

    public static void StartListening(Action onActivateRequested)
    {
        if (_showEvent is null || _listenerThread is not null) return;

        _listenerThread = new Thread(() =>
        {
            while (!_stopping && _showEvent is not null)
            {
                try
                {
                    if (_showEvent.WaitOne())
                    {
                        if (_stopping) break;
                        onActivateRequested();
                    }
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "AsyaWave.SingleInstanceListener"
        };
        _listenerThread.Start();
    }

    public static void Release()
    {
        _stopping = true;
        try { _showEvent?.Set(); } catch { /* ignore */ }
        try { _showEvent?.Dispose(); } catch { /* ignore */ }
        _showEvent = null;

        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { /* ignore */ }
            try { _mutex.Dispose(); } catch { /* ignore */ }
            _mutex = null;
        }
    }
}
