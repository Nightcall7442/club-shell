using System.Text.Json;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Pcs;
using ClubShell.Server.Agents;
using ClubShell.Server.Auth;
using ClubShell.Server.Idempotency;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Realtime;
using ClubShell.Server.Sessions;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ClubShell.Server.Admin;

/// <summary>
/// The hall editor (slice S4, DESIGN §9): <c>adminPcs</c> (seats with map position, device, hardware, last telemetry and the
/// last heartbeat's games volume, D-73),
/// and for the owner <c>adminAddPc</c> (a seat without a PC yet: approved, <c>offline</c>, no HWID), <c>adminUpdatePc</c>
/// (partial; <c>maintenance:false</c> is also how a PC waiting for approval is approved, D-7; <c>maintenance:true</c> opens
/// the re-enroll window of a reinstalled PC for <c>Agents:ReenrollWindowMin</c>, D-78; <c>stateless</c> marks a PC without
/// persistent storage, SHELL_CHANGES 25) and <c>adminDeletePc</c> (soft
/// delete: the agent's tokens answer <c>401 revoked</c>, its socket closes 4401; <c>409 pcBusy</c> during a session). A
/// taken seat number is <c>400 number taken</c> (the contract declares no 409 there). Changing name, zone or number bumps
/// <c>config_version</c> (they are in <c>AgentServerConfig</c>), a zone also <c>catalog_version</c>, and the PC gets
/// <c>refreshConfig</c> with explicit flags (§5.9).
/// </summary>
public static class PcAdminEndpoints
{
    public static readonly string[] Operations = ["adminPcs", "adminAddPc", "adminUpdatePc", "adminDeletePc"];

    private static readonly string[] Devices = ["pc", "console", "vr", "other"];

