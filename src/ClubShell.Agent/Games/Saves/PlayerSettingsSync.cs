using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using ClubShell.Agent.Games.Accounts;
using ClubShell.Agent.Ipc;
using ClubShell.Agent.Users;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Users;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Http;
using ClubShell.Core.IO;
using ClubShell.Core.Security;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Games.Saves;

/// <summary>
/// The end of a session or a sign-out: the player's game settings still on the PC go to their account before the kiosk
/// profile is reset or the PC reboots (D-114). <see cref="Saves.PlayerSavesService"/> starts it with its own release
/// and waits for both.
/// </summary>
public interface IPlayerSettingsFlush
{
    /// <summary><see langword="true"/> while a final save runs: the profile reset and the reboot wait.</summary>
    bool Busy { get; }

    /// <summary>Starts the final save of every game laid out for a player, in the background, once their games have closed.</summary>
    void BeginFlush(string reason);

    /// <summary>Waits up to <paramref name="max"/> for the final save; <see langword="false"/> when the wait ran out.</summary>
    Task<bool> WaitFlushedAsync(TimeSpan max, CancellationToken cancellationToken);
}

/// <summary>
/// "Sit at any PC — it plays like home": the player's own settings for a game (binds, sensitivity, graphics —
/// <see cref="Game.SettingsPaths"/>) follow their account (D-114).
/// <list type="bullet">
/// <item><b>Restore</b> just before the game starts (<see cref="RestoreAsync"/>): the PC's own files at those paths are
/// the club's baseline, snapshotted first; then the player's bundle from the server (or a newer one this PC could not
/// send yet) is put in place. A marker on disk (<c>laid-out-&lt;game&gt;.json</c>) remembers whose settings are out, so an
/// Agent restart, a crash or a missed exit never leaves them unsaved or in the next player's game.</item>
/// <item><b>Save</b> when the game exits (<see cref="SaveAsync"/>), every <see cref="PlayerSettingsSyncSettings.UploadIntervalSec"/>
/// while it runs (only when something changed, without touching the files) and at the session's end or sign-out
/// (<see cref="BeginFlush"/>, which the profile reset waits for). After the last save the club's baseline is put back,
/// so the next player starts from the club's defaults, never from the previous player's.</item>
/// <item>A save the server did not take stays in <c>outbox</c> and is retried (<see cref="TickAsync"/>) for
/// <see cref="PlayerSettingsSyncSettings.OutboxMaxAgeHours"/>; the next restore for that player on this PC uses it, as it
/// is newer than the server's copy. The server keeps the newest capture.</item>
/// <item>Guests' games are reset to the baseline after the run, never uploaded. Files that hold a launcher's sign-in are
/// never packed or unpacked (<see cref="GameSettingsPaths.HoldsCredentials"/>): players share the PCs.</item>
/// <item>The Shell hears every outcome (<c>sync.status {kind: gameSettings}</c>); failures are logged as warnings with
/// the reason and never block a launch or an exit.</item>
/// </list>
/// Platform-neutral: the files go through <see cref="SettingsBundle"/>, the network through <see cref="IServerClient"/>
/// and an <see cref="HttpClient"/>, so the triggers are unit-tested on any OS.
/// </summary>
public sealed class PlayerSettingsSync : IPlayerSettingsFlush, IHostedService, IDisposable
{
    private const string ZipMediaType = "application/zip";
    private const string MarkerPrefix = "laid-out-";

    private static readonly JsonSerializerOptions MarkerJson = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServerClient _server;
    private readonly IKioskProfilePaths _profile;
    private readonly IKioskFileAccess _files;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly ILogger<PlayerSettingsSync> _logger;
    private readonly IIpcEventPublisher? _events;
    private readonly ShellUserContext? _users;
    private readonly IClock _clock;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly object _flushGate = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _flush = Task.CompletedTask;
    private Task _loop = Task.CompletedTask;

    /// <summary>Creates the sync.</summary>
    public PlayerSettingsSync(
        IHttpClientFactory httpClientFactory,
        IServerClient server,
        IKioskProfilePaths profile,
        IKioskFileAccess files,
        IOptionsMonitor<AgentSettings> settings,
        ILogger<PlayerSettingsSync> logger,
        IIpcEventPublisher? events = null,
        ShellUserContext? users = null,
        IClock? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _server = server;
        _profile = profile;
        _files = files;
        _settings = settings;
        _logger = logger;
        _events = events;
        _users = users;
        _clock = clock ?? SystemClock.Instance;
    }

