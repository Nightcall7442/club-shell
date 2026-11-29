using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Serialization;
using ClubShell.Server.Auth;
using ClubShell.Server.Infrastructure;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Agents;

/// <summary>A row of <c>pcs</c> as the agent surface needs it (DESIGN §4.2).</summary>
public sealed class PcRow
{
    public Guid Id { get; init; }
    public Guid ClubId { get; init; }
    public int Number { get; init; }
    public string Name { get; init; } = "";
    public string Zone { get; init; } = "";
    public string? Hwid { get; init; }
    public string IpAddress { get; init; } = "";

    /// <summary>The MAC the agent reported (lower case, colons): what a Wake-on-LAN packet addresses; null before the first report.</summary>
    public string? MacAddress { get; init; }
    public bool Approved { get; init; }
    public bool Maintenance { get; init; }

    /// <summary>Marked by the owner as a PC without persistent storage (a diskless seat): it re-registers at every boot (SHELL_CHANGES 25).</summary>
    public bool Stateless { get; init; }

    public byte[]? SigningSecret { get; init; }
    public int CredentialsVersion { get; init; }
    public string AgentVersion { get; init; } = "";
    public string ShellVersion { get; init; } = "";
    public DateTimeOffset? LastHeartbeatAt { get; init; }

    /// <summary>When the agent last closed its socket itself (shutdown, reboot); cleared when it connects again.</summary>
    public DateTimeOffset? GoodbyeAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }

    /// <summary>The Windows <c>MachineGuid</c> the agent last reported (D-110); null before 1.0.33 agents.</summary>
    public string? MachineGuid { get; init; }

    /// <summary>The MACs of the PC's physical adapters it reported (D-110), <see cref="MacAddress"/> among them once registered.</summary>
    public string[] MacAddresses { get; init; } = [];

    /// <summary>
    /// The PC this one probably duplicates (D-110): created for a machine with a MAC of that PC that could not prove to be it,
    /// or renumbered by M0032 out of that PC's number. The owner merges or deletes it; null — no hint.
    /// </summary>
    public Guid? DuplicateOf { get; init; }

    /// <summary>Where the PC stands on the hall plan and where its monitor faces (SHELL_CHANGES 94).</summary>
    public int X { get; init; }

    public int Y { get; init; }

    public int Rotation { get; init; }

    /// <summary>The open session of the PC: the status and <c>Pc.currentSessionId</c> are derived from it (DESIGN §6.6).</summary>
    public Guid? OpenSessionId { get; init; }

    public string? OpenSessionState { get; init; }

    /// <summary>
    /// Derived status (DESIGN §6.6): maintenance, else offline without a live socket or a fresh heartbeat, else locked or
    /// busy by the open session, else free.
    /// </summary>
    public PcStatus Status(bool connected, DateTimeOffset now, TimeSpan offlineAfter) =>
        Maintenance ? PcStatus.Maintenance
        : Offline(connected, now, offlineAfter) ? PcStatus.Offline
        : OpenSessionState == "locked" ? PcStatus.Locked
        : OpenSessionState is not null ? PcStatus.Busy
        : PcStatus.Free;

    /// <summary>No live socket and no heartbeat within <paramref name="offlineAfter"/>, maintenance or not (DESIGN §6.6).</summary>
    public bool Offline(bool connected, DateTimeOffset now, TimeSpan offlineAfter) =>
        !connected && (LastHeartbeatAt is not { } at || now - at >= offlineAfter);

    /// <summary>The wire <c>Pc</c>; <c>hwid</c> is set only for the PC itself.</summary>
    public Pc ToPc(PcStatus status, bool withHwid) => new(
        Id, Name, Zone, Number, withHwid ? Hwid : null, IpAddress, status, CurrentSessionId: OpenSessionId, AgentVersion,
        ShellVersion.Length > 0 ? ShellVersion : "0.0.0", LastHeartbeatAt ?? CreatedAt);
}

/// <summary>How <see cref="PcRepository.RegisterAsync"/> judged the proof of a re-registration (D-78).</summary>
public enum ProofOutcome
{
    /// <summary>No proof needed: a new or pending PC, the first credentials after approval, or <see cref="RegisterProofMode.Off"/>.</summary>
    NotNeeded,

    /// <summary>Signed with the PC's secret: new tokens, the secret is kept.</summary>
    Proven,

    /// <summary><see cref="RegisterProofMode.Audit"/> without a valid proof: new credentials as before D-78.</summary>
    Unproven,

