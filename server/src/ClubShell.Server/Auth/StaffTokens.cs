using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ClubShell.Server.Admin;
using ClubShell.Server.Agents;
using ClubShell.Server.Infrastructure;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Auth;

/// <summary>
/// Staff sign-in and tokens (DESIGN §3.5). A PIN is stored as <c>HMAC-SHA256(pepper, pin)</c>: deterministic, so the login
/// finds the one staff row by index (<c>UNIQUE(network_id, pin_hmac)</c>). The pepper is 32 random bytes in
/// <see cref="AuthOptions.PepperPath"/>, created on first start; without it every PIN is lost. A token is 32 random bytes
/// (<c>st_</c> + base64url), only its SHA-256 is stored; it lives <see cref="AuthOptions.StaffTokenSlidingHours"/> since its
/// last use and at most <see cref="AuthOptions.StaffTokenAbsoluteDays"/>, and dies with logout or the staff member's
/// deactivation or a new PIN (checked on every request). <c>ck_…</c> is the owner (synthetic "API key"), compared in
/// constant time with <c>clubs.api_key_hash</c> and never revoked by logout. Wrong PINs are limited by
/// <see cref="StaffLoginGuard"/>.
/// </summary>
public sealed class StaffTokens(NpgsqlDataSource db, AuthOptions options, TimeProvider clock, StaffLoginGuard guard, ILogger<StaffTokens> logger)
{
    public const string ApiKeyName = "API key";

    private readonly Lazy<byte[]> _pepper = new(() => LoadOrCreatePepper(options.PepperPath));

    public byte[] PinHmac(string pin) => HMACSHA256.HashData(_pepper.Value, Encoding.UTF8.GetBytes(pin));

    /// <summary>
    /// The network source of a PIN attempt (<see cref="StaffLoginGuard"/>): an IPv4 address (also when mapped into IPv6), or
    /// the /64 of an IPv6 one — a single subscriber usually holds a whole /64 and could otherwise rotate addresses; "" when
    /// unknown.
    /// </summary>
    public static string PinLimitKey(IPAddress? ip)
    {
        if (ip is null)
        {
            return "";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return ip.ToString();
        }

        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// The active staff member of <paramref name="pin"/> with a new token, or null for a wrong PIN; <c>429 rateLimited</c>
    /// when a limit of <see cref="StaffLoginGuard"/> is full for this attempt's source (the browser of
    /// <paramref name="deviceId"/> when the club trusts it, else <paramref name="client"/>). The limits are checked before and
    /// under the club's lock, and the lookup with the failure, or with the token and the trusted browser, is one transaction:
    /// parallel requests cannot all pass the check before a failure is recorded, and a restart forgets nothing (D-76).
    /// </summary>
    /// <remarks>
    /// The PIN is unique only inside its network, so it is looked up in one club: the one of <paramref name="clubCode"/>, or
    /// the only club of the server when no code is sent (400 <c>clubCode required</c> once there are more, counting nothing).
    /// An unknown code or a disabled club is a wrong PIN: it counts as an attempt and does not tell which codes exist.
    /// </remarks>
    public async Task<(string Token, StaffContext Staff)?> LoginAsync(string pin, string? clubCode, IPAddress? client, string? deviceId)
    {
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync();
        var code = string.IsNullOrWhiteSpace(clubCode) ? null : clubCode.Trim().ToUpperInvariant();
        var clubs = (await c.QueryAsync<(Guid Id, bool Disabled)>(
            "SELECT id, disabled FROM clubs WHERE @code IS NULL OR code = @code ORDER BY created_at, id LIMIT 2", new { code })).ToList();
        if (code is null && clubs.Count > 1)
        {
            throw ApiException.Validation("clubCode", "required", "This server holds several clubs: send the club code with the PIN");
        }

        var clubId = clubs is [{ Disabled: false } club] ? club.Id : Guid.Empty;
        var source = await guard.SourceAsync(c, clubId, client, deviceId, now);
        await guard.CheckAsync(c, null, source, now);
        await using var tx = await c.BeginTransactionAsync();
        await StaffLoginGuard.LockAsync(c, tx, clubId);
        await guard.CheckAsync(c, tx, source, now);

        // FOR SHARE: a new PIN or a deactivation (which lock the row to update it) waits for this sign-in and then revokes its
        // token, or this sign-in waits for them and reads the new row; a plain read could still match the old PIN and store a
        // token after the revocation ran (D-77).
        var staff = clubId == Guid.Empty
            ? null
            : await c.QuerySingleOrDefaultAsync<StaffRow>(
                $"{StaffRow.Select} WHERE s.club_id = @clubId AND s.pin_hmac = @hmac AND s.active AND NOT cl.disabled FOR SHARE OF s",
                new { clubId, hmac = PinHmac(pin) }, tx);
        if (staff is null)
        {
            await guard.FailAsync(c, tx, source, now);
            await tx.CommitAsync();

            // Security event (DESIGN §3.7); the PIN itself is never logged.
            logger.LogWarning("Wrong staff PIN from {Ip} for club {ClubId}", client, clubId);
            return null;
        }

        var token = "st_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        await c.ExecuteAsync(
            """
            INSERT INTO staff_tokens (token_hash, staff_id, club_id, created_at, last_used_at, expires_at)
            VALUES (@hash, @Id, @ClubId, @now, @now, @expires)
            """,
            new { hash = Hash(token), staff.Id, staff.ClubId, now, expires = now.AddDays(options.StaffTokenAbsoluteDays) }, tx);
        await StaffLoginGuard.TrustAsync(c, tx, source, staff.Id, now);
        await tx.CommitAsync();
        logger.LogInformation("Staff {StaffId} of club {ClubId} signed in from {Ip} (trusted browser: {Trusted})", staff.Id, staff.ClubId, client, source.Trusted);
        return (token, staff.ToContext());
    }

