using System.Collections.Concurrent;
using System.Runtime.Versioning;
using ClubShell.Agent.Games.Accounts;
using ClubShell.Agent.Games.Saves;
using ClubShell.Agent.Session;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Ipc;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Windows.Processes;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace ClubShell.Agent.Games;

/// <summary>Everything the tracker needs to follow one launched game to its exit.</summary>
/// <param name="Game">Catalogue entry.</param>
/// <param name="Request">Executed launch request.</param>
/// <param name="Running">Process as reported to the Shell.</param>
/// <param name="Lease">Account-pool lease in use, when any.</param>
/// <param name="Injection">Credential injection to undo on exit, when any.</param>
/// <param name="AntiCheat">Pre-launch anti-cheat result (echoed in the exit report).</param>
/// <param name="Job">
/// Job object the game process was assigned to (disposed on exit). Not kill-on-close (D-99): the game outlives an Agent
/// restart and is ended only where that is meant (the session's end, "close game").
/// </param>
/// <param name="LaunchDurationMs">Launch latency.</param>
/// <param name="Process">
/// Handle to the game's process kept from its creation, when the Agent started the game itself; the exit is read from it,
/// so a game gone before the watcher attached still reports its real code. Taken and disposed by the watcher.
/// </param>
public sealed record GameLaunchRecord(
    Game Game,
    LaunchRequest Request,
    RunningGame Running,
    ActiveLease? Lease,
    InjectionResult? Injection,
    AntiCheatCheckResult AntiCheat,
    JobObject Job,
    int LaunchDurationMs,
    SafeProcessHandle? Process = null);

/// <summary>Raised once a tracked game has exited and all cleanup ran.</summary>
/// <param name="Record">Launch record.</param>
/// <param name="FinalState"><see cref="GameState.Exited"/> or <see cref="GameState.Killed"/>.</param>
/// <param name="ExitCode">Process exit code (-1 when unknown).</param>
/// <param name="PlayedSec">Seconds between launch and exit.</param>
/// <param name="At">Exit time.</param>
public sealed record GameExitedEventArgs(GameLaunchRecord Record, GameState FinalState, int ExitCode, int PlayedSec, DateTimeOffset At);

