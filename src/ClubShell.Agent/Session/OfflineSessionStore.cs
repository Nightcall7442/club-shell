using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Users;
using ClubShell.Contracts.Wallet;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using PlaySession = ClubShell.Contracts.Sessions.Session;

namespace ClubShell.Agent.Session;

/// <summary>The <c>POST /sessions</c> call still owed to the server for a session created offline.</summary>
/// <param name="Request">Create request (<c>startedAt</c> and <c>clientSessionId</c> set).</param>
/// <param name="IdempotencyKey">Key reused on every replay so the server never creates a duplicate.</param>
public sealed record OfflineSessionCreate(SessionCreateRequest Request, Guid IdempotencyKey);

/// <summary>
/// An offline-created session that ended before the server ever saw it: its create call and its end report, replayed in
/// that order by <see cref="OfflineSessionStore.FlushAsync"/> so the play is charged once the server is back.
/// </summary>
/// <param name="Id">Row id.</param>
/// <param name="Create">The create call still owed (with <c>startedAt</c> and <c>clientSessionId</c>).</param>
/// <param name="End">The end report (reason, seconds used, end time).</param>
/// <param name="Attempts">Rejected replays so far.</param>
public sealed record FinishedOfflineSession(long Id, OfflineSessionCreate Create, SessionEndReport End, int Attempts);

/// <summary>Session row loaded from the store.</summary>
/// <param name="Session">Persisted session (seconds as of <paramref name="UpdatedAt"/>).</param>
/// <param name="UpdatedAt">Time of the last save; the restorer subtracts the gap from the remaining time.</param>
/// <param name="PendingCreate">Create call still owed to the server, when created offline.</param>
public sealed record StoredSession(PlaySession Session, DateTimeOffset UpdatedAt, OfflineSessionCreate? PendingCreate);

/// <summary>Outbox row.</summary>
/// <param name="Id">Row id (FIFO order).</param>
/// <param name="SessionId">Target session.</param>
/// <param name="Event">Event to replay.</param>
/// <param name="CreatedAt">Enqueue time.</param>
/// <param name="Attempts">Delivery attempts that ended in a non-retryable error.</param>
public sealed record QueuedSessionEvent(long Id, Guid SessionId, SessionEvent Event, DateTimeOffset CreatedAt, int Attempts);

/// <summary>Outbox counters.</summary>
/// <param name="Pending">Events waiting for delivery.</param>
/// <param name="DeadLettered">Events given up on.</param>
/// <param name="OldestPendingAt">Enqueue time of the oldest pending event.</param>
public sealed record OfflineQueueStats(int Pending, int DeadLettered, DateTimeOffset? OldestPendingAt);

/// <summary>Outcome of one <see cref="OfflineSessionStore.FlushAsync"/> round; maps onto <c>offlineQueueFlushed</c>.</summary>
/// <param name="Sent">Events acknowledged by the server.</param>
/// <param name="DeadLettered">Events moved to the dead-letter set during this round.</param>
/// <param name="Remaining">Events still pending (server unreachable or backoff active).</param>
/// <param name="OfflineFrom">Enqueue time of the oldest event sent in this round.</param>
/// <param name="OfflineTo">Enqueue time of the newest event sent in this round.</param>
public sealed record OfflineFlushResult(int Sent, int DeadLettered, int Remaining, DateTimeOffset? OfflineFrom, DateTimeOffset? OfflineTo)
{
    /// <summary>Round that sent nothing and changed nothing.</summary>
    public static OfflineFlushResult Empty { get; } = new(0, 0, 0, null, null);
}

/// <summary>
/// SQLite store (<c>offline.storePath</c>, WAL) holding the current session, the session-event outbox, the
/// launch-report outbox and the offline login cache (ARCHITECTURE.md §8). One connection per operation
/// (Microsoft.Data.Sqlite pools them); writes are serialized by a semaphore so callers never see <c>SQLITE_BUSY</c>.
/// </summary>
public sealed class OfflineSessionStore : IDisposable
{
    /// <summary>Non-retryable delivery failures after which an event is dead-lettered.</summary>
    public const int MaxDeliveryAttempts = 5;

    /// <summary>PBKDF2-SHA256 iterations used by <see cref="HashPassword"/>.</summary>
    public const int Pbkdf2Iterations = 210_000;

    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinDeferral = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeadLetterRetention = TimeSpan.FromDays(30);
    private const int DeadLetterCap = 1000;

    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IClock _clock;
    private readonly ILogger<OfflineSessionStore> _logger;
    private readonly ITokenStore? _tokens;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;
    private long _nextFlushAllowedAt;
    private TimeSpan _backoff = MinBackoff;
    private bool _backoffActive;

    /// <summary>Finished sessions waiting for another open session to end: row id → last refusal and how long to wait after it.</summary>
    private readonly ConcurrentDictionary<long, (long At, TimeSpan Delay)> _deferredFinished = new();

