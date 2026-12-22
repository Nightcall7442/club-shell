using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Serialization;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Updates;

/// <summary>
/// D-124: whether an update is between its install and its confirmation (the new version started). A power action then
/// is postponed (<c>PowerCommands</c>): a PC switched off seconds after Windows Installer returned had its new files zeroed.
/// </summary>
public interface IUpdateInFlight
{
    /// <summary>What is in flight, for the log and the Shell's message; <see langword="null"/> when nothing is.</summary>
    string? Describe();
}

/// <summary>An <see cref="IUpdateInFlight"/> that never reports an update.</summary>
public sealed class NoUpdateInFlight : IUpdateInFlight
{
    /// <summary>The instance.</summary>
    public static readonly NoUpdateInFlight Instance = new();

    private NoUpdateInFlight()
    {
    }

    /// <inheritdoc />
    public string? Describe() => null;
}

/// <summary>Outcome of a process run by <see cref="IProcessStarter.RunAsync"/>.</summary>
/// <param name="ExitCode">Exit code.</param>
/// <param name="StandardOutput">Captured stdout.</param>
/// <param name="StandardError">Captured stderr.</param>
public sealed record ProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>Starts installer processes; abstracted so the applier is testable and the Windows layer can substitute <c>CreateProcessAsUser</c> variants.</summary>
public interface IProcessStarter
{
    /// <summary>Runs a process to completion (no shell, no window, output captured); kills it after <paramref name="timeout"/>.</summary>
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Starts a process without waiting (used for self-update, where the installer stops the calling service). Returns the process id.</summary>
    int StartDetached(string fileName, IReadOnlyList<string> arguments, string? workingDirectory);
}

/// <summary>Default <see cref="IProcessStarter"/> over <see cref="Process"/> (<c>UseShellExecute = false</c>, arguments passed as a list, never a shell).</summary>
public sealed class ProcessStarter : IProcessStarter
{
    /// <inheritdoc />
    public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        using var process = new Process();
        process.StartInfo = CreateStartInfo(fileName, arguments, null, redirect: true);
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {fileName}");
        }

        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"{fileName} did not exit within {timeout}");
        }

        return new ProcessResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    /// <inheritdoc />
    public int StartDetached(string fileName, IReadOnlyList<string> arguments, string? workingDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        using var process = new Process();
        process.StartInfo = CreateStartInfo(fileName, arguments, workingDirectory, redirect: false);
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {fileName}");
        }

        return process.Id;
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, IReadOnlyList<string> arguments, string? workingDirectory, bool redirect)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            WorkingDirectory = workingDirectory ?? string.Empty,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }
}

/// <summary>A verified package staged in <c>pending-update\</c> awaiting apply.</summary>
/// <param name="Component">Component.</param>
/// <param name="Version">Package version.</param>
/// <param name="PackagePath">Staged package path.</param>
/// <param name="Sha256">Package hash (re-checked before apply).</param>
/// <param name="Mandatory">Apply even during a session.</param>
/// <param name="StagedAt">Staging time.</param>
/// <param name="PreviousVersion">Version installed when staged (rollback target).</param>
/// <param name="Attempts">Apply attempts so far.</param>
public sealed record PendingUpdate(
    UpdateComponent Component,
    string Version,
    string PackagePath,
    string Sha256,
    bool Mandatory,
    DateTimeOffset StagedAt,
    string PreviousVersion,
    int Attempts);

/// <summary>Marker written before an apply so the next Agent start can detect a failed upgrade (ARCHITECTURE.md §11).</summary>
/// <param name="Component">Component.</param>
/// <param name="FromVersion">Version before the apply.</param>
/// <param name="ToVersion">Version being applied.</param>
/// <param name="PackagePath">Package applied.</param>
/// <param name="CreatedAt">Marker time.</param>
/// <param name="Attempts">Apply attempts.</param>
public sealed record RollbackMarker(
    UpdateComponent Component,
    string FromVersion,
    string ToVersion,
    string PackagePath,
    DateTimeOffset CreatedAt,
    int Attempts);

