using FluentMigrator;

namespace ClubShell.Server.Db.Migrations;

/// <summary>
/// D-127: «Игроки могут открывать панель видеокарты» (<c>features.gpuPanel</c>) is on by default now — the owner asked for
/// it, and the agents roll NVIDIA's settings back at every boot. A stored <c>false</c> is usually the old default the
/// console copied into every save of the features, so it is turned on once and the versions bumped (the PCs refresh their
/// config); switched off after the deploy, it stays off. Down leaves the owner's switch alone, as M0009 did for callAdmin.
/// </summary>
[Migration(2026120201, "features.gpuPanel on once (players may open the video card panel)")]
public sealed class M0037_GpuPanelForPlayers : Migration
{
    public override void Up() => Execute.Sql("""
        UPDATE clubs
        SET settings = jsonb_set(settings, '{features,gpuPanel}', 'true'),
            settings_version = settings_version + 1,
            config_version = config_version + 1
        WHERE settings #>> '{features,gpuPanel}' = 'false';
        """);

    public override void Down()
    {
    }
}
