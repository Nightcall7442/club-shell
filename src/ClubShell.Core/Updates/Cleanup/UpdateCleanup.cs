using ClubShell.Contracts.Commands;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Updates.Cleanup;

/// <summary>
/// Automatic cleanup of what old versions left behind (D-122, <c>storage.cleanup</c>, the owner's «Автоочистка»). One run,
/// idempotent, never throws; with <c>storage.cleanup.enabled = false</c> it deletes nothing. In order:
/// <list type="number">
/// <item>Processes (<see cref="ProcessCleanupRules"/>): ClubShell executables of an old path, the update runner's copy or
/// the helper updater left running, a Shell outside the kiosk's session, orphaned WebView2 processes of the Shell. Not
/// while a session is open (the next run does it).</item>
/// <item>The update runner's scheduled task <c>\ClubShell\AgentUpdate</c>, once no update is under way and no runner runs.</item>
/// <item><c>pending-update\</c>: the runner's copy of the Agent (<c>runner\</c>) and a job file no runner will finish, once no
/// update is under way; staged packages other than the pending one (or the one being installed): of a version up to the
/// running one at once, others an hour after they were written.</item>
/// <item><c>cache\updates\</c>: packages and partial downloads of versions up to the running one; newer ones that are not
/// staged after a week (partial downloads after two days); the Shell backup when it holds the version that runs (the one
/// previous Shell is kept for rollback otherwise); with the system drive low on space also the download copy of a staged
/// package.</item>
/// <item><c>logs\</c>: ClubShell logs (Agent, Shell, update and installer logs, crash dumps) older than
/// <c>logRetainDays</c> (<c>lowDiskLogRetainDays</c> with the drive low on space), then the oldest above <c>logsMaxMb</c>;
/// never the <c>keepNewestLogs</c> newest nor one written in the last hour.</item>
/// </list>
/// Every deletion goes through <see cref="CleanupGuard"/>: inside <c>ProgramData\ClubShell</c>, the install folder or the
/// Shell's folder, never through a link. Windows Installer's own cache (<c>C:\Windows\Installer</c>) is not ClubShell's and
/// is never touched. One summary line goes to the log; <see cref="LastReport"/> rides on the heartbeat.
/// </summary>
public sealed class UpdateCleanup
{
    /// <summary>A downloaded package that is not staged is kept this long (the pruning of earlier versions).</summary>
    public static readonly TimeSpan StalePackageAge = TimeSpan.FromDays(7);

    /// <summary>A partial download is kept this long (it resumes).</summary>
    public static readonly TimeSpan StalePartialAge = TimeSpan.FromDays(2);

    /// <summary>A staged file or a job that might still be in use is left alone this long.</summary>
    public static readonly TimeSpan InFlightAge = TimeSpan.FromHours(1);

    /// <summary>A job file younger than this means an update is under way.</summary>
    public static readonly TimeSpan JobFreshAge = TimeSpan.FromHours(2);

    /// <summary>An update result nobody read is deleted after this long.</summary>
    public static readonly TimeSpan StaleResultAge = TimeSpan.FromDays(7);

    /// <summary>Log extensions the cleanup counts as ClubShell logs.</summary>
    public static readonly IReadOnlySet<string> LogExtensions = new HashSet<string>([".log", ".txt", ".json", ".clef", ".gz", ".zip", ".dmp", ".old", ".bak"], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] PackageExtensions = [".msi", ".exe", ".zip"];
    private const string TempExtension = ".tmp";

    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IUpdateApplier _applier;
    private readonly ICleanupFileSystem _fs;
    private readonly ICleanupTaskScheduler _tasks;
    private readonly ICleanupProcessSource? _processes;
    private readonly IClock _clock;
    private readonly ILogger<UpdateCleanup> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the cleanup; without <paramref name="processes"/> no process is looked at.</summary>
    public UpdateCleanup(
        IOptionsMonitor<AgentSettings> settings,
        IUpdateApplier applier,
        ICleanupFileSystem fs,
        ICleanupTaskScheduler tasks,
        IClock clock,
        ILogger<UpdateCleanup> logger,
        ICleanupProcessSource? processes = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _applier = applier;
        _fs = fs;
        _tasks = tasks;
        _clock = clock;
        _logger = logger;
        _processes = processes;
    }

    /// <summary>The installed Agent executable (this one).</summary>
    public string AgentExePath { get; set; } = Path.Combine(AppContext.BaseDirectory, ProcessCleanupRules.AgentExeName);

    /// <summary>This process.</summary>
    public int CurrentPid { get; set; } = Environment.ProcessId;