    /// <summary><see cref="RegisterProofMode.Enforce"/> without a valid proof, in the owner's window for an offline PC: new credentials.</summary>
    Reenrolled,

    /// <summary>
    /// Without a valid proof, from a PC the owner marked as without persistent storage (<see cref="PcRow.Stateless"/>):
    /// it lost its secret at boot, which is expected. New credentials; under <see cref="RegisterProofMode.Enforce"/> only
    /// while the PC is offline, as for the re-enroll window.
    /// </summary>
    Stateless,

    /// <summary><see cref="RegisterProofMode.Enforce"/> without a valid proof otherwise: nothing written, no credentials.</summary>
    Refused,
}

/// <summary>
/// Outcome of <see cref="PcRepository.RegisterAsync"/>: no <see cref="RefreshToken"/> means no credentials (pending or
/// <see cref="ProofOutcome.Refused"/>). <see cref="Problem"/> says why a proof failed: <c>none</c> | <c>mismatch</c> |
/// <c>clockSkew</c> | <c>replay</c>. <see cref="Rebound"/>: the PC came with a HWID the server did not know and was
/// recognised as an existing PC by its machine identity (D-110), which now carries the new HWID.
/// </summary>
public sealed record RegisterResult(PcRow Pc, string? RefreshToken, ProofOutcome Proof, string? Problem, bool Rebound = false);

/// <summary>
/// What <see cref="PcRepository.RegisterAsync"/> needs to judge a re-registration (D-78): the mode, the request's signature
/// (<see langword="null"/> when unsigned), the replay log and whether a PC has a live socket.
/// </summary>
public sealed class RegisterProofGate(
    RegisterProofMode mode, SignedRequest? proof, ReplayLog replays, TimeSpan window, Func<Guid, bool> connected, TimeSpan offlineAfter)
{
    public RegisterProofMode Mode => mode;

    /// <summary><see langword="null"/> when the request is signed with <paramref name="secret"/>, in the window and not a repeat; else why not.</summary>
    public string? Problem(Guid pcId, byte[] secret, DateTimeOffset now) =>
        proof is null ? "none"
        : RequestSignature.Check(proof, secret, window, now) switch
        {
            SignatureCheck.Ok => replays.Seen(pcId, proof.Timestamp, proof.Signature) ? "replay" : null,
            SignatureCheck.Missing => "none",
            SignatureCheck.ClockSkew => "clockSkew",
            _ => "mismatch",
        };

    public bool Offline(PcRow pc, DateTimeOffset now) => pc.Offline(connected(pc.Id), now, offlineAfter);

    /// <summary>
    /// <see cref="Offline"/>, or gone by its own word (SHELL_CHANGES 57): no socket and a goodbye since — a PC that rebooted
    /// within <c>offlineAfter</c> of its last heartbeat. Used only for a PC without persistent storage.
    /// </summary>
    public bool OfflineOrSaidGoodbye(PcRow pc, DateTimeOffset now) => Offline(pc, now) || (!connected(pc.Id) && pc.GoodbyeAt is not null);
}

/// <summary>Outcome of <see cref="PcRepository.RefreshAsync"/>; anything but <see cref="Ok"/> is a <c>401</c> reason.</summary>
public enum RefreshOutcome
{
    Ok,
    Revoked,
    Expired,
    Reused,
}

/// <summary>PC registry, agent credentials, heartbeats, telemetry and agent events (DESIGN §3.2, §4.2).</summary>
public sealed class PcRepository(NpgsqlDataSource db, ILogger<PcRepository> logger)
{
    private const string Columns = """
        id, club_id, number, name, zone, hwid, ip_address, mac_address, approved, maintenance, stateless, signing_secret, credentials_version,
        agent_version, shell_version, last_heartbeat_at, goodbye_at, created_at, deleted_at, x, y, rotation,
        machine_guid, mac_addresses, duplicate_of,
        (SELECT s.id FROM sessions s WHERE s.pc_id = pcs.id AND s.state <> 'ended') AS open_session_id,
        (SELECT s.state FROM sessions s WHERE s.pc_id = pcs.id AND s.state <> 'ended') AS open_session_state
        """;

    public async Task<PcRow?> FindAsync(Guid id)
    {
        await using var c = await db.OpenConnectionAsync();
        return await c.QuerySingleOrDefaultAsync<PcRow>($"SELECT {Columns} FROM pcs WHERE id = @id", new { id });
    }