    /// <summary>Maximum time for one download or upload.</summary>
    public static TimeSpan TransferTimeout => TimeSpan.FromMinutes(2);

    /// <summary>The Steam client's folder for <c>{steamPath}</c> (the configured or installed one, never the player's registry).</summary>
    public Func<string?> SteamFolder { get; set; } = () => null;

    /// <summary>Ids of the games running now (the <see cref="GameSessionTracker"/> sets it).</summary>
    public Func<IReadOnlyCollection<Guid>> RunningGames { get; set; } = () => Array.Empty<Guid>();

    /// <summary>Pause between two looks at the running games while the final save waits for them to close.</summary>
    public TimeSpan FlushPoll { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <inheritdoc />
    public bool Busy
    {
        get
        {
            lock (_flushGate)
            {
                return !_flush.IsCompleted;
            }
        }
    }

    private PlayerSettingsSyncSettings Options => _settings.CurrentValue.Games.PlayerSettings;

    private long MaxBytes => Options.MaxMb * 1024L * 1024L;

    private string BundleRoot => _settings.CurrentValue.ResolvePath(Options.Root);

    private string OutboxDir => Path.Combine(BundleRoot, "outbox");

    private string BaselinePath(Guid gameId) => Path.Combine(BundleRoot, $"baseline-{gameId:N}.zip");

    private string MarkerPath(Guid gameId) => Path.Combine(BundleRoot, $"{MarkerPrefix}{gameId:N}.json");

    private string OutboxZip(Guid userId, Guid gameId) => Path.Combine(OutboxDir, $"{userId:N}-{gameId:N}.zip");

    private bool Applies(Game game, Guid userId) =>
        Options.Enabled && userId != Guid.Empty && game.SettingsPaths is { Count: > 0 };

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Options.Enabled)
        {
            _loop = Task.Run(LoopAsync, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "Player settings loop did not stop in time");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    /// <summary>
    /// Puts the player's saved settings for <paramref name="game"/> in place before it starts. Returns
    /// <see langword="true"/> when something was restored.
    /// </summary>
    public async Task<bool> RestoreAsync(Game game, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!Applies(game, userId))
        {
            return false;
        }

        SemaphoreSlim gate = Gate(game.Id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string tmp = Path.Combine(BundleRoot, $"{userId:N}-{game.Id:N}-download.zip");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TransferTimeout);
            CancellationToken ct = timeout.Token;
            Directory.CreateDirectory(BundleRoot);

            // Another player's settings still out for this game (an Agent that stopped before their save): theirs first.
            if (LoadMarker(game.Id) is { } stale && stale.UserId != userId)
            {
                _logger.LogWarning("Player settings of {Title}: the previous player's ({UserId}) were still on this PC; saving them first", game.Title, stale.UserId);
                await SaveCoreAsync(stale, reset: true, ct).ConfigureAwait(false);
            }

            // The club's own files, kept until the last save of this player puts them back. A snapshot left by a crash is
            // still the club's (it was taken before any player's settings were written), so it is never retaken.
            string? steam = SteamFolder();
            string baseline = BaselinePath(game.Id);
            if (!File.Exists(baseline))
            {
                int packed = await Task.Run(() => SettingsBundle.Pack(_files, Targets(game, steam), baseline, MaxBytes, writeEmpty: true, ct), ct).ConfigureAwait(false);
                if (packed < 0)
                {
                    _logger.LogWarning("Settings paths of {Title} hold more than {Max} bytes; player settings skipped for this game (check its paths in «Игры»)", game.Title, MaxBytes);
                    Publish(PlayerSyncState.TooLarge, game.Id, game.Title);
                    return false;
                }
            }

            bool guest = _users?.User is { Role: UserRole.Guest } user && user.Id == userId;
            var marker = new LaidOut(userId, !guest, JsonDefaults.Serialize(game), null, _clock.UtcNow);
            if (LoadMarker(game.Id) is { UserId: var same } existing && same == userId)
            {
                // Still this player's from the last run (an Agent restart in between, an exit save not reached): the files
                // on the PC are theirs and newer than any copy on the server, so nothing is laid over them.
                SaveMarker(game.Id, existing with { GameJson = marker.GameJson });
                _logger.LogInformation("Player settings of {Title}: still laid out for {UserId} from the last run", game.Title, userId);
                return false;
            }

            SaveMarker(game.Id, marker);
            if (guest)
            {
                _logger.LogInformation("Player settings of {Title}: a guest plays with the club's own; reset after the game", game.Title);
                return false;
            }

            string? source = null;
            string? sha = null;
            string pending = OutboxZip(userId, game.Id);
            if (File.Exists(pending))
            {
                // This PC's last save of the player, which the server has not taken yet: newer than the server's copy.
                source = pending;
                sha = await Signing.Sha256FileAsync(pending, ct).ConfigureAwait(false);
                _logger.LogInformation("Player settings of {Title}: restoring the copy this PC could not send yet", game.Title);
            }
            else
            {
                PlayerSettingsBundle? bundle = await _server.GetPlayerSettingsAsync(userId, game.Id, ct).ConfigureAwait(false);
                if (bundle is null)
                {
                    _logger.LogInformation("Player settings of {Title}: none saved for {UserId} yet; the club's apply", game.Title, userId);
                    return false;
                }

                if (bundle.SizeBytes > MaxBytes)
                {
                    _logger.LogWarning("Settings for {Title} are {Size} bytes, above the {Max} byte limit; skipped", game.Title, bundle.SizeBytes, MaxBytes);
                    return false;
                }

                using HttpClient http = _httpClientFactory.CreateClient(RetryPolicy.DownloadHttpClientName);
                using (HttpResponseMessage response = await http.GetAsync(new Uri(bundle.Url), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using FileStream file = new(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await CopyBoundedAsync(body, file, MaxBytes, ct).ConfigureAwait(false);
                }

                sha = await Signing.Sha256FileAsync(tmp, ct).ConfigureAwait(false);
                if (!sha.Equals(bundle.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Settings for {Title} failed SHA-256 verification; skipped", game.Title);
                    return false;
                }

                source = tmp;
            }

            var refused = new List<string>();
            int files = await Task.Run(() => SettingsBundle.Unpack(_files, source, PlayerTargets(game, steam, forRestore: true), refused), ct).ConfigureAwait(false);
            WarnRefused(game, refused);
            SaveMarker(game.Id, marker with { LastSha = source == tmp ? sha : marker.LastSha });
            _logger.LogInformation("Player settings restored for {Title}: {Files} files", game.Title, files);
            if (files > 0)
            {
                Publish(PlayerSyncState.Restored, game.Id, game.Title);
            }

            return files > 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Player settings for {Title} not restored; launching with the PC's own", game.Title);
            return false;
        }
        finally
        {
            TryDelete(tmp);
            gate.Release();
        }
    }

    /// <summary>
    /// The game exited: zips the player's settings, stores them on the server and puts the club's baseline back. Returns
    /// the stored bundle, or <see langword="null"/> when skipped, unchanged or failed (a failed one waits in the outbox).
    /// </summary>
    public async Task<PlayerSettingsBundle?> SaveAsync(Game game, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!Options.Enabled)
        {
            return null;
        }

        SemaphoreSlim gate = Gate(game.Id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Only what this Agent laid out for that player: the club's own files are never uploaded as anyone's.
            return LoadMarker(game.Id) is { } marker && marker.UserId == userId
                ? await SaveCoreAsync(marker, reset: true, cancellationToken).ConfigureAwait(false)
                : null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// One periodic pass: the settings of the games being played go to the account when they changed (the files stay);
    /// those of a player who is gone and whose game is closed are saved and reset; the outbox is retried.
    /// </summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        if (!Options.Enabled)
        {
            return;
        }

        IReadOnlyCollection<Guid> running = RunningGames();
        Guid? member = _users?.User is { Role: not UserRole.Guest } user ? user.Id : null;
        foreach ((Guid gameId, LaidOut marker) in LoadMarkers())
        {
            SemaphoreSlim gate = Gate(gameId);
            if (!await gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
            {
                continue; // a restore or a save of this game is under way
            }

            try
            {
                if (LoadMarker(gameId) is not { } current)
                {
                    continue;
                }

                bool here = current.UserId == member || running.Contains(gameId);
                if (here)
                {
                    await SaveCoreAsync(current, reset: false, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogInformation("Player settings of {GameId}: player {UserId} is gone and the game is closed; saving and resetting", gameId, current.UserId);
                    await SaveCoreAsync(current, reset: true, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        await RetryOutboxAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void BeginFlush(string reason)
    {
        if (!Options.Enabled)
        {
            return;
        }

        lock (_flushGate)
        {
            if (!_flush.IsCompleted)
            {
                return;
            }

            _flush = Task.Run(() => FlushAsync(reason));
        }
    }

    /// <inheritdoc />
    public async Task<bool> WaitFlushedAsync(TimeSpan max, CancellationToken cancellationToken)
    {
        Task flush;
        lock (_flushGate)
        {
            flush = _flush;
        }

        try
        {
            await flush.WaitAsync(max, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Player settings: the final save did not finish within {Max}; the profile is reset anyway (the outbox keeps what was packed)", max);
            return false;
        }
    }

    private async Task FlushAsync(string reason)
    {
        try
        {
            List<(Guid GameId, LaidOut Marker)> markers = LoadMarkers();
            if (markers.Count > 0)
            {
                // Many games write their settings on the way out: wait for them to close (the session cleanup asked them to).
                long started = _clock.GetTimestamp();
                var wait = TimeSpan.FromSeconds(Options.FlushWaitSec);
                while (markers.Exists(m => RunningGames().Contains(m.GameId)) && _clock.GetElapsedTime(started) < wait)
                {
                    await Task.Delay(FlushPoll, _stopping.Token).ConfigureAwait(false);
                }

                _logger.LogInformation("Player settings: final save of {Count} game(s) ({Reason})", markers.Count, reason);
                foreach ((Guid gameId, _) in markers)
                {
                    SemaphoreSlim gate = Gate(gameId);
                    await gate.WaitAsync(_stopping.Token).ConfigureAwait(false);
                    try
                    {
                        if (LoadMarker(gameId) is { } current)
                        {
                            await SaveCoreAsync(current, reset: true, _stopping.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }

            await RetryOutboxAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            _logger.LogInformation("Player settings: final save stopped with the Agent; the markers stay for the next start");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Player settings: final save failed");
        }
    }

    /// <summary>
    /// Packs the settings <paramref name="marker"/> laid out and stores them when they changed since the last save; with
    /// <paramref name="reset"/> puts the club's baseline back and forgets the marker. Under the game's gate.
    /// </summary>
    private async Task<PlayerSettingsBundle?> SaveCoreAsync(LaidOut marker, bool reset, CancellationToken cancellationToken)
    {
        Game game = JsonDefaults.Deserialize<Game>(marker.GameJson) ?? throw new InvalidDataException("Laid-out marker without its game");
        string? steam = SteamFolder();
        string tmp = Path.Combine(BundleRoot, $"{marker.UserId:N}-{game.Id:N}-upload.zip");
        PlayerSettingsBundle? saved = null;
        try
        {
            if (marker.Upload)
            {
                (saved, string? sha) = await PackAndUploadAsync(game, marker, steam, tmp, cancellationToken).ConfigureAwait(false);
                if (sha is not null && !reset)
                {
                    SaveMarker(game.Id, marker with { LastSha = sha });
                }
            }
        }
        finally
        {
            TryDelete(tmp);
            if (reset)
            {
                ResetToBaseline(game, steam);
            }
        }

        return saved;
    }

    /// <summary>The upload itself; returns the stored bundle and the sha now on the server (or unchanged), null on nothing to save or failure.</summary>
    private async Task<(PlayerSettingsBundle? Saved, string? Sha)> PackAndUploadAsync(Game game, LaidOut marker, string? steam, string tmp, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TransferTimeout);
        CancellationToken ct = timeout.Token;
        int files;
        try
        {
            files = await Task.Run(() => SettingsBundle.Pack(_files, PlayerTargets(game, steam, forRestore: false), tmp, MaxBytes, writeEmpty: false, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Player settings of {Title} could not be read (the game may hold them); tried again later", game.Title);
            return (null, null);
        }

        if (files == 0)
        {
            _logger.LogInformation("Player settings of {Title}: nothing at its settings paths; nothing to save", game.Title);
            return (null, null);
        }

        if (files < 0)
        {
            _logger.LogWarning("Settings for {Title} are above the {Max} byte limit; not saved (check its paths in «Игры»)", game.Title, MaxBytes);
            Publish(PlayerSyncState.TooLarge, game.Id, game.Title);
            return (null, null);
        }

        long size = new FileInfo(tmp).Length;
        string sha = await Signing.Sha256FileAsync(tmp, ct).ConfigureAwait(false);
        if (sha.Equals(marker.LastSha, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Player settings of {Title} unchanged since the last save", game.Title);
            return (null, sha);
        }

        try
        {
            PlayerSettingsBundle stored = await UploadAsync(marker.UserId, game.Id, tmp, sha, size, ct).ConfigureAwait(false);
            _logger.LogInformation("Player settings saved for {Title}: {Files} files, {Size} bytes", game.Title, files, size);
            TryDelete(OutboxZip(marker.UserId, game.Id));
            Publish(PlayerSyncState.Saved, game.Id, game.Title);
            return (stored, sha);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Keep(marker.UserId, game, tmp);
            throw;
        }
        catch (TooLargeException ex)
        {
            _logger.LogWarning("Settings for {Title} ({Size} bytes) exceed the server limit {Max}; not saved", game.Title, size, ex.Max);
            Publish(PlayerSyncState.TooLarge, game.Id, game.Title);
            return (null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Player settings for {Title} not saved ({Error}); kept on this PC and retried", game.Title, ex.Message);
            Keep(marker.UserId, game, tmp);
            Publish(PlayerSyncState.Failed, game.Id, game.Title);
            return (null, null);
        }
    }

    private async Task<PlayerSettingsBundle> UploadAsync(Guid userId, Guid gameId, string zip, string sha, long size, CancellationToken ct)
    {
        SaveUploadTarget target = await _server.GetPlayerSettingsUploadTargetAsync(userId, gameId, ct).ConfigureAwait(false);
        if (size > target.MaxBytes)
        {
            throw new TooLargeException(target.MaxBytes);
        }

        using HttpClient http = _httpClientFactory.CreateClient(RetryPolicy.DownloadHttpClientName);
        await using (FileStream file = new(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        using (var content = new StreamContent(file))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue(ZipMediaType);
            content.Headers.ContentLength = size;
            using HttpResponseMessage response = await http.PutAsync(new Uri(target.UploadUrl), content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }

        return await _server.CommitPlayerSettingsAsync(userId, gameId, new PlayerSettingsCommitRequest(target.UploadUrl, sha, size), ct).ConfigureAwait(false);
    }

    /// <summary>Keeps a zip the server did not take, for <see cref="RetryOutboxAsync"/> and the next restore here.</summary>
    private void Keep(Guid userId, Game game, string zip)
    {
        try
        {
            Directory.CreateDirectory(OutboxDir);
            AtomicFile.Copy(zip, OutboxZip(userId, game.Id));
            AtomicFile.WriteAllText(Path.ChangeExtension(OutboxZip(userId, game.Id), ".json"), JsonSerializer.Serialize(new Pending(userId, game.Id, game.Title, _clock.UtcNow), MarkerJson));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Player settings of {Title} could not be kept for a retry", game.Title);
        }
    }

    private async Task RetryOutboxAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(OutboxDir))
        {
            return;
        }

        foreach (string meta in Directory.EnumerateFiles(OutboxDir, "*.json").ToList())
        {
            string zip = Path.ChangeExtension(meta, ".zip");
            Pending? pending = null;
            try
            {
                pending = StateFile.Read(meta, static bytes => JsonSerializer.Deserialize<Pending>(bytes, MarkerJson), _logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Outbox entry {Meta} unreadable", meta);
            }

            if (pending is null || !File.Exists(zip) || _clock.UtcNow - pending.At > TimeSpan.FromHours(Options.OutboxMaxAgeHours))
            {
                _logger.LogWarning("Player settings outbox: {Meta} dropped (unreadable or older than {Hours} h)", Path.GetFileName(meta), Options.OutboxMaxAgeHours);
                TryDelete(meta);
                TryDelete(zip);
                continue;
            }

            SemaphoreSlim gate = Gate(pending.GameId);
            if (!await gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TransferTimeout);
                long size = new FileInfo(zip).Length;
                string sha = await Signing.Sha256FileAsync(zip, timeout.Token).ConfigureAwait(false);
                await UploadAsync(pending.UserId, pending.GameId, zip, sha, size, timeout.Token).ConfigureAwait(false);
                _logger.LogInformation("Player settings of {Title} for {UserId} sent from the outbox", pending.Title, pending.UserId);
                TryDelete(meta);
                TryDelete(zip);
                if (_users?.User?.Id == pending.UserId)
                {
                    Publish(PlayerSyncState.Saved, pending.GameId, pending.Title);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Player settings of {Title} still not sent from the outbox ({Error})", pending.Title, ex.Message);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>Removes the player's files at the targets and restores the club's snapshot taken before the first launch; the marker goes with it.</summary>
    private void ResetToBaseline(Game game, string? steam)
    {
        string baseline = BaselinePath(game.Id);
        try
        {
            if (File.Exists(baseline))
            {
                IReadOnlyList<SettingsTarget> targets = Targets(game, steam);
                var refused = new List<string>();
                SettingsBundle.Clear(_files, targets, refused);
                SettingsBundle.Unpack(_files, baseline, targets, refused);
                WarnRefused(game, refused);
                File.Delete(baseline);
            }

            TryDelete(MarkerPath(game.Id));
        }
        catch (Exception ex)
        {
            // The snapshot and the marker stay for the next attempt; the next restore reuses the snapshot.
            _logger.LogWarning(ex, "Club settings of {Title} could not be put back after the game", game.Title);
        }
    }

    private void WarnRefused(Game game, List<string> refused)
    {
        if (refused.Count > 0)
        {
            _logger.LogWarning("Settings of {Title}: the kiosk account may not change {Path} ({Count} in all); left as they are", game.Title, refused[0], refused.Count);
        }
    }

    // Looking for the places a "*" names is already work in the player's folders.
    private IReadOnlyList<SettingsTarget> Targets(Game game, string? steam) =>
        _files.Run(() => SettingsBundle.Targets(game, _profile, steam));

    private IReadOnlyList<SettingsTarget> PlayerTargets(Game game, string? steam, bool forRestore) =>
        _files.Run(() => SettingsBundle.PlayerTargets(game, _profile, steam, forRestore));

    private async Task LoopAsync()
    {
        CancellationToken ct = _stopping.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Options.UploadIntervalSec), _clock.Provider, ct).ConfigureAwait(false);
                await TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Player settings: periodic save failed");
            }
        }
    }

    private void Publish(PlayerSyncState state, Guid gameId, string title)
    {
        if (_events is null)
        {
            return;
        }

        try
        {
            _ = _events.PublishAsync(IpcMessages.Events.SyncStatus, new PlayerSyncStatus(PlayerSyncKind.GameSettings, state, _clock.UtcNow, gameId, title), CancellationToken.None).AsTask();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "sync.status not published");
        }
    }

    private SemaphoreSlim Gate(Guid gameId) => _locks.GetOrAdd(gameId, _ => new SemaphoreSlim(1, 1));

    private LaidOut? LoadMarker(Guid gameId)
    {
        string path = MarkerPath(gameId);
        try
        {
            return StateFile.Read(path, static bytes => JsonSerializer.Deserialize<LaidOut>(bytes, MarkerJson), _logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Player settings marker {Path} unreadable", path);
            return null;
        }
    }

    private List<(Guid GameId, LaidOut Marker)> LoadMarkers()
    {
        var list = new List<(Guid, LaidOut)>();
        if (!Directory.Exists(BundleRoot))
        {
            return list;
        }

        foreach (string file in Directory.EnumerateFiles(BundleRoot, MarkerPrefix + "*.json"))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file)[MarkerPrefix.Length..], "N", out Guid gameId) && LoadMarker(gameId) is { } marker)
            {
                list.Add((gameId, marker));
            }
        }

        return list;
    }

    private void SaveMarker(Guid gameId, LaidOut marker)
    {
        Directory.CreateDirectory(BundleRoot);
        string path = MarkerPath(gameId);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(marker, MarkerJson));
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Bundle exceeds {maxBytes} bytes");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Cannot delete {Path}", path);
        }
    }

    /// <summary>Whose settings are laid out for a game (<c>laid-out-&lt;game&gt;.json</c>).</summary>
    /// <param name="UserId">The player.</param>
    /// <param name="Upload">Saved to the account (a member) or only reset after the run (a guest).</param>
    /// <param name="GameJson">The catalogue entry as launched: its paths and install folder, for a save after a restart.</param>
    /// <param name="LastSha">SHA-256 of the bundle on the server for this run, so an unchanged one is not sent again.</param>
    /// <param name="Since">When they were laid out.</param>
    private sealed record LaidOut(Guid UserId, bool Upload, string GameJson, string? LastSha, DateTimeOffset Since);

    /// <summary>A save kept for a retry (<c>outbox\&lt;user&gt;-&lt;game&gt;.json</c> next to its zip).</summary>
    private sealed record Pending(Guid UserId, Guid GameId, string Title, DateTimeOffset At);

    private sealed class TooLargeException(long max) : Exception($"Above the server limit of {max} bytes")
    {
        public long Max { get; } = max;
    }
}
