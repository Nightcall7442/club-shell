using FluentMigrator;

namespace ClubShell.Server.Db.Migrations;

/// <summary>
/// D-134: the hall map (<c>GET /admin/overview</c>, every 2 s per console) reads the club's sessions ended in the last half
/// hour, the reports those started in the period; no index of <c>sessions</c> led with the club, so each read went through
/// the history of every club. Built <c>CONCURRENTLY</c> like M0035: sessions go on while they build.
/// </summary>
[Migration(2026122200, TransactionBehavior.None, "sessions: indexes by club")]
public sealed class M0038_ClubSessionIndexes : Migration
{
    public override void Up()
    {
        Execute.Sql("CREATE INDEX CONCURRENTLY IF NOT EXISTS sessions_club_ended ON sessions (club_id, ended_at) WHERE state = 'ended'");
        Execute.Sql("CREATE INDEX CONCURRENTLY IF NOT EXISTS sessions_club_started ON sessions (club_id, started_at)");
    }

    public override void Down()
    {
        Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS sessions_club_started");
        Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS sessions_club_ended");
    }
}