    /// <summary>The live PCs and seats of a club by seat number (the hall map, <c>PcStatusWorker</c>).</summary>
    public async Task<IReadOnlyList<PcRow>> ListAsync(Guid? clubId = null)
    {
        await using var c = await db.OpenConnectionAsync();
        return (await c.QueryAsync<PcRow>(
            $"SELECT {Columns} FROM pcs WHERE deleted_at IS NULL AND (@clubId IS NULL OR club_id = @clubId) ORDER BY number, created_at", new { clubId })).ToList();
    }

    /// <summary>
    /// Registration by HWID (DESIGN §3.2, §9) in one transaction; registrations of a club are serialized on its row.
    /// Known HWID: same PC, inventory updated, approval/status untouched. Unknown HWID: first the machine identity (D-110) —
    /// a live PC of the club that shares a physical MAC with the request and either is the agent's <c>previousPcId</c> and
    /// is signed with that PC's secret, or carries the same Windows <c>MachineGuid</c>, or waits for approval without a
    /// different <c>MachineGuid</c> — is the same PC: it takes the new HWID and re-registers like a known one (the proof gate
    /// below applies to it). A cloned image shares the <c>MachineGuid</c> but not the MACs, so it is a PC of its own. Else a
    /// new PC with a free seat number (the Windows name's when free, else the next one; never one a live PC holds, M0032);
    /// one that shares a MAC with a live PC it could not prove to be is always pending and marked <c>duplicate_of</c> it, for
    /// the owner to merge or delete (no silent rebinding by MAC alone, §9). An approved PC gets a new signing secret,
    /// <c>credentials_version + 1</c> (every earlier token of the PC is revoked) and a fresh refresh token. A pending PC
    /// gets no credentials. A HWID of another club is <c>409 conflict</c>, as is a seat taken by a concurrent change.
    /// <para>
    /// An approved PC that already holds a secret re-registers by <paramref name="gate"/> (D-78): with a valid proof it
    /// keeps the secret (a lost response is retried with the same proof); without one, audit re-issues as above and
    /// enforce writes nothing (<see cref="ProofOutcome.Refused"/>) unless the owner's re-enroll window is open and the PC
    /// offline. A PC marked as without persistent storage re-registers without a proof as expected
    /// (<see cref="ProofOutcome.Stateless"/>; under enforce while offline). Any new credentials close the window.
    /// </para>
    /// </summary>
    public async Task<RegisterResult> RegisterAsync(
        Guid clubId, AgentRegisterRequest request, string mac, bool autoApprove, TimeSpan refreshTtl, DateTimeOffset now, RegisterProofGate gate)
    {
        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT 1 FROM clubs WHERE id = @clubId FOR UPDATE", new { clubId }, tx);

        var hardware = ServerJson.Jsonb(JsonDefaults.Serialize(request.Hardware));
        var macs = IdentityMacs(mac, request.MacAddresses);
        var machineGuid = NormalizeMachineGuid(request.MachineGuid);

        // One proof check per PC and request: the replay log remembers a signature the first time it is checked.
        var problems = new Dictionary<Guid, string?>();
        string? ProblemOf(PcRow pc) => problems.TryGetValue(pc.Id, out var seen) ? seen : problems[pc.Id] = gate.Problem(pc.Id, pc.SigningSecret!, now);

        var known = await c.QuerySingleOrDefaultAsync<PcRow>(
            $"SELECT {Columns} FROM pcs WHERE hwid = @hwid AND deleted_at IS NULL", new { hwid = request.Hwid }, tx);
        PcRow? duplicateOf = null;
        var rebound = false;
        if (known is null)
        {
            (known, duplicateOf) = await SameMachineAsync(c, tx, clubId, macs, machineGuid, request.PreviousPcId, ProblemOf);
            rebound = known is not null;
        }

        Guid id;
        var proof = ProofOutcome.NotNeeded;
        string? problem = null;
        if (known is not null)
        {
            if (known.ClubId != clubId)
            {
                throw new ApiException(StatusCodes.Status409Conflict, ErrorCode.Conflict, "HWID belongs to a PC of another club", new { reason = "hwidTaken" });
            }

            id = known.Id;

            // The first credentials after the owner's approval (no secret yet, D-7) need no proof.
            if (gate.Mode != RegisterProofMode.Off && known.Approved && known.SigningSecret is not null)
            {
                problem = ProblemOf(known);
                if (problem is null)
                {
                    proof = ProofOutcome.Proven;
                }
                else if (known.Stateless && (gate.Mode == RegisterProofMode.Audit || gate.OfflineOrSaidGoodbye(known, now)))
                {
                    proof = ProofOutcome.Stateless;
                }
                else if (gate.Mode == RegisterProofMode.Audit)
                {
                    proof = ProofOutcome.Unproven;
                }
                else if (gate.Offline(known, now)
                    && await c.ExecuteScalarAsync<bool>("SELECT coalesce(reenroll_until > @now, false) FROM pcs WHERE id = @id", new { id, now }, tx))
                {
                    proof = ProofOutcome.Reenrolled;
                }
                else
                {
                    // Nothing is written (the transaction rolls back): the PC keeps its inventory, HWID, tokens and socket.
                    return new RegisterResult(known, null, ProofOutcome.Refused, problem, rebound);
                }
            }

            await c.ExecuteAsync(
                """
                UPDATE pcs SET hwid = @hwid, machine_name = @machineName, mac_address = @mac, ip_address = @ip, hardware = @hardware::jsonb,
                               agent_version = @agentVersion, machine_guid = coalesce(@machineGuid, machine_guid),
                               mac_addresses = ARRAY(SELECT DISTINCT m FROM unnest(@macs || mac_addresses) AS m LIMIT 16), updated_at = @now
                WHERE id = @id
                """,
                new
                {
                    id, hwid = request.Hwid, machineName = request.MachineName, mac, ip = request.IpAddress, hardware, agentVersion = request.AgentVersion,
                    machineGuid, macs, now,
                },
                tx);

            // A clone boots with the reference PC's Windows name and the owner renames it afterwards: while the PC still
            // waits for approval and keeps its generated name, the new name moves it to that seat number (when free).
            if (!known.Approved && known.Name == GeneratedName(known.Number) && SeatNumberOf(request.MachineName) is { } wanted && wanted != known.Number)
            {
                await c.ExecuteAsync(
                    """
                    UPDATE pcs SET number = @wanted, name = @name
                    WHERE id = @id AND NOT EXISTS (
                        SELECT 1 FROM pcs o WHERE o.club_id = @clubId AND o.deleted_at IS NULL AND o.id <> @id
                                              AND (o.number = @wanted OR lower(o.name) = lower(@name)))
                    """,
                    new { id, clubId, wanted, name = GeneratedName(wanted) },
                    tx);
            }
        }
        else
        {
            // Clones of one image register in boot order; a Windows name such as "PC-17" keeps the seat number instead.
            var number = await FreeNumberAsync(c, tx, clubId, SeatNumberOf(request.MachineName));
            var approved = autoApprove && duplicateOf is null;

            // SHELL_CHANGES 94: a new PC takes the first free cell of the hall, not (0, 0) under another PC.
            var (x, y) = await Admin.HallLayout.FreeCellAsync(c, tx, clubId);
            id = Guid.CreateVersion7(now);
            try
            {
                await c.ExecuteAsync(
                    """
                    INSERT INTO pcs (id, club_id, number, name, zone, x, y, device_kind, hwid, mac_address, mac_addresses, machine_guid, machine_name,
                                     ip_address, hardware, approved, maintenance, agent_version, duplicate_of, created_at, updated_at)
                    VALUES (@id, @clubId, @number, @name, @zone, @x, @y, 'pc', @hwid, @mac, @macs, @machineGuid, @machineName,
                            @ip, @hardware::jsonb, @approved, NOT @approved, @agentVersion, @duplicateOf, @now, @now)
                    """,
                    new
                    {
                        id, clubId, number, name = GeneratedName(number), zone = duplicateOf?.Zone ?? "", x, y, hwid = request.Hwid,
                        mac, macs, machineGuid, machineName = request.MachineName, ip = request.IpAddress, hardware, approved,
                        agentVersion = request.AgentVersion, duplicateOf = duplicateOf?.Id, now,
                    },
                    tx);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // A seat or a HWID taken by a concurrent change (the owner adding a seat): the agent retries with its backoff.
                throw new ApiException(
                    StatusCodes.Status409Conflict, ErrorCode.Conflict, "The seat or the HWID was taken concurrently",
                    new { reason = ex.ConstraintName == "pcs_hwid" ? "hwidTaken" : "numberTaken" });
            }
        }

        string? refresh = null;
        if (await c.ExecuteScalarAsync<bool>("SELECT approved FROM pcs WHERE id = @id", new { id }, tx))
        {
            await c.ExecuteAsync(
                """
                UPDATE pcs SET signing_secret = CASE WHEN @keep THEN signing_secret ELSE @secret END,
                               credentials_version = credentials_version + 1, reenroll_until = NULL
                WHERE id = @id;
                DELETE FROM agent_refresh_tokens WHERE pc_id = @id;
                """,
                new { id, keep = proof == ProofOutcome.Proven, secret = RandomNumberGenerator.GetBytes(32) },
                tx);
            refresh = await IssueRefreshTokenAsync(c, tx, id, refreshTtl, now);
        }

        var pc = await c.QuerySingleAsync<PcRow>($"SELECT {Columns} FROM pcs WHERE id = @id", new { id }, tx);
        await tx.CommitAsync();
        return new RegisterResult(pc, refresh, proof, problem, rebound);
    }

