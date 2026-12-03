namespace ClubShell.Contracts.Games;

/// <summary>
/// Rules for <see cref="Game.SettingsPaths"/> shared by the club server (the owner's edits, the presets) and the Agent
/// (what it packs and unpacks), D-114. A player's game settings travel between PCs that other players use next, so a
/// path that holds a launcher's sign-in (Steam, Riot, Epic, Battle.net, EA, Ubisoft, iCCup, Minecraft accounts) is never
/// carried: a copy of it would sign the next player into someone else's account. Whatever the owner types, those files
/// are left out.
/// </summary>
public static class GameSettingsPaths
{
    // Lower-case fragments of a normalised path (forward slashes) that mark a launcher's credentials or session tokens.
    private static readonly string[] CredentialFragments =
    [
        "/steam/config/",            // loginusers.vdf, config.vdf (remembered sign-ins), ssfn files sit next to it
        "{steampath}/config/",
        "loginusers.vdf",
        "/ssfn",
        "/appdata/local/steam/",     // local.vdf: Steam's refresh tokens
        "%localappdata%/steam/",
        "/riot client/",
        "riotgamesprivatesettings",
        "/riot games/riot client",
        "/epicgameslauncher",
        "/battle.net",
        "/blizzard entertainment/battle.net",
        "/ea desktop",
        "/electronic arts/ea desktop",
        "/origin/",
        "/ubisoft game launcher",
        "/iccup",                    // D-126: the iCCup Launcher's files (its remembered login, its anti-hack's state)
        "launcher_accounts",
        "launcher_msa_credentials",
        "launcher_profiles",
        "tlauncherprofiles",
        "/.tlauncher",
        "/cookies",
        "login data",
        "credentials",
        "/token",
    ];

    /// <summary>
    /// <see langword="true"/> when <paramref name="path"/> (a template such as <c>%APPDATA%\Battle.net</c>, or a resolved
    /// file path) is, or lies inside, a place where a launcher keeps a player's sign-in.
    /// </summary>
    public static bool HoldsCredentials(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string normalized = "/" + path.Trim().Replace('\\', '/').ToLowerInvariant() + "/";
        foreach (string fragment in CredentialFragments)
        {
            if (normalized.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <see langword="true"/> when <paramref name="template"/> is only an anchor (<c>%APPDATA%</c>, <c>%USERPROFILE%\</c>,
    /// <c>{installPath}</c>): the whole profile or game folder is no one game's settings.
    /// </summary>
    public static bool IsBareAnchor(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        string t = template.Trim().TrimEnd('\\', '/');
        return t.Length == 0
               || (t.StartsWith('%') && t.EndsWith('%') && t.IndexOf('%', 1) == t.Length - 1)
               || (t.StartsWith('{') && t.EndsWith('}') && t.IndexOf('}') == t.Length - 1);
    }
}