/// <summary>Marker suppressing a version after a failed apply.</summary>
/// <param name="Component">Component.</param>
/// <param name="Version">Failed version.</param>
/// <param name="Reason">Failure description.</param>
/// <param name="FailedAt">Failure time.</param>
/// <param name="RetryAfter">When the version may be attempted again.</param>
public sealed record FailedUpdateMarker(
    UpdateComponent Component,
    string Version,
    string Reason,
    DateTimeOffset FailedAt,
    DateTimeOffset RetryAfter);

/// <summary>Stages verified packages and applies them (msiexec / helper updater), tracking pending, rollback and failed state on disk.</summary>
public interface IUpdateApplier
{
    /// <summary>Copies the verified package into <c>pending-update\</c> and records it as pending.</summary>
    Task<PendingUpdate> StageAsync(UpdateManifest manifest, string packagePath, string currentVersion, CancellationToken cancellationToken);

    /// <summary>Pending update of <paramref name="component"/>, when any.</summary>
    Task<PendingUpdate?> GetPendingAsync(UpdateComponent component, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the rollback marker (and counts the attempt) before anything installed is touched, for an apply done outside
    /// <see cref="ApplyAsync"/>. Whoever finds the marker later knows the install may be half done.
    /// </summary>
    Task BeginApplyAsync(PendingUpdate pending, CancellationToken cancellationToken);

    /// <summary>
    /// Applies the pending update: Shell packages run synchronously through <c>msiexec /i /qn /norestart</c>;
    /// Agent packages are handed to the helper updater (or msiexec) detached, because the installer stops this
    /// service. Writes the rollback marker first. Returns <c>scheduled = false</c> when nothing is pending.
    /// </summary>
    Task<UpdateApplyResponse> ApplyAsync(UpdateComponent component, CancellationToken cancellationToken);

    /// <summary>Removes the pending record and staged package.</summary>
    Task ClearPendingAsync(UpdateComponent component, CancellationToken cancellationToken);

    /// <summary>Called at start-up with the running version: clears pending/rollback state when the update reached <paramref name="runningVersion"/>.</summary>
    Task ConfirmAppliedAsync(UpdateComponent component, string runningVersion, CancellationToken cancellationToken);

    /// <summary>Records a failed apply; the version is suppressed for <see cref="UpdateChecker.FailedSuppression"/>.</summary>
    Task MarkFailedAsync(UpdateComponent component, string version, string reason, CancellationToken cancellationToken);

    /// <summary><see langword="true"/> while <paramref name="version"/> is suppressed by a failed marker.</summary>
    Task<bool> IsMarkedFailedAsync(UpdateComponent component, string version, CancellationToken cancellationToken);

    /// <summary>Rollback marker of <paramref name="component"/>, when an apply is in flight or failed to complete.</summary>
    Task<RollbackMarker?> GetRollbackMarkerAsync(UpdateComponent component, CancellationToken cancellationToken);

    /// <summary>Deletes the rollback marker.</summary>
    Task ClearRollbackMarkerAsync(UpdateComponent component, CancellationToken cancellationToken);

    /// <summary>The outcome <see cref="AgentUpdateRunner"/> left for this start (read once, then deleted); <see langword="null"/> when none.</summary>
    Task<AgentUpdateResult?> TakeAgentUpdateResultAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Default <see cref="IUpdateApplier"/>: state files live in <c>pending-update\</c>
/// (<c>&lt;component&gt;.json</c>, <c>rollback-&lt;component&gt;.json</c>, <c>failed-&lt;component&gt;.json</c>), packages
/// under <c>pending-update\&lt;component&gt;\</c>. Installer logs go to <c>logs\update-&lt;component&gt;-&lt;version&gt;.log</c>.
/// </summary>
public sealed class UpdateApplier : IUpdateApplier, IUpdateInFlight, IDisposable
{
    /// <summary>Windows Installer executable.</summary>
    public const string MsiExec = "msiexec.exe";

    /// <summary>Helper that stops the service, installs the Agent MSI and restarts it.</summary>
    public const string UpdaterHelperFileName = "ClubShell.Updater.exe";

    /// <summary>Scheduled task that runs <see cref="AgentUpdateRunner"/> outside the service's process tree (D-119).</summary>
    public const string AgentUpdateTaskName = @"\ClubShell\AgentUpdate";

    /// <summary>Folder under <c>pending-update\</c> holding the runner's copy of the Agent executable.</summary>
    public const string RunnerDirectoryName = "runner";

    /// <summary><c>ERROR_SUCCESS_REBOOT_REQUIRED</c>.</summary>
    public const int MsiRebootRequired = 3010;

    private static readonly JsonSerializerOptions JsonOptions = CreateOptions();
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(10);

    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IProcessStarter _processStarter;
    private readonly IClock _clock;
    private readonly ILogger<UpdateApplier> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _disposed;

    /// <summary>Creates the applier.</summary>
    public UpdateApplier(IOptionsMonitor<AgentSettings> settings, IProcessStarter processStarter, IClock clock, ILogger<UpdateApplier> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(processStarter);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _processStarter = processStarter;
        _clock = clock;
        _logger = logger;
        UpdaterHelperPath = Path.Combine(AppContext.BaseDirectory, UpdaterHelperFileName);
        RunnerSourcePath = Path.Combine(AppContext.BaseDirectory, "ClubShellAgent.exe");
    }

    /// <summary>
    /// The Agent executable copied to <c>pending-update\runner\</c> to run <see cref="AgentUpdateRunner"/> (the installed one is
    /// replaced by the MSI while the runner waits for it); without it the old direct <c>msiexec</c> start is the fallback.
    /// </summary>
    public string? RunnerSourcePath { get; set; }

    /// <summary>How long a job without a result counts as an update the runner is still busy with.</summary>
    public TimeSpan RunnerBusyWindow { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Job file of the runner.</summary>
    public string AgentJobPath => Path.Combine(PendingDirectory, "agent-update-job.json");

    /// <summary>Result file the runner leaves for the next Agent start.</summary>
    public string AgentResultPath => Path.Combine(PendingDirectory, "agent-update-result.json");

    /// <summary>Path of the helper updater used for Agent self-update; msiexec is used directly when the file does not exist.</summary>
    public string UpdaterHelperPath { get; set; }

    /// <summary>Root of the staging area (<c>pending-update\</c>).</summary>
    public string PendingDirectory => _settings.CurrentValue.PendingUpdateDir;

    /// <inheritdoc />
    public async Task<PendingUpdate> StageAsync(UpdateManifest manifest, string packagePath, string currentVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        ArgumentException.ThrowIfNullOrEmpty(currentVersion);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.Combine(PendingDirectory, ComponentName(manifest.Component));
            Directory.CreateDirectory(directory);
            var staged = Path.Combine(directory, StagedFileName(manifest, packagePath));
            if (!string.Equals(Path.GetFullPath(staged), Path.GetFullPath(packagePath), StringComparison.OrdinalIgnoreCase))
            {
                AtomicFile.Copy(packagePath, staged);
            }

            var pending = new PendingUpdate(manifest.Component, manifest.Version, staged, manifest.Sha256, manifest.Mandatory, _clock.UtcNow, currentVersion, 0);
            await WriteAsync(PendingPath(manifest.Component), pending, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Component} {Version} staged at {Path}", manifest.Component, manifest.Version, staged);
            return pending;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Name of the staged package: the Agent's MSI under its release name <c>ClubShell-&lt;version&gt;.msi</c> (the setup EXE
    /// under <c>ClubShellSetup-&lt;version&gt;.exe</c>), the name Windows Installer then keeps as the package's source, so a
    /// repair from the release file (<c>msiexec /fvamus ClubShell-1.0.34.msi</c>) is accepted. Until 1.0.34 it was the
    /// download name <c>agent-&lt;version&gt;.msi</c>, and a repair from the release file failed with 1603 (SECREPAIR,
    /// SHELL_CHANGES 100). Anything else keeps its download name.
    /// </summary>
    public static string StagedFileName(UpdateManifest manifest, string packagePath)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        var name = Path.GetFileName(packagePath);
        if (manifest.Component != UpdateComponent.Agent)
        {
            return name;
        }

        var version = manifest.PackageFileName();
        version = version[(version.IndexOf('-', StringComparison.Ordinal) + 1)..^Path.GetExtension(version).Length];
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".msi" => $"{AgentMsiPrefix}{version}.msi",
            ".exe" => $"{AgentSetupPrefix}{version}.exe",
            _ => name,
        };
    }

    /// <summary>
    /// D-124: what the Agent MSI writes, flushed and checked by the update runner after the install: this Agent's folder,
    /// the Shell's folder next to it, and the themes in ProgramData.
    /// </summary>
    public IReadOnlyList<string> InstalledDirectories()
    {
        var agentDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var directories = new List<string> { agentDir };
        if (Path.GetDirectoryName(agentDir) is { Length: > 0 } root && Directory.Exists(Path.Combine(root, "Shell")))
        {
            directories.Add(Path.Combine(root, "Shell"));
        }

        directories.Add(_settings.CurrentValue.ThemesDir);
        return directories;
    }

    /// <summary>Release file name prefix of the Agent MSI (<c>ClubShell-&lt;version&gt;.msi</c>, tools/scripts/package.ps1).</summary>
    public const string AgentMsiPrefix = "ClubShell-";

    /// <summary>Release file name prefix of the setup bundle (<c>ClubShellSetup-&lt;version&gt;.exe</c>).</summary>
    public const string AgentSetupPrefix = "ClubShellSetup-";

    /// <inheritdoc />
    public string? Describe()
    {
        var since = _clock.UtcNow.UtcDateTime - RunnerBusyWindow;
        try
        {
            foreach (var component in new[] { UpdateComponent.Agent, UpdateComponent.Shell })
            {
                var marker = RollbackPath(component);
                if (File.Exists(marker) && File.GetLastWriteTimeUtc(marker) > since)
                {
                    return $"the {ComponentName(component)} update is not confirmed yet";
                }
            }

            if (File.Exists(AgentJobPath) && !File.Exists(AgentResultPath) && File.GetLastWriteTimeUtc(AgentJobPath) > since)
            {
                return "the agent update runner is installing";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Update state not checked");
        }

        return null;
    }

    /// <inheritdoc />
    public Task<PendingUpdate?> GetPendingAsync(UpdateComponent component, CancellationToken cancellationToken) =>
        ReadAsync<PendingUpdate>(PendingPath(component), cancellationToken);

    /// <inheritdoc />
    public async Task BeginApplyAsync(PendingUpdate pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await MarkApplyingAsync(pending, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<PendingUpdate> MarkApplyingAsync(PendingUpdate pending, CancellationToken cancellationToken)
    {
        pending = pending with { Attempts = pending.Attempts + 1 };
        await WriteAsync(PendingPath(pending.Component), pending, cancellationToken).ConfigureAwait(false);
        await WriteAsync(RollbackPath(pending.Component), new RollbackMarker(pending.Component, pending.PreviousVersion, pending.Version, pending.PackagePath, _clock.UtcNow, pending.Attempts), cancellationToken).ConfigureAwait(false);
        return pending;
    }

    /// <inheritdoc />
    public async Task<UpdateApplyResponse> ApplyAsync(UpdateComponent component, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = await ReadAsync<PendingUpdate>(PendingPath(component), cancellationToken).ConfigureAwait(false);
            if (pending is null)
            {
                _logger.LogInformation("No pending {Component} update to apply", component);
                return new UpdateApplyResponse(false);
            }

            if (!File.Exists(pending.PackagePath))
            {
                await DeleteAsync(PendingPath(component), cancellationToken).ConfigureAwait(false);
                throw new UpdateException(UpdatePhase.Applying, $"Staged package {pending.PackagePath} is missing");
            }

            var now = _clock.UtcNow;
            pending = await MarkApplyingAsync(pending, cancellationToken).ConfigureAwait(false);

            var logsDir = _settings.CurrentValue.LogsDir;
            Directory.CreateDirectory(logsDir);
            var logPath = Path.Combine(logsDir, $"update-{ComponentName(component)}-{pending.Version}.log");
            var (fileName, arguments) = BuildInstallCommand(pending.PackagePath, logPath);

            if (component == UpdateComponent.Agent)
            {
                // D-119: never msiexec as a child of this service (the MSI stops and deletes it; a failed install left the PC
                // without its service). The runner stops the service, installs and always starts it again.
                if (await TryLaunchRunnerAsync(pending, logPath, cancellationToken).ConfigureAwait(false))
                {
                    return new UpdateApplyResponse(true, now);
                }

                if (File.Exists(UpdaterHelperPath))
                {
                    fileName = UpdaterHelperPath;
                    arguments = new[] { "--package", pending.PackagePath, "--version", pending.Version, "--log", logPath };
                }

                var pid = _processStarter.StartDetached(fileName, arguments, Path.GetDirectoryName(pending.PackagePath));
                _logger.LogWarning("Agent update {Version} handed to {FileName} (pid {Pid}) without the runner; the service will be restarted by the installer", pending.Version, fileName, pid);
                return new UpdateApplyResponse(true, now);
            }

            _logger.LogInformation("Applying Shell update {Version} via {FileName}", pending.Version, fileName);
            ProcessResult result;
            try
            {
                result = await _processStarter.RunAsync(fileName, arguments, InstallTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Not started, or ended by the timeout: a failed install like any other exit code.
                await WriteFailedAsync(component, pending.Version, ex.Message, CancellationToken.None).ConfigureAwait(false);
                throw new UpdateException(UpdatePhase.Applying, ex.Message, ex);
            }

            if (result.ExitCode is 0 or MsiRebootRequired)
            {
                await DeleteAsync(PendingPath(component), cancellationToken).ConfigureAwait(false);
                await DeleteAsync(RollbackPath(component), cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Shell update {Version} applied (exit code {ExitCode})", pending.Version, result.ExitCode);
                return new UpdateApplyResponse(true, now);
            }

            var reason = $"{Path.GetFileName(fileName)} exited with {result.ExitCode}";
            await WriteFailedAsync(component, pending.Version, reason, cancellationToken).ConfigureAwait(false);
            _logger.LogError("Shell update {Version} failed: {Reason}; stderr: {StdErr}", pending.Version, reason, result.StandardError);
            throw new UpdateException(UpdatePhase.Applying, reason);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task ClearPendingAsync(UpdateComponent component, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = await ReadAsync<PendingUpdate>(PendingPath(component), cancellationToken).ConfigureAwait(false);
            await DeleteAsync(PendingPath(component), cancellationToken).ConfigureAwait(false);
            if (pending is not null && File.Exists(pending.PackagePath))
            {
                File.Delete(pending.PackagePath);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task ConfirmAppliedAsync(UpdateComponent component, string runningVersion, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(runningVersion);
        var marker = await GetRollbackMarkerAsync(component, cancellationToken).ConfigureAwait(false);
        if (marker is null)
        {
            return;
        }

        if (SemanticVersion.TryParse(marker.ToVersion, out var target) && SemanticVersion.TryParse(runningVersion, out var running) && running == target)
        {
            _logger.LogInformation("{Component} update to {Version} confirmed; clearing pending state", component, runningVersion);
            await ClearPendingAsync(component, cancellationToken).ConfigureAwait(false);
            await ClearRollbackMarkerAsync(component, cancellationToken).ConfigureAwait(false);
            return;
        }

        _logger.LogWarning("{Component} is running {Running} but the last apply targeted {Target} (attempt {Attempts}); rollback marker kept", component, runningVersion, marker.ToVersion, marker.Attempts);
    }

    /// <inheritdoc />
    public Task MarkFailedAsync(UpdateComponent component, string version, string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentNullException.ThrowIfNull(reason);
        return WriteFailedAsync(component, version, reason, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> IsMarkedFailedAsync(UpdateComponent component, string version, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        var marker = await ReadAsync<FailedUpdateMarker>(FailedPath(component), cancellationToken).ConfigureAwait(false);
        return marker is not null
            && string.Equals(marker.Version, version, StringComparison.OrdinalIgnoreCase)
            && marker.RetryAfter > _clock.UtcNow;
    }

    /// <inheritdoc />
    public Task<RollbackMarker?> GetRollbackMarkerAsync(UpdateComponent component, CancellationToken cancellationToken) =>
        ReadAsync<RollbackMarker>(RollbackPath(component), cancellationToken);

    /// <inheritdoc />
    public Task ClearRollbackMarkerAsync(UpdateComponent component, CancellationToken cancellationToken) =>
        DeleteAsync(RollbackPath(component), cancellationToken);

    /// <inheritdoc />
    public Task<AgentUpdateResult?> TakeAgentUpdateResultAsync(CancellationToken cancellationToken)
    {
        var result = AgentUpdateRunner.ReadResult(AgentResultPath);
        if (result is not null)
        {
            _ = DeleteAsync(AgentResultPath, cancellationToken);
            _ = DeleteAsync(AgentJobPath, cancellationToken);
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Task Scheduler definition of the runner: SYSTEM, highest privileges, started on demand only, never stopped for
    /// batteries or idleness, at most an hour, one instance.
    /// </summary>
    public static string BuildRunnerTaskXml(string runnerExe, string jobPath, string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(runnerExe);
        ArgumentException.ThrowIfNullOrEmpty(jobPath);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var task = new XElement(ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", "ClubShell: installs an Agent update outside the service and starts the service again (D-119)")),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", "S-1-5-18"),
                    new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "AllowHardTerminate", "true"),
                new XElement(ns + "StartWhenAvailable", "true"),
                new XElement(ns + "AllowStartOnDemand", "true"),
                new XElement(ns + "Enabled", "true"),
                new XElement(ns + "Hidden", "false"),
                new XElement(ns + "IdleSettings",
                    new XElement(ns + "StopOnIdleEnd", "false"),
                    new XElement(ns + "RestartOnIdle", "false")),
                new XElement(ns + "ExecutionTimeLimit", "PT1H"),
                new XElement(ns + "Priority", "4")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", runnerExe),
                    new XElement(ns + "Arguments", $"{AgentUpdateRunner.Switch} \"{jobPath}\""),
                    new XElement(ns + "WorkingDirectory", workingDirectory))));
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" + task.ToString();
    }

    /// <summary>
    /// Copies the Agent executable to <c>pending-update\runner\</c>, writes the job and starts the runner through a SYSTEM
    /// scheduled task — outside this service's process tree, so the MSI stopping the service cannot take it down. When
    /// Task Scheduler refuses, the runner is started directly (it stops the service itself and outlives it).
    /// <see langword="false"/> when there is no executable to copy.
    /// </summary>
    private async Task<bool> TryLaunchRunnerAsync(PendingUpdate pending, string logPath, CancellationToken cancellationToken)
    {
        var source = RunnerSourcePath;
        if (string.IsNullOrEmpty(source) || !File.Exists(source))
        {
            _logger.LogWarning("Update runner source {Path} not found", source);
            return false;
        }

        // One runner per update: the decision loop may come back to a staged package before the service has stopped.
        if (AgentUpdateRunner.ReadJob(AgentJobPath) is { } running
            && string.Equals(running.Version, pending.Version, StringComparison.OrdinalIgnoreCase)
            && File.GetLastWriteTimeUtc(AgentJobPath) > _clock.UtcNow.UtcDateTime - RunnerBusyWindow
            && !File.Exists(AgentResultPath))
        {
            _logger.LogInformation("Agent update {Version} is already with the update runner", pending.Version);
            return true;
        }

        var runnerDir = Path.Combine(PendingDirectory, RunnerDirectoryName);
        var runnerExe = Path.Combine(runnerDir, Path.GetFileName(source));
        try
        {
            Directory.CreateDirectory(runnerDir);
            AtomicFile.Copy(source, runnerExe);
            await DeleteAsync(AgentResultPath, cancellationToken).ConfigureAwait(false);
            AgentUpdateRunner.WriteJob(AgentJobPath, new AgentUpdateJob(pending.PackagePath, pending.Version, logPath, AgentResultPath, AgentUpdateTaskName, InstalledDirectories()));
            var xmlPath = Path.Combine(runnerDir, "agent-update-task.xml");
            await AtomicFile.WriteAllTextAsync(xmlPath, BuildRunnerTaskXml(runnerExe, AgentJobPath, runnerDir), Encoding.Unicode, cancellationToken).ConfigureAwait(false);

            var created = await _processStarter.RunAsync("schtasks.exe", ["/Create", "/F", "/TN", AgentUpdateTaskName, "/XML", xmlPath], TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            if (created.ExitCode == 0)
            {
                var run = await _processStarter.RunAsync("schtasks.exe", ["/Run", "/TN", AgentUpdateTaskName], TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                if (run.ExitCode == 0)
                {
                    _logger.LogInformation("Agent update {Version} handed to the update runner (scheduled task {Task}); log {Log}", pending.Version, AgentUpdateTaskName, logPath);
                    return true;
                }

                _logger.LogWarning("schtasks /Run exited with {ExitCode}: {Output}", run.ExitCode, run.StandardError + run.StandardOutput);
            }
            else
            {
                _logger.LogWarning("schtasks /Create exited with {ExitCode}: {Output}", created.ExitCode, created.StandardError + created.StandardOutput);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "The update runner could not be prepared through Task Scheduler");
            if (!File.Exists(runnerExe))
            {
                return false;
            }
        }

        try
        {
            AgentUpdateRunner.WriteJob(AgentJobPath, new AgentUpdateJob(pending.PackagePath, pending.Version, logPath, AgentResultPath, InstalledDirectories: InstalledDirectories()));
            var pid = _processStarter.StartDetached(runnerExe, [AgentUpdateRunner.Switch, AgentJobPath], runnerDir);
            _logger.LogInformation("Agent update {Version} handed to the update runner (pid {Pid}); log {Log}", pending.Version, pid, logPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "The update runner could not be started");
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lock.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Installer command line for a staged package: <c>msiexec /i &lt;msi&gt; /qn /norestart /l*v &lt;log&gt;</c>, or <c>&lt;exe&gt; /quiet /norestart</c>.</summary>
    public static (string FileName, IReadOnlyList<string> Arguments) BuildInstallCommand(string packagePath, string logPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        ArgumentException.ThrowIfNullOrEmpty(logPath);
        if (packagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (packagePath, new[] { "/quiet", "/norestart", "/log", logPath });
        }

        return (MsiExec, new[] { "/i", packagePath, "/qn", "/norestart", "/l*v", logPath });
    }

    private static string ComponentName(UpdateComponent component) => component == UpdateComponent.Agent ? "agent" : "shell";

    private string PendingPath(UpdateComponent component) => Path.Combine(PendingDirectory, ComponentName(component) + ".json");

    private string RollbackPath(UpdateComponent component) => Path.Combine(PendingDirectory, "rollback-" + ComponentName(component) + ".json");

    private string FailedPath(UpdateComponent component) => Path.Combine(PendingDirectory, "failed-" + ComponentName(component) + ".json");

    private Task WriteFailedAsync(UpdateComponent component, string version, string reason, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        return WriteAsync(FailedPath(component), new FailedUpdateMarker(component, version, reason, now, now + UpdateChecker.FailedSuppression), cancellationToken);
    }

    private async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            // D-124: a zeroed or unparsable file (pending-update\shell.json after a power cut) is moved aside.
            return await StateFile.ReadAsync(path, static bytes => JsonSerializer.Deserialize<T>(bytes, JsonOptions), _logger, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Update state file {Path} is unreadable; ignoring it", path);
            return null;
        }
    }

    private async Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        await AtomicFile.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), cancellationToken).ConfigureAwait(false);
    }

    private Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete update state file {Path}", path);
        }

        return Task.CompletedTask;
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        options.Converters.Add(new UtcDateTimeOffsetConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
