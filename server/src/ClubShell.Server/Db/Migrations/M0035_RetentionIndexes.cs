using FluentMigrator;

namespace ClubShell.Server.Db.Migrations;

/// <summary>
/// D-121: the housekeeping deletes by age (<see cref="Infrastructure.MaintenanceWorker"/>, every 10 min) read
/// <c>pc_metrics</c> by <c>at</c> (its key is <c>(pc_id, at)</c>) and <c>telemetry_events</c> by <c>received_at</c> (its index
/// leads with <c>club_id</c>): without an index of their own each pass read the whole of both tables — a week of samples of
/// every PC — a burst of disk reads on a small hosted database every ten minutes. Built <c>CONCURRENTLY</c>, outside a
/// transaction and one statement at a time: the agents keep writing while it builds.
/// </summary>
[Migration(2026112860, TransactionBehavior.None, "retention indexes")]
public sealed class M0035_RetentionIndexes : Migration
{
    public override void Up()
    {
        Execute.Sql("CREATE INDEX CONCURRENTLY IF NOT EXISTS pc_metrics_at ON pc_metrics (at)");
        Execute.Sql("CREATE INDEX CONCURRENTLY IF NOT EXISTS telemetry_events_age ON telemetry_events (received_at)");
    }

    public override void Down()
    {
        Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS telemetry_events_age");
        Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS pc_metrics_at");
    }
}