/// <summary>
/// Tracks running games by pid: waits for process exit, publishes <c>game.stateChanged</c>, restores injected
/// credentials, uploads cloud saves, releases account leases, sends the <see cref="LaunchReportPhase.Exit"/> report
/// (through the offline outbox when the server is unreachable) and disposes the per-launch <see cref="JobObject"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GameSessionTracker : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long after an early exit a successor (a launcher's hand-over, a bootstrapper, a game restarting itself after an
    /// update or a settings change) is looked for. 5 s was too short for a launcher that updates before it hands over:
    /// the game was reported exited while it came up, and that exit released its lease and closed its launcher (D-99).
    /// </summary>
    public static readonly TimeSpan SuccessorWait = TimeSpan.FromSeconds(60);

    /// <summary>The same for a process that ran <see cref="EarlyExit"/> or longer: a player who quits gets the Shell back soon.</summary>
    public static readonly TimeSpan LateSuccessorWait = TimeSpan.FromSeconds(15);

    /// <summary>A game process that exits within this of its start is likely to hand over to another one.</summary>
    public static readonly TimeSpan EarlyExit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SuccessorPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>How often the game's job is looked at for new processes during <see cref="GameProcessJournal.EarlyExit"/> (D-117).</summary>
    private static readonly TimeSpan JournalPoll = TimeSpan.FromSeconds(1);

    private readonly IServerClient _server;
    private readonly OfflineSessionStore _outbox;
    private readonly AccountPool _pool;
    private readonly AccountInjector _injector;
    private readonly CloudSaveSync _saves;
    private readonly PlayerSettingsSync? _playerSettings;
    private readonly IGameEventSink _events;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IClock _clock;
    private readonly ILogger<GameSessionTracker> _logger;
    private readonly ConcurrentDictionary<int, TrackedGame> _games = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly RunningGamesFile _file;

    /// <summary>Creates the tracker.</summary>
    public GameSessionTracker(
        IServerClient server,
        OfflineSessionStore outbox,
        AccountPool pool,
        AccountInjector injector,
        CloudSaveSync saves,
        IGameEventSink events,
        IOptionsMonitor<AgentSettings> settings,
        IClock clock,
        ILogger<GameSessionTracker> logger,
        PlayerSettingsSync? playerSettings = null)
    {
        _playerSettings = playerSettings;
        if (playerSettings is not null)
        {
            // The final save at the session end waits for these to close (D-114).
            playerSettings.RunningGames = () => _games.Values.Select(t => t.Record.Game.Id).ToHashSet();
        }

        _server = server;
        _outbox = outbox;
        _pool = pool;
        _injector = injector;
        _saves = saves;
        _events = events;
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _file = new RunningGamesFile(
            () =>
            {
                AgentSettings current = _settings.CurrentValue;
                return Path.Combine(current.ResolvePersistentPath(current.Paths.Cache), RunningGamesFile.FileName);
            },
            logger);
    }

    /// <summary>The games the previous Agent followed when it stopped (<see cref="RunningGamesFile"/>, D-99).</summary>
    public IReadOnlyList<RunningGameEntry> LoadPersisted() => _file.Load();

    /// <summary>Start time (UTC) of the process <paramref name="pid"/>, or <see langword="null"/> when there is none.</summary>
    public static DateTime? ProcessStartUtc(int pid)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Rewrites <see cref="RunningGamesFile"/> with the games followed now.</summary>
    private void Persist()
    {
        var entries = _games.Values.Distinct().Select(t =>
        {
            GameLaunchRecord r = t.Record;
            return new RunningGameEntry(
                r.Game.Id,
                r.Game.Title,
                r.Running.Pid,
                ProcessStartUtc(r.Running.Pid),
                r.Running.StartedAt,
                r.Request.SessionId,
                r.Request.UserId,
                r.Lease?.LeaseId ?? r.Request.AccountLeaseId,
                r.AntiCheat.Kind,
                r.LaunchDurationMs);
        }).ToList();
        _file.Save(entries);
    }

    /// <summary>A tracked game exited (after cleanup).</summary>
    public event EventHandler<GameExitedEventArgs>? Exited;

    /// <summary>Number of tracked games.</summary>
    public int Count => _games.Count;

    /// <summary>Running games as reported over IPC / heartbeat.</summary>
    public IReadOnlyList<RunningGame> ListRunning() => _games.Values.Select(t => t.Record.Running).OrderBy(r => r.StartedAt).ToList();

    /// <summary>All launch records currently tracked.</summary>
    public IReadOnlyList<GameLaunchRecord> All() => _games.Values.Select(t => t.Record).ToList();

    /// <summary>Record for <paramref name="pid"/>, or <see langword="null"/>.</summary>
    public GameLaunchRecord? Find(int pid) => _games.TryGetValue(pid, out TrackedGame? tracked) ? tracked.Record : null;

    /// <summary>Records of every running instance of <paramref name="gameId"/>.</summary>
    public IReadOnlyList<GameLaunchRecord> FindByGame(Guid gameId) => _games.Values.Where(t => t.Record.Game.Id == gameId).Select(t => t.Record).ToList();

    /// <summary>Starts following <paramref name="record"/>; returns once the watcher is attached (not when the game exits).</summary>
    public Task TrackAsync(GameLaunchRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_cts.IsCancellationRequested, this);
        var tracked = new TrackedGame(record, CancellationTokenSource.CreateLinkedTokenSource(_cts.Token)) { WatchedSince = _clock.GetTimestamp() };
        if (!_games.TryAdd(record.Running.Pid, tracked))
        {
            tracked.Ended.Dispose();
            throw IpcError.Conflict($"Pid {record.Running.Pid} is already tracked").ToException();
        }

        Persist();
        _ = tracked.Journal.Started(record.Running.Pid, null, ImageName(record.Running.Pid), record.Running.StartedAt);
        tracked.Watch = Task.Run(() => WatchAsync(tracked), CancellationToken.None);
        _ = Task.Run(() => ObserveJobAsync(tracked), CancellationToken.None);
        _logger.LogInformation("Tracking {Title} pid {Pid} (session {SessionId}, lease {LeaseId})", record.Game.Title, record.Running.Pid, record.Request.SessionId, record.Lease?.LeaseId);
        return Task.CompletedTask;
    }

    /// <summary>Marks <paramref name="pid"/> as killed by the Agent so its exit is reported as <see cref="GameState.Killed"/>.</summary>
    public void MarkKilled(int pid, AccountLeaseReleaseReason releaseReason = AccountLeaseReleaseReason.Manual)
    {
        if (_games.TryGetValue(pid, out TrackedGame? tracked))
        {
            tracked.Killed = true;
            tracked.ReleaseReason = releaseReason;
        }
    }

    /// <summary>Completes when <paramref name="pid"/> is no longer tracked (exit processed) or immediately when unknown.</summary>
    public async Task WaitForExitAsync(int pid, CancellationToken cancellationToken)
    {
        if (!_games.TryGetValue(pid, out TrackedGame? tracked) || tracked.Watch is null)
        {
            return;
        }

        await tracked.Watch.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        Task[] watchers = _games.Values.Select(t => t.Watch ?? Task.CompletedTask).ToArray();
        try
        {
            await Task.WhenAll(watchers).WaitAsync(DisposeWait).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "Tracker watchers did not finish within {Wait}", DisposeWait);
        }

        _cts.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    private async Task WatchAsync(TrackedGame tracked)
    {
        int pid = tracked.Record.Running.Pid;
        CancellationToken ct = _cts.Token;
        SafeProcessHandle? handle = tracked.Record.Process;
        tracked.Record = tracked.Record with { Process = null };
        using SafeProcessHandle? owned = handle;
        int exitCode;
        while (true)
        {
            try
            {
                exitCode = handle is not null
                    ? await ProcessWatcher.WatchHandleAsync(handle, ct).ConfigureAwait(false)
                    : await ProcessWatcher.WatchPidAsync(pid, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Agent shutting down: leave the game alone, keep leases for the next Agent instance to reconcile.
                return;
            }
            catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception)
            {
                _logger.LogDebug(ex, "Pid {Pid} already gone when the watcher attached", pid);
                exitCode = -1;
            }

            // The handle is the first process's; a successor is watched by pid.
            handle = null;

            // A launcher that hands over and exits (Counter-Strike 1.6's cstrike.exe restarts itself): follow the
            // process that carries on, so the game stays "running", can be closed and is ended with the session.
            int? next;
            try
            {
                TimeSpan wait = SuccessorWaitFor(_clock.GetElapsedTime(tracked.WatchedSince));
                next = tracked.Killed ? null : await FindSuccessorAsync(tracked, pid, wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (next is not { } successor || !_games.TryAdd(successor, tracked))
            {
                break;
            }

            _games.TryRemove(pid, out _);
            tracked.Record = tracked.Record with { Running = tracked.Record.Running with { Pid = successor } };
            tracked.WatchedSince = _clock.GetTimestamp();
            Persist();
            string? successorName = ImageName(successor);
            tracked.Journal.Exited(pid, exitCode, _clock.UtcNow);
            _ = tracked.Journal.Started(successor, null, successorName, _clock.UtcNow);
            _logger.LogInformation(
                "{Title}: pid {Pid} exited with code {ExitCode} after {RanSec}s and handed over to pid {Successor} ({Name}, runs as {Identity}); following it",
                tracked.Record.Game.Title,
                pid,
                ExitCodes.Format(exitCode),
                (int)Math.Max(0, (_clock.UtcNow - tracked.Record.Running.StartedAt).TotalSeconds),
                successor,
                successorName,
                ProcessIdentity.Describe(successor));
            await PublishAsync(new GameStateChanged(tracked.Record.Game.Id, tracked.Record.Game.Title, GameState.Running, _clock.UtcNow, successor), ct).ConfigureAwait(false);
            pid = successor;
        }

        GameLaunchRecord record = tracked.Record;
        _games.TryRemove(pid, out _);
        Persist();
        DateTimeOffset now = _clock.UtcNow;
        int playedSec = (int)Math.Max(0, (now - record.Running.StartedAt).TotalSeconds);
        GameState state = tracked.Killed ? GameState.Killed : GameState.Exited;
        _logger.LogInformation("{Title} pid {Pid} {State} with exit code {ExitCode} after {PlayedSec}s", record.Game.Title, pid, state, ExitCodes.Format(exitCode), playedSec);
        tracked.Journal.Exited(pid, exitCode, now);
        if (!tracked.Killed && GameProcessJournal.IsEarlyExit(TimeSpan.FromSeconds(playedSec)))
        {
            // D-117: "it starts, then an error comes up and it quits" — what the game's processes did, in one line.
            _logger.LogWarning(
                "{Title} ended {PlayedSec}s after its start (exit code {ExitCode}{Meaning}). Its processes: {Journal}. If the game was still on screen, its "
                + "real process ran outside what the Agent follows (list it in the card's «Процессы игры»); if it showed an error, its text and the "
                + "Windows Application event log name the cause",
                record.Game.Title,
                playedSec,
                ExitCodes.Format(exitCode),
                ExitCodes.Describe(exitCode) is { } meaning ? ": " + meaning : "",
                tracked.Journal.Summary());
        }

        try
        {
            await tracked.Ended.CancelAsync().ConfigureAwait(false);
            tracked.Ended.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Disposed with the tracker.
        }

        await PublishAsync(new GameStateChanged(record.Game.Id, record.Game.Title, state, now, pid, exitCode), ct).ConfigureAwait(false);

        if (record.Injection is not null)
        {
            try
            {
                await _injector.RestoreAsync(record.Injection, record.Game.Launcher, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Credential restore failed for {Title}", record.Game.Title);
            }
        }

        // A launcher client another game kept running for its pooled account may close now.
        await _injector.KillDeferredAsync(ct).ConfigureAwait(false);

        if (record.Lease is { } lease)
        {
            CloudSaveUpload? upload = await _saves.UploadAsync(record.Game, lease, ct).ConfigureAwait(false);
            if (_settings.CurrentValue.Games.AccountPool.ReleaseOnExit || tracked.Killed)
            {
                await _pool.ReleaseAsync(lease.LeaseId, tracked.ReleaseReason ?? AccountLeaseReleaseReason.Exit, upload, ct).ConfigureAwait(false);
            }
        }
        else if (record.Request.AccountLeaseId is { } adoptedLease)
        {
            // A game taken back after an Agent restart: its lease is known by id only.
            await _pool.ReleaseUnheldAsync(record.Game.Id, adoptedLease, tracked.ReleaseReason ?? AccountLeaseReleaseReason.Exit, ct).ConfigureAwait(false);
        }

        var report = new LaunchReport(
            record.Request.SessionId,
            record.Request.UserId,
            LaunchResult.Success(pid, record.Running.StartedAt, record.Lease?.LeaseId),
            record.LaunchDurationMs,
            record.Game.Launcher,
            record.AntiCheat,
            LaunchReportPhase.Exit,
            exitCode,
            playedSec);
        await _outbox.SendLaunchReportAsync(_server, record.Game.Id, report, ct).ConfigureAwait(false);

        // After the account is back in the pool and the exit is reported: the settings upload must not hold up the
        // session-end cleanup, which only waits a few seconds for exit processing.
        if (_playerSettings is not null)
        {
            await _playerSettings.SaveAsync(record.Game, record.Request.UserId, ct).ConfigureAwait(false);
        }

        try
        {
            record.Job.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Job dispose failed for pid {Pid}", pid);
        }

        try
        {
            Exited?.Invoke(this, new GameExitedEventArgs(record, state, exitCode, playedSec, now));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GameSessionTracker.Exited handler threw");
        }
    }

    /// <summary>How long a successor is looked for after a process that ran <paramref name="ran"/> exited.</summary>
    public static TimeSpan SuccessorWaitFor(TimeSpan ran) => ran < EarlyExit ? SuccessorWait : LateSuccessorWait;

    /// <summary>
    /// The process a game's exited launcher handed over to, looked for during <paramref name="wait"/> (real time):
    /// first what is left in the game's job (children inherit it; a configured game image such as <c>war3.exe</c>
    /// first), else a process with one of the game's image names in the same session, started since the launch and not
    /// tracked already — one a launcher started outside the job (through a broker) is put into it.
    /// </summary>
    private async Task<int?> FindSuccessorAsync(TrackedGame tracked, int exitedPid, TimeSpan wait, CancellationToken cancellationToken)
    {
        GameLaunchRecord record = tracked.Record;
        IReadOnlyList<string> names = GameImages.All(record.Game);
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        while (true)
        {
            if (Successor(record, exitedPid, names, tracked.SessionId) is { } found)
            {
                return found;
            }

            if (Environment.TickCount64 >= deadline)
            {
                _logger.LogInformation(
                    "{Title}: pid {Pid} exited and no process of the game ({Names}) followed within {Wait}s",
                    record.Game.Title,
                    exitedPid,
                    string.Join(", ", names),
                    (int)wait.TotalSeconds);
                return null;
            }

            await Task.Delay(SuccessorPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private int? Successor(GameLaunchRecord record, int exitedPid, IReadOnlyList<string> names, uint? sessionId)
    {
        try
        {
            List<(int Pid, string? Name)> inJob = record.Job.QueryProcessIds()
                .Where(id => id != exitedPid && !_games.ContainsKey(id))
                .Select(id => (id, ImageName(id)))
                .ToList();
            if (GameImages.ChooseInJob(inJob, record.Game) is { } chosen)
            {
                return chosen;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Job of {Title} not queryable", record.Game.Title);
        }

        if (sessionId is null)
        {
            return null;
        }

        DateTime launchedLocal = record.Running.StartedAt.LocalDateTime.AddSeconds(-5);
        foreach (string name in names)
        {
            foreach (System.Diagnostics.Process candidate in System.Diagnostics.Process.GetProcessesByName(name))
            {
                using (candidate)
                {
                    try
                    {
                        if (candidate.Id != exitedPid && !_games.ContainsKey(candidate.Id) && (uint)candidate.SessionId == sessionId && candidate.StartTime >= launchedLocal)
                        {
                            AdoptIntoJob(record, candidate.Id, name);
                            return candidate.Id;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // Exited meanwhile or not queryable.
                    }
                }
            }
        }

        return ChildOutsideJob(record, exitedPid, sessionId.Value, launchedLocal);
    }

    /// <summary>
    /// D-117: a process the exited one started outside the game's job — a launcher that creates the game with
    /// <c>CREATE_BREAKAWAY_FROM_JOB</c>, which the job allows — in the same session and since the launch; put into the job.
    /// </summary>
    private int? ChildOutsideJob(GameLaunchRecord record, int exitedPid, uint sessionId, DateTime launchedLocal)
    {
        IReadOnlyList<ProcessSnapshotEntry> snapshot;
        try
        {
            snapshot = ProcessKiller.Snapshot();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _logger.LogDebug(ex, "Process snapshot failed while looking for the successor of {Title}", record.Game.Title);
            return null;
        }

        var processes = snapshot.Select(e => (e.Pid, e.ParentPid, (string?)e.ExeName)).ToList();
        var rejected = new HashSet<int>();
        while (GameImages.ChooseChild(processes, exitedPid, record.Game, p => _games.ContainsKey(p) || rejected.Contains(p)) is { } child)
        {
            try
            {
                using System.Diagnostics.Process candidate = System.Diagnostics.Process.GetProcessById(child);
                if ((uint)candidate.SessionId == sessionId && candidate.StartTime >= launchedLocal)
                {
                    AdoptIntoJob(record, child, candidate.ProcessName);
                    return child;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Exited meanwhile or not queryable.
            }

            _ = rejected.Add(child);
        }

        return null;
    }

    /// <summary>
    /// D-117: logs every process that shows up in the game's job during <see cref="GameProcessJournal.EarlyExit"/> and how
    /// it ends, into the game's <see cref="GameProcessJournal"/>. Stops with the game.
    /// </summary>
    private async Task ObserveJobAsync(TrackedGame tracked)
    {
        CancellationToken ct;
        try
        {
            ct = tracked.Ended.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        long until = Environment.TickCount64 + (long)GameProcessJournal.EarlyExit.TotalMilliseconds;
        try
        {
            while (!ct.IsCancellationRequested && Environment.TickCount64 < until)
            {
                List<int> fresh;
                try
                {
                    fresh = tracked.Record.Job.QueryProcessIds().Where(p => !tracked.Journal.Contains(p)).ToList();
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                if (fresh.Count > 0)
                {
                    Dictionary<int, ProcessSnapshotEntry> byPid;
                    try
                    {
                        byPid = ProcessKiller.Snapshot().GroupBy(e => e.Pid).ToDictionary(g => g.Key, g => g.First());
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        byPid = [];
                    }

                    foreach (int pid in fresh)
                    {
                        ProcessSnapshotEntry? entry = byPid.GetValueOrDefault(pid);
                        string? name = entry?.ExeName ?? ImageName(pid);
                        if (tracked.Journal.Started(pid, entry?.ParentPid, name, _clock.UtcNow))
                        {
                            _logger.LogInformation("{Title}: {Name} pid {Pid} (parent {Parent}, runs as {Identity}) started in the game's job", tracked.Record.Game.Title, name, pid, entry?.ParentPid, ProcessIdentity.Describe(pid));
                            _ = Task.Run(() => WatchJobProcessAsync(tracked, pid, name, ct), CancellationToken.None);
                        }
                    }
                }

                await Task.Delay(JournalPoll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The game ended or the Agent stops.
        }
    }

    /// <summary>Logs how a process of the game's job ended (D-117).</summary>
    private async Task WatchJobProcessAsync(TrackedGame tracked, int pid, string? name, CancellationToken ct)
    {
        DateTimeOffset started = _clock.UtcNow;
        int code;
        try
        {
            code = await ProcessWatcher.WatchPidAsync(pid, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception)
        {
            code = -1;
        }

        tracked.Journal.Exited(pid, code, _clock.UtcNow);
        int ran = (int)Math.Max(0, (_clock.UtcNow - started).TotalSeconds);
        if (code == 0)
        {
            _logger.LogInformation("{Title}: {Name} pid {Pid} exited with code 0 after {RanSec}s", tracked.Record.Game.Title, name, pid, ran);
        }
        else
        {
            _logger.LogWarning(
                "{Title}: {Name} pid {Pid} exited with code {ExitCode}{Meaning} after {RanSec}s",
                tracked.Record.Game.Title,
                name,
                pid,
                ExitCodes.Format(code),
                ExitCodes.Describe(code) is { } meaning ? " (" + meaning + ")" : "",
                ran);
        }
    }

    /// <summary>A successor found outside the game's job goes into it, so the job's kill-on-close still ends it with the game.</summary>
    private void AdoptIntoJob(GameLaunchRecord record, int pid, string name)
    {
        try
        {
            record.Job.Assign(pid);
            _logger.LogInformation("{Title}: {Name} pid {Pid} started outside the game's job; assigned to it", record.Game.Title, name, pid);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            _logger.LogInformation(ex, "{Title}: {Name} pid {Pid} runs outside the game's job and cannot join it; it is followed by pid", record.Game.Title, name, pid);
        }
    }

    private static string? ImageName(int pid)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task PublishAsync(GameStateChanged change, CancellationToken cancellationToken)
    {
        try
        {
            await _events.PublishAsync(change, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "game.stateChanged publish failed for {GameId}", change.GameId);
        }
    }

    private sealed class TrackedGame
    {
        public TrackedGame(GameLaunchRecord record, CancellationTokenSource ended)
        {
            Record = record;
            Ended = ended;
            SessionId = ClubShell.Windows.Native.Kernel32.ProcessIdToSessionId((uint)record.Running.Pid, out uint session) ? session : null;
        }

        /// <summary>Re-pointed at the successor when a launcher hands over (see <c>FindSuccessorAsync</c>).</summary>
        public GameLaunchRecord Record { get; set; }

        /// <summary>WTS session of the launched process, for finding its successor.</summary>
        public uint? SessionId { get; }

        public Task? Watch { get; set; }

        /// <summary>Monotonic timestamp since the current process is followed.</summary>
        public long WatchedSince { get; set; }

        public bool Killed { get; set; }

        public AccountLeaseReleaseReason? ReleaseReason { get; set; }

        /// <summary>The game's processes since its start (D-117).</summary>
        public GameProcessJournal Journal { get; } = new();

        /// <summary>Cancelled once the game's exit is processed: ends the job observation (D-117).</summary>
        public CancellationTokenSource Ended { get; }
    }
}