    /// <summary>
    /// Creates the store; the file is created on first use. <paramref name="tokens"/> tells whose player token a queued
    /// sign-out may still be replayed with (<see cref="QueueLogoutAsync"/>); without it queued sign-outs are not replayed.
    /// </summary>
    public OfflineSessionStore(IOptionsMonitor<AgentSettings> settings, IClock clock, ILogger<OfflineSessionStore> logger, ITokenStore? tokens = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _tokens = tokens;
        var current = settings.CurrentValue;
        DatabasePath = current.ResolvePersistentPath(current.Offline.StorePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString();
    }

    /// <summary>Absolute path of the database file.</summary>
    public string DatabasePath { get; }

    /// <summary>Time before which <see cref="FlushAsync"/> returns without contacting the server (exponential backoff after a failure).</summary>
    public TimeSpan FlushBackoffRemaining
    {
        get
        {
            if (!_backoffActive)
            {
                return TimeSpan.Zero;
            }

            var elapsed = _clock.GetElapsedTime(_nextFlushAllowedAt);
            return elapsed >= TimeSpan.Zero ? TimeSpan.Zero : -elapsed;
        }
    }

    /// <summary>Creates the schema when missing and switches the file to WAL. Idempotent; every operation calls it.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS sessions(
                    id TEXT PRIMARY KEY,
                    json TEXT NOT NULL,
                    state TEXT NOT NULL,
                    updatedAt TEXT NOT NULL,
                    createJson TEXT NULL,
                    createKey TEXT NULL);
                CREATE TABLE IF NOT EXISTS events(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    sessionId TEXT NOT NULL,
                    json TEXT NOT NULL,
                    createdAt TEXT NOT NULL,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    deadLetter INTEGER NOT NULL DEFAULT 0,
                    lastError TEXT NULL);
                CREATE INDEX IF NOT EXISTS ix_events_pending ON events(deadLetter, id);
                CREATE TABLE IF NOT EXISTS reports(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    gameId TEXT NOT NULL,
                    json TEXT NOT NULL,
                    createdAt TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS users(
                    username TEXT PRIMARY KEY,
                    userId TEXT NOT NULL,
                    hash TEXT NULL,
                    userJson TEXT NOT NULL,
                    cachedAt TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_users_userId ON users(userId);
                CREATE TABLE IF NOT EXISTS finished(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    createJson TEXT NOT NULL,
                    createKey TEXT NOT NULL,
                    endJson TEXT NOT NULL,
                    createdAt TEXT NOT NULL,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    lastError TEXT NULL);
                CREATE TABLE IF NOT EXISTS pins(
                    userId TEXT PRIMARY KEY,
                    hash TEXT NOT NULL,
                    cachedAt TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS logouts(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    userId TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    createdAt TEXT NOT NULL);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
            _logger.LogInformation("Offline store ready at {Path}", DatabasePath);
        }
        finally
        {
            _initLock.Release();
        }
    }

    #region Sessions

    /// <summary>Upserts the current session (only one row is kept) together with the create call still owed to the server.</summary>
    public async Task SaveSessionAsync(PlaySession session, OfflineSessionCreate? pendingCreate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM sessions WHERE id <> @id;
                INSERT INTO sessions(id, json, state, updatedAt, createJson, createKey)
                VALUES (@id, @json, @state, @updatedAt, @createJson, @createKey)
                ON CONFLICT(id) DO UPDATE SET
                    json = excluded.json,
                    state = excluded.state,
                    updatedAt = excluded.updatedAt,
                    createJson = excluded.createJson,
                    createKey = excluded.createKey;
                """;
            command.Parameters.AddWithValue("@id", session.Id.ToString("D"));
            command.Parameters.AddWithValue("@json", JsonDefaults.Serialize(session));
            command.Parameters.AddWithValue("@state", StateName(session.State));
            command.Parameters.AddWithValue("@updatedAt", Stamp(_clock.UtcNow));
            command.Parameters.AddWithValue("@createJson", pendingCreate is null ? DBNull.Value : (object)JsonDefaults.Serialize(pendingCreate.Request));
            command.Parameters.AddWithValue("@createKey", pendingCreate is null ? DBNull.Value : (object)pendingCreate.IdempotencyKey.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Loads the persisted open session, or <see langword="null"/> when none (ended rows are ignored).</summary>
    public async Task<StoredSession?> LoadCurrentAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json, updatedAt, createJson, createKey FROM sessions
            WHERE state NOT IN ('idle', 'ended')
            ORDER BY updatedAt DESC LIMIT 1;
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        PlaySession? session;
        try
        {
            session = JsonDefaults.Deserialize<PlaySession>(reader.GetString(0));
        }
        catch (System.Text.Json.JsonException ex)
        {
            _logger.LogWarning(ex, "Persisted session is unreadable and will be discarded");
            return null;
        }

        if (session is null)
        {
            return null;
        }

        var updatedAt = ParseStamp(reader.GetString(1));
        OfflineSessionCreate? pending = null;
        if (!reader.IsDBNull(2) && !reader.IsDBNull(3))
        {
            var request = JsonDefaults.Deserialize<SessionCreateRequest>(reader.GetString(2));
            if (request is not null && Guid.TryParse(reader.GetString(3), out var key))
            {
                pending = new OfflineSessionCreate(request, key);
            }
        }

        return new StoredSession(session, updatedAt, pending);
    }

    /// <summary>Keeps an offline-created session that ended before the server saw it, for <see cref="FlushAsync"/>.</summary>
    public async Task QueueFinishedAsync(OfflineSessionCreate create, SessionEndReport end, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(end);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            // Its queued events go: the server never knew the session, and the create + end replay carries what billing
            // needs (start, end, seconds used); events posted to an ended session would only be rejected.
            command.CommandText = """
                INSERT INTO finished(createJson, createKey, endJson, createdAt) VALUES (@createJson, @createKey, @endJson, @createdAt);
                DELETE FROM events WHERE sessionId = @sessionId;
                """;
            command.Parameters.AddWithValue("@sessionId", (create.Request.ClientSessionId ?? Guid.Empty).ToString("D"));
            command.Parameters.AddWithValue("@createJson", JsonDefaults.Serialize(create.Request));
            command.Parameters.AddWithValue("@createKey", create.IdempotencyKey.ToString("D"));
            command.Parameters.AddWithValue("@endJson", JsonDefaults.Serialize(end));
            command.Parameters.AddWithValue("@createdAt", Stamp(_clock.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Finished offline sessions still owed to the server (fewer than <see cref="MaxDeliveryAttempts"/> rejections), oldest first.</summary>
    public async Task<IReadOnlyList<FinishedOfflineSession>> PendingFinishedAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, createJson, createKey, endJson, attempts FROM finished WHERE attempts < @max ORDER BY id;";
        command.Parameters.AddWithValue("@max", MaxDeliveryAttempts);
        var result = new List<FinishedOfflineSession>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var request = JsonDefaults.Deserialize<SessionCreateRequest>(reader.GetString(1));
            var end = JsonDefaults.Deserialize<SessionEndReport>(reader.GetString(3));
            if (request is not null && end is not null && Guid.TryParse(reader.GetString(2), out var key))
            {
                result.Add(new FinishedOfflineSession(reader.GetInt64(0), new OfflineSessionCreate(request, key), end, reader.GetInt32(4)));
            }
        }

        return result;
    }

    /// <summary>
    /// Types of the events of <paramref name="sessionId"/> the server has not taken yet, an end still owed as a finished
    /// offline session included: until they are delivered the server's view of that session is older than this PC's.
    /// </summary>
    public async Task<IReadOnlySet<SessionEventType>> UndeliveredAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var types = new HashSet<SessionEventType>();
        using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT DISTINCT json_extract(json, '$.type') FROM events WHERE deadLetter = 0 AND sessionId = @sessionId AND json_valid(json);";
            command.Parameters.AddWithValue("@sessionId", sessionId.ToString("D"));
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0) && Enum.TryParse<SessionEventType>(reader.GetString(0), ignoreCase: true, out var type))
                {
                    types.Add(type);
                }
            }
        }

        if ((await PendingFinishedAsync(cancellationToken).ConfigureAwait(false)).Any(f => f.Create.Request.ClientSessionId == sessionId))
        {
            types.Add(SessionEventType.Ended);
        }

        return types;
    }

    /// <summary>Removes every persisted session row (called once a session is settled).</summary>
    public async Task ClearSessionAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM sessions;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Renames a session (the server declined the client-generated id at replay): the session row and every queued event
    /// are rewritten with <paramref name="newId"/>.
    /// </summary>
    public async Task RemapSessionAsync(Guid oldId, Guid newId, CancellationToken cancellationToken)
    {
        if (oldId == newId)
        {
            return;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction();
            var rewrites = new List<(long Id, string Json)>();
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT id, json FROM events WHERE sessionId = @old;";
                select.Parameters.AddWithValue("@old", oldId.ToString("D"));
                using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var sessionEvent = JsonDefaults.Deserialize<SessionEvent>(reader.GetString(1));
                    if (sessionEvent is not null)
                    {
                        rewrites.Add((reader.GetInt64(0), JsonDefaults.Serialize(sessionEvent with { SessionId = newId })));
                    }
                }
            }

            foreach (var (id, json) in rewrites)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE events SET sessionId = @new, json = @json WHERE id = @id;";
                update.Parameters.AddWithValue("@new", newId.ToString("D"));
                update.Parameters.AddWithValue("@json", json);
                update.Parameters.AddWithValue("@id", id);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using (var session = connection.CreateCommand())
            {
                session.Transaction = transaction;
                session.CommandText = "UPDATE sessions SET id = @new WHERE id = @old;";
                session.Parameters.AddWithValue("@new", newId.ToString("D"));
                session.Parameters.AddWithValue("@old", oldId.ToString("D"));
                await session.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
            _logger.LogInformation("Remapped offline session {OldId} to server id {NewId} ({Events} queued events rewritten)", oldId, newId, rewrites.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    #endregion

    #region Outbox

    /// <summary>Appends an event to the outbox. When <c>offline.maxQueue</c> is reached the oldest pending event is dropped.</summary>
    public async Task EnqueueEventAsync(SessionEvent sessionEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionEvent);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var max = Math.Max(1, _settings.CurrentValue.Offline.MaxQueue);
            using (var count = connection.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM events WHERE deadLetter = 0;";
                var pending = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (pending >= max)
                {
                    using var drop = connection.CreateCommand();
                    drop.CommandText = "DELETE FROM events WHERE id IN (SELECT id FROM events WHERE deadLetter = 0 ORDER BY id LIMIT @n);";
                    drop.Parameters.AddWithValue("@n", pending - max + 1);
                    var dropped = await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    _logger.LogWarning("Offline outbox full ({Max}); dropped {Dropped} oldest event(s)", max, dropped);
                }
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO events(sessionId, json, createdAt) VALUES (@sessionId, @json, @createdAt);";
            insert.Parameters.AddWithValue("@sessionId", sessionEvent.SessionId.ToString("D"));
            insert.Parameters.AddWithValue("@json", JsonDefaults.Serialize(sessionEvent));
            insert.Parameters.AddWithValue("@createdAt", Stamp(_clock.UtcNow));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Oldest pending events (FIFO), at most <paramref name="max"/>. Rows stay in the outbox until <see cref="AckAsync"/>.</summary>
    public async Task<IReadOnlyList<QueuedSessionEvent>> DequeueBatchAsync(int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, sessionId, json, createdAt, attempts FROM events WHERE deadLetter = 0 ORDER BY id LIMIT @max;";
        command.Parameters.AddWithValue("@max", max);
        var result = new List<QueuedSessionEvent>();
        var corrupt = new List<long>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                SessionEvent? sessionEvent = null;
                try
                {
                    sessionEvent = JsonDefaults.Deserialize<SessionEvent>(reader.GetString(2));
                }
                catch (System.Text.Json.JsonException)
                {
                    // Handled below.
                }

                if (sessionEvent is null || !Guid.TryParse(reader.GetString(1), out var sessionId))
                {
                    corrupt.Add(id);
                    continue;
                }

                result.Add(new QueuedSessionEvent(id, sessionId, sessionEvent, ParseStamp(reader.GetString(3)), reader.GetInt32(4)));
            }
        }

        if (corrupt.Count > 0)
        {
            await DeadLetterAsync(corrupt, "unreadable row", cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Deletes delivered events.</summary>
    public Task AckAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken) =>
        UpdateByIdsAsync("DELETE FROM events WHERE id IN ({0});", ids, null, cancellationToken);

    /// <summary>Records a non-retryable failure; rows reaching <see cref="MaxDeliveryAttempts"/> are dead-lettered.</summary>
    public Task MarkFailedAsync(IReadOnlyCollection<long> ids, string error, CancellationToken cancellationToken) =>
        UpdateByIdsAsync(
            "UPDATE events SET attempts = attempts + 1, lastError = @error, deadLetter = CASE WHEN attempts + 1 >= " + MaxDeliveryAttempts.ToString(CultureInfo.InvariantCulture) + " THEN 1 ELSE 0 END WHERE id IN ({0});",
            ids,
            error,
            cancellationToken);

    /// <summary>Gives up on the events (kept for diagnostics until <see cref="PurgeAsync"/>).</summary>
    public Task DeadLetterAsync(IReadOnlyCollection<long> ids, string reason, CancellationToken cancellationToken) =>
        UpdateByIdsAsync("UPDATE events SET deadLetter = 1, lastError = @error WHERE id IN ({0});", ids, reason, cancellationToken);

    /// <summary>Outbox counters for heartbeats and telemetry.</summary>
    public async Task<OfflineQueueStats> GetQueueStatsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM events WHERE deadLetter = 0) + (SELECT COUNT(*) FROM reports) + (SELECT COUNT(*) FROM finished WHERE attempts < @max) + (SELECT COUNT(*) FROM logouts),
                (SELECT COUNT(*) FROM events WHERE deadLetter = 1) + (SELECT COUNT(*) FROM finished WHERE attempts >= @max),
                (SELECT MIN(createdAt) FROM (SELECT createdAt FROM events WHERE deadLetter = 0 UNION ALL SELECT createdAt FROM reports UNION ALL SELECT createdAt FROM finished WHERE attempts < @max UNION ALL SELECT createdAt FROM logouts));
            """;
        command.Parameters.AddWithValue("@max", MaxDeliveryAttempts);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new OfflineQueueStats(0, 0, null);
        }

        return new OfflineQueueStats(reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : ParseStamp(reader.GetString(2)));
    }