    public static void MapPcAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapApiGroup("/api/v1/admin/pcs");
        api.MapGet("", ListAsync).WithMetadata(new AuthRequirement(AuthMode.Staff));
        api.MapPost("", AddAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapPatch("/{pcId:guid}", UpdateAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapDelete("/{pcId:guid}", DeleteAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapPost("/{pcId:guid}/merge", MergeAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
    }

    private static async Task<IResult> ListAsync(
        HttpContext context, NpgsqlDataSource db, PcRepository pcs, AgentSocketHub hub, AgentOptions agents, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync();
        var map = (await c.QueryAsync<(Guid Id, int X, int Y, string DeviceKind, string? Hardware, string? Metrics, string? GamesVolume, string? KioskUser, int Rotation)>(
            """
            SELECT p.id, p.x, p.y, p.device_kind, p.hardware::text,
                   (SELECT m.data::text FROM pc_metrics m WHERE m.pc_id = p.id ORDER BY m.at DESC LIMIT 1),
                   (p.last_heartbeat -> 'gamesVolume')::text, (p.last_heartbeat -> 'kioskUser')::text, p.rotation
            FROM pcs p WHERE p.club_id = @ClubId AND p.deleted_at IS NULL
            """,
            new { staff.ClubId })).ToDictionary(m => m.Id);
        var items = (await pcs.ListAsync(staff.ClubId)).Select(pc =>
        {
            var wire = pc.ToPc(pc.Status(hub.IsConnected(pc.Id), now, TimeSpan.FromSeconds(agents.OfflineAfterSec)), withHwid: false);

            // A PC registered between the two reads is drawn with the column defaults of a new seat.
            var m = map.TryGetValue(pc.Id, out var row) ? row : (pc.Id, 0, 0, "pc", null, null, null, null, 0);
            return new AdminHallPc(
                wire.Id, wire.Name, wire.Zone, wire.Number, wire.Hwid, wire.IpAddress, wire.Status, wire.CurrentSessionId, wire.AgentVersion,
                wire.ShellVersion, wire.LastHeartbeatAt, m.X, m.Y, m.DeviceKind,
                m.Hardware is null ? null : JsonElement.Parse(m.Hardware), m.Metrics is null ? null : JsonElement.Parse(m.Metrics),
                m.GamesVolume is null ? null : JsonElement.Parse(m.GamesVolume), pc.Stateless, KioskAlert(m.KioskUser), m.Rotation,
                pc.Approved, pc.DuplicateOf, pc.MacAddress);
        }).ToList();
        return AdminJson.Ok(new AdminHallPcList(items, await CounterEndpoints.ZonesAsync(c, staff.ClubId), await HallLayout.PlanAsync(c, staff.ClubId)));
    }

    /// <summary><c>kioskAlert</c> of the hall from the last heartbeat's <c>kioskUser</c>: the sign-in screen first, it stops the PC.</summary>
    private static string? KioskAlert(string? kioskUser)
    {
        if (kioskUser is null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(kioskUser);
        bool Flag(string name) => doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        return Flag("logonLost") ? "logonLost" : Flag("profileResetFailed") ? "profileResetFailed" : null;
    }

    private static async Task<IResult> AddAsync(HttpContext context, [FromBody] JsonElement body, IdempotencyStore store, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var r = Api.Read<AdminPcChange>(body, "zone", "number");
        Check(r);
        var device = r.Device ?? "pc";
        var number = r.Number!.Value;
        var name = r.Name ?? $"{(device == "pc" ? "PC" : device.ToUpperInvariant())}-{number:D2}";
        return await store.ExecuteHttpAsync(context, ShiftEndpoints.Principal(staff), keyRequired: false, body, async (c, tx) =>
        {
            var now = clock.GetUtcNow();
            var id = Guid.CreateVersion7(now);

            // SHELL_CHANGES 94: no two PCs in one cell; a seat without x/y takes the first free cell.
            await HallLayout.LockAsync(c, tx, staff.ClubId);
            var (x, y) = r.X is not null && r.Y is not null ? (r.X.Value, r.Y.Value) : await HallLayout.FreeCellAsync(c, tx, staff.ClubId);
            await HallLayout.EnsureFreeAsync(c, tx, staff.ClubId, x, y);
            await SeatAsync(c, tx, () => c.ExecuteAsync(
                """
                INSERT INTO pcs (id, club_id, number, name, zone, x, y, rotation, device_kind, approved, maintenance, created_at, updated_at)
                VALUES (@id, @ClubId, @number, @name, @Zone, @x, @y, coalesce(@Rotation, 0), @device, true, false, @now, @now)
                """,
                new { id, staff.ClubId, number, name, r.Zone, x, y, r.Rotation, device, now },
                tx));
            await Audit.WriteAsync(c, tx, staff, now, "pcAdd", pcId: id, detail: $"{r.Zone} · {number}", meta: new { device });
            var pc = new Pc(id, name, r.Zone!, number, null, "", PcStatus.Offline, null, "", "0.0.0", now);
            return new IdempotentResult(StatusCodes.Status200OK, AdminJson.ToElement(new AdminPcResponse(pc)));
        });
    }

    private static async Task<IResult> UpdateAsync(
        HttpContext context, Guid pcId, [FromBody] JsonElement body, NpgsqlDataSource db, PcRepository pcs, CommandDispatcher commands,
        AgentSocketHub hub, AgentOptions agents, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var r = Api.Read<AdminPcChange>(body);
        Check(r);
        var pc = await CounterEndpoints.LivePcAsync(pcs, staff, pcId);
        var now = clock.GetUtcNow();
        var config = (r.Name is not null && r.Name != pc.Name) || (r.Number is not null && r.Number != pc.Number);
        var zone = r.Zone is not null && r.Zone != pc.Zone;
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            if (r.X is not null || r.Y is not null)
            {
                // SHELL_CHANGES 94: no two PCs in one cell.
                await HallLayout.LockAsync(c, tx, staff.ClubId);
                await HallLayout.EnsureFreeAsync(c, tx, staff.ClubId, r.X ?? pc.X, r.Y ?? pc.Y, pc.Id);
            }

            // maintenance:true also opens the re-enroll window of a reinstalled or reimaged PC, false closes it (D-78).
            await SeatAsync(c, tx, () => c.ExecuteAsync(
                """
                UPDATE pcs SET zone = coalesce(@Zone, zone), name = coalesce(@Name, name), number = coalesce(@Number, number),
                               x = coalesce(@X, x), y = coalesce(@Y, y), rotation = coalesce(@Rotation, rotation), device_kind = coalesce(@Device, device_kind),
                               maintenance = coalesce(@Maintenance, maintenance), stateless = coalesce(@Stateless, stateless),
                               approved = approved OR coalesce(NOT @Maintenance, false),
                               reenroll_until = CASE WHEN @Maintenance THEN @reenrollUntil WHEN NOT @Maintenance THEN NULL ELSE reenroll_until END,
                               updated_at = @now
                WHERE id = @pcId
                """,
                new { pcId, r.Zone, r.Name, r.Number, r.X, r.Y, r.Rotation, r.Device, r.Maintenance, r.Stateless, reenrollUntil = now.AddMinutes(agents.ReenrollWindowMin), now },
                tx));
            if (config || zone)
            {
                await c.ExecuteAsync(
                    "UPDATE clubs SET config_version = config_version + 1, catalog_version = catalog_version + @catalog, updated_at = @now WHERE id = @ClubId",
                    new { staff.ClubId, catalog = zone ? 1 : 0, now }, tx);
            }

            await Audit.WriteAsync(c, tx, staff, now, "pcUpdate", pcId: pc.Id, detail: pc.Name, meta: r);
            await tx.CommitAsync();
        }

        if (config || zone)
        {
            // Zone decides the catalog and the tariffs the PC shows (§5.9); the flags must be explicit.
            await commands.EnqueueAsync(pc.ClubId, pc.Id, NewCommand.RefreshConfig(new RefreshConfigCommand(Config: true, Games: zone ? true : null, Tariffs: zone ? true : null)));
        }

        var updated = (await pcs.FindAsync(pc.Id))!;
        return AdminJson.Ok(new AdminPcResponse(updated.ToPc(updated.Status(hub.IsConnected(pc.Id), clock.GetUtcNow(), TimeSpan.FromSeconds(agents.OfflineAfterSec)), withHwid: false)));
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, Guid pcId, NpgsqlDataSource db, PcRepository pcs, AgentSocketHub hub, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var pc = await CounterEndpoints.LivePcAsync(pcs, staff, pcId);
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();

            // SessionService.CreateAsync takes KEY SHARE on this row and re-checks deleted_at: FOR UPDATE orders the two. A
            // session committed first is seen by the check below (pcBusy); a create that locks after us waits for this
            // commit and answers 404 pc, so no session opens on a deleted seat.
            await c.ExecuteAsync("SELECT 1 FROM pcs WHERE id = @pcId FOR UPDATE", new { pcId }, tx);
            if (await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM sessions WHERE pc_id = @pcId AND state <> 'ended')", new { pcId }, tx))
            {
                throw SessionService.Conflict("pcBusy");
            }

            await c.ExecuteAsync("UPDATE pcs SET deleted_at = @now, updated_at = @now WHERE id = @pcId", new { pcId, now }, tx);
            await Audit.WriteAsync(c, tx, staff, now, "pcDelete", pcId: pcId, detail: pc.Name);
            await tx.CommitAsync();
        }

        await hub.RevokeAsync(pcId);
        return AdminJson.Ok(AdminJson.OkBody);
    }

    /// <summary>
    /// Beyond the contract (D-110): <c>POST /admin/pcs/{pcId}/merge {intoPcId}</c> — the PC <c>pcId</c> is a duplicate of
    /// <c>intoPcId</c> (the same machine registered twice): the kept PC takes the duplicate's machine — HWID, machine id,
    /// MACs, inventory, versions — keeps its own seat, name, zone, place on the map, approval and history, and its agent
    /// gets new credentials at its next registration (the secret is cleared, as at an approval: the duplicate's agent never
    /// held it). The duplicate is retired (soft-deleted, its history stays), every token of both is revoked and both
    /// sockets close. A duplicate without a HWID (a seat the owner added) gives nothing but goes. <c>400 intoPcId
    /// required|same</c>, <c>404 pc</c> for either, <c>409 pcBusy</c> while either has an open session. Journal <c>pcMerge</c>.
    /// </summary>
    private static async Task<IResult> MergeAsync(
        HttpContext context, Guid pcId, [FromBody] JsonElement body, NpgsqlDataSource db, PcRepository pcs, AgentSocketHub hub, AgentOptions agents,
        TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var r = Api.Read<AdminPcMerge>(body, "intoPcId");
        if (r.IntoPcId == pcId)
        {
            throw ApiException.Validation("intoPcId", "same");
        }

        var duplicate = await CounterEndpoints.LivePcAsync(pcs, staff, pcId);
        var kept = await CounterEndpoints.LivePcAsync(pcs, staff, r.IntoPcId!.Value);
        var now = clock.GetUtcNow();
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            // As at a delete: FOR UPDATE orders the merge with a session being opened on either PC.
            await c.ExecuteAsync("SELECT 1 FROM pcs WHERE id = ANY(@ids) ORDER BY id FOR UPDATE", new { ids = new[] { duplicate.Id, kept.Id } }, tx);
            if (await c.ExecuteScalarAsync<bool>(
                    "SELECT EXISTS (SELECT 1 FROM sessions WHERE pc_id = ANY(@ids) AND state <> 'ended')", new { ids = new[] { duplicate.Id, kept.Id } }, tx))
            {
                throw SessionService.Conflict("pcBusy");
            }

            await c.ExecuteAsync(
                """
                UPDATE pcs SET deleted_at = @now, hwid = NULL, duplicate_of = NULL, credentials_version = credentials_version + 1, updated_at = @now
                WHERE id = @duplicate;
                UPDATE pcs k SET hwid = d.hwid, machine_guid = coalesce(d.machine_guid, k.machine_guid), mac_address = coalesce(d.mac_address, k.mac_address),
                                 mac_addresses = ARRAY(SELECT DISTINCT m FROM unnest(d.mac_addresses || k.mac_addresses) AS m LIMIT 16),
                                 machine_name = d.machine_name, ip_address = d.ip_address, hardware = coalesce(d.hardware, k.hardware),
                                 agent_version = d.agent_version, shell_version = d.shell_version,
                                 signing_secret = NULL, credentials_version = k.credentials_version + 1, reenroll_until = NULL,
                                 duplicate_of = NULL, updated_at = @now
                FROM (SELECT @hwid::text AS hwid, machine_guid, mac_address, mac_addresses, machine_name, ip_address, hardware, agent_version, shell_version
                      FROM pcs WHERE id = @duplicate) d
                WHERE k.id = @kept AND d.hwid IS NOT NULL;
                UPDATE pcs SET duplicate_of = @kept WHERE duplicate_of = @duplicate AND deleted_at IS NULL;
                DELETE FROM agent_refresh_tokens WHERE pc_id = ANY(@ids);
                """,
                new { duplicate = duplicate.Id, kept = kept.Id, hwid = duplicate.Hwid, ids = new[] { duplicate.Id, kept.Id }, now },
                tx);
            await Audit.WriteAsync(c, tx, staff, now, "pcMerge", pcId: kept.Id, detail: $"{duplicate.Name} → {kept.Name}", meta: new { merged = duplicate.Id });
            await tx.CommitAsync();
        }

        await hub.RevokeAsync(duplicate.Id);
        await hub.RevokeAsync(kept.Id);
        var updated = (await pcs.FindAsync(kept.Id))!;
        return AdminJson.Ok(new AdminPcResponse(updated.ToPc(updated.Status(hub.IsConnected(kept.Id), clock.GetUtcNow(), TimeSpan.FromSeconds(agents.OfflineAfterSec)), withHwid: false)));
    }

    /// <summary>
    /// A seat number another live PC holds (a pending one too, M0032) is <c>400 number taken</c> (<c>pcs_number</c>), a name
    /// another live PC carries in any case <c>400 name taken</c> (<c>pcs_name</c>, D-110): the contract declares no 409 there.
    /// </summary>
    private static async Task SeatAsync(NpgsqlConnection c, NpgsqlTransaction tx, Func<Task<int>> write)
    {
        await c.ExecuteAsync("SAVEPOINT seat", transaction: tx);
        try
        {
            await write();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.ConstraintName is "pcs_number" or "pcs_name")
        {
            await c.ExecuteAsync("ROLLBACK TO SAVEPOINT seat", transaction: tx);
            throw ApiException.Validation(ex.ConstraintName == "pcs_name" ? "name" : "number", "taken");
        }
    }

    private static void Check(AdminPcChange r)
    {
        if (r.Zone is { } zone && (zone.Length is 0 or > 32))
        {
            throw ApiException.Validation("zone", zone.Length == 0 ? "min" : "max");
        }

        if (r.Name is { } name && (name.Length is 0 or > 32))
        {
            throw ApiException.Validation("name", name.Length == 0 ? "min" : "max");
        }

        if (r.Number is < 1 or > 9999)
        {
            throw ApiException.Validation("number", r.Number < 1 ? "min" : "max");
        }

        if (r.X is < 0 or > 200 || r.Y is < 0 or > 200)
        {
            throw ApiException.Validation(r.X is < 0 or > 200 ? "x" : "y", "range");
        }

        HallLayout.CheckRotation(r.Rotation);

        if (r.Device is { } device && !Devices.Contains(device, StringComparer.Ordinal))
        {
            throw ApiException.Validation("device", "enum");
        }
    }
}
