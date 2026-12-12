using System.Diagnostics;

namespace AsyaWave.Core.Mihomo;

public readonly record struct GameModeEvaluation(
    bool IsActive,
    string? ActiveProcessName,
    bool EnteredNow,
    bool ExitedNow);

/// <summary>
/// Detects running competitive / anti-cheat game processes without opening cross-process handles
/// (avoiding kernel anti-cheat ObRegisterCallbacks conflicts such as Tencent ACE / SGuard) and
/// manages enter/exit hysteresis for Automatic Game Mode.
/// </summary>
public static class GameModeDetector
{
    /// <summary>
    /// Games that actively run during gameplay/lobby (intentionally excludes always-on launchers like WeGame.exe
    /// or background tray helpers like ACE-Tray.exe so Game Mode turns off cleanly after closing the game).
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultGameProcessNames =
    [
        "League of Legends.exe",
        "LeagueClient.exe",
        "LeagueClientUx.exe",
        "VALORANT-Win64-Shipping.exe",
        "cs2.exe",
        "DeltaForceClient-Win64-Shipping.exe",
        "S1Game-Win64-Shipping.exe",
        "FateTrigger.exe",
        "TslGame.exe",
        "NarakaBladepoint.exe",
        "r5apex.exe",
        "Overwatch.exe",
        "S1Game-Win64-Shipping.exe",
        "FateTrigger.exe",
        "YuanShen.exe",
        "StarRail.exe",
        "ZenlessZoneZero.exe"
    ];

    /// <summary>
    /// Built-in game, anti-cheat, and game-accelerator processes for the DIRECT bypass whitelist preset.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultBypassPresetProcessNames =
    [
        "League of Legends.exe",
        "LeagueClient.exe",
        "LeagueClientUx.exe",
        "LeagueClientUxRender.exe",
        "RiotClientServices.exe",
        "WeGame.exe",
        "tgp_daemon.exe",
        "CrossProxy.exe",
        "SGuard64.exe",
        "SGuardSvc64.exe",
        "ACE-Tray.exe",
        "cs2.exe",
        "VALORANT-Win64-Shipping.exe",
        "DeltaForceClient-Win64-Shipping.exe",
        "S1Game-Win64-Shipping.exe",
        "FateTrigger.exe",
        "TslGame.exe",
        "NarakaBladepoint.exe",
        "uu.exe",
        "uu_launcher.exe",
        "leigod.exe",
        "qiyou.exe",
        "xunyou.exe"
    ];

    public static List<string> NormalizeProcessNames(IEnumerable<string>? rawNames)
    {
        var results = new List<string>();
        if (rawNames is null) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawNames)
        {
            var clean = (raw ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Contains(','))
                clean = clean.Split(',')[0].Trim();
            if (string.IsNullOrWhiteSpace(clean))
                continue;
            if (!clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                clean += ".exe";
            if (seen.Add(clean))
                results.Add(clean);
        }
        return results;
    }

    public static string? MatchRunningGameProcess(
        IEnumerable<string>? runningProcessNames,
        IEnumerable<string>? watchedGameNames)
    {
        if (runningProcessNames is null || watchedGameNames is null)
            return null;

        var watched = NormalizeProcessNames(watchedGameNames);
        if (watched.Count == 0)
            return null;

        var runningSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in runningProcessNames)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            runningSet.Add(trimmed);
            if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                runningSet.Add(trimmed + ".exe");
        }

        foreach (var candidate in watched)
        {
            if (runningSet.Contains(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// Reads only ProcessName from the OS process snapshot (NtQuerySystemInformation on Windows)
    /// without calling OpenProcess or touching MainModule/Handle on protected game processes.
    /// </summary>
    public static List<string> SnapshotRunningProcessNames()
    {
        var names = new List<string>(128);
        Process[] procs;
        try
        {
            procs = Process.GetProcesses();
        }
        catch
        {
            return names;
        }

        foreach (var proc in procs)
        {
            try
            {
                var name = proc.ProcessName;
                if (!string.IsNullOrWhiteSpace(name))
                    names.Add(name);
            }
            catch
            {
                // Ignore restricted or exiting processes
            }
            finally
            {
                proc.Dispose();
            }
        }
        return names;
    }
}

/// <summary>
/// Hysteresis state machine for Automatic Game Mode: enters immediately when a watched game launches
/// and waits for a configurable grace period after all watched game processes exit before restoring TUN.
/// </summary>
public sealed class GameModeStateTracker
{
    private readonly TimeSpan _exitGracePeriod;
    private bool _isActive;
    private string? _activeProcessName;
    private DateTimeOffset? _lastSeenUtc;
    private bool _suppressedUntilAllExit;

    public GameModeStateTracker(TimeSpan? exitGracePeriod = null)
    {
        _exitGracePeriod = exitGracePeriod ?? TimeSpan.FromSeconds(15);
    }

    public bool IsActive => _isActive;
    public string? ActiveProcessName => _activeProcessName;

    public GameModeEvaluation Evaluate(string? detectedGameProcess, DateTimeOffset utcNow)
    {
        bool hasGame = !string.IsNullOrWhiteSpace(detectedGameProcess);

        if (_suppressedUntilAllExit)
        {
            if (!hasGame)
            {
                if (_lastSeenUtc is null)
                    _lastSeenUtc = utcNow;
                else if (utcNow - _lastSeenUtc.Value >= _exitGracePeriod)
                {
                    _suppressedUntilAllExit = false;
                    _lastSeenUtc = null;
                }
            }
            else
            {
                _lastSeenUtc = utcNow;
            }
            return new GameModeEvaluation(false, null, false, false);
        }

        if (hasGame)
        {
            _lastSeenUtc = utcNow;
            if (!_isActive)
            {
                _isActive = true;
                _activeProcessName = detectedGameProcess;
                return new GameModeEvaluation(true, _activeProcessName, EnteredNow: true, ExitedNow: false);
            }

            _activeProcessName = detectedGameProcess;
            return new GameModeEvaluation(true, _activeProcessName, EnteredNow: false, ExitedNow: false);
        }

        if (!_isActive)
            return new GameModeEvaluation(false, null, false, false);

        if (_lastSeenUtc is not null && utcNow - _lastSeenUtc.Value < _exitGracePeriod)
            return new GameModeEvaluation(true, _activeProcessName, EnteredNow: false, ExitedNow: false);

        _isActive = false;
        _activeProcessName = null;
        _lastSeenUtc = null;
        return new GameModeEvaluation(false, null, EnteredNow: false, ExitedNow: true);
    }

    /// <summary>
    /// Allows the user to manually exit Game Mode during an active game session without immediately
    /// re-triggering on the next poll until the game has exited past the grace period.
    /// </summary>
    public void SuppressUntilAllExit(DateTimeOffset utcNow)
    {
        _isActive = false;
        _activeProcessName = null;
        _suppressedUntilAllExit = true;
        _lastSeenUtc = utcNow;
    }

    public void Reset()
    {
        _isActive = false;
        _activeProcessName = null;
        _lastSeenUtc = null;
        _suppressedUntilAllExit = false;
    }
}
