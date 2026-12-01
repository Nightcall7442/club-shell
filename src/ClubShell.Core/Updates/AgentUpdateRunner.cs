using System.Text.Json;
using System.Text.Json.Serialization;
using ClubShell.Core.IO;

namespace ClubShell.Core.Updates;

/// <summary>State of the Agent's Windows service as <see cref="IAgentServiceControl"/> reports it.</summary>
public enum AgentServiceState
{
    /// <summary>No service of that name.</summary>
    NotInstalled,

    /// <summary>Stopped.</summary>
    Stopped,

    /// <summary>Start pending.</summary>
    StartPending,

    /// <summary>Stop pending.</summary>
    StopPending,

    /// <summary>Running.</summary>
    Running,

    /// <summary>Paused, pausing or continuing.</summary>
    Paused,
}

/// <summary>Control of the <c>ClubShellAgent</c> service for <see cref="AgentUpdateRunner"/> (abstracted for tests).</summary>
public interface IAgentServiceControl
{
    /// <summary>Current state.</summary>
    AgentServiceState Query();

    /// <summary>Asks the SCM to stop the service; never throws for a service that is already stopped or missing.</summary>
    void RequestStop();

    /// <summary>Asks the SCM to start the service; never throws for a service that is already running.</summary>
    void RequestStart();

    /// <summary>Terminates the service's process (a stop that hangs); <see langword="false"/> when nothing was killed.</summary>
    bool Kill();

    /// <summary>Start type automatic (a failed install may leave it otherwise).</summary>
    void EnsureAutoStart();

    /// <summary>Registers the service again from the installed executable, when a rolled-back install left none.</summary>
    bool Register();
}

/// <summary>What <see cref="AgentUpdateRunner"/> is asked to install (<c>pending-update\agent-update-job.json</c>).</summary>
/// <param name="PackagePath">Staged MSI (or EXE) of the Agent.</param>
/// <param name="Version">Version being installed.</param>
/// <param name="LogPath">Verbose installer log (<c>logs\update-agent-&lt;version&gt;.log</c>).</param>
/// <param name="ResultPath">Where the outcome is written for the next Agent start.</param>
/// <param name="TaskName">Scheduled task that runs the runner, deleted at the end; <see langword="null"/> when started directly.</param>
/// <param name="InstalledDirectories">
/// D-124: where the package installs (<c>C:\Program Files\ClubShell</c>, <c>C:\ProgramData\ClubShell\themes</c>): flushed to
/// the disk and checked after the install; <see langword="null"/> (a job written by 1.0.34 or older) skips that.
/// </param>
public sealed record AgentUpdateJob(string PackagePath, string Version, string LogPath, string ResultPath, string? TaskName = null, IReadOnlyList<string>? InstalledDirectories = null);

/// <summary>Outcome of one Agent install (<c>pending-update\agent-update-result.json</c>), read by the Agent at its next start.</summary>
/// <param name="Version">Version that was installed.</param>
/// <param name="ExitCode">Installer exit code; <see langword="null"/> when the installer never ran.</param>
/// <param name="Succeeded">Exit code 0, 3010 or 1641.</param>
/// <param name="ServiceRunning">The service was running when the runner finished.</param>
/// <param name="Error">What went wrong, when anything did.</param>
/// <param name="StartedAt">Runner start.</param>
/// <param name="FinishedAt">Runner end.</param>
public sealed record AgentUpdateResult(
    string Version,
    int? ExitCode,
    bool Succeeded,
    bool ServiceRunning,
    string? Error,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt);

