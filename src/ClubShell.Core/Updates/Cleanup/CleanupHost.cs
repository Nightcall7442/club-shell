using System.Globalization;

namespace ClubShell.Core.Updates.Cleanup;

/// <summary>The processes of this PC for the cleanup (WMI on Windows; a fake in tests).</summary>
public interface ICleanupProcessSource
{
    /// <summary>Every process with what could be read about it.</summary>
    Task<IReadOnlyList<CleanupProcess>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ends <paramref name="process"/> if a process of that id is still the one listed (same start time, same image);
    /// <see langword="false"/> when it was gone, was another one by now, or could not be ended.
    /// </summary>
    bool End(CleanupProcess process);

    /// <summary>
    /// Processes of <paramref name="processes"/> the cleanup must leave alone with everything they started: the Shell the
    /// Agent tracks, the running games and what runs in their jobs.
    /// </summary>
    IReadOnlySet<int> ProtectedPids(IReadOnlyList<CleanupProcess> processes);

    /// <summary>The kiosk's active Windows session, when there is one.</summary>
    int? KioskSessionId();
}

/// <summary>The Task Scheduler for the cleanup.</summary>
public interface ICleanupTaskScheduler
{
    /// <summary><see langword="true"/> when the task exists; <see langword="null"/> when that could not be told.</summary>
    Task<bool?> ExistsAsync(string taskName, CancellationToken cancellationToken);

    /// <summary>Deletes the task; <see langword="true"/> when it is gone.</summary>
    Task<bool> DeleteAsync(string taskName, CancellationToken cancellationToken);
}

/// <summary><see cref="ICleanupTaskScheduler"/> over <c>schtasks.exe</c>.</summary>
public sealed class SchtasksCleanupTaskScheduler : ICleanupTaskScheduler
{
    private readonly IProcessStarter _processes;

    /// <summary>Creates the scheduler.</summary>
    public SchtasksCleanupTaskScheduler(IProcessStarter processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        _processes = processes;
    }

    /// <inheritdoc />
    public async Task<bool?> ExistsAsync(string taskName, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _processes.RunAsync("schtasks.exe", ["/Query", "/TN", taskName], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string taskName, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _processes.RunAsync("schtasks.exe", ["/Delete", "/TN", taskName, "/F"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>What one cleanup run did.</summary>
/// <param name="At">When it ran.</param>
/// <param name="Reason">Why it ran (<c>start</c>, <c>shellUpdate</c>, <c>daily</c>, <c>sessionEnd</c>).</param>
/// <param name="Skipped">Why nothing was done (<c>disabled</c>), or <see langword="null"/>.</param>
/// <param name="FilesDeleted">Files deleted.</param>
/// <param name="DirectoriesDeleted">Folders deleted.</param>
/// <param name="BytesFreed">Bytes freed.</param>
/// <param name="ProcessesEnded">Processes ended.</param>
/// <param name="TasksDeleted">Scheduled tasks deleted.</param>
/// <param name="Failures">Deletions or kills that failed (tried again next time).</param>
/// <param name="LowDisk">The system drive was below <c>storage.cleanup.lowDiskFreeGb</c>.</param>
/// <param name="FreeBytes">Free space on the system drive after the run, when known.</param>
/// <param name="ProcessesDeferred">Processes were not looked at (a session is open); they are on the next run.</param>
public sealed record CleanupReport(
    DateTimeOffset At,
    string Reason,
    string? Skipped,
    int FilesDeleted,
    int DirectoriesDeleted,
    long BytesFreed,
    int ProcessesEnded,
    int TasksDeleted,
    int Failures,
    bool LowDisk,
    long? FreeBytes,
    bool ProcessesDeferred)
{
    /// <summary>A run that did nothing because of <paramref name="skipped"/>.</summary>
    public static CleanupReport Nothing(DateTimeOffset at, string reason, string skipped) => new(at, reason, skipped, 0, 0, 0, 0, 0, 0, false, null, false);

    /// <summary>The one line of the Agent log.</summary>
    public string Summary()
    {
        if (Skipped is not null)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Cleanup ({Reason}) skipped: {Skipped}");
        }

        var free = FreeBytes is { } bytes ? string.Create(CultureInfo.InvariantCulture, $", {bytes / (1024.0 * 1024 * 1024):0.0} GB free") : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Cleanup ({Reason}{(LowDisk ? ", low disk" : string.Empty)}): {BytesFreed / (1024.0 * 1024):0.0} MB freed, {FilesDeleted} files, {DirectoriesDeleted} folders, {ProcessesEnded} processes, {TasksDeleted} tasks, {Failures} failed{(ProcessesDeferred ? ", processes deferred (session open)" : string.Empty)}{free}");
    }
}

/// <summary>Parsing helpers of the Windows process source.</summary>
public static class CleanupParsing
{
    /// <summary>A CIM <c>datetime</c> (<c>yyyyMMddHHmmss.ffffff+UUU</c>, UUU the offset in minutes) as UTC; <see langword="null"/> when it is not one.</summary>
    public static DateTimeOffset? ParseCimDateTime(string? text)
    {
        if (text is not { Length: 25 } || (text[21] != '+' && text[21] != '-'))
        {
            return null;
        }

        if (!DateTime.TryParseExact(text[..21], "yyyyMMddHHmmss.ffffff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            || !int.TryParse(text[22..], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 14 * 60)
        {
            return null;
        }

        var offset = TimeSpan.FromMinutes(text[21] == '-' ? -minutes : minutes);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