    /// <summary>
    /// A staff member's PIN typed on the club PC <paramref name="pc"/> (<c>POST /agents/{pcId}/staff/verify</c>), before the
    /// Agent lets them sign in to their own Windows account there: the active member of the PC's club with this PIN who may
    /// service PCs (an owner, or a cashier with the owner's mark), written to the staff journal as <c>pcCommand</c>
    /// <c>serviceSignIn</c>. <c>401 invalidPin</c> for a wrong PIN, <c>403 pcService</c> for a member without the right.
    /// Wrong PINs count with the cash desk's (<see cref="StaffLoginGuard"/>): per PC (<c>pc:&lt;id&gt;</c>) and in the club's
    /// budget for untrusted sources, so a player guessing at a PC is limited like an outsider and cannot lock out the desks;
    /// past a limit <c>429 rateLimited</c>, the right PIN too.
    /// </summary>
    public async Task<StaffContext> VerifyForPcAsync(string pin, PcRow pc)
    {
        ArgumentNullException.ThrowIfNull(pc);
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync();
        var source = new StaffLoginGuard.Source(pc.ClubId, "pc:" + pc.Id.ToString("N"), Trusted: false, DeviceHash: null);
        await guard.CheckAsync(c, null, source, now);
        await using var tx = await c.BeginTransactionAsync();
        await StaffLoginGuard.LockAsync(c, tx, pc.ClubId);
        await guard.CheckAsync(c, tx, source, now);
        var staff = await c.QuerySingleOrDefaultAsync<StaffRow>(
            $"{StaffRow.Select} WHERE s.club_id = @ClubId AND s.pin_hmac = @hmac AND s.active AND NOT cl.disabled",
            new { pc.ClubId, hmac = PinHmac(pin) }, tx);
        if (staff is null)
        {
            await guard.FailAsync(c, tx, source, now);
            await tx.CommitAsync();

            // Security event (DESIGN §3.7); the PIN itself is never logged.
            logger.LogWarning("Wrong staff PIN on PC {PcId} ({PcName}) of club {ClubId}", pc.Id, pc.Name, pc.ClubId);
            throw ApiException.Unauthorized("invalidPin", "No active staff member with this PIN");
        }

        if (!StaffAdminEndpoints.PcService(staff.Role, staff.PcService))
        {
            await tx.RollbackAsync();
            logger.LogWarning("Staff {StaffId} may not service PCs: Windows sign-in on PC {PcId} ({PcName}) refused", staff.Id, pc.Id, pc.Name);
            throw ApiException.Forbidden("pcService", "This staff member may not sign in to the club's PCs");
        }

        var member = staff.ToContext();
        await Audit.WriteAsync(c, tx, member, now, "pcCommand", pcId: pc.Id, detail: $"{pc.Name} · serviceSignIn", meta: new { kind = "serviceSignIn" });
        await tx.CommitAsync();
        logger.LogInformation("Staff {StaffId} of club {ClubId} signs in to Windows on PC {PcId} ({PcName}) for service", staff.Id, staff.ClubId, pc.Id, pc.Name);
        return member;
    }

