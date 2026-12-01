using System.Collections.Concurrent;
using System.Runtime.Versioning;
using ClubShell.Contracts.Games;
using ClubShell.Windows.Network;

namespace ClubShell.Agent.Games;

/// <summary>
/// D-126: inbound allow rules in Windows Defender Firewall for an exe game's executables (the catalogue's exe and the
/// game images it names, <c>war3.exe</c> beside the iCCup Launcher), ensured before the game starts. Without a rule,
/// the first time a program listens (Warcraft III hosting a game on 6112) Windows asks «Разрешить доступ?» — a dialog the
/// player cannot answer without an administrator's password, which comes up over the game, takes the foreground off a
/// full-screen game and leaves hosting blocked. Outgoing traffic is never restricted by ClubShell for a game (the web
/// filter's address rules cover web ports only, <see cref="ClubShell.Agent.Policy.WebFilterPolicyModule.BlockedPorts"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GameFirewall
{
    /// <summary>Rule name stem: <c>ClubShell-Game-{id}-{n}</c>.</summary>
    public const string RuleStem = "Game-";

    private readonly FirewallRules _firewall;
    private readonly ILogger<GameFirewall> _logger;

    /// <summary>Programs a rule was ensured for since the Agent started (rule name → program).</summary>
    private readonly ConcurrentDictionary<string, string> _ensured = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the manager.</summary>
    public GameFirewall(FirewallRules firewall, ILogger<GameFirewall> logger)
    {
        ArgumentNullException.ThrowIfNull(firewall);
        ArgumentNullException.ThrowIfNull(logger);
        _firewall = firewall;
        _logger = logger;
    }

    /// <summary>
    /// The executables of <paramref name="game"/> that get an inbound allow rule: an exe game's executable and each of its
    /// <see cref="Game.GameProcessNames"/> found (<paramref name="exists"/>) in the executable's folder. None for a game of
    /// another launcher, an exe a player could replace (<see cref="GameImages.AdminRefusal"/>), or a relative path.
    /// </summary>
    public static IReadOnlyList<string> ProgramsFor(Game game, string profilesRoot, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(exists);
        if (game.Launcher != LauncherType.Exe || string.IsNullOrWhiteSpace(game.ExePath))
        {
            return [];
        }

        string exe = game.ExePath.Trim().Trim('"').Replace('/', '\\');
        bool rooted = (exe.Length > 3 && char.IsAsciiLetter(exe[0]) && exe[1] == ':' && exe[2] == '\\') || exe.StartsWith(@"\\", StringComparison.Ordinal);
        if (!rooted || GameImages.AdminRefusal(exe, profilesRoot) is not null || exe.Contains('"', StringComparison.Ordinal))
        {
            return [];
        }

        var programs = new List<string> { exe };
        string folder = exe[..exe.LastIndexOf('\\')];
        foreach (string name in GameImages.Configured(game))
        {
            string candidate = folder + "\\" + name + ".exe";
            if (!programs.Contains(candidate, StringComparer.OrdinalIgnoreCase) && exists(candidate))
            {
                programs.Add(candidate);
            }
        }

        return programs;
    }

    /// <summary>The rule's name for the <paramref name="index"/>-th program of <paramref name="game"/>.</summary>
    public static string RuleName(Game game, int index)
    {
        ArgumentNullException.ThrowIfNull(game);
        return RuleStem + game.Id.ToString("N") + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Ensures the rules of <paramref name="game"/>, once per program per Agent run; never throws but on cancellation.</summary>
    public async Task<int> EnsureAsync(Game game, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        string profiles = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
        IReadOnlyList<string> programs = ProgramsFor(game, profiles, File.Exists);
        int ensured = 0;
        for (int i = 0; i < programs.Count; i++)
        {
            string name = RuleName(game, i);
            if (_ensured.TryGetValue(name, out string? program) && string.Equals(program, programs[i], StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                await _firewall.EnsureRuleAsync(name, FirewallDirection.Inbound, FirewallAction.Allow, program: programs[i], cancellationToken: cancellationToken).ConfigureAwait(false);
                _ensured[name] = programs[i];
                ensured++;
                _logger.LogInformation("{Title}: inbound firewall rule allows {Program} (no «allow access» prompt for the player)", game.Title, programs[i]);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                _logger.LogWarning(ex, "{Title}: inbound firewall rule for {Program} not added", game.Title, programs[i]);
            }
        }

        return ensured;
    }
}
