using ClubShell.Contracts.Games;

namespace ClubShell.Agent.Games;

/// <summary>
/// D-126: what the Agent knows about Warcraft III 1.26a and the iCCup Launcher, the pure part. Classic Battle.net no
/// longer serves 1.26a: online play works only when <c>war3.exe</c> talks to iCCup, which the iCCup Launcher sees to.
/// A <c>war3.exe</c> that starts without it — straight from the catalogue, or under another identity than the launcher's
/// — reads the stock gateway list (<c>*.battle.net</c>) from its HKCU and shows «Не удалось установить соединение с
/// Battle.net». WC3 keeps that list in <c>HKCU\Software\Blizzard Entertainment\Warcraft III</c>, value
/// <c>Battle.net Gateways</c> (REG_MULTI_SZ: a format tag such as <c>1001</c>, the selected entry's number, then three
/// lines per gateway — host, time zone, name).
/// </summary>
public static class Warcraft3
{
    /// <summary>The key under HKCU that holds the gateway list.</summary>
    public const string GatewaysKey = @"Software\Blizzard Entertainment\Warcraft III";

    /// <summary>The gateway list's value name (REG_MULTI_SZ).</summary>
    public const string GatewaysValue = "Battle.net Gateways";

    /// <summary>Image names (bare, lower case) of Warcraft III's own executables.</summary>
    private static readonly string[] GameImageNames = ["war3", "frozen throne", "warcraft iii", "w3l"];

    /// <summary>
    /// Image-name fragment of the iCCup Launcher and its helpers (anti-hack, updater): they sit in the game's folder and
    /// all carry the name.
    /// </summary>
    public const string IccupFragment = "iccup";

    /// <summary>Whether <paramref name="imageName"/> (with or without a path or <c>.exe</c>) is one of iCCup's programs.</summary>
    public static bool IsIccupImage(string? imageName) =>
        GameImages.Bare(imageName) is { } bare && bare.Contains(IccupFragment, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="imageName"/> is Warcraft III itself (<c>war3.exe</c>, <c>Frozen Throne.exe</c>, <c>Warcraft III.exe</c>).</summary>
    public static bool IsGameImage(string? imageName) =>
        GameImages.Bare(imageName) is { } bare && GameImageNames.Contains(bare.ToLowerInvariant());

    /// <summary>A catalogue entry that starts Warcraft III, through the iCCup Launcher or straight.</summary>
    public static bool Is(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        return game.Launcher == LauncherType.Exe && GameImages.All(game).Any(n => IsIccupImage(n) || IsGameImage(n));
    }

    /// <summary>The catalogue starts the iCCup Launcher (not <c>war3.exe</c> itself).</summary>
    public static bool ThroughIccup(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        return game.Launcher == LauncherType.Exe && IsIccupImage(game.ExePath);
    }

    /// <summary>The gateway list as WC3 keeps it, parsed; <see langword="null"/> for a missing or malformed value.</summary>
    public static Gateways? Parse(object? value)
    {
        if (value is not string[] lines || lines.Length < 2)
        {
            return null;
        }

        var hosts = new List<Gateway>();
        for (int i = 2; i + 2 < lines.Length; i += 3)
        {
            string host = lines[i].Trim();
            if (host.Length > 0)
            {
                hosts.Add(new Gateway(host, lines[i + 2].Trim()));
            }
        }

        int? selected = int.TryParse(lines[1].Trim(), out int n) ? n : null;
        return new Gateways(lines[0].Trim(), selected, hosts);
    }

    /// <summary>One gateway of the list.</summary>
    public sealed record Gateway(string Host, string Name)
    {
        /// <summary>A Blizzard host (<c>*.battle.net</c>, <c>*.blizzard.com</c>): 1.26a can no longer play there.</summary>
        public bool IsBlizzard => EndsWithDomain(Host, "battle.net") || EndsWithDomain(Host, "blizzard.com");

        /// <summary>An iCCup host.</summary>
        public bool IsIccup => Host.Contains(IccupFragment, StringComparison.OrdinalIgnoreCase) || Name.Contains(IccupFragment, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The parsed gateway list.</summary>
    /// <param name="Format">The first line (<c>1001</c> and the like).</param>
    /// <param name="Selected">The selected entry, 1-based as WC3 writes it; <see langword="null"/> when unreadable.</param>
    /// <param name="Hosts">The gateways in order.</param>
    public sealed record Gateways(string Format, int? Selected, IReadOnlyList<Gateway> Hosts)
    {
        /// <summary>The selected gateway, or the first one when the number is out of range.</summary>
        public Gateway? Current => Hosts.Count == 0 ? null
            : Selected is { } s && s >= 1 && s <= Hosts.Count ? Hosts[s - 1]
            : Hosts[0];

        /// <summary>War3 would try Blizzard's servers: the error «Не удалось установить соединение с Battle.net» on 1.26a.</summary>
        public bool PointsAtBlizzard => Current?.IsBlizzard == true;

        /// <summary>For the log: <c>selected iCCup (host); 4 gateway(s): a, b, c, d</c>.</summary>
        public override string ToString() =>
            Current is { } current
                ? $"selected {current.Name} ({current.Host}){(PointsAtBlizzard ? " — a Blizzard server, unreachable for 1.26a" : "")}; {Hosts.Count} gateway(s): {string.Join(", ", Hosts.Select(h => h.Host))}"
                : "no gateways";
    }

    /// <summary>For the log: the parsed list, or what is wrong with the value.</summary>
    public static string Describe(object? value) =>
        value is null ? "none (WC3 falls back to its built-in Blizzard gateways)"
        : Parse(value) is { } gateways ? gateways.ToString()
        : $"unreadable ({value.GetType().Name})";

    /// <summary>
    /// Whether the gateway list LocalSystem's HKCU holds (<paramref name="system"/>: where an iCCup Launcher started with
    /// administrator rights as LocalSystem writes it) is to be copied into the player's (<paramref name="player"/>): the
    /// system one is a readable list and the player's differs. The launcher is the authority on its gateways.
    /// </summary>
    public static bool ShouldMirror(object? system, object? player) =>
        system is string[] from && Parse(from) is { Hosts.Count: > 0 } && !(player is string[] to && from.SequenceEqual(to, StringComparer.Ordinal));

    private static bool EndsWithDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || (host.Length > domain.Length && host[^(domain.Length + 1)] == '.' && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase));
}