    /// <summary>The staff member of a live token or of the club API key; null when neither.</summary>
    public async Task<StaffContext?> ValidateAsync(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        await using var c = await db.OpenConnectionAsync();
        if (token.StartsWith("ck_", StringComparison.Ordinal))
        {
            var clubs = await c.QueryAsync<(Guid Id, Guid NetworkId, byte[] Hash)>("SELECT id, network_id, api_key_hash FROM clubs WHERE api_key_hash IS NOT NULL AND NOT disabled");
            var presented = ApiKeyHash(token);
            StaffContext? found = null;
            foreach (var club in clubs)
            {
                // Every club is compared: no early exit that would time which one matched.
                if (CryptographicOperations.FixedTimeEquals(presented, club.Hash))
                {
                    found ??= new StaffContext(null, ApiKeyName, "owner", club.Id, club.NetworkId);
                }
            }

            return found;
        }

        var now = clock.GetUtcNow();
        var hash = Hash(token);
        var staff = await c.QuerySingleOrDefaultAsync<StaffRow>(
            """
            SELECT s.id, s.name, s.role, s.club_id, cl.network_id, t.last_used_at <= @touchBefore AS stale
            FROM staff_tokens t JOIN staff s ON s.id = t.staff_id JOIN clubs cl ON cl.id = s.club_id
            WHERE t.token_hash = @hash AND s.active AND NOT cl.disabled AND t.revoked_at IS NULL AND t.expires_at > @now AND t.last_used_at > @idle
            """,
            new { hash, now, idle = now.AddHours(-options.StaffTokenSlidingHours), touchBefore = now - TouchEvery });
        if (staff is { Stale: true })
        {
            await TouchAsync(c, hash, now);
        }

        return staff?.ToContext();
    }

    /// <summary>
    /// D-121: how often a token's <c>last_used_at</c> (its sliding lifetime of hours) is written. The console asks a dozen
    /// endpoints at once with one token, and each request wrote that one row: they queued on its lock, and any hiccup of the
    /// database held all of them for the full command timeout.
    /// </summary>
    public static readonly TimeSpan TouchEvery = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The sliding touch, never waiting (D-121): the row is taken with <c>SKIP LOCKED</c> — a parallel request of the same
    /// console that is touching it already is enough — under a 1 s lock and 2 s statement limit, and committed without
    /// waiting for the WAL flush (losing one touch in a crash costs nothing). Any failure only logs: the request it belongs to
    /// was already authenticated by the read.
    /// </summary>
    private async Task TouchAsync(NpgsqlConnection c, byte[] hash, DateTimeOffset now)
    {
        try
        {
            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("SET LOCAL lock_timeout = '1s'; SET LOCAL statement_timeout = '2s'; SET LOCAL synchronous_commit = off", transaction: tx);
            await c.ExecuteAsync(
                """
                UPDATE staff_tokens t SET last_used_at = @now
                FROM (SELECT token_hash FROM staff_tokens WHERE token_hash = @hash AND last_used_at < @now FOR NO KEY UPDATE SKIP LOCKED) due
                WHERE t.token_hash = due.token_hash
                """,
                new { hash, now }, tx);
            await tx.CommitAsync();
        }
        catch (NpgsqlException ex)
        {
            logger.LogDebug(ex, "Staff token touch skipped");
        }
    }

    /// <summary>Revokes a PIN token; an unknown or already revoked one (and <c>ck_</c>) is a no-op.</summary>
    public async Task RevokeAsync(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        await using var c = await db.OpenConnectionAsync();
        await c.ExecuteAsync("UPDATE staff_tokens SET revoked_at = @now WHERE token_hash = @hash AND revoked_at IS NULL", new { hash = Hash(token), now = clock.GetUtcNow() });
    }

