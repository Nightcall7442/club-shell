using FluentMigrator;

namespace ClubShell.Server.Db.Migrations;

/// <summary>
/// A player's own settings for each game (D-114): the zip the agent packs from the game's <c>settingsPaths</c> (binds,
/// sensitivity, graphics), kept on the club server so they follow the player to any PC. One row per player and game,
/// the newest capture wins (<c>captured_at</c>: when the agent asked to upload it). <c>player_game_setting_links</c>
/// holds the one-time upload and download links the agent uses (the zip moves outside the signed API, like a
/// pre-signed URL): only the hash of the link's token is stored, a link lives 10 minutes.
/// </summary>
[Migration(2026112840, "player game settings")]
public sealed class M0033_PlayerGameSettings : Migration
{
    public override void Up() => Execute.Sql(
        """
        CREATE TABLE player_game_settings (
            user_id      uuid NOT NULL REFERENCES users(id),
            game_id      uuid NOT NULL,
            bytes        bytea NOT NULL,
            sha256       text NOT NULL,
            size_bytes   bigint NOT NULL CHECK (size_bytes > 0),
            captured_at  timestamptz NOT NULL,
            updated_at   timestamptz NOT NULL,
            pc_id        uuid NULL,
            PRIMARY KEY (user_id, game_id)
        );

        CREATE TABLE player_game_setting_links (
            token_hash   bytea PRIMARY KEY,
            kind         text NOT NULL CHECK (kind IN ('upload', 'download')),
            user_id      uuid NOT NULL,
            game_id      uuid NOT NULL,
            pc_id        uuid NOT NULL,
            created_at   timestamptz NOT NULL,
            expires_at   timestamptz NOT NULL,
            bytes        bytea NULL
        );
        CREATE INDEX player_game_setting_links_expiry ON player_game_setting_links (expires_at);
        """);

    public override void Down() => Execute.Sql("DROP TABLE player_game_setting_links; DROP TABLE player_game_settings;");
}