/// <summary>
/// Installs an Agent package outside the Agent's own process tree (D-119): <c>ClubShellAgent.exe --run-update &lt;job&gt;</c>,
/// started from a copy of the executable by a one-shot SYSTEM scheduled task (<see cref="UpdateApplier"/>). Until 1.0.33
/// the Agent ran <c>msiexec</c> itself, as a child of the very service the MSI stops and deletes; when the install failed
/// Windows Installer rolled back, the service — stopped cleanly by the MSI, so no SCM recovery — stayed stopped and the
/// Shell showed «Служба клуба отключена» until someone came to the PC. Now: (1) the service is stopped first, with a
/// generous wait (the MSI's own stop waits only 30 s, which a busy Agent can outlast: error 1921 and a rollback), and a
/// stop that hangs is ended; (2) the installer runs with Restart Manager off (it must not close the player's Shell) and
/// is retried while another install holds the Windows Installer (1618); (3) D-124: the installed files are flushed to
/// the disk (Windows Installer leaves them in the file cache, and a power cut seconds later left them zeroed) and read
/// back; damaged ones get a repair install (<c>msiexec /fvamus</c>) once; (4) whatever happened, the service is
/// registered if missing, set to start automatically and started; (5) the outcome is written for the Agent's next start.
/// </summary>
public sealed class AgentUpdateRunner
{
    /// <summary>Command-line switch of the runner mode.</summary>
    public const string Switch = "--run-update";

    /// <summary><c>ERROR_SUCCESS_REBOOT_INITIATED</c>.</summary>
    public const int MsiRebootInitiated = 1641;

    /// <summary><c>ERROR_INSTALL_ALREADY_RUNNING</c>: another install holds the Windows Installer.</summary>
    public const int MsiBusy = 1618;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IAgentServiceControl _service;
    private readonly IProcessStarter _processes;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string> _log;
    private readonly Func<AgentUpdateJob, IInstalledFiles?> _installedFiles;

    /// <summary>Creates the runner.</summary>
    /// <param name="service">Service control.</param>
    /// <param name="processes">Starts the installer.</param>
    /// <param name="delay">Delay (tests).</param>
    /// <param name="now">Clock (tests).</param>
    /// <param name="log">Step log.</param>
    /// <param name="installedFiles">The installed files of a job (default: <see cref="InstalledFiles"/> over <see cref="AgentUpdateJob.InstalledDirectories"/>).</param>
    public AgentUpdateRunner(IAgentServiceControl service, IProcessStarter processes, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null, Action<string>? log = null, Func<AgentUpdateJob, IInstalledFiles?>? installedFiles = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(processes);
        _service = service;
        _processes = processes;
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _log = log ?? (_ => { });
        _installedFiles = installedFiles ?? (static job => job.InstalledDirectories is { Count: > 0 } directories ? new InstalledFiles(directories) : null);
    }

    /// <summary>Pause before the stop, so the Agent can acknowledge the server's command first.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a graceful stop may take before the process is ended.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>How long to wait for the service to report running after each start request.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Start requests before giving up (the SCM recovery actions and the next boot remain).</summary>
    public int StartAttempts { get; init; } = 3;

    /// <summary>Polling interval of the service state.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Installer runs while <see cref="MsiBusy"/> is returned.</summary>
    public int BusyAttempts { get; init; } = 5;

    /// <summary>Wait between <see cref="MsiBusy"/> retries.</summary>
    public TimeSpan BusyDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest an installer run may take.</summary>
    public TimeSpan InstallTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary><see langword="true"/> for the exit codes Windows Installer uses for success.</summary>
    public static bool IsSuccess(int exitCode) => exitCode is 0 or UpdateApplier.MsiRebootRequired or MsiRebootInitiated;

    /// <summary>
    /// The installer command line: <c>msiexec /i &lt;msi&gt; /qn /norestart /l*v &lt;log&gt; MSIRESTARTMANAGERCONTROL=Disable</c>
    /// (files in use, the running Shell's exe, are replaced at the next reboot instead of the Shell being closed), or
    /// <c>&lt;exe&gt; /quiet /norestart /log &lt;log&gt;</c>.
    /// </summary>
    public static (string FileName, IReadOnlyList<string> Arguments) InstallerCommand(AgentUpdateJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (fileName, arguments) = UpdateApplier.BuildInstallCommand(job.PackagePath, job.LogPath);
        if (string.Equals(fileName, UpdateApplier.MsiExec, StringComparison.OrdinalIgnoreCase))
        {
            arguments = [.. arguments, "MSIRESTARTMANAGERCONTROL=Disable"];
        }

        return (fileName, arguments);
    }

