using FluentMigrator;

namespace ClubShell.Server.Db.Migrations;

/// <summary>
/// D-122: the owner's «Автоочистка» (<c>clubs.auto_cleanup</c>, on unless switched off): the club's PCs delete what old
/// ClubShell versions left behind — processes, update packages, the update runner's copy and task, old logs. Sent to the
/// agents as <c>storage.cleanup.enabled</c> of their config. A constant default: no table rewrite.
/// </summary>
[Migration(2026112900, "clubs: automatic cleanup of old versions")]
public sealed class M0036_AutoCleanup : Migration
{
    public override void Up() => Execute.Sql("ALTER TABLE clubs ADD COLUMN auto_cleanup boolean NOT NULL DEFAULT true");

    public override void Down() => Execute.Sql("ALTER TABLE clubs DROP COLUMN auto_cleanup");
}
