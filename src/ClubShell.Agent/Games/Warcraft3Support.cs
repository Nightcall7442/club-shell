using System.Runtime.Versioning;
using System.Security;
using ClubShell.Agent.Users;
using ClubShell.Contracts.Games;
using ClubShell.Windows.Processes;
using ClubShell.Windows.Registry;
using Microsoft.Win32;

namespace ClubShell.Agent.Games;

/// <summary>
/// D-126: the Windows side of <see cref="Warcraft3"/>. Before a launch of Warcraft III (through the iCCup Launcher or
/// not) it logs how the game will start and the gateway list the player's HKCU holds; once it started, as whom its
/// processes run; when it ends, the gateway lists again — so «Не удалось установить соединение с Battle.net» on a PC is
/// told apart in its log. For a game started with administrator rights as LocalSystem (the kiosk account is no
/// administrator) the iCCup Launcher writes its gateways into LocalSystem's HKCU, while a <c>war3.exe</c> it starts
/// under the player's identity (a launcher that drops its rights for the game) reads the player's: the list is mirrored
/// from LocalSystem's HKCU into the player's before the launch and while the game starts.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Warcraft3Support
{
    /// <summary>How long after the start the gateway list is mirrored (the launcher's window, its «Play», war3 coming up).</summary>
    public static readonly TimeSpan MirrorWindow = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan MirrorPoll = TimeSpan.FromSeconds(2);

    private readonly TempUserProvisioner _provisioner;
    private readonly ILogger<Warcraft3Support> _logger;

    /// <summary>Creates the helper and follows the tracker's game exits.</summary>
    public Warcraft3Support(TempUserProvisioner provisioner, GameSessionTracker tracker, ILogger<Warcraft3Support> logger)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(logger);
        _provisioner = provisioner;
        _logger = logger;
        tracker.Exited += (_, e) => Exited(e);
    }

    /// <summary>
    /// What a launch of <paramref name="game"/> is known to lead to, or <see langword="null"/> when nothing: the reasons a
    /// Warcraft III entry fails online, for the log and the tests.
    /// </summary>
    public static string? Concern(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!Warcraft3.Is(game))
        {
            return null;
        }

        if (!Warcraft3.ThroughIccup(game))
        {
            return "the catalogue starts Warcraft III itself, not the iCCup Launcher: war3.exe reads the stock Blizzard gateways and 1.26a cannot "
                + "connect there («Не удалось установить соединение с Battle.net»); point the card's exe at «iCCup Launcher.exe»";
        }

        return GameImages.ElevationOf(game) switch
        {
            GameElevationMode.None => "the iCCup Launcher asks for administrator rights and the card has neither «Запускать с правами "
                + "администратора» nor «без прав»: the launch fails with error 740; turn on «Запускать с правами администратора»",
            GameElevationMode.Invoker => "the iCCup Launcher runs without administrator rights («Запускать без прав администратора»): if it "
                + "cannot set war3.exe up, war3 reaches for Blizzard's servers («Не удалось установить соединение с Battle.net»); turn on "
                + "«Запускать с правами администратора» instead",
            _ => GameImages.Configured(game).Any(Warcraft3.IsGameImage) ? null
                : "the card does not name war3.exe among the game's processes: the Agent may lose the game when the launcher hands over",
        };
    }

    /// <summary>Before the launch: logs the plan and the player's gateways; for a game elevated as LocalSystem copies LocalSystem's gateways to the player.</summary>
    public void BeforeLaunch(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!Warcraft3.Is(game))
        {
            return;
        }

        try
        {
            string? sid = PlayerSid();
            GameElevationMode mode = GameImages.ElevationOf(game);
            _logger.LogInformation(
                "{Title} (Warcraft III): starts {Exe} {How}; the player's ({Sid}) gateways: {Gateways}",
                game.Title,
                game.ExePath,
                mode switch
                {
                    GameElevationMode.Administrator => "with administrator rights (the player's full token if the kiosk account is an administrator, else LocalSystem)",
                    GameElevationMode.Invoker => "as the player without administrator rights (RunAsInvoker)",
                    _ => "as the player",
                },
                sid ?? "hive not loaded",
                sid is null ? "unknown" : Warcraft3.Describe(Read(sid)));
            if (Concern(game) is { } concern)
            {
                _logger.LogWarning("{Title}: {Concern}", game.Title, concern);
            }

            if (mode == GameElevationMode.Administrator)
            {
                _logger.LogInformation("{Title}: LocalSystem's gateways: {Gateways}", game.Title, Warcraft3.Describe(Read(ProcessIdentityInfo.LocalSystemSid)));
                _ = Mirror(game);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            _logger.LogWarning(ex, "{Title}: Warcraft III gateways not read", game.Title);
        }
    }

    /// <summary>
    /// The game started as <paramref name="pid"/>: logs its identity and, for a game elevated as LocalSystem, mirrors the
    /// gateway list for <see cref="MirrorWindow"/> while <paramref name="running"/> says the game still runs.
    /// </summary>
    public void Started(Game game, int pid, Func<bool> running)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(running);
        if (!Warcraft3.Is(game))
        {
            return;
        }

        ProcessIdentityInfo? identity = ProcessIdentity.Of(pid);
        _logger.LogInformation("{Title}: pid {Pid} runs as {Identity}", game.Title, pid, identity?.ToString() ?? "unknown");
        if (GameImages.ElevationOf(game) != GameElevationMode.Administrator || identity is { IsLocalSystem: false })
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            DateTimeOffset until = DateTimeOffset.UtcNow + MirrorWindow;
            while (DateTimeOffset.UtcNow < until && running())
            {
                await Task.Delay(MirrorPoll).ConfigureAwait(false);
                try
                {
                    _ = Mirror(game);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
                {
                    _logger.LogWarning(ex, "{Title}: gateways not mirrored", game.Title);
                    return;
                }
            }
        });
    }

    private void Exited(GameExitedEventArgs e)
    {
        Game game = e.Record.Game;
        if (!Warcraft3.Is(game))
        {
            return;
        }

        try
        {
            string? sid = PlayerSid();
            _logger.LogInformation(
                "{Title} (Warcraft III) ended after {PlayedSec}s with exit code {ExitCode}; elevation {Mode}; the player's gateways: {Player}; LocalSystem's: {System}",
                game.Title,
                e.PlayedSec,
                e.ExitCode,
                GameImages.ElevationOf(game),
                sid is null ? "hive not loaded" : Warcraft3.Describe(Read(sid)),
                Warcraft3.Describe(Read(ProcessIdentityInfo.LocalSystemSid)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            _logger.LogDebug(ex, "{Title}: Warcraft III gateways not read at exit", game.Title);
        }
    }

    /// <summary>Copies LocalSystem's gateway list into the player's HKCU when they differ (<see cref="Warcraft3.ShouldMirror"/>).</summary>
    private bool Mirror(Game game)
    {
        if (PlayerSid() is not { } sid)
        {
            return false;
        }

        object? system = Read(ProcessIdentityInfo.LocalSystemSid);
        if (!Warcraft3.ShouldMirror(system, Read(sid)))
        {
            return false;
        }

        RegistryHelper.Set(RegistryHive.Users, sid + "\\" + Warcraft3.GatewaysKey, Warcraft3.GatewaysValue, system!, RegistryValueKind.MultiString);
        _logger.LogInformation("{Title}: gateways copied from LocalSystem's HKCU into the player's: {Gateways}", game.Title, Warcraft3.Describe(system));
        return true;
    }

    private string? PlayerSid()
    {
        string sid = _provisioner.Sid;
        return string.IsNullOrEmpty(sid) || !RegistryHelper.Exists(RegistryHive.Users, sid) ? null : sid;
    }

    private static object? Read(string sid) =>
        RegistryHelper.GetValue(RegistryHive.Users, sid + "\\" + Warcraft3.GatewaysKey, Warcraft3.GatewaysValue, out _);
}