    /// <summary>
    /// The live PC of the club an unknown HWID belongs to by its machine identity (D-110), else the PC it shares a MAC with
    /// (<c>DuplicateOf</c>, a hint for the owner). Candidates share a MAC with <paramref name="macs"/>, the agent's
    /// <paramref name="previousPcId"/> first. One is the same PC when the request is signed with its secret (the agent still
    /// holds its credentials, only the HWID drifted), or it carries the same <c>MachineGuid</c>, or it waits for approval
    /// without a different <c>MachineGuid</c> (no credentials at stake). A MAC alone never names an approved PC (§9).
    /// </summary>
    private static async Task<(PcRow? Same, PcRow? DuplicateOf)> SameMachineAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, Guid clubId, string[] macs, string? machineGuid, Guid? previousPcId, Func<PcRow, string?> problemOf)
    {
        if (macs.Length == 0)
        {
            return (null, null);
        }

        var previous = previousPcId ?? Guid.Empty;
        var candidates = (await c.QueryAsync<PcRow>(
            $"""
            SELECT {Columns} FROM pcs
            WHERE club_id = @clubId AND deleted_at IS NULL AND (mac_address = ANY(@macs) OR mac_addresses && @macs)
            ORDER BY id = @previous DESC, approved DESC, last_heartbeat_at DESC NULLS LAST, created_at DESC
            LIMIT 8
            """,
            new { clubId, macs, previous },
            tx)).ToList();
        foreach (var pc in candidates)
        {
            if (pc.Id == previous && pc.SigningSecret is not null && problemOf(pc) is null)
            {
                return (pc, null);
            }

            if (machineGuid is not null && pc.MachineGuid == machineGuid)
            {
                return (pc, null);
            }

            if (!pc.Approved && (pc.MachineGuid is null || pc.Id == previous))
            {
                return (pc, null);
            }
        }

        return (null, candidates.FirstOrDefault());
    }

    /// <summary>
    /// A seat number no live PC of the club holds and whose generated name no live PC carries (M0032): <paramref name="wanted"/>
    /// (the Windows name's) when free, else the first free one above the highest.
    /// </summary>
    private static async Task<int> FreeNumberAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid clubId, int? wanted)
    {
        var taken = (await c.QueryAsync<(int Number, string Name)>(
            "SELECT number, lower(name) FROM pcs WHERE club_id = @clubId AND deleted_at IS NULL", new { clubId }, tx)).ToList();
        var numbers = taken.Select(t => t.Number).ToHashSet();
        var names = taken.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        bool Free(int n) => !numbers.Contains(n) && !names.Contains(GeneratedName(n).ToLowerInvariant());
        if (wanted is { } w && Free(w))
        {
            return w;
        }

        var number = numbers.Count == 0 ? 1 : numbers.Max() + 1;
        while (!Free(number))
        {
            number++;
        }

        return number;
    }

    /// <summary>
    /// The MACs that name the machine (D-110): the primary one and the agent's list, normalized like
    /// <see cref="AgentEndpoints.NormalizeMac"/>, only well-formed and not all zeros or ones; at most 9.
    /// </summary>
    public static string[] IdentityMacs(string primary, IReadOnlyList<string>? reported) =>
        new[] { primary }.Concat((reported ?? []).Take(16).Where(m => m is { Length: <= 64 }).Select(AgentEndpoints.NormalizeMac))
            .Where(m => m.Length == 17 && m != "00:00:00:00:00:00" && m != "ff:ff:ff:ff:ff:ff")
            .Distinct(StringComparer.Ordinal)
            .Take(9)
            .ToArray();

    /// <summary>A <c>MachineGuid</c> as stored (<c>D</c> format, lower case), or null when absent or not a GUID.</summary>
    public static string? NormalizeMachineGuid(string? value) =>
        Guid.TryParse(value, out var guid) && guid != Guid.Empty ? guid.ToString("D") : null;

    /// <summary>
    /// One-time rotation (DESIGN §3.2): the token is consumed by <c>UPDATE … WHERE used_at IS NULL RETURNING</c>; a used
    /// token means it leaked, so the PC's <c>cv</c> is bumped and all its refresh tokens deleted (<see cref="RefreshOutcome.Reused"/>).
    /// A deleted PC, an outdated <c>cv</c> or another HWID is <see cref="RefreshOutcome.Revoked"/>. The signing secret is
    /// not rotated in v1.
    /// </summary>
    public async Task<(RefreshOutcome Outcome, PcRow? Pc, string? RefreshToken)> RefreshAsync(string token, string hwid, TimeSpan refreshTtl, DateTimeOffset now)
    {
        var hash = TokenService.HashRefreshToken(token);
        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var row = await c.QuerySingleOrDefaultAsync<RefreshRow>(
            "UPDATE agent_refresh_tokens SET used_at = @now WHERE token_hash = @hash AND used_at IS NULL RETURNING pc_id, cv, expires_at",
            new { hash, now },
            tx);
        if (row is null)
        {
            var reusedBy = await c.QuerySingleOrDefaultAsync<Guid?>("SELECT pc_id FROM agent_refresh_tokens WHERE token_hash = @hash", new { hash }, tx);
            if (reusedBy is { } pcId)
            {
                await c.ExecuteAsync(
                    """
                    UPDATE pcs SET credentials_version = credentials_version + 1 WHERE id = @pcId;
                    DELETE FROM agent_refresh_tokens WHERE pc_id = @pcId;
                    """,
                    new { pcId },
                    tx);
            }

            var owner = reusedBy is { } id ? await c.QuerySingleAsync<PcRow>($"SELECT {Columns} FROM pcs WHERE id = @id", new { id }, tx) : null;
            await tx.CommitAsync();
            return (owner is null ? RefreshOutcome.Revoked : RefreshOutcome.Reused, owner, null);
        }

        var pc = await c.QuerySingleOrDefaultAsync<PcRow>($"SELECT {Columns} FROM pcs WHERE id = @id", new { id = row.PcId }, tx);
        var outcome = row.ExpiresAt <= now ? RefreshOutcome.Expired
            : pc is null || pc.DeletedAt is not null || pc.CredentialsVersion != row.Cv || !SameHwid(pc.Hwid, hwid) ? RefreshOutcome.Revoked
            : RefreshOutcome.Ok;
        var refresh = outcome == RefreshOutcome.Ok ? await IssueRefreshTokenAsync(c, tx, row.PcId, refreshTtl, now) : null;
        await tx.CommitAsync();
        return (outcome, pc, refresh);
    }

    /// <summary>
    /// The agent closed its socket itself at <paramref name="now"/> (<see langword="null"/>: it connected again, SHELL_CHANGES
    /// 44), for <paramref name="reason"/> — <c>reboot</c> or <c>shutdown</c> when it started that itself (SHELL_CHANGES 60).
    /// </summary>
    public async Task SetGoodbyeAsync(Guid id, DateTimeOffset? now, string? reason = null)
    {
        reason = now is null || reason is not ("reboot" or "shutdown") ? null : reason;
        await using var c = await db.OpenConnectionAsync();
        await c.ExecuteAsync(
            """
            UPDATE pcs SET goodbye_at = @now::timestamptz, goodbye_reason = @reason
            WHERE id = @id AND (goodbye_at IS DISTINCT FROM @now::timestamptz OR goodbye_reason IS DISTINCT FROM @reason)
            """,
            new { id, now, reason });
    }

    /// <summary>
    /// D-118: an unplanned end of the PC's WebSocket (<c>telemetry_events kind=linkDrop</c>, <c>data</c> = who ended it,
    /// why, close status, seconds up); «Состояние ПК» counts them per PC over 24 h. Kept as long as the other events.
    /// </summary>
    public async Task RecordLinkDropAsync(Guid clubId, Guid pcId, DateTimeOffset now, object data)
    {
        await using var c = await db.OpenConnectionAsync();
        await c.ExecuteAsync(
            "INSERT INTO telemetry_events (club_id, pc_id, kind, at, data, received_at) VALUES (@clubId, @pcId, 'linkDrop', @now, @data::jsonb, @now)",
            new { clubId, pcId, now, data = JsonSerializer.Serialize(data) });
    }

    /// <summary>
    /// D-118: the agent's account of its previous link (<c>X-ClubShell-Link</c>) goes with the last drop the server recorded
    /// for the PC within the hour that has none yet; without such a drop (a server restart, a planned reconnect) it is only logged.
    /// </summary>
    public async Task AttachLinkReportAsync(Guid pcId, DateTimeOffset now, string report)
    {
        await using var c = await db.OpenConnectionAsync();
        await c.ExecuteAsync(
            """
            UPDATE telemetry_events SET data = data || jsonb_build_object('agent', @report::text)
            WHERE id = (SELECT id FROM telemetry_events
                        WHERE pc_id = @pcId AND kind = 'linkDrop' AND at >= @since AND data -> 'agent' IS NULL
                        ORDER BY at DESC, id DESC LIMIT 1)
            """,
            new { pcId, report, since = now - TimeSpan.FromHours(1) });
    }

    public async Task RecordHeartbeatAsync(Guid id, HeartbeatRequest request, DateTimeOffset now)
    {
        await using var c = await db.OpenConnectionAsync();
        await c.ExecuteAsync(
            """
            UPDATE pcs SET last_heartbeat_at = @now, last_heartbeat = @heartbeat::jsonb, agent_version = @agentVersion,
                           shell_version = @shellVersion, ip_address = @ip
            WHERE id = @id
            """,
            new
            {
                id, now, heartbeat = ServerJson.Jsonb(JsonDefaults.Serialize(request)), agentVersion = request.AgentVersion,
                shellVersion = request.ShellVersion, ip = request.IpAddress,
            });
    }

    /// <summary>
    /// Telemetry batch (DESIGN §4.2): samples to <c>pc_metrics</c> (a repeated sample time is kept once), diagnostic
    /// events to <c>telemetry_events</c>, inventory to <c>pcs.hardware</c>. One transaction, two array inserts. The admin calls
    /// among the events — <c>callAdmin</c> the agent could not deliver by the route, «[user report]» texts — are copied to the
    /// desk's inbox (D-62, <see cref="Support.AdminCalls"/>), each checked first and under its own savepoint: a bad one is
    /// skipped and logged, and the batch's samples and inventory still commit.
    /// </summary>
    public async Task IngestTelemetryAsync(PcRow pc, TelemetryBatch batch, DateTimeOffset now)
    {
        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();

        // D-121: telemetry is written best effort — a stall answers 503 soon (the agent sends the batch again) rather than
        // holding a pooled connection.
        await c.ExecuteAsync("SET LOCAL lock_timeout = '2s'; SET LOCAL statement_timeout = '10s'", transaction: tx);
        await c.ExecuteAsync(
            """
            INSERT INTO pc_metrics (pc_id, at, data)
            SELECT @pcId, at, data::jsonb FROM unnest(@ats, @data) AS s(at, data)
            ON CONFLICT DO NOTHING
            """,
            new { pcId = pc.Id, ats = batch.Samples.Select(s => Utc(s.At)).ToArray(), data = batch.Samples.Select(s => ServerJson.Jsonb(JsonDefaults.Serialize(s))).ToArray() },
            tx);
        await c.ExecuteAsync(
            """
            INSERT INTO telemetry_events (club_id, pc_id, kind, at, data, received_at)
            SELECT @clubId, @pcId, kind, at, data::jsonb, @now FROM unnest(@kinds, @ats, @data) AS e(kind, at, data)
            """,
            new
            {
                clubId = pc.ClubId, pcId = pc.Id, now,
                kinds = batch.Events.Select(e => e.Kind).ToArray(),
                ats = batch.Events.Select(e => Utc(e.At)).ToArray(),
                data = batch.Events.Select(e => ServerJson.Jsonb(e.Data.GetRawText())).ToArray(),
            },
            tx);
        if (batch.Hardware is { } hardware)
        {
            await c.ExecuteAsync("UPDATE pcs SET hardware = @hardware::jsonb WHERE id = @id", new { id = pc.Id, hardware = ServerJson.Jsonb(JsonDefaults.Serialize(hardware)) }, tx);
        }

        foreach (var call in Support.AdminCalls.FromTelemetry(pc, batch.Events, logger))
        {
            await c.ExecuteAsync("SAVEPOINT admin_calls", transaction: tx);
            try
            {
                if (await Support.AdminCalls.InsertAsync(c, tx, pc, call, now) is null)
                {
                    logger.LogWarning("PC {PcId}: a problem report over the hourly cap was dropped", pc.Id);
                }

                await c.ExecuteAsync("RELEASE SAVEPOINT admin_calls", transaction: tx);
            }
            catch (NpgsqlException ex)
            {
                await c.ExecuteAsync("ROLLBACK TO SAVEPOINT admin_calls", transaction: tx);
                logger.LogWarning(ex, "PC {PcId}: an admin call from telemetry could not be stored", pc.Id);
            }
        }

        await tx.CommitAsync();
    }

    /// <summary>
    /// A WS <c>event</c> frame (DESIGN §6.3): <c>anticheatViolation</c> → <c>anticheat_reports</c>; <c>hardwareChanged</c>
    /// → <c>pcs.hardware</c> and <c>telemetry_events</c>; the other five → <c>telemetry_events</c> only (billing and status
    /// come from REST).
    /// </summary>
    public async Task WriteAgentEventAsync(PcRow pc, AgentEventType type, string name, DateTimeOffset at, JsonElement payload, DateTimeOffset now)
    {
        await using var c = await db.OpenConnectionAsync();
        var data = ServerJson.Jsonb(payload.GetRawText());
        if (type == AgentEventType.AnticheatViolation)
        {
            await c.ExecuteAsync(
                "INSERT INTO anticheat_reports (id, club_id, pc_id, data, at) VALUES (@id, @clubId, @pcId, @data::jsonb, @at)",
                new { id = Guid.CreateVersion7(now), clubId = pc.ClubId, pcId = pc.Id, data, at });
            return;
        }

        if (type == AgentEventType.HardwareChanged && payload.TryGetProperty("hardware", out var hardware) && hardware.ValueKind == JsonValueKind.Object)
        {
            await c.ExecuteAsync("UPDATE pcs SET hardware = @hardware::jsonb WHERE id = @id", new { id = pc.Id, hardware = ServerJson.Jsonb(hardware.GetRawText()) });
        }

        await c.ExecuteAsync(
            "INSERT INTO telemetry_events (club_id, pc_id, kind, at, data, received_at) VALUES (@clubId, @pcId, @name, @at, @data::jsonb, @now)",
            new { clubId = pc.ClubId, pcId = pc.Id, name, at, data, now });
    }

    private static async Task<string> IssueRefreshTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid pcId, TimeSpan ttl, DateTimeOffset now)
    {
        var token = TokenService.NewRefreshToken();
        await c.ExecuteAsync(
            """
            INSERT INTO agent_refresh_tokens (token_hash, pc_id, cv, expires_at, created_at)
            SELECT @hash, id, credentials_version, @expires, @now FROM pcs WHERE id = @pcId
            """,
            new { hash = TokenService.HashRefreshToken(token), pcId, expires = now + ttl, now },
            tx);
        return token;
    }

    private sealed class RefreshRow
    {
        public Guid PcId { get; init; }
        public int Cv { get; init; }
        public DateTimeOffset ExpiresAt { get; init; }
    }

    private static bool SameHwid(string? stored, string presented) =>
        stored is not null && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(stored), System.Text.Encoding.UTF8.GetBytes(presented));

    /// <summary>Array parameters bypass the Dapper handler: UTC and truncated to ms here (DESIGN §4).</summary>
    private static DateTime Utc(DateTimeOffset at) => new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    private static readonly Regex SeatName = new("^(?:PC|ПК)?[ _-]?0*([1-9][0-9]{0,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>The name a new PC gets from its seat number (<c>PC-07</c>) until the owner renames it.</summary>
    public static string GeneratedName(int number) => string.Create(CultureInfo.InvariantCulture, $"PC-{number:D2}");

    /// <summary>The seat number a Windows name such as <c>PC-17</c>, <c>pc17</c>, <c>ПК-05</c> or <c>17</c> stands for.</summary>
    public static int? SeatNumberOf(string machineName)
    {
        var match = SeatName.Match(machineName.Trim());
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }
}
