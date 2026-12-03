namespace ClubShell.Core.Updates.Cleanup;

/// <summary>A running process as the cleanup sees it.</summary>
/// <param name="Pid">Process id.</param>
/// <param name="ParentPid">Parent process id (the parent may be gone, or the id reused).</param>
/// <param name="Name">Image name (<c>clubshell-shell.exe</c>).</param>
/// <param name="ImagePath">Full image path; <see langword="null"/> when it could not be read — such a process is never ended.</param>
/// <param name="CommandLine">Command line, when readable.</param>
/// <param name="SessionId">Windows session.</param>
/// <param name="StartedAt">Start time; <see langword="null"/> when unknown — such a process is never ended.</param>
public sealed record CleanupProcess(int Pid, int ParentPid, string Name, string? ImagePath, string? CommandLine, int SessionId, DateTimeOffset? StartedAt);

/// <summary>Why <see cref="ProcessCleanupRules"/> ends a process.</summary>
public enum ProcessCleanupReason
{
    /// <summary>A ClubShell executable running from a path other than the installed one (an old install).</summary>
    OldInstallPath,

    /// <summary>The Agent update runner's copy (or the old helper updater) with no update in progress, over an hour old.</summary>
    StaleUpdateRunner,

    /// <summary>The installed Shell running in a session other than the kiosk's active one.</summary>
    OrphanedShell,

    /// <summary>A WebView2 process of the Shell whose Shell is gone.</summary>
    OrphanedWebView,
}

/// <summary>A process to end and why.</summary>
public sealed record ProcessCleanupTarget(CleanupProcess Process, ProcessCleanupReason Reason);

/// <summary>What <see cref="ProcessCleanupRules.Plan"/> knows about this PC.</summary>
public sealed class ProcessCleanupContext
{
    /// <summary>This Agent's own process.</summary>
    public required int CurrentPid { get; init; }

    /// <summary>Processes never ended, with their descendants: the tracked Shell, the running games.</summary>
    public IReadOnlySet<int> ProtectedPids { get; init; } = new HashSet<int>();

    /// <summary>The installed Agent executable.</summary>
    public required string AgentExePath { get; init; }

    /// <summary>The installed Shell executable (<c>shell.exePath</c>).</summary>
    public required string ShellExePath { get; init; }

    /// <summary><c>true</c> when <see cref="ShellExePath"/> exists: without it no Shell is ended (the configuration may be wrong).</summary>
    public bool ShellExeExists { get; init; } = true;

    /// <summary>Where the update runner's copy of the Agent runs from (<c>pending-update\runner</c>).</summary>
    public required string RunnerDirectory { get; init; }

    /// <summary>An Agent update is under way (a fresh job file, a rollback marker): the runner and the helper are left alone.</summary>
    public bool UpdateInFlight { get; init; }

    /// <summary>The kiosk's active session, when known.</summary>
    public int? KioskSessionId { get; init; }

    /// <summary>Now.</summary>
    public required DateTimeOffset Now { get; init; }
}

/// <summary>
/// Which ClubShell processes the automatic cleanup ends (D-122). Only processes it can identify by their image path
/// inside ClubShell's own folders (<see cref="CleanupGuard"/>), of the executables ClubShell ships (<see cref="ManagedNames"/>),
/// and WebView2 processes that carry the Shell's name on their command line; never one without a readable path or start
/// time, never this Agent, the protected processes (the Shell it tracks, the games) or anything they started.
/// <list type="bullet">
/// <item>The Agent, the Shell or the helper updater running from another path than the installed one: an old version.</item>
/// <item>The update runner's copy (<c>pending-update\runner</c>) or the helper updater, an hour after it started, when no
/// update is under way (the runner's own task allows it an hour).</item>
/// <item>The installed Shell in a session that is not the kiosk's active one, ten minutes after it started.</item>
/// <item>A <c>msedgewebview2.exe</c> started for <c>clubshell-shell.exe</c> whose parent is gone, two minutes after it
/// started, with its WebView2 children.</item>
/// </list>
/// The installed Agent at its own path (a command-line run) and the installed Shell in the kiosk's session are never ended.
/// </summary>
public static class ProcessCleanupRules
{
    /// <summary>The Agent executable.</summary>
    public const string AgentExeName = "ClubShellAgent.exe";

    /// <summary>The Shell executable.</summary>
    public const string ShellExeName = "clubshell-shell.exe";

    /// <summary>The helper updater of Agents up to 1.0.33.</summary>
    public const string HelperExeName = UpdateApplier.UpdaterHelperFileName;

    /// <summary>WebView2's process.</summary>
    public const string WebViewExeName = "msedgewebview2.exe";

    /// <summary>The executables the cleanup may end.</summary>
    public static readonly IReadOnlySet<string> ManagedNames = new HashSet<string>([AgentExeName, ShellExeName, HelperExeName], StringComparer.OrdinalIgnoreCase);

    /// <summary>How long the runner or the helper may run before it counts as stuck.</summary>
    public static readonly TimeSpan RunnerMaxAge = TimeSpan.FromHours(1);

    /// <summary>How long a Shell outside the kiosk's session is left alone (a logon in progress).</summary>
    public static readonly TimeSpan OrphanShellMinAge = TimeSpan.FromMinutes(10);

