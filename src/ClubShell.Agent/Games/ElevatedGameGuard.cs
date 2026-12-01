using System.Runtime.Versioning;
using ClubShell.Windows.Processes;

namespace ClubShell.Agent.Games;

/// <summary>
/// D-126: a game started with administrator rights (<see cref="GameElevationMode.Administrator"/>, the iCCup Launcher)
/// runs as LocalSystem when the kiosk account is no administrator, its children too. A link in a launcher's window
/// (iCCup's news, «Регистрация») would then open a browser, Explorer or a console as LocalSystem on the player's desktop
/// — the whole PC in the player's hands. The guard ends such a program when an elevated game's process starts it:
/// a shell, a script host, a browser, an editor, a system tool (<see cref="IsEscapeImage"/>). The game's own images and
/// anything else (its anti-hack, its updater, an embedded WebView) are left alone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ElevatedGameGuard : IDisposable
{
    /// <summary>Bare image names (lower case) of programs an elevated game never needs to start.</summary>
    private static readonly HashSet<string> EscapeImages = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "powershell_ise", "wscript", "cscript", "mshta",
        "explorer", "control", "mmc", "regedit", "regedt32", "taskmgr", "rundll32", "openwith", "notepad", "write", "wordpad", "msconfig",
        "chrome", "msedge", "firefox", "opera", "iexplore", "browser", "brave", "vivaldi", "yandex", "launcher_opera",
    };

    private readonly ProcessWatcher _watcher;
    private readonly ProcessKiller _killer;
    private readonly GameSessionTracker _tracker;
    private readonly ILogger<ElevatedGameGuard> _logger;
    private readonly object _gate = new();
    private bool _subscribed;

    /// <summary>Creates the guard; it watches once an elevated game started (<see cref="Watch"/>).</summary>
    public ElevatedGameGuard(ProcessWatcher watcher, ProcessKiller killer, GameSessionTracker tracker, ILogger<ElevatedGameGuard> logger)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(killer);
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(logger);
        _watcher = watcher;
        _killer = killer;
        _tracker = tracker;
        _logger = logger;
    }

    /// <summary>Whether <paramref name="imageName"/> is a program an elevated game is never allowed to start.</summary>
    public static bool IsEscapeImage(string? imageName) => GameImages.Bare(imageName) is { } bare && EscapeImages.Contains(bare);

    /// <summary>Starts watching new processes (idempotent).</summary>
    public void Watch()
    {
        lock (_gate)
        {
            if (_subscribed)
            {
                return;
            }

            _watcher.ProcessStarted += OnStarted;
            _subscribed = true;
        }

        _watcher.Start();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_subscribed)
            {
                _watcher.ProcessStarted -= OnStarted;
                _subscribed = false;
            }
        }
    }

    private void OnStarted(object? sender, ProcessStartedEventArgs e)
    {
        if (!IsEscapeImage(e.Name))
        {
            return;
        }

        foreach (GameLaunchRecord record in _tracker.All())
        {
            if (GameImages.ElevationOf(record.Game) != GameElevationMode.Administrator || !StartedBy(record, e))
            {
                continue;
            }

            // A program the game opened for the player as the player (a launcher dropping its rights) is no escape.
            if (ProcessIdentity.Of(e.Pid) is { Elevated: false })
            {
                return;
            }

            KilledProcess? killed = _killer.KillProcess(e.Pid, TimeSpan.Zero);
            _logger.LogWarning(
                "{Title} runs with administrator rights and started {Name} (pid {Pid}, parent {Parent}): ended{Killed} — it would run with the game's rights on the player's desktop",
                record.Game.Title,
                e.Name,
                e.Pid,
                e.ParentPid,
                killed is null ? " (already gone or not ended)" : "");
            return;
        }
    }

    private static bool StartedBy(GameLaunchRecord record, ProcessStartedEventArgs e)
    {
        if (record.Running.Pid == e.ParentPid)
        {
            return true;
        }

        try
        {
            return record.Job.IsInJob(e.Pid) || (e.ParentPid > 4 && record.Job.IsInJob(e.ParentPid));
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }
}
