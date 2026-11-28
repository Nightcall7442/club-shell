using ClubShell.Contracts.Games;

namespace ClubShell.Server.Games;

/// <summary>
/// One preset of <c>settingsPaths</c> (D-114): where a popular club game keeps a player's own settings.
/// <c>Verified</c> — the place is well known and stable; otherwise it is the best known one, still to be checked on a
/// club PC (the agent just finds nothing there when it is wrong). <c>Cloud</c> — the game also keeps (some of) its
/// settings on the player's own launcher account, so they follow the player when they sign in to it anyway.
/// <c>Paths</c> empty — nothing to carry (the game keeps everything on the account).
/// </summary>
public sealed record SettingsPreset(
    string Key, string Title, string Launcher, string? LauncherAppId, IReadOnlyList<string> Paths, bool Verified, bool Cloud);

/// <summary>
/// The presets of <c>settingsPaths</c> (D-114). A game whose <c>settings_paths</c> the owner never set (<c>NULL</c>) and
/// whose launcher and app id match a preset gets that preset's paths in <c>GET /games</c>, so CS2, PUBG and the rest carry
/// the player's settings without any setup; an owner's own list — an empty one too («не переносить») — always wins. Games
/// started by an exe (Minecraft, CS 1.6) have no stable id: their presets are only offered in «Игры» to pick. Tokens:
/// <c>%APPDATA%</c>, <c>%LOCALAPPDATA%</c>, <c>%USERPROFILE%</c>, <c>%DOCUMENTS%</c>, <c>%SAVEDGAMES%</c> (the kiosk
/// profile), <c>{installPath}</c> (the game's folder), <c>{steamPath}</c> (the Steam client's folder) and one <c>*</c>
/// path segment (any Steam account folder under <c>userdata</c>). Nothing here holds a launcher's sign-in
/// (<see cref="GameSettingsPaths.HoldsCredentials"/>).
/// </summary>
public static class SettingsPresets
{
    /// <summary>Bumped with every change of <see cref="All"/>: part of the catalog ETag, so the PCs read the new paths.</summary>
    public const int Version = 1;

    public static IReadOnlyList<SettingsPreset> All { get; } =
    [
        new("cs2", "Counter-Strike 2", "steam", "730",
            [@"{steamPath}\userdata\*\730\local\cfg", @"{installPath}\game\csgo\cfg\autoexec.cfg"], Verified: false, Cloud: true),
        new("dota2", "Dota 2", "steam", "570",
            [@"{steamPath}\userdata\*\570\remote\cfg", @"{installPath}\game\dota\cfg\autoexec.cfg"], Verified: false, Cloud: true),
        new("pubg", "PUBG: BATTLEGROUNDS", "steam", "578080",
            [@"%LOCALAPPDATA%\TslGame\Saved\Config\WindowsNoEditor"], Verified: true, Cloud: false),
        new("apex", "Apex Legends", "steam", "1172470",
            [@"%SAVEDGAMES%\Respawn\Apex\local", @"%SAVEDGAMES%\Respawn\Apex\profile"], Verified: true, Cloud: false),
        new("gtav", "Grand Theft Auto V", "steam", "271590",
            [@"%DOCUMENTS%\Rockstar Games\GTA V\settings.xml"], Verified: true, Cloud: false),
        new("rust", "Rust", "steam", "252490",
            [@"{installPath}\cfg\client.cfg", @"{installPath}\cfg\keys.cfg"], Verified: true, Cloud: false),
        new("thefinals", "THE FINALS", "steam", "2073850",
            [@"%LOCALAPPDATA%\Discovery\Saved\Config\WindowsClient"], Verified: false, Cloud: false),
        new("fortnite", "Fortnite", "epic", "fn",
            [@"%LOCALAPPDATA%\FortniteGame\Saved\Config\WindowsClient\GameUserSettings.ini"], Verified: true, Cloud: true),
        new("rocketleague", "Rocket League", "epic", "rl",
            [@"%DOCUMENTS%\My Games\Rocket League\TAGame\Config"], Verified: true, Cloud: true),
        new("overwatch2", "Overwatch 2", "battleNet", "pro",
            [@"%DOCUMENTS%\Overwatch\Settings\Settings_v0.ini"], Verified: true, Cloud: true),
        new("warzone", "Call of Duty: Warzone", "battleNet", "auks",
            [@"%DOCUMENTS%\Call of Duty\players"], Verified: false, Cloud: true),
        new("fc24", "EA SPORTS FC 24", "ea", "fc24",
            [@"%DOCUMENTS%\FC 24\fcsetup.ini"], Verified: false, Cloud: false),
        new("valorant", "VALORANT", "riot", "valorant", [], Verified: true, Cloud: true),
        new("lol", "League of Legends", "riot", "league_of_legends", [], Verified: true, Cloud: true),
        new("minecraft", "Minecraft (Java)", "exe", null,
            [@"%APPDATA%\.minecraft\options.txt", @"%APPDATA%\.minecraft\servers.dat"], Verified: true, Cloud: false),
        new("cs16", "Counter-Strike 1.6", "exe", null,
            [@"{installPath}\cstrike\config.cfg", @"{installPath}\cstrike\userconfig.cfg"], Verified: true, Cloud: false),
    ];

    /// <summary>The preset for a game started by <paramref name="launcher"/> with <paramref name="appId"/>, or null (exe games never match).</summary>
    public static SettingsPreset? For(string? launcher, string? appId) =>
        string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(launcher)
            ? null
            : All.FirstOrDefault(p => p.LauncherAppId is not null
                                      && string.Equals(p.Launcher, launcher, StringComparison.OrdinalIgnoreCase)
                                      && string.Equals(p.LauncherAppId, appId.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The paths the PCs use: the owner's list when they set one (<paramref name="stored"/> not null, empty = none),
    /// else the matching preset's, else none. A path that holds a launcher's sign-in never goes out.
    /// </summary>
    public static (IReadOnlyList<string> Paths, bool FromPreset) Effective(string[]? stored, string? launcher, string? appId)
    {
        if (stored is not null)
        {
            return ([.. stored.Where(Allowed)], false);
        }

        return For(launcher, appId) is { Paths.Count: > 0 } preset ? (preset.Paths, true) : ([], false);
    }

    /// <summary>A path the owner may store: not a bare anchor and nowhere near a launcher's sign-in.</summary>
    public static bool Allowed(string path) => !GameSettingsPaths.IsBareAnchor(path) && !GameSettingsPaths.HoldsCredentials(path);
}