    /// <summary>
    /// Revokes every live token of <paramref name="staffId"/> but <paramref name="keep"/> (the caller's own, when members change
    /// their own PIN), in the caller's transaction: a new PIN signs out whoever learned the old one (D-77).
    /// </summary>
    public static Task RevokeOthersAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid staffId, string? keep, DateTimeOffset now) =>
        c.ExecuteAsync(
            "UPDATE staff_tokens SET revoked_at = @now WHERE staff_id = @staffId AND revoked_at IS NULL AND token_hash <> @keep",
            new { staffId, now, keep = Hash(keep ?? "") },
            tx);

    /// <summary>
    /// The first owner, on every start (D-77). With an empty <c>staff</c> table the owner of the first club is created with
    /// <paramref name="ownerPin"/> (<c>Club:OwnerPin</c>), which must be 4–8 digits like any staff PIN — else the start fails
    /// naming the setting, never the value; or, without it, with a random 6-digit PIN written to
    /// <see cref="AuthOptions.OwnerPinPath"/> first (the data volume already holds the pepper, which with a database dump
    /// opens every PIN anyway). Only the path is logged: the log reaches the hosting dashboard, chats and screenshots. No path,
    /// or a file that cannot be written, fails the start with nobody created. Once staff exists, every start reminds without
    /// the PIN: the generated PIN still in use (its file goes once it is not), a <c>Club:OwnerPin</c> left in the settings.
    /// </summary>
    public async Task EnsureOwnerAsync(string? ownerPin)
    {
        await using var c = await db.OpenConnectionAsync();
        if (await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM staff)"))
        {
            await RemindAsync(c, ownerPin);
            return;
        }

        if (!string.IsNullOrEmpty(ownerPin))
        {
            if (!StaffAdminEndpoints.IsPin(ownerPin))
            {
                throw new InvalidOperationException("Club:OwnerPin must be 4 to 8 digits (0-9); the owner was not created");
            }

            await InsertOwnerAsync(c, ownerPin);
            logger.LogInformation("No staff yet: owner created with the PIN of Club:OwnerPin; change it in the console, then remove the setting");
            return;
        }

        var path = options.OwnerPinPath;
        if (path.Length == 0)
        {
            throw new InvalidOperationException("No staff yet: set Club:OwnerPin, or Auth:OwnerPinPath for a generated PIN; the owner was not created");
        }

        var pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        WriteSecret(path, pin + "\n");
        try
        {
            if (await InsertOwnerAsync(c, pin) == 0)
            {
                File.Delete(path);
                return;
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        logger.LogWarning("No staff yet: owner created with a generated PIN, written to {Path} (readable by the server's user only); sign in with it and change it in the console", path);
    }

    private Task<int> InsertOwnerAsync(NpgsqlConnection c, string pin) =>
        c.ExecuteAsync(
            """
            INSERT INTO staff (id, network_id, club_id, name, role, pin_hmac)
            SELECT @id, network_id, id, 'Владелец', 'owner', @hmac FROM clubs ORDER BY created_at, id LIMIT 1
            ON CONFLICT DO NOTHING
            """,
            new { id = Guid.CreateVersion7(clock.GetUtcNow()), hmac = PinHmac(pin) });

    /// <summary>The reminders of a start with staff; never the PIN, and nothing here stops the start.</summary>
    private async Task RemindAsync(NpgsqlConnection c, string? ownerPin)
    {
        var path = options.OwnerPinPath;
        if (path.Length > 0 && File.Exists(path))
        {
            try
            {
                if (await InUseAsync(c, (await File.ReadAllTextAsync(path)).Trim(), ownersOnly: false))
                {
                    logger.LogWarning("The owner still signs in with the generated PIN in {Path}: change it in the console; the file goes at the next start after that", path);
                }
                else
                {
                    File.Delete(path);
                    logger.LogInformation("The generated owner PIN in {Path} is no longer used: file removed", path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The generated owner PIN file {Path} could not be checked or removed: {Error}", path, ex.Message);
            }
        }

        if (!string.IsNullOrEmpty(ownerPin))
        {
            if (await InUseAsync(c, ownerPin, ownersOnly: true))
            {
                logger.LogWarning("Club:OwnerPin is still the PIN of an active owner: change that PIN in the console, then remove the setting (Railway: Club__OwnerPin)");
            }
            else
            {
                logger.LogInformation("Club:OwnerPin is not used once the club has staff: remove the setting (Railway: Club__OwnerPin)");
            }
        }
    }

    /// <summary>An active member (an owner, with <paramref name="ownersOnly"/>) signs in with <paramref name="pin"/>.</summary>
    private Task<bool> InUseAsync(NpgsqlConnection c, string pin, bool ownersOnly) =>
        c.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM staff WHERE pin_hmac = @hmac AND active AND (NOT @ownersOnly OR role = 'owner'))",
            new { hmac = PinHmac(pin), ownersOnly });

    /// <summary>
    /// The club API key (<c>adminApiKey</c>): the current <c>ck_&lt;32 hex&gt;</c>, created on first read (a fresh club has
    /// none; the mock creates one with the club). Runs in the caller's transaction, which must hold the <c>clubs</c> row.
    /// </summary>
    public async Task<string> CurrentApiKeyAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid clubId)
    {
        var sealedKey = await c.ExecuteScalarAsync<byte[]?>("SELECT api_key_sealed FROM clubs WHERE id = @clubId", new { clubId }, tx);
        return sealedKey is null ? await RotateApiKeyAsync(c, tx, clubId) : Unseal(sealedKey);
    }

    /// <summary>
    /// A new club API key (<c>adminRotateApiKey</c>); the previous one stops at this commit, without a grace period
    /// (D-6). Stored as an HMAC under the pepper for <see cref="ValidateAsync"/> and sealed (AES-GCM, key derived from the
    /// pepper) for <see cref="CurrentApiKeyAsync"/>: never in plain text, never logged.
    /// </summary>
    public async Task<string> RotateApiKeyAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid clubId)
    {
        var key = "ck_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await c.ExecuteAsync(
            "UPDATE clubs SET api_key_hash = @hash, api_key_sealed = @sealed, updated_at = @now WHERE id = @clubId",
            new { clubId, hash = ApiKeyHash(key), @sealed = Seal(key), now = clock.GetUtcNow() },
            tx);
        return key;
    }

    private byte[] ApiKeyHash(string key) => HMACSHA256.HashData(_pepper.Value, Encoding.UTF8.GetBytes("api-key:" + key));

    /// <summary>The AES-256 key of the sealed API key: derived from the pepper, so a database dump alone does not reveal it.</summary>
    private byte[] SealingKey() => HMACSHA256.HashData(_pepper.Value, "clubshell/api-key/seal/v1"u8);

    /// <summary><c>nonce(12) ‖ ciphertext ‖ tag(16)</c>.</summary>
    private byte[] Seal(string key)
    {
        var plain = Encoding.UTF8.GetBytes(key);
        var box = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(box.AsSpan(0, 12));
        using var aes = new AesGcm(SealingKey(), 16);
        aes.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(12, plain.Length), box.AsSpan(12 + plain.Length));
        return box;
    }

    private string Unseal(byte[] box)
    {
        var plain = new byte[box.Length - 28];
        using var aes = new AesGcm(SealingKey(), 16);
        aes.Decrypt(box.AsSpan(0, 12), box.AsSpan(12, plain.Length), box.AsSpan(12 + plain.Length), plain);
        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>
    /// <paramref name="text"/> as the whole of <paramref name="path"/>: created 0600 on Unix in one step (never readable by
    /// others, not even for a moment) under a temporary name and renamed into place, so a crash leaves no half-written file.
    /// </summary>
    private static void WriteSecret(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.Delete(temp);
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, file))
        {
            stream.Write(Encoding.ASCII.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>32 random bytes created once (0600 on Unix), never over a file another process just wrote.</summary>
    private static byte[] LoadOrCreatePepper(string path)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            try
            {
                using var stream = new FileStream(path, file);
                stream.Write(RandomNumberGenerator.GetBytes(32));
            }
            catch (IOException) when (File.Exists(path))
            {
            }
        }

        var pepper = File.ReadAllBytes(path);
        return pepper.Length >= 32 ? pepper : throw new InvalidOperationException($"PIN pepper {path} is shorter than 32 bytes");
    }

    private sealed class StaffRow
    {
        public const string Select = "SELECT s.id, s.name, s.role, s.club_id, cl.network_id, s.pc_service FROM staff s JOIN clubs cl ON cl.id = s.club_id";

        public Guid Id { get; init; }
        public string Name { get; init; } = "";
        public string Role { get; init; } = "";
        public Guid ClubId { get; init; }
        public Guid NetworkId { get; init; }
        public bool PcService { get; init; }

        /// <summary>The token's <c>last_used_at</c> is older than <see cref="TouchEvery"/> (read by <see cref="ValidateAsync"/>).</summary>
        public bool Stale { get; init; }

        public StaffContext ToContext() => new(Id, Name, Role, ClubId, NetworkId);
    }
}