    /// <summary>
    /// Sends <c>POST /games/{id}/launch-report</c>. When the server cannot be reached (transport failure, timeout,
    /// retryable or auth error, or the Agent stopping) the report is kept in the outbox and replayed by
    /// <see cref="FlushAsync"/>; any other rejection is logged and the report dropped. Never throws for delivery failures.
    /// </summary>
    public async Task SendLaunchReportAsync(IServerClient server, Guid gameId, LaunchReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(report);

        // A catalogue value newer than this build reads as Unknown; "unknown" is not a wire value, so never send it.
        if (report.Launcher == LauncherType.Unknown)
        {
            _logger.LogWarning("Launch report ({Phase}) for game {GameId} not sent: its launcher is unknown to this Agent", report.Phase, gameId);
            return;
        }

        if (report.AntiCheat.Kind == AntiCheatKind.Unknown)
        {
            // No checker exists for it, so nothing was checked.
            report = report with { AntiCheat = report.AntiCheat with { Kind = AntiCheatKind.None } };
        }

        try
        {
            await server.SendLaunchReportAsync(gameId, report, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (ServerApiException ex) when (!IsUndelivered(ex))
        {
            _logger.LogWarning("Launch report ({Phase}) for game {GameId} rejected: {Code} ({Message}); dropped", report.Phase, gameId, ex.Code, ex.Message);
            return;
        }
        catch (Exception ex) when (IsUndelivered(ex))
        {
            _logger.LogWarning("Launch report ({Phase}) for game {GameId} not delivered ({Message}); queued for replay", report.Phase, gameId, ex.Message);
        }

        try
        {
            await InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            await _writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                using var connection = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO reports(gameId, json, createdAt) VALUES (@gameId, @json, @createdAt);
                    DELETE FROM reports WHERE id NOT IN (SELECT id FROM reports ORDER BY id DESC LIMIT @max);
                    """;
                command.Parameters.AddWithValue("@gameId", gameId.ToString("D"));
                command.Parameters.AddWithValue("@json", JsonDefaults.Serialize(report));
                command.Parameters.AddWithValue("@createdAt", Stamp(_clock.UtcNow));
                command.Parameters.AddWithValue("@max", Math.Max(1, _settings.CurrentValue.Offline.MaxQueue));
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or ObjectDisposedException)
        {
            _logger.LogWarning(ex, "Launch report for game {GameId} could not be queued; it is lost", gameId);
        }
    }

    /// <summary>
    /// Replays the outbox through <c>POST /sessions/{id}/events</c> in FIFO batches of ≤ 100 grouped by session, then the
    /// queued launch reports (≤ 100 per round). A retryable failure (server unreachable, auth) stops the round and arms
    /// an exponential backoff (5 s → 5 min); any other server error counts one attempt and dead-letters the event batch
    /// after <see cref="MaxDeliveryAttempts"/>, or drops the launch report.
    /// </summary>
    public async Task<OfflineFlushResult> FlushAsync(IServerClient server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (FlushBackoffRemaining > TimeSpan.Zero)
        {
            var stats = await GetQueueStatsAsync(cancellationToken).ConfigureAwait(false);
            return new OfflineFlushResult(0, 0, stats.Pending, null, null);
        }

        DateTimeOffset? from = null;
        DateTimeOffset? to = null;
        // Finished offline sessions first: they are older than anything still queued for a session the server knows.
        var (sent, deadLettered, stopped) = await ReplayFinishedAsync(server, cancellationToken).ConfigureAwait(false);
        while (!stopped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = await DequeueBatchAsync(SessionEventsBatch.MaxEvents, cancellationToken).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }

            var sessionId = batch[0].SessionId;
            var run = new List<QueuedSessionEvent>();
            foreach (var item in batch)
            {
                if (item.SessionId != sessionId)
                {
                    break;
                }

                run.Add(item);
            }

            var ids = run.Select(e => e.Id).ToArray();
            var key = BatchKey(sessionId, ids[0], ids[^1]);
            try
            {
                await server.PostSessionEventsAsync(sessionId, new SessionEventsBatch(run.Select(e => e.Event).ToArray()), key, cancellationToken).ConfigureAwait(false);
                await AckAsync(ids, cancellationToken).ConfigureAwait(false);
                sent += run.Count;
                from ??= run[0].CreatedAt;
                to = run[^1].CreatedAt;
                ResetBackoff();
            }
            catch (ServerApiException ex) when (ex.IsRetryable || ex.IsAuthFailure)
            {
                _logger.LogWarning("Offline flush paused: {Code} ({Message}); next attempt in {Backoff}", ex.Code, ex.Message, _backoff);
                ArmBackoff();
                stopped = true;
            }
            catch (ServerApiException ex)
            {
                var exhausted = run.Count(e => e.Attempts + 1 >= MaxDeliveryAttempts);
                await MarkFailedAsync(ids, $"{ex.Code}: {ex.Message}", cancellationToken).ConfigureAwait(false);
                deadLettered += exhausted;
                _logger.LogWarning("Offline flush batch for session {SessionId} rejected: {Code} ({Message}); {DeadLettered} dead-lettered", sessionId, ex.Code, ex.Message, exhausted);
                if (ex.Code == ErrorCode.NotFound)
                {
                    // The session does not exist server-side; nothing else for it will succeed either.
                    ArmBackoff();
                    stopped = true;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (ex is HttpRequestException or OperationCanceledException or TimeoutException))
            {
                _logger.LogWarning(ex, "Offline flush transport failure; next attempt in {Backoff}", _backoff);
                ArmBackoff();
                stopped = true;
            }
        }

        if (!stopped)
        {
            foreach (var (id, gameId, report, createdAt) in await PendingLaunchReportsAsync(cancellationToken).ConfigureAwait(false))
            {
                if (report is not null)
                {
                    try
                    {
                        await server.SendLaunchReportAsync(gameId, report, cancellationToken).ConfigureAwait(false);
                        sent++;
                        from = from is { } first && first <= createdAt ? first : createdAt;
                        to = to is { } last && last >= createdAt ? last : createdAt;
                        ResetBackoff();
                    }
                    catch (ServerApiException ex) when (!IsUndelivered(ex))
                    {
                        _logger.LogWarning("Queued launch report for game {GameId} rejected: {Code} ({Message}); dropped", gameId, ex.Code, ex.Message);
                    }
                    catch (Exception ex) when (IsUndelivered(ex) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                    {
                        _logger.LogWarning("Launch report replay paused ({Message}); next attempt in {Backoff}", ex.Message, _backoff);
                        ArmBackoff();
                        break;
                    }
                }

                await UpdateByIdsAsync("DELETE FROM reports WHERE id IN ({0});", [id], null, cancellationToken).ConfigureAwait(false);
            }

            // Last: a sign-out settles any session still open with the time of its replay, so every `ended` goes first.
            sent += await ReplayLogoutsAsync(server, cancellationToken).ConfigureAwait(false);
        }

        var remaining = (await GetQueueStatsAsync(cancellationToken).ConfigureAwait(false)).Pending;
        if (sent > 0 || deadLettered > 0)
        {
            _logger.LogInformation("Offline flush: sent={Sent} deadLettered={DeadLettered} remaining={Remaining}", sent, deadLettered, remaining);
        }

        return new OfflineFlushResult(sent, deadLettered, remaining, from, to);
    }

    /// <summary>
    /// Replays every finished offline session as <c>POST /sessions</c> (same idempotency key, so a repeat after a lost
    /// answer is the same session) and <c>POST /sessions/{id}/end</c>. Returns the number replayed, the number given up, and
    /// whether the round stopped (server unreachable: backoff armed). A rejection counts one attempt and keeps the row for
    /// diagnostics; <c>sessionAlreadyActive</c> only defers the row (15 s → 5 min).
    /// </summary>
    private async Task<(int Sent, int DeadLettered, bool Stopped)> ReplayFinishedAsync(IServerClient server, CancellationToken cancellationToken)
    {
        var sent = 0;
        var deadLettered = 0;
        foreach (var item in await PendingFinishedAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_deferredFinished.TryGetValue(item.Id, out var deferred) && _clock.GetElapsedTime(deferred.At) < deferred.Delay)
            {
                continue;
            }

            try
            {
                var created = await server.CreateSessionAsync(item.Create.Request, item.Create.IdempotencyKey, cancellationToken).ConfigureAwait(false);
                try
                {
                    await server.EndSessionAsync(created.Id, item.End, cancellationToken).ConfigureAwait(false);
                }
                catch (ServerApiException ex) when (ex.Code == ErrorCode.SessionNotActive)
                {
                    // An earlier round got this far before its answer was lost.
                }

                await UpdateByIdsAsync("DELETE FROM finished WHERE id IN ({0});", [item.Id], null, cancellationToken).ConfigureAwait(false);
                _ = _deferredFinished.TryRemove(item.Id, out _);
                sent++;
                ResetBackoff();
                _logger.LogInformation("Offline session {SessionId} replayed: {Seconds} s played, ended {EndedAt}", created.Id, item.End.SecondsUsed, item.End.EndedAt);
            }
            catch (ServerApiException ex) when (ex.IsRetryable || ex.IsAuthFailure)
            {
                _logger.LogWarning("Offline session replay paused: {Code} ({Message}); next attempt in {Backoff}", ex.Code, ex.Message, _backoff);
                ArmBackoff();
                return (sent, deadLettered, true);
            }
            catch (ServerApiException ex) when (ex.Code == ErrorCode.SessionAlreadyActive)
            {
                // The PC or the player has another session open: temporary, so no attempt is counted. Only this row waits —
                // the `ended` that frees the PC may be in the events behind it.
                var delay = deferred.Delay == TimeSpan.Zero ? MinDeferral : deferred.Delay * 2;
                delay = delay > MaxBackoff ? MaxBackoff : delay;
                _deferredFinished[item.Id] = (_clock.GetTimestamp(), delay);
                _logger.LogInformation("Offline session {SessionId} waits for another open session ({Message}); next attempt in {Delay}", item.Create.Request.ClientSessionId, ex.Message, delay);
            }
            catch (ServerApiException ex)
            {
                deadLettered += item.Attempts + 1 >= MaxDeliveryAttempts ? 1 : 0;
                await UpdateByIdsAsync("UPDATE finished SET attempts = attempts + 1, lastError = @error WHERE id IN ({0});", [item.Id], $"{ex.Code}: {ex.Message}", cancellationToken).ConfigureAwait(false);
                _logger.LogError("Offline session {SessionId} ({Seconds} s played) rejected by the server: {Code} ({Message}); attempt {Attempt} of {Max}", item.Create.Request.ClientSessionId, item.End.SecondsUsed, ex.Code, ex.Message, item.Attempts + 1, MaxDeliveryAttempts);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (ex is HttpRequestException or OperationCanceledException or TimeoutException))
            {
                _logger.LogWarning(ex, "Offline session replay transport failure; next attempt in {Backoff}", _backoff);
                ArmBackoff();
                return (sent, deadLettered, true);
            }
        }

        return (sent, deadLettered, false);
    }

    #endregion

    #region Users

    /// <summary>
    /// Caches a user for offline login. A <see langword="null"/> <paramref name="offlineHash"/> (QR/card/token login) keeps the
    /// previously stored password hash.
    /// </summary>
    public async Task CacheUserAsync(string username, string? offlineHash, User user, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(user);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO users(username, userId, hash, userJson, cachedAt)
                VALUES (@username, @userId, @hash, @userJson, @cachedAt)
                ON CONFLICT(username) DO UPDATE SET
                    userId = excluded.userId,
                    hash = COALESCE(excluded.hash, users.hash),
                    userJson = excluded.userJson,
                    cachedAt = excluded.cachedAt;
                """;
            command.Parameters.AddWithValue("@username", NormalizeUsername(username));
            command.Parameters.AddWithValue("@userId", user.Id.ToString("D"));
            command.Parameters.AddWithValue("@hash", string.IsNullOrWhiteSpace(offlineHash) ? DBNull.Value : (object)offlineHash);
            command.Parameters.AddWithValue("@userJson", JsonDefaults.Serialize(user));
            command.Parameters.AddWithValue("@cachedAt", Stamp(_clock.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Cached profile of <paramref name="userId"/> (any age), or <see langword="null"/>.</summary>
    public async Task<User?> GetCachedUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT userJson FROM users WHERE userId = @userId ORDER BY cachedAt DESC LIMIT 1;";
        command.Parameters.AddWithValue("@userId", userId.ToString("D"));
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return json is null ? null : JsonDefaults.Deserialize<User>(json);
    }

    /// <summary>
    /// Verifies <paramref name="password"/> against the cached hash of <paramref name="username"/>. Returns the cached profile,
    /// or <see langword="null"/> when the user is unknown, the cache is older than <c>offline.userCacheTtlHours</c>, no
    /// password hash was stored, or the password is wrong.
    /// </summary>
    public async Task<User?> TryOfflineLoginAsync(string username, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT hash, userJson, cachedAt FROM users WHERE username = @username;";
        command.Parameters.AddWithValue("@username", NormalizeUsername(username));
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
        {
            return null;
        }

        var ttl = TimeSpan.FromHours(Math.Max(1, _settings.CurrentValue.Offline.UserCacheTtlHours));
        var cachedAt = ParseStamp(reader.GetString(2));
        if (_clock.UtcNow - cachedAt > ttl)
        {
            _logger.LogInformation("Offline login for {Username} refused: cache expired", username);
            return null;
        }

        if (!VerifyPassword(reader.GetString(0), password))
        {
            return null;
        }

        return JsonDefaults.Deserialize<User>(reader.GetString(1));
    }

    /// <summary>
    /// Sets the main balance of every cached row of <paramref name="userId"/> (a <c>walletUpdated</c> push, a charge taken
    /// offline), so an offline start or extension is checked against what the player really has; <paramref name="bonus"/>
    /// (D-106: the bonus account, play time only) likewise when given. No-op when not cached.
    /// </summary>
    public async Task UpdateCachedBalanceAsync(Guid userId, Money balance, Money? bonus, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<(string Username, User User)>();
            using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT username, userJson FROM users WHERE userId = @userId;";
                select.Parameters.AddWithValue("@userId", userId.ToString("D"));
                using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (JsonDefaults.Deserialize<User>(reader.GetString(1)) is { } user)
                    {
                        rows.Add((reader.GetString(0), user));
                    }
                }
            }

            foreach (var (username, user) in rows)
            {
                using var update = connection.CreateCommand();
                // cachedAt is left alone: a balance update does not make the cached password any fresher.
                update.CommandText = "UPDATE users SET userJson = @userJson WHERE username = @username;";
                update.Parameters.AddWithValue("@userJson", JsonDefaults.Serialize(user with { Balance = balance, Bonus = bonus ?? user.Bonus }));
                update.Parameters.AddWithValue("@username", username);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    #endregion

    #region Unlock PINs

    /// <summary>Keeps the salted hash (<see cref="HashPassword"/>) of the last PIN verified or set on this PC for <paramref name="userId"/>.</summary>
    public async Task SavePinHashAsync(Guid userId, string hash, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO pins(userId, hash, cachedAt) VALUES (@userId, @hash, @cachedAt)
                ON CONFLICT(userId) DO UPDATE SET hash = excluded.hash, cachedAt = excluded.cachedAt;
                """;
            command.Parameters.AddWithValue("@userId", userId.ToString("D"));
            command.Parameters.AddWithValue("@hash", hash);
            command.Parameters.AddWithValue("@cachedAt", Stamp(_clock.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>The cached PIN hash of <paramref name="userId"/>, or <see langword="null"/>.</summary>
    public async Task<string?> GetPinHashAsync(Guid userId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT hash FROM pins WHERE userId = @userId;";
        command.Parameters.AddWithValue("@userId", userId.ToString("D"));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>Forgets the cached PIN of <paramref name="userId"/> (the server says none is set).</summary>
    public async Task DeletePinHashAsync(Guid userId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM pins WHERE userId = @userId;";
            command.Parameters.AddWithValue("@userId", userId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    #endregion

    #region Sign-outs

    /// <summary>
    /// Queues <c>POST /auth/logout</c> of <paramref name="userId"/> that could not reach the server; replayed last by
    /// <see cref="FlushAsync"/> with the player token still held for that player (dropped when it is gone or replaced).
    /// </summary>
    public async Task QueueLogoutAsync(Guid userId, SessionEndReason reason, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO logouts(userId, reason, createdAt) VALUES (@userId, @reason, @createdAt);";
            command.Parameters.AddWithValue("@userId", userId.ToString("D"));
            command.Parameters.AddWithValue("@reason", JsonDefaults.Serialize(reason));
            command.Parameters.AddWithValue("@createdAt", Stamp(_clock.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Drops every queued sign-out: a new sign-in on this PC replaces the player token server-side, and replaying an old
    /// sign-out with a token reused by an offline sign-in would throw the player out.
    /// </summary>
    public async Task DropQueuedLogoutsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM logouts;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<int> ReplayLogoutsAsync(IServerClient server, CancellationToken cancellationToken)
    {
        if (FlushBackoffRemaining > TimeSpan.Zero)
        {
            return 0;
        }

        var rows = new List<(long Id, Guid UserId, SessionEndReason Reason)>();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, userId, reason FROM logouts ORDER BY id;";
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                SessionEndReason reason = SessionEndReason.User;
                try
                {
                    reason = JsonDefaults.Deserialize<SessionEndReason>(reader.GetString(2));
                }
                catch (System.Text.Json.JsonException)
                {
                    // Replayed as a plain sign-out.
                }

                rows.Add((reader.GetInt64(0), Guid.TryParse(reader.GetString(1), out var userId) ? userId : Guid.Empty, reason is SessionEndReason.Unknown ? SessionEndReason.User : reason));
            }
        }

        var sent = 0;
        foreach (var (id, userId, reason) in rows)
        {
            if (_tokens?.User?.UserId is not { } holder || holder != userId)
            {
                _logger.LogInformation("Queued sign-out of {UserId} dropped: this PC no longer holds that player's token", userId);
                await UpdateByIdsAsync("DELETE FROM logouts WHERE id IN ({0});", [id], null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await server.LogoutAsync(new LogoutRequest(reason), cancellationToken).ConfigureAwait(false);
                sent++;
                ResetBackoff();
                _logger.LogInformation("Queued sign-out of {UserId} ({Reason}) replayed", userId, reason);
            }
            catch (ServerApiException ex) when (ex.IsRetryable)
            {
                _logger.LogWarning("Queued sign-out replay paused: {Code} ({Message}); next attempt in {Backoff}", ex.Code, ex.Message, _backoff);
                ArmBackoff();
                return sent;
            }
            catch (ServerApiException ex)
            {
                // Refused: the token is gone server-side (expired, replaced), which is what the sign-out wanted.
                _logger.LogInformation("Queued sign-out of {UserId} refused by the server ({Code}); dropped", userId, ex.Code);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (ex is HttpRequestException or OperationCanceledException or TimeoutException))
            {
                _logger.LogWarning(ex, "Queued sign-out replay transport failure; next attempt in {Backoff}", _backoff);
                ArmBackoff();
                return sent;
            }

            await UpdateByIdsAsync("DELETE FROM logouts WHERE id IN ({0});", [id], null, cancellationToken).ConfigureAwait(false);
        }

        return sent;
    }

    #endregion

    /// <summary>
    /// Drops expired user cache rows and old/excess dead-lettered events, then runs <c>VACUUM</c> when anything was removed.
    /// </summary>
    /// <returns>Rows deleted.</returns>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var now = _clock.UtcNow;
            var deleted = 0;
            using (var users = connection.CreateCommand())
            {
                users.CommandText = "DELETE FROM users WHERE cachedAt < @before; DELETE FROM pins WHERE cachedAt < @before;";
                users.Parameters.AddWithValue("@before", Stamp(now - TimeSpan.FromHours(Math.Max(1, _settings.CurrentValue.Offline.UserCacheTtlHours))));
                deleted += await users.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using (var old = connection.CreateCommand())
            {
                old.CommandText = "DELETE FROM events WHERE deadLetter = 1 AND createdAt < @before;";
                old.Parameters.AddWithValue("@before", Stamp(now - DeadLetterRetention));
                deleted += await old.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            using (var excess = connection.CreateCommand())
            {
                excess.CommandText = "DELETE FROM events WHERE deadLetter = 1 AND id NOT IN (SELECT id FROM events WHERE deadLetter = 1 ORDER BY id DESC LIMIT @cap);";
                excess.Parameters.AddWithValue("@cap", DeadLetterCap);
                deleted += await excess.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (deleted > 0)
            {
                using var vacuum = connection.CreateCommand();
                vacuum.CommandText = "VACUUM;";
                await vacuum.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Offline store purged {Deleted} row(s)", deleted);
            }

            return deleted;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Hashes a secret as <c>pbkdf2$&lt;iterations&gt;$&lt;salt-base64&gt;$&lt;hash-base64&gt;</c> (PBKDF2-SHA256, 16-byte salt, 32-byte hash).</summary>
    public static string HashPassword(string password, int iterations = Pbkdf2Iterations)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1000);
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        return string.Create(CultureInfo.InvariantCulture, $"pbkdf2${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    /// <summary>
    /// Verifies <paramref name="password"/> against a <see cref="HashPassword"/> string. Any other format (including Argon2id
    /// PHC strings, which this build cannot evaluate) fails closed.
    /// </summary>
    public static bool VerifyPassword(string encoded, string password)
    {
        if (string.IsNullOrEmpty(encoded) || password is null)
        {
            return false;
        }

        var parts = encoded.Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], "pbkdf2", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) || iterations < 1 || iterations > 10_000_000)
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length == 0 || expected.Length == 0)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _writeLock.Dispose();
        _initLock.Dispose();
        using var probe = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(probe);
        GC.SuppressFinalize(this);
    }

    private static string NormalizeUsername(string username) => username.Trim().ToLowerInvariant();

    private static string StateName(SessionState state)
    {
        var name = state.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>The server could not take the request now; the same request may succeed later.</summary>
    private static bool IsUndelivered(Exception ex) =>
        ex is HttpRequestException or TimeoutException or OperationCanceledException or ServerApiException { IsRetryable: true } or ServerApiException { IsAuthFailure: true };

    /// <summary>Oldest queued launch reports (FIFO, ≤ 100); an unreadable row comes back with a <see langword="null"/> report so it is deleted.</summary>
    private async Task<List<(long Id, Guid GameId, LaunchReport? Report, DateTimeOffset CreatedAt)>> PendingLaunchReportsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, gameId, json, createdAt FROM reports ORDER BY id LIMIT 100;";
        var rows = new List<(long Id, Guid GameId, LaunchReport? Report, DateTimeOffset CreatedAt)>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            LaunchReport? report = null;
            try
            {
                report = JsonDefaults.Deserialize<LaunchReport>(reader.GetString(2));
            }
            catch (System.Text.Json.JsonException)
            {
                // Deleted by the caller.
            }

            var validGame = Guid.TryParse(reader.GetString(1), out var gameId);
            rows.Add((reader.GetInt64(0), gameId, validGame ? report : null, ParseStamp(reader.GetString(3))));
        }

        return rows;
    }

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseStamp(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : DateTimeOffset.UnixEpoch;

    private static Guid BatchKey(Guid sessionId, long firstId, long lastId)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{sessionId:D}:{firstId}:{lastId}"));
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        return new Guid(digest[..16]);
    }

    private void ArmBackoff()
    {
        _backoffActive = true;
        _nextFlushAllowedAt = _clock.GetTimestamp() + (long)(_backoff.TotalSeconds * _clock.Provider.TimestampFrequency);
        var next = TimeSpan.FromTicks(_backoff.Ticks * 2);
        _backoff = next > MaxBackoff ? MaxBackoff : next;
    }

    private void ResetBackoff()
    {
        _backoffActive = false;
        _backoff = MinBackoff;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task UpdateByIdsAsync(string sqlTemplate, IReadOnlyCollection<long> ids, string? error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            var names = new List<string>(ids.Count);
            var index = 0;
            foreach (var id in ids)
            {
                var name = "@p" + index.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                command.Parameters.AddWithValue(name, id);
                index++;
            }

            command.CommandText = string.Format(CultureInfo.InvariantCulture, sqlTemplate, string.Join(",", names));
            if (error is not null)
            {
                command.Parameters.AddWithValue("@error", error.Length > 512 ? error[..512] : error);
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
