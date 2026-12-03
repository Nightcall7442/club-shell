namespace ClubShell.Server.Games;

/// <summary>
/// D-126: what the console tells the owner about a catalogue card set up in a way known to fail — a code per finding,
/// the console words it. Only Warcraft III / iCCup so far: classic Battle.net no longer serves 1.26a, online play works
/// only through the iCCup Launcher, which asks for administrator rights and hands over to <c>war3.exe</c>. A card that
/// starts <c>war3.exe</c> itself, or the launcher without administrator rights, ends in «Не удалось установить соединение
/// с Battle.net» on the PC. Nothing is changed for the owner: the console offers the recommended settings to apply.
/// </summary>
public static class GameAdvice
{
    /// <summary>The card starts Warcraft III itself (<c>war3.exe</c>, <c>Frozen Throne.exe</c>) for iCCup/DotA, not the iCCup Launcher.</summary>
    public const string IccupBypassed = "iccupBypassed";

    /// <summary>The card starts the iCCup Launcher without «Запускать с правами администратора».</summary>
    public const string IccupNotElevated = "iccupNotElevated";

    /// <summary>The card starts the iCCup Launcher without <c>war3.exe</c> among the game's processes.</summary>
    public const string IccupNoGameProcess = "iccupNoGameProcess";

    private static readonly string[] Warcraft3Images = ["war3", "frozen throne", "warcraft iii", "w3l"];

    /// <summary>The findings for a card (empty for none), in the order the console shows them.</summary>
    public static IReadOnlyList<string> For(string title, string launcher, string? exePath, bool runAsAdmin, IReadOnlyList<string>? gameProcessNames)
    {
        if (!string.Equals(launcher, "exe", StringComparison.OrdinalIgnoreCase) || Bare(exePath) is not { } exe)
        {
            return [];
        }

        var advice = new List<string>();
        if (exe.Contains("iccup", StringComparison.OrdinalIgnoreCase))
        {
            if (!runAsAdmin)
            {
                advice.Add(IccupNotElevated);
            }

            if (gameProcessNames is null || !gameProcessNames.Any(n => Bare(n) is { } name && name.Equals("war3", StringComparison.OrdinalIgnoreCase)))
            {
                advice.Add(IccupNoGameProcess);
            }
        }
        else if (Warcraft3Images.Contains(exe.ToLowerInvariant())
                 && (title.Contains("iccup", StringComparison.OrdinalIgnoreCase) || title.Contains("dota", StringComparison.OrdinalIgnoreCase)))
        {
            advice.Add(IccupBypassed);
        }

        return advice;
    }

    private static string? Bare(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string file = path.Trim().Trim('"');
        file = file[(file.LastIndexOfAny(['\\', '/']) + 1)..];
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^4];
        }

        file = file.Trim();
        return file.Length == 0 ? null : file;
    }
}
