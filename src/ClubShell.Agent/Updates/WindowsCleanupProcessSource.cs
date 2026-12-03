using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using ClubShell.Agent.Games;
using ClubShell.Agent.Policy;
using ClubShell.Agent.Watchdog;
using ClubShell.Core.Updates.Cleanup;
using ClubShell.Windows.Hardware;

namespace ClubShell.Agent.Updates;

/// <summary>
/// The processes of this PC for <see cref="UpdateCleanup"/> (D-122): one <c>Win32_Process</c> query (image path, command
/// line, parent, session and start time of every process), ended with <see cref="Process.Kill()"/> only while the id still
/// names the process that was listed (same start time). The Shell the watchdog tracks, the running games and whatever the
/// allowlist protects are left alone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCleanupProcessSource : ICleanupProcessSource
{
    private const string Query = "SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine, SessionId, CreationDate FROM Win32_Process";
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    private readonly WmiQueries _wmi;
    private readonly ShellLauncher _launcher;
    private readonly GameSessionTracker _games;
    private readonly IProtectedProcesses _protected;
    private readonly ILogger<WindowsCleanupProcessSource> _logger;

    /// <summary>Creates the source.</summary>
    public WindowsCleanupProcessSource(WmiQueries wmi, ShellLauncher launcher, GameSessionTracker games, IProtectedProcesses protectedProcesses, ILogger<WindowsCleanupProcessSource> logger)
    {
        ArgumentNullException.ThrowIfNull(wmi);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(protectedProcesses);
        ArgumentNullException.ThrowIfNull(logger);
        _wmi = wmi;
        _launcher = launcher;
        _games = games;
        _protected = protectedProcesses;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CleanupProcess>> ListAsync(CancellationToken cancellationToken)
    {
        var result = await _wmi.TryQueryAsync(WmiQueries.CimV2, Query, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Win32_Process did not answer");
        }

        var list = new List<CleanupProcess>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            if (Int(row, "ProcessId") is not { } pid || pid <= 4)
            {
                continue;
            }

            list.Add(new CleanupProcess(
                pid,
                Int(row, "ParentProcessId") ?? 0,
                row.TryGetValue("Name", out var name) ? name as string ?? string.Empty : string.Empty,
                row.TryGetValue("ExecutablePath", out var path) ? path as string : null,
                row.TryGetValue("CommandLine", out var line) ? line as string : null,
                Int(row, "SessionId") ?? -1,
                CleanupParsing.ParseCimDateTime(row.TryGetValue("CreationDate", out var created) ? created as string : null)));
        }

        return list;
    }

    /// <inheritdoc />
    public bool End(CleanupProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            using var running = Process.GetProcessById(process.Pid);
            var started = new DateTimeOffset(running.StartTime.ToUniversalTime(), TimeSpan.Zero);
            if (process.StartedAt is not { } listed || (started - listed).Duration() > StartTolerance)
            {
                return false;
            }

            running.Kill(entireProcessTree: false);
            return running.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            // Gone already.
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            _logger.LogDebug(ex, "Ending {Name} (pid {Pid}) failed", process.Name, process.Pid);
            return false;
        }
    }

    /// <inheritdoc />
    public IReadOnlySet<int> ProtectedPids(IReadOnlyList<CleanupProcess> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        var pids = new HashSet<int> { Environment.ProcessId };
        if (_launcher.Current?.Pid is { } shell)
        {
            pids.Add(shell);
        }

        foreach (var game in _games.All())
        {
            pids.Add(game.Running.Pid);
        }

        foreach (var process in processes)
        {
            var name = process.Name;
            if ((ProcessCleanupRules.ManagedNames.Contains(name) || string.Equals(name, ProcessCleanupRules.WebViewExeName, StringComparison.OrdinalIgnoreCase))
                && _protected.IsProtected(process.Pid))
            {
                pids.Add(process.Pid);
            }
        }

        return pids;
    }

    /// <inheritdoc />
    public int? KioskSessionId() => _launcher.ActiveSessionId;

    private static int? Int(IReadOnlyDictionary<string, object?> row, string name) =>
        row.TryGetValue(name, out var value) && value is not null
            ? Convert.ToInt32(value, CultureInfo.InvariantCulture)
            : null;
}