    /// <summary>The running Agent's version.</summary>
    public string AgentVersion { get; set; } = ClubShellVersion.Current;

    /// <summary>The installed Shell's version, when known (what it said in <c>auth.hello</c>, else its file version).</summary>
    public Func<string?> ShellVersion { get; set; } = static () => null;

    /// <summary>A session is open: processes are left for the next run.</summary>
    public Func<bool> SessionOpen { get; set; } = static () => false;

    /// <summary>A path on the system drive (its free space decides <see cref="CleanupReport.LowDisk"/>).</summary>
    public string SystemDrivePath { get; set; } = Environment.SystemDirectory is { Length: > 0 } system ? system : AppContext.BaseDirectory;

    /// <summary>The last run that was not skipped, for the heartbeat.</summary>
    public CleanupReport? LastReport { get; private set; }

    /// <summary>Runs once (concurrent calls wait for each other); never throws except for cancellation.</summary>
    public async Task<CleanupReport> RunAsync(string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var report = await RunCoreAsync(reason, cancellationToken).ConfigureAwait(false);
            if (report.Skipped is null)
            {
                LastReport = report;
                _logger.LogInformation("{Summary}", report.Summary());
            }
            else
            {
                _logger.LogDebug("{Summary}", report.Summary());
            }

            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cleanup ({Reason}) failed", reason);
            return CleanupReport.Nothing(_clock.UtcNow, reason, "failed: " + ex.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CleanupReport> RunCoreAsync(string reason, CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var options = settings.Storage.Cleanup;
        var now = _clock.UtcNow;
        if (!options.Enabled)
        {
            return CleanupReport.Nothing(now, reason, "disabled");
        }

        var freeBefore = _fs.FreeBytes(SystemDrivePath);
        var lowDisk = freeBefore is { } free && free < options.LowDiskFreeGb * 1024L * 1024L * 1024L;
        var guard = new CleanupGuard(_fs, Roots(settings));
        var pendingDir = settings.PendingUpdateDir;
        var runnerDir = Path.Combine(pendingDir, UpdateApplier.RunnerDirectoryName);
        var jobPath = Path.Combine(pendingDir, "agent-update-job.json");
        var resultPath = Path.Combine(pendingDir, "agent-update-result.json");

        // What an update under way still needs.
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Dictionary<UpdateComponent, PendingUpdate>();
        var updateInFlight = false;
        foreach (var component in new[] { UpdateComponent.Agent, UpdateComponent.Shell })
        {
            if (await _applier.GetPendingAsync(component, cancellationToken).ConfigureAwait(false) is { } staged)
            {
                pending[component] = staged;
                AddKeep(keep, staged.PackagePath);
            }

            if (await _applier.GetRollbackMarkerAsync(component, cancellationToken).ConfigureAwait(false) is { } marker)
            {
                AddKeep(keep, marker.PackagePath);
                updateInFlight |= component == UpdateComponent.Agent;
            }
        }

        var jobEntry = _fs.Stat(jobPath);
        var job = jobEntry is null ? null : AgentUpdateRunner.ParseJob(_fs.ReadAllText(jobPath));
        if (job is not null)
        {
            AddKeep(keep, job.PackagePath);
        }

        updateInFlight |= jobEntry is not null && now - jobEntry.LastWriteUtc < JobFreshAge;

        var processesEnded = 0;
        var failures = 0;
        var deferred = false;
        var runnerAlive = false;
        if (_processes is not null)
        {
            (processesEnded, failures, deferred, runnerAlive) = await CleanProcessesAsync(settings, guard, runnerDir, updateInFlight, now, cancellationToken).ConfigureAwait(false);
        }

        // The runner's task and files once it is done with them.
        var tasksDeleted = 0;
        if (!updateInFlight && !runnerAlive)
        {
            if (await _tasks.ExistsAsync(UpdateApplier.AgentUpdateTaskName, cancellationToken).ConfigureAwait(false) == true)
            {
                if (await _tasks.DeleteAsync(UpdateApplier.AgentUpdateTaskName, cancellationToken).ConfigureAwait(false))
                {
                    tasksDeleted++;
                }
                else
                {
                    failures++;
                }
            }

            if (_fs.Stat(runnerDir) is { IsDirectory: true })
            {
                _ = guard.TryDeleteTree(runnerDir);
            }

            if (jobEntry is not null && _fs.Stat(resultPath) is null)
            {
                _ = guard.TryDeleteFile(jobEntry);
            }
        }

        if (_fs.Stat(resultPath) is { IsDirectory: false } result && now - result.LastWriteUtc > StaleResultAge)
        {
            _ = guard.TryDeleteFile(result);
        }

        CleanStaged(guard, pendingDir, keep, now);
        CleanDownloads(guard, settings, keep, pending, lowDisk, now);
        CleanLogs(guard, settings.LogsDir, lowDisk ? options.LowDiskLogRetainDays : options.LogRetainDays, options.LogsMaxMb, options.KeepNewestLogs, now);

        return new CleanupReport(
            now,
            reason,
            null,
            guard.FilesDeleted,
            guard.DirectoriesDeleted,
            guard.BytesFreed,
            processesEnded,
            tasksDeleted,
            failures + guard.Failures,
            lowDisk,
            _fs.FreeBytes(SystemDrivePath),
            deferred);
    }

    private IEnumerable<string?> Roots(AgentSettings settings)
    {
        yield return settings.Paths.ProgramData;
        var agentDir = Path.GetDirectoryName(AgentExePath);
        var installRoot = Path.GetDirectoryName(agentDir);
        yield return CleanupGuard.IsAcceptableRoot(installRoot) ? installRoot : agentDir;
        yield return Path.GetDirectoryName(settings.Shell.ExePath);
    }

    private async Task<(int Ended, int Failures, bool Deferred, bool RunnerAlive)> CleanProcessesAsync(
        AgentSettings settings, CleanupGuard guard, string runnerDir, bool updateInFlight, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<CleanupProcess> processes;
        try
        {
            processes = await _processes!.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Process list for the cleanup unavailable");
            return (0, 0, false, true);
        }

        bool RunnerRuns(IEnumerable<CleanupProcess> list) => list.Any(p => p.ImagePath is { } image && CleanupGuard.IsInside(runnerDir, image));
        if (SessionOpen())
        {
            return (0, 0, true, RunnerRuns(processes));
        }

        var context = new ProcessCleanupContext
        {
            CurrentPid = CurrentPid,
            ProtectedPids = _processes.ProtectedPids(processes),
            AgentExePath = AgentExePath,
            ShellExePath = settings.Shell.ExePath,
            ShellExeExists = _fs.Stat(settings.Shell.ExePath) is { IsDirectory: false },
            RunnerDirectory = runnerDir,
            UpdateInFlight = updateInFlight,
            KioskSessionId = _processes.KioskSessionId(),
            Now = now,
        };
        var ended = 0;
        var failures = 0;
        var gone = new HashSet<int>();
        foreach (var target in ProcessCleanupRules.Plan(processes, context, guard))
        {
            if (_processes.End(target.Process))
            {
                ended++;
                gone.Add(target.Process.Pid);
                _logger.LogInformation("Cleanup ended {Name} (pid {Pid}, {Path}): {Reason}", target.Process.Name, target.Process.Pid, target.Process.ImagePath, target.Reason);
            }
            else
            {
                failures++;
            }
        }

        return (ended, failures, false, RunnerRuns(processes.Where(p => !gone.Contains(p.Pid))));
    }

    /// <summary>
    /// Staged files under <c>pending-update\agent</c> and <c>\shell</c> that no pending update or install needs: a package of
    /// a version up to the running one at once (the update it carried is done), anything else an hour after it was written.
    /// </summary>
    private void CleanStaged(CleanupGuard guard, string pendingDir, HashSet<string> keep, DateTimeOffset now)
    {
        var agentVersion = Parse(AgentVersion);
        var shellVersion = Parse(SafeShellVersion());
        foreach (var component in new[] { "agent", "shell" })
        {
            foreach (var entry in _fs.List(Path.Combine(pendingDir, component)))
            {
                if (entry.IsDirectory || Kept(keep, entry.Path))
                {
                    continue;
                }

                var done = TryParsePackage(entry.Path, out var kind, out var version, out _)
                    && (kind == UpdateComponent.Agent ? agentVersion : shellVersion) is { } running && version.CompareTo(running) <= 0;
                if (done || now - entry.LastWriteUtc >= InFlightAge)
                {
                    _ = guard.TryDeleteFile(entry);
                }
            }
        }
    }

    private void CleanDownloads(CleanupGuard guard, AgentSettings settings, HashSet<string> keep, Dictionary<UpdateComponent, PendingUpdate> pending, bool lowDisk, DateTimeOffset now)
    {
        var directory = settings.UpdatesDownloadDir;
        var agentVersion = Parse(AgentVersion);
        var shellVersion = Parse(SafeShellVersion());
        foreach (var entry in _fs.List(directory))
        {
            if (entry.IsDirectory)
            {
                if (string.Equals(Path.GetFileName(entry.Path), "shell-backup", StringComparison.OrdinalIgnoreCase))
                {
                    CleanShellBackup(guard, entry, shellVersion, pending.ContainsKey(UpdateComponent.Shell));
                }

                continue;
            }

            if (Kept(keep, entry.Path))
            {
                continue;
            }

            var age = now - entry.LastWriteUtc;
            if (!TryParsePackage(entry.Path, out var component, out var version, out var partial))
            {
                // Anything else in the download folder: the pruning of earlier versions.
                if (age >= StalePackageAge)
                {
                    _ = guard.TryDeleteFile(entry);
                }

                continue;
            }

            var current = component == UpdateComponent.Agent ? agentVersion : shellVersion;
            var notNewer = current is { } running && version.CompareTo(running) <= 0;
            var staged = pending.TryGetValue(component, out var p) && Parse(p.Version) is { } stagedVersion && stagedVersion.CompareTo(version) == 0;
            var stale = partial ? age >= StalePartialAge : age >= StalePackageAge && !staged;
            if (notNewer || stale || (lowDisk && staged && !partial))
            {
                _ = guard.TryDeleteFile(entry);
            }
        }
    }

    /// <summary>The Shell backup goes once it holds the version that runs: there is nothing to roll back to then.</summary>
    private void CleanShellBackup(CleanupGuard guard, CleanupEntry backup, SemanticVersion? running, bool shellPending)
    {
        if (running is not { } current || shellPending)
        {
            return;
        }

        var held = Parse(_fs.ReadAllText(Path.Combine(backup.Path, ".version"))?.Trim());
        if (held is { } version && version.CompareTo(current) == 0)
        {
            _ = guard.TryDeleteTree(backup.Path);
        }
    }

    private void CleanLogs(CleanupGuard guard, string directory, int retainDays, int maxMb, int keepNewest, DateTimeOffset now)
    {
        var logs = _fs.List(directory)
            .Where(e => !e.IsDirectory && LogExtensions.Contains(Path.GetExtension(e.Path)))
            .OrderByDescending(e => e.LastWriteUtc)
            .ToList();
        var kept = logs.Take(Math.Max(1, keepNewest)).Concat(logs.Where(e => now - e.LastWriteUtc < InFlightAge)).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cutoff = now - TimeSpan.FromDays(Math.Max(1, retainDays));
        var remaining = new List<CleanupEntry>();
        foreach (var log in logs)
        {
            if (!kept.Contains(log.Path) && log.LastWriteUtc < cutoff && guard.TryDeleteFile(log))
            {
                continue;
            }

            remaining.Add(log);
        }

        var cap = Math.Max(1, maxMb) * 1024L * 1024L;
        var total = remaining.Sum(e => e.Length);
        foreach (var log in Enumerable.Reverse(remaining))
        {
            if (total <= cap)
            {
                break;
            }

            if (!kept.Contains(log.Path) && guard.TryDeleteFile(log))
            {
                total -= log.Length;
            }
        }
    }

    private string? SafeShellVersion()
    {
        try
        {
            return ShellVersion();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Shell version for the cleanup unavailable");
            return null;
        }
    }

    /// <summary><c>agent-1.0.34.msi</c>, <c>ClubShell-1.0.34.msi</c> (a staged Agent MSI under its release name, D-125), <c>shell-1.0.34.zip</c>, <c>agent-1.0.35-beta.1.tmp</c>: the component, the version and whether it is a partial download.</summary>
    public static bool TryParsePackage(string path, out UpdateComponent component, out SemanticVersion version, out bool partial)
    {
        component = UpdateComponent.Unknown;
        version = SemanticVersion.Zero;
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(name);
        partial = string.Equals(extension, TempExtension, StringComparison.OrdinalIgnoreCase);
        if (!partial && !PackageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var dash = stem.IndexOf('-', StringComparison.Ordinal);
        if (dash <= 0)
        {
            return false;
        }

        component = stem[..dash].ToLowerInvariant() switch
        {
            "agent" or "clubshell" or "clubshellsetup" => UpdateComponent.Agent,
            "shell" => UpdateComponent.Shell,
            _ => UpdateComponent.Unknown,
        };
        return component != UpdateComponent.Unknown && SemanticVersion.TryParse(stem[(dash + 1)..], out version);
    }

    private static SemanticVersion? Parse(string? text) => SemanticVersion.TryParse(text, out var version) ? version : null;

    private static void AddKeep(HashSet<string> keep, string? path)
    {
        if (CleanupGuard.Normalize(path) is { } full)
        {
            keep.Add(full);
        }
    }

    private static bool Kept(HashSet<string> keep, string path) => CleanupGuard.Normalize(path) is { } full && keep.Contains(full);
}
