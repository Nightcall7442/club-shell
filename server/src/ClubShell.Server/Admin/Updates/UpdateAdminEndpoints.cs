using System.Text.Json;
using ClubShell.Contracts.Commands;
using ClubShell.Server.Agents;
using ClubShell.Server.Auth;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Realtime;
using ClubShell.Server.Updates;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ClubShell.Server.Admin;

/// <summary>
/// «Обновления ClubShell» in the admin console (owner only, beyond the contract, UPDATES.md §8):
/// <list type="bullet">
/// <item><c>GET /admin/updates</c> — the releases published to this server, whether the club's PCs update by themselves at
/// night, and each PC's Agent and Shell versions, online and busy;</item>
/// <item><c>PATCH /admin/updates {auto?, autoCleanup?}</c> — «Обновлять автоматически»: <c>getUpdateManifest</c> then offers
/// the release to the club's PCs, which install it in their apply window (04:00–07:00 by default) with nobody on them;
/// «Автоочистка» (D-122, on by default): the PCs delete what old versions left behind (<c>storage.cleanup.enabled</c> of
/// their config);</item>
/// <item><c>POST /admin/updates/apply {channel?, pcIds?}</c> — «Обновить ClubShell» now: to every connected PC of the club
/// (or the ones named) whose Agent or Shell is older than the channel's release, an <c>update</c> command per such
/// component with the release's manifest (Shell first: an Agent update restarts the service). A free PC installs at once,
/// a busy one when its session ends (<c>afterSession</c>); an offline PC gets nothing (<c>offline</c>), as an update that
/// fires hours later may surprise a player. An Agent before <see cref="SelfUpdateMinAgent"/> is not sent its package (D-119:
/// <c>agentManual</c>, <c>manual</c> when nothing else was due) unless <c>forceAgent</c>; its Shell still is. Each PC sent to is
/// journalled as <c>pcCommand</c> · <c>update</c>.</item>
/// </list>
/// </summary>
public static class UpdateAdminEndpoints
{
    public static void MapUpdateAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapApiGroup("/api/v1/admin/updates").WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapGet("", StatusAsync);
        api.MapPatch("", SetAutoAsync);
        api.MapPost("/apply", ApplyAsync);
        api.MapPost("/check", Check);
    }

    /// <summary>
    /// «Проверить обновления» (UPDATES.md §8.3): the server takes the newest GitHub release itself, in the background
    /// (a package is tens of megabytes); <c>GET /admin/updates</c> shows how it went (<c>check</c>). <c>501</c> without
    /// <c>Updates:GitHub:Repository</c>; <c>202</c> also while a check already runs.
    /// </summary>
    private static IResult Check(HttpContext context, GitHubImport import)
    {
        if (!import.Enabled)
        {
            throw ApiException.NotImplemented("updateCheck");
        }

        var started = import.Start("stable");
        return AdminJson.Ok(new { started, check = CheckView(import.State) }, StatusCodes.Status202Accepted);
    }

    private static object CheckView(ImportState s) => new
    {
        state = s.State,
        version = s.Version,
        error = s.Error,
        at = s.At == DateTimeOffset.MinValue ? (DateTimeOffset?)null : s.At,
    };

    private static async Task<IResult> StatusAsync(
        HttpContext context, NpgsqlDataSource db, Releases releases, PcRepository pcs, AgentSocketHub hub, GitHubImport import)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        await using var c = await db.OpenConnectionAsync();
        var (auto, autoCleanup) = await c.QuerySingleAsync<(bool, bool)>("SELECT auto_update, auto_cleanup FROM clubs WHERE id = @ClubId", new { staff.ClubId });
        var published = new List<object>();
        foreach (var channel in Releases.Channels)
        {
            if (await releases.LatestAsync(channel) is { } release)
            {
                var agent = release.Component(UpdateComponent.Agent);
                var shell = release.Component(UpdateComponent.Shell);
                published.Add(new
                {
                    channel,
                    version = release.Version,
                    publishedAt = release.PublishedAt,
                    agent = agent?.Version,
                    shell = shell?.Version,
                    notes = shell?.ReleaseNotes ?? agent?.ReleaseNotes ?? "",
                    mandatory = (agent?.Mandatory ?? false) || (shell?.Mandatory ?? false),
                });
            }
        }

        var items = (await pcs.ListAsync(staff.ClubId)).Where(p => p.Approved).Select(p => new
        {
            id = p.Id,
            name = p.Name,
            number = p.Number,
            online = hub.IsConnected(p.Id),
            busy = p.OpenSessionId is not null,
            agentVersion = p.AgentVersion,
            shellVersion = p.ShellVersion,
        });
        // canCheck/check (UPDATES.md §8.3): «Проверить обновления» takes the newest GitHub release to this server.
        return AdminJson.Ok(new { auto, autoCleanup, releases = published, pcs = items, canCheck = import.Enabled, check = CheckView(import.State) });
    }

    private static async Task<IResult> SetAutoAsync(
        HttpContext context, [FromBody] JsonElement body, NpgsqlDataSource db, PcRepository pcs, AgentSocketHub hub, CommandDispatcher dispatcher, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        bool? Flag(string name) =>
            body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw ApiException.Validation(name, "type", "true or false"),
                }
                : null;

        var auto = Flag("auto");
        var autoCleanup = Flag("autoCleanup");
        if (auto is null && autoCleanup is null)
        {
            throw ApiException.Validation("auto", "required");
        }

        await using var c = await db.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var now = clock.GetUtcNow();
        var changed = false;
        if (auto is { } a)
        {
            changed |= await c.ExecuteAsync(
                "UPDATE clubs SET auto_update = @a, config_version = config_version + 1, updated_at = @now WHERE id = @ClubId AND auto_update <> @a",
                new { a, staff.ClubId, now }, tx) > 0;
            await Audit.WriteAsync(c, tx, staff, now, "settingsSave", detail: a ? "Автообновление ClubShell включено" : "Автообновление ClubShell выключено",
                meta: new { autoUpdate = a });
        }

        if (autoCleanup is { } clean)
        {
            changed |= await c.ExecuteAsync(
                "UPDATE clubs SET auto_cleanup = @clean, config_version = config_version + 1, updated_at = @now WHERE id = @ClubId AND auto_cleanup <> @clean",
                new { clean, staff.ClubId, now }, tx) > 0;
            await Audit.WriteAsync(c, tx, staff, now, "settingsSave", detail: clean ? "Автоочистка ClubShell включена" : "Автоочистка ClubShell выключена",
                meta: new { autoCleanup = clean });
        }

        var (savedAuto, savedCleanup) = await c.QuerySingleAsync<(bool, bool)>("SELECT auto_update, auto_cleanup FROM clubs WHERE id = @ClubId", new { staff.ClubId }, tx);
        await tx.CommitAsync();
        if (changed)
        {
            // updates.enabled and storage.cleanup.enabled of the agent config follow the switches: the connected PCs fetch it now.
            foreach (var pc in (await pcs.ListAsync(staff.ClubId)).Where(p => p.Approved && hub.IsConnected(p.Id)))
            {
                await dispatcher.EnqueueAsync(pc.ClubId, pc.Id, NewCommand.RefreshConfig(new RefreshConfigCommand(Config: true)));
            }
        }

        return AdminJson.Ok(new { ok = true, auto = savedAuto, autoCleanup = savedCleanup });
    }

    /// <summary>The first Agent whose self-update runs outside its own service and always starts it again (D-119); its pre-releases count.</summary>
    public const string SelfUpdateMinAgent = "1.0.34-0";

    /// <summary>
    /// Whether the Agent <paramref name="agentVersion"/> must be updated by hand: up to 1.0.33 it ran <c>msiexec</c> as a child of
    /// the service the MSI stops, and a failed install left the PC with the service stopped (D-119). Unknown counts as old.
    /// </summary>
    public static bool NeedsManualAgentUpdate(string? agentVersion) => Releases.Compare(agentVersion, SelfUpdateMinAgent) < 0;

    private static async Task<IResult> ApplyAsync(
        HttpContext context, [FromBody] JsonElement body, NpgsqlDataSource db, Releases releases, PcRepository pcs, AgentSocketHub hub,
        CommandDispatcher dispatcher, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        if (body.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
        {
            throw ApiException.Validation("body", "schema", "JSON object expected");
        }

        var channel = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("channel", out var ch) && ch.ValueKind == JsonValueKind.String
            ? ch.GetString()!
            : "stable";
        if (!Releases.Channels.Contains(channel, StringComparer.Ordinal))
        {
            throw ApiException.Validation("channel", "enum");
        }

        HashSet<Guid>? only = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("pcIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            only = [];
            foreach (var id in ids.EnumerateArray())
            {
                only.Add(id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var g) ? g : throw ApiException.Validation("pcIds", "format"));
            }
        }

        // D-119: an Agent older than SelfUpdateMinAgent runs the installer as a child of its own service, and a failed install
        // left the PC without that service. Its Agent is updated by hand once («manual»); {forceAgent: true} sends it anyway.
        var forceAgent = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("forceAgent", out var fa) && fa.ValueKind == JsonValueKind.True;

        var release = await releases.LatestAsync(channel) ?? throw ApiException.NotFound("release");
        var agent = release.Component(UpdateComponent.Agent);
        var shell = release.Component(UpdateComponent.Shell);
        var targets = (await pcs.ListAsync(staff.ClubId)).Where(p => p.Approved && (only is null || only.Contains(p.Id))).ToList();
        if (only is not null && targets.Count != only.Count)
        {
            throw ApiException.NotFound("pc");
        }

        var results = new List<object>();
        var sent = new List<(Guid PcId, ServerCommandEnvelope Command)>();
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();
            foreach (var pc in targets)
            {
                // Shell first: an Agent package restarts the service, and a Shell command sent after it waits for the new one.
                var needed = new List<UpdateManifest>();
                if (shell is not null && Releases.Compare(shell.Version, pc.ShellVersion) > 0)
                {
                    needed.Add(shell);
                }

                var agentManual = false;
                if (agent is not null && Releases.Compare(agent.Version, pc.AgentVersion) > 0)
                {
                    if (forceAgent || !NeedsManualAgentUpdate(pc.AgentVersion))
                    {
                        needed.Add(agent);
                    }
                    else
                    {
                        agentManual = true;
                    }
                }

                string result;
                if (needed.Count == 0)
                {
                    result = agentManual ? "manual" : "upToDate";
                }
                else if (!hub.IsConnected(pc.Id))
                {
                    result = "offline";
                }
                else
                {
                    foreach (var manifest in needed)
                    {
                        var command = NewCommand.Update(new UpdateCommand(manifest.Component, ApplyNow: true, manifest));
                        sent.Add((pc.Id, await dispatcher.QueueAsync(tx, pc.ClubId, pc.Id, command, issuedByStaffId: staff.StaffId)));
                    }

                    await Audit.WriteAsync(c, tx, staff, now, "pcCommand", pcId: pc.Id, detail: $"{pc.Name} · update {release.Version}",
                        meta: new { kind = "update", version = release.Version, components = needed.Select(m => m.Component == UpdateComponent.Agent ? "agent" : "shell").ToArray() });
                    result = pc.OpenSessionId is not null ? "afterSession" : "sent";
                }

                results.Add(new { pcId = pc.Id, name = pc.Name, result, agentManual });
            }

            await tx.CommitAsync();
        }

        foreach (var (pcId, command) in sent)
        {
            await dispatcher.SendAsync(pcId, command);
        }

        return AdminJson.Ok(new { channel, version = release.Version, results });
    }
}