    /// <summary>How long an orphaned WebView2 process is left alone (it may be closing by itself).</summary>
    public static readonly TimeSpan OrphanWebViewMinAge = TimeSpan.FromMinutes(2);

    /// <summary>The processes to end, each once, with the reason.</summary>
    public static IReadOnlyList<ProcessCleanupTarget> Plan(IReadOnlyList<CleanupProcess> processes, ProcessCleanupContext context, CleanupGuard guard)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guard);
        var byPid = new Dictionary<int, CleanupProcess>();
        foreach (var process in processes)
        {
            byPid.TryAdd(process.Pid, process);
        }

        var children = processes.Where(p => p.Pid != p.ParentPid).ToLookup(p => p.ParentPid);
        var protectedPids = Descendants([context.CurrentPid, .. context.ProtectedPids], byPid, children);
        var targets = new List<ProcessCleanupTarget>();
        var taken = new HashSet<int>();

        void Add(CleanupProcess process, ProcessCleanupReason reason)
        {
            if (!protectedPids.Contains(process.Pid) && taken.Add(process.Pid))
            {
                targets.Add(new ProcessCleanupTarget(process, reason));
            }
        }

        foreach (var process in processes)
        {
            if (protectedPids.Contains(process.Pid) || process.StartedAt is not { } started || process.ImagePath is not { Length: > 0 } image)
            {
                continue;
            }

            var age = context.Now - started;
            var name = Path.GetFileName(image);
            if (string.Equals(name, WebViewExeName, StringComparison.OrdinalIgnoreCase))
            {
                if (age >= OrphanWebViewMinAge && IsShellWebView(process) && IsOrphan(process, byPid))
                {
                    Add(process, ProcessCleanupReason.OrphanedWebView);
                    foreach (var pid in Descendants([process.Pid], byPid, children))
                    {
                        if (byPid.TryGetValue(pid, out var child) && pid != process.Pid
                            && string.Equals(child.Name, WebViewExeName, StringComparison.OrdinalIgnoreCase) && child.StartedAt is not null && child.ImagePath is not null)
                        {
                            Add(child, ProcessCleanupReason.OrphanedWebView);
                        }
                    }
                }

                continue;
            }

            if (!ManagedNames.Contains(name) || !string.Equals(name, process.Name, StringComparison.OrdinalIgnoreCase) || guard.RootOf(image) is null)
            {
                continue;
            }

            if (CleanupGuard.IsInside(context.RunnerDirectory, image))
            {
                if (!context.UpdateInFlight && age >= RunnerMaxAge)
                {
                    Add(process, ProcessCleanupReason.StaleUpdateRunner);
                }

                continue;
            }

            if (string.Equals(name, HelperExeName, StringComparison.OrdinalIgnoreCase))
            {
                if (!context.UpdateInFlight && age >= RunnerMaxAge)
                {
                    Add(process, ProcessCleanupReason.StaleUpdateRunner);
                }

                continue;
            }

            if (string.Equals(name, AgentExeName, StringComparison.OrdinalIgnoreCase))
            {
                if (!CleanupGuard.Same(image, context.AgentExePath))
                {
                    Add(process, ProcessCleanupReason.OldInstallPath);
                }

                continue;
            }

            // The Shell.
            if (!context.ShellExeExists)
            {
                continue;
            }

            if (!CleanupGuard.Same(image, context.ShellExePath))
            {
                Add(process, ProcessCleanupReason.OldInstallPath);
            }
            else if (context.KioskSessionId is { } kiosk && process.SessionId != kiosk && age >= OrphanShellMinAge)
            {
                Add(process, ProcessCleanupReason.OrphanedShell);
            }
        }

        return targets;
    }

    /// <summary>A WebView2 process started for the Shell (<c>--webview-exe-name=clubshell-shell.exe</c>).</summary>
    public static bool IsShellWebView(CleanupProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        return process.CommandLine is { } line && line.Contains("--webview-exe-name=" + ShellExeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The parent is gone: no process has its id, the one that has it started later (the id was reused), or it is neither
    /// the Shell nor another WebView2 process.
    /// </summary>
    private static bool IsOrphan(CleanupProcess process, Dictionary<int, CleanupProcess> byPid)
    {
        if (!byPid.TryGetValue(process.ParentPid, out var parent) || parent.Pid == process.Pid)
        {
            return true;
        }

        if (parent.StartedAt is { } parentStart && process.StartedAt is { } start && parentStart > start)
        {
            return true;
        }

        return !string.Equals(parent.Name, ShellExeName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parent.Name, WebViewExeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><paramref name="roots"/> and every process started by one of them (a child that started before its parent is someone else's).</summary>
    private static HashSet<int> Descendants(IEnumerable<int> roots, Dictionary<int, CleanupProcess> byPid, ILookup<int, CleanupProcess> children)
    {
        var result = new HashSet<int>();
        var queue = new Queue<int>(roots);
        while (queue.Count > 0)
        {
            var pid = queue.Dequeue();
            if (!result.Add(pid))
            {
                continue;
            }

            var parentStart = byPid.TryGetValue(pid, out var parent) ? parent.StartedAt : null;
            foreach (var child in children[pid])
            {
                if (parentStart is null || child.StartedAt is null || child.StartedAt >= parentStart)
                {
                    queue.Enqueue(child.Pid);
                }
            }
        }

        return result;
    }
}
