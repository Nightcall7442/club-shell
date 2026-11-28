using FluentMigrator;

namespace ClubShell.Server.Db.Migrations;

/// <summary>
/// One PC per machine and one seat per number (D-110). Before it an agent whose HWID drifted (a WMI query timing out at
/// boot, another primary adapter) registered as a new PC that took over the number of the PC with its MAC as a pending
/// copy, so the hall showed «два ПК с номером 17», again at every drift. Adds the machine identity the server matches an
/// unknown HWID on — <c>machine_guid</c> (the Windows <c>MachineGuid</c>), <c>mac_addresses</c> (the physical adapters'
/// MACs) — and <c>duplicate_of</c>, the owner's hint for a PC that shares a MAC with another it could not prove to be.
/// <para>
/// Then the duplicates already there, per club and number, keeping the approved PC (else one with an open session, else
/// the one heard from last, else the oldest): a pending copy without any session and with the kept PC's MAC (or none) is
/// the same machine — it is retired (soft-deleted, its history stays) and its agent comes back to the kept PC by its
/// signed re-registration; any other is renumbered to the next free number (its generated name follows) and marked
/// <c>duplicate_of</c> the kept PC for the owner to merge or delete. Live PCs with the same name (any case) get
/// <c>«name #number»</c>. Then the seat number is unique among all live PCs, pending ones included (it was among the
/// approved only), and so is the name. Down puts the old index back and drops the columns; it does not bring duplicates back.
/// </para>
/// </summary>
[Migration(2026112802, "pcs: machine identity, one live PC per number and name")]
public sealed class M0032_PcIdentity : Migration
{
    private const string Now = "date_trunc('milliseconds', now())";

    public override void Up() => Execute.Sql(
        $$"""
        ALTER TABLE pcs ADD COLUMN machine_guid text NULL,
                        ADD COLUMN mac_addresses text[] NOT NULL DEFAULT '{}',
                        ADD COLUMN duplicate_of uuid NULL REFERENCES pcs(id) ON DELETE SET NULL;
        UPDATE pcs SET mac_addresses = ARRAY[mac_address] WHERE mac_address IS NOT NULL AND mac_address <> '';

        DO $dedupe$
        DECLARE
            r record;
            free integer;
            renamed text;
            k integer;
        BEGIN
            FOR r IN
                WITH live AS (
                    SELECT p.id, p.club_id, p.number, p.name, p.approved, p.mac_address, p.last_heartbeat_at, p.created_at,
                           EXISTS (SELECT 1 FROM sessions s WHERE s.pc_id = p.id AND s.state <> 'ended') AS busy,
                           EXISTS (SELECT 1 FROM sessions s WHERE s.pc_id = p.id) AS used
                    FROM pcs p WHERE p.deleted_at IS NULL),
                ranked AS (
                    SELECT live.*, first_value(id) OVER w AS keeper, row_number() OVER w AS rn
                    FROM live
                    WINDOW w AS (PARTITION BY club_id, number ORDER BY approved DESC, busy DESC, last_heartbeat_at DESC NULLS LAST, created_at, id))
                SELECT ranked.*, k.mac_address AS keeper_mac FROM ranked JOIN pcs k ON k.id = ranked.keeper
                WHERE rn > 1 ORDER BY club_id, number, rn
            LOOP
                IF NOT r.approved AND NOT r.used AND (r.mac_address IS NULL OR r.mac_address = '' OR r.mac_address = r.keeper_mac) THEN
                    UPDATE pcs SET deleted_at = {{Now}}, duplicate_of = r.keeper, updated_at = {{Now}} WHERE id = r.id;
                ELSE
                    SELECT coalesce(max(number), 0) + 1 INTO free FROM pcs WHERE club_id = r.club_id AND deleted_at IS NULL;
                    UPDATE pcs SET number = free,
                                   name = CASE WHEN name = 'PC-' || CASE WHEN r.number < 10 THEN '0' ELSE '' END || r.number
                                               THEN 'PC-' || CASE WHEN free < 10 THEN '0' ELSE '' END || free ELSE name END,
                                   duplicate_of = r.keeper, updated_at = {{Now}}
                    WHERE id = r.id;
                END IF;
            END LOOP;

            FOR r IN
                SELECT id, club_id, number, name FROM (
                    SELECT p.id, p.club_id, p.number, p.name,
                           row_number() OVER (PARTITION BY p.club_id, lower(p.name) ORDER BY p.approved DESC, p.number, p.created_at, p.id) AS rn
                    FROM pcs p WHERE p.deleted_at IS NULL) named
                WHERE rn > 1 ORDER BY club_id, number
            LOOP
                k := 0;
                LOOP
                    renamed := left(r.name, 32 - length(' #' || r.number) - CASE WHEN k = 0 THEN 0 ELSE length('-' || k) END)
                               || ' #' || r.number || CASE WHEN k = 0 THEN '' ELSE '-' || k END;
                    EXIT WHEN NOT EXISTS (
                        SELECT 1 FROM pcs o WHERE o.club_id = r.club_id AND o.deleted_at IS NULL AND lower(o.name) = lower(renamed));
                    k := k + 1;
                END LOOP;
                UPDATE pcs SET name = renamed, updated_at = {{Now}} WHERE id = r.id;
            END LOOP;
        END
        $dedupe$;

        DROP INDEX pcs_number;
        -- Every live PC holds its seat, a pending one too (D-110): approving it can no longer collide.
        CREATE UNIQUE INDEX pcs_number ON pcs (club_id, number) WHERE deleted_at IS NULL;
        CREATE UNIQUE INDEX pcs_name ON pcs (club_id, lower(name)) WHERE deleted_at IS NULL;
        """);

    public override void Down() => Execute.Sql(
        """
        DROP INDEX pcs_name;
        DROP INDEX pcs_number;
        CREATE UNIQUE INDEX pcs_number ON pcs (club_id, number) WHERE deleted_at IS NULL AND approved;
        ALTER TABLE pcs DROP COLUMN duplicate_of, DROP COLUMN mac_addresses, DROP COLUMN machine_guid;
        """);
}