    /// <summary>
    /// The repair command of an MSI: <c>msiexec /fvamus &lt;msi&gt; /qn /norestart /l*v &lt;log&gt;.repair.log
    /// MSIRESTARTMANAGERCONTROL=Disable</c> (every file rewritten from the package, the package re-cached);
    /// an EXE package is simply run again.
    /// </summary>
    public static (string FileName, IReadOnlyList<string> Arguments) RepairCommand(AgentUpdateJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.PackagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return InstallerCommand(job);
        }

        return (UpdateApplier.MsiExec, ["/fvamus", job.PackagePath, "/qn", "/norestart", "/l*v", job.LogPath + ".repair.log", "MSIRESTARTMANAGERCONTROL=Disable"]);
    }

    /// <summary>Reads a job file; <see langword="null"/> when it is missing or unreadable (a damaged one is moved aside).</summary>
    public static AgentUpdateJob? ReadJob(string path)
    {
        try
        {
            return StateFile.ReadJson<AgentUpdateJob>(path, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Parses the text of a job file; <see langword="null"/> when it is not one.</summary>
    public static AgentUpdateJob? ParseJob(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<AgentUpdateJob>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes a job file.</summary>
    public static void WriteJob(string path, AgentUpdateJob job)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(job);
        WriteAtomically(path, JsonSerializer.SerializeToUtf8Bytes(job, JsonOptions));
    }

    /// <summary>Reads a result file; <see langword="null"/> when it is missing or unreadable (a damaged one is moved aside).</summary>
    public static AgentUpdateResult? ReadResult(string path)
    {
        try
        {
            return StateFile.ReadJson<AgentUpdateResult>(path, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Runs the whole update; never throws (except for cancellation) and always leaves the service started if it can.</summary>
    public async Task<AgentUpdateResult> RunAsync(AgentUpdateJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var startedAt = _now();
        int? exitCode = null;
        string? error = null;
        _log($"Agent update {job.Version} from {job.PackagePath}");
        try
        {
            await _delay(InitialDelay, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(job.PackagePath))
            {
                error = $"Package {job.PackagePath} is missing";
            }
            else
            {
                await StopServiceAsync(cancellationToken).ConfigureAwait(false);
                exitCode = await InstallAsync(job, cancellationToken).ConfigureAwait(false);
                if (!IsSuccess(exitCode.Value))
                {
                    error = $"Installer exited with {exitCode.Value} (log {job.LogPath})";
                }
                else
                {
                    error = await SettleInstalledFilesAsync(job, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error = "Cancelled";
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (error is not null)
        {
            _log(error);
        }

        // Whatever happened above: a PC must never stay without its service.
        bool running = await EnsureRunningAsync(CancellationToken.None).ConfigureAwait(false);
        var result = new AgentUpdateResult(job.Version, exitCode, exitCode is { } code && IsSuccess(code), running, error, startedAt, _now());
        try
        {
            WriteAtomically(job.ResultPath, JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log($"Result not written: {ex.Message}");
        }

        if (job.TaskName is { Length: > 0 } task)
        {
            try
            {
                _ = await _processes.RunAsync("schtasks.exe", ["/Delete", "/TN", task, "/F"], TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"Scheduled task {task} not deleted: {ex.Message}");
            }
        }

        _log($"Agent update {job.Version} finished: exit code {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}, service {(running ? "running" : "NOT running")}");
        return result;
    }

    private async Task StopServiceAsync(CancellationToken cancellationToken)
    {
        // Two rounds: a stop that hangs is ended, and the SCM recovery may start it again right away.
        for (var round = 0; round < 2; round++)
        {
            var state = _service.Query();
            if (state is AgentServiceState.Stopped or AgentServiceState.NotInstalled)
            {
                return;
            }

            _log($"Stopping the service ({state})");
            _service.RequestStop();
            if (await WaitForAsync(s => s is AgentServiceState.Stopped or AgentServiceState.NotInstalled, StopTimeout, cancellationToken).ConfigureAwait(false))
            {
                _log("Service stopped");
                return;
            }

            _log($"The service did not stop within {StopTimeout}; ending its process");
            _ = _service.Kill();
            if (await WaitForAsync(s => s is AgentServiceState.Stopped or AgentServiceState.NotInstalled, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        _log("The service is still not stopped; installing anyway");
    }

    /// <summary>
    /// D-124: flushes the installed files and reads them back; damaged ones get one repair install, then the same again.
    /// Returns the error to report, or <see langword="null"/> when everything reads back.
    /// </summary>
    private async Task<string?> SettleInstalledFilesAsync(AgentUpdateJob job, CancellationToken cancellationToken)
    {
        if (_installedFiles(job) is not { } files)
        {
            return null;
        }

        try
        {
            _log($"Flushed {files.Flush()} installed file(s) to the disk");
            var damaged = files.FindDamaged();
            if (damaged.Count == 0)
            {
                return null;
            }

            _log($"Damaged after the install: {string.Join(", ", damaged)}; repairing");
            var exitCode = await RunInstallerAsync(RepairCommand(job), cancellationToken).ConfigureAwait(false);
            _log($"Repair exited with {exitCode}; flushed {files.Flush()} installed file(s)");
            damaged = files.FindDamaged();
            return damaged.Count == 0 ? null : $"Installed files still damaged after a repair (exit code {exitCode}): {string.Join(", ", damaged)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Checking the installed files failed: {ex.Message}");
            return null;
        }
    }

    private Task<int> InstallAsync(AgentUpdateJob job, CancellationToken cancellationToken) =>
        RunInstallerAsync(InstallerCommand(job), cancellationToken);

    private async Task<int> RunInstallerAsync((string FileName, IReadOnlyList<string> Arguments) command, CancellationToken cancellationToken)
    {
        var (fileName, arguments) = command;
        for (var attempt = 1; ; attempt++)
        {
            _log($"Running {fileName} {string.Join(' ', arguments)} (attempt {attempt})");
            var result = await _processes.RunAsync(fileName, arguments, InstallTimeout, cancellationToken).ConfigureAwait(false);
            _log($"{fileName} exited with {result.ExitCode}");
            if (result.ExitCode != MsiBusy || attempt >= BusyAttempts)
            {
                return result.ExitCode;
            }

            await _delay(BusyDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> EnsureRunningAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_service.Query() == AgentServiceState.NotInstalled)
            {
                _log("The service is missing; registering it again");
                _ = _service.Register();
            }

            _service.EnsureAutoStart();
            for (var attempt = 1; attempt <= StartAttempts; attempt++)
            {
                var state = _service.Query();
                if (state == AgentServiceState.Running)
                {
                    return true;
                }

                if (state is AgentServiceState.Stopped or AgentServiceState.Paused)
                {
                    _log($"Starting the service (attempt {attempt})");
                    _service.RequestStart();
                }

                if (await WaitForAsync(s => s == AgentServiceState.Running, StartTimeout, cancellationToken).ConfigureAwait(false))
                {
                    _log("Service running");
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"Starting the service failed: {ex.Message}");
        }

        return _service.Query() == AgentServiceState.Running;
    }

    private async Task<bool> WaitForAsync(Func<AgentServiceState, bool> done, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        while (true)
        {
            if (done(_service.Query()))
            {
                return true;
            }

            if (waited >= timeout)
            {
                return false;
            }

            await _delay(Poll, cancellationToken).ConfigureAwait(false);
            waited += Poll;
        }
    }

    private static void WriteAtomically(string path, byte[] bytes) => AtomicFile.WriteAllBytes(path, bytes);
}
