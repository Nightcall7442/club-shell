using ClubShell.Agent.Games;
using ClubShell.Agent.Policy;
using ClubShell.Contracts.Games;
using ClubShell.Windows.Network;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-126: Warcraft III 1.26a through the iCCup Launcher — what in ClubShell could make it show «Не удалось установить
/// соединение с Battle.net», decided in pure code: which entries are Warcraft III, what the Agent warns about, the gateway
/// list and when it is mirrored, the firewall rules, the web filter's reach and the elevated-game guard.
/// </summary>
public sealed class Warcraft3Tests
{
    private static Game Exe(string exe, bool? admin = null, bool? invoker = null, params string[] images) => new(
        Guid.Parse("25fd5de4-08b2-4ebf-b92a-ae470600ae3c"), "DotA (iCCup)", LauncherType.Exe, null, exe, null, null, true, [], [], "", null, null, "", 12, 0, null,
        false, AntiCheatKind.None, null, 1.5, RunAsInvoker: invoker, RunAsAdmin: admin, GameProcessNames: images.Length == 0 ? null : images);

    private const string Launcher = @"G:\Warcraft III\iCCup Launcher.exe";

    private static readonly string[] IccupGateways =
    [
        "1001", "02",
        "uswest.battle.net", "8", "Lordaeron (U.S. West)",
        "iccup.example", "-3", "iCCup",
    ];

    private static readonly string[] BlizzardGateways =
    [
        "1001", "01",
        "uswest.battle.net", "8", "Lordaeron (U.S. West)",
        "useast.battle.net", "6", "Azeroth (U.S. East)",
    ];

    [Fact]
    public void Warcraft_iii_entries_are_recognised_through_iccup_or_straight()
    {
        Assert.True(Warcraft3.Is(Exe(Launcher, admin: true, images: "war3.exe")));
        Assert.True(Warcraft3.ThroughIccup(Exe(Launcher)));
        Assert.True(Warcraft3.Is(Exe(@"G:\Warcraft III\war3.exe")));
        Assert.True(Warcraft3.Is(Exe(@"G:\Warcraft III\Frozen Throne.exe")));
        Assert.False(Warcraft3.ThroughIccup(Exe(@"G:\Warcraft III\Frozen Throne.exe")));
        Assert.False(Warcraft3.Is(Exe(@"G:\CS\cstrike.exe")));
        Assert.True(Warcraft3.IsIccupImage("iCCup AntiHack.exe"));
        Assert.False(Warcraft3.IsIccupImage("war3.exe"));
    }

    [Fact]
    public void The_agent_names_each_card_setup_known_to_fail_online()
    {
        Assert.Contains("not the iCCup Launcher", Warcraft3Support.Concern(Exe(@"G:\Warcraft III\war3.exe")));
        Assert.Contains("error 740", Warcraft3Support.Concern(Exe(Launcher, images: "war3.exe")));
        Assert.Contains("without administrator rights", Warcraft3Support.Concern(Exe(Launcher, invoker: true, images: "war3.exe")));
        Assert.Contains("war3.exe", Warcraft3Support.Concern(Exe(Launcher, admin: true)));

        // The recommended card: the launcher, with administrator rights, war3.exe named.
        Assert.Null(Warcraft3Support.Concern(Exe(Launcher, admin: true, images: "war3.exe")));
        Assert.Null(Warcraft3Support.Concern(Exe(@"G:\CS\cstrike.exe")));
    }

    [Fact]
    public void The_gateway_list_is_read_as_warcraft_keeps_it()
    {
        Warcraft3.Gateways iccup = Warcraft3.Parse(IccupGateways)!;
        Assert.Equal(2, iccup.Hosts.Count);
        Assert.Equal("iccup.example", iccup.Current!.Host);
        Assert.True(iccup.Current.IsIccup);
        Assert.False(iccup.PointsAtBlizzard);

        Warcraft3.Gateways stock = Warcraft3.Parse(BlizzardGateways)!;
        Assert.True(stock.PointsAtBlizzard);
        Assert.Contains("Blizzard server", stock.ToString());

        // An index out of range falls back to the first entry; a value that is no list is unreadable.
        Assert.Equal("uswest.battle.net", Warcraft3.Parse(new[] { "1001", "09", "uswest.battle.net", "8", "Lordaeron" })!.Current!.Host);
        Assert.Null(Warcraft3.Parse("uswest.battle.net"));
        Assert.Null(Warcraft3.Parse(null));
        Assert.StartsWith("none", Warcraft3.Describe(null));
        Assert.Equal(@"Software\Blizzard Entertainment\Warcraft III", Warcraft3.GatewaysKey);
        Assert.Equal("Battle.net Gateways", Warcraft3.GatewaysValue);
    }

    [Fact]
    public void LocalSystems_gateways_are_mirrored_to_the_player_only_when_they_differ()
    {
        // The launcher (as LocalSystem) wrote iCCup's list; the player's fresh profile has none, or Blizzard's.
        Assert.True(Warcraft3.ShouldMirror(IccupGateways, null));
        Assert.True(Warcraft3.ShouldMirror(IccupGateways, BlizzardGateways));
        Assert.False(Warcraft3.ShouldMirror(IccupGateways, IccupGateways.ToArray()));

        // Nothing (or garbage) in LocalSystem's HKCU never wipes the player's list.
        Assert.False(Warcraft3.ShouldMirror(null, IccupGateways));
        Assert.False(Warcraft3.ShouldMirror("x", IccupGateways));
        Assert.False(Warcraft3.ShouldMirror(new[] { "1001", "01" }, IccupGateways));
    }

    [Fact]
    public void An_exe_game_and_its_game_images_get_inbound_allow_rules()
    {
        Game iccup = Exe(Launcher, admin: true, images: ["war3.exe", "Frozen Throne.exe"]);
        IReadOnlyList<string> programs = GameFirewall.ProgramsFor(iccup, @"C:\Users", path => path.EndsWith("war3.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([Launcher, @"G:\Warcraft III\war3.exe"], programs);
        Assert.StartsWith("Game-25fd5de408b24ebfb92aae470600ae3c-", GameFirewall.RuleName(iccup, 1));

        // Not for a launcher-client game, a relative path, or an exe a player could replace.
        Assert.Empty(GameFirewall.ProgramsFor(iccup with { Launcher = LauncherType.Steam }, @"C:\Users", _ => true));
        Assert.Empty(GameFirewall.ProgramsFor(Exe("war3.exe"), @"C:\Users", _ => true));
        Assert.Empty(GameFirewall.ProgramsFor(Exe(@"C:\Users\club\Desktop\war3.exe"), @"C:\Users", _ => true));
    }

    [Fact]
    public void The_web_filter_never_reaches_iccup_or_game_ports()
    {
        Assert.Contains("iccup.com", DnsFilter.ProtectedDomains);
        Assert.True(DnsFilter.IsProtected("gw.iccup.com"));
        Assert.Empty(DnsFilter.NormalizeDomains(["iccup.com", "*.iccup.com", "www.iccup.com"]));

        // The address rules block web ports only: Warcraft III's 6112-6119 on a shared address stay open.
        Assert.Equal([80, 443], WebFilterPolicyModule.BlockedPorts);
        Assert.DoesNotContain(WebFilterPolicyModule.BlockedPorts, p => p is >= 6112 and <= 6119);
    }

    [Fact]
    public void An_elevated_game_may_not_open_a_shell_or_a_browser()
    {
        foreach (string name in new[] { "cmd.exe", "powershell.exe", "explorer.exe", "chrome.exe", "msedge.exe", "iexplore.exe", "rundll32.exe", "OpenWith.exe" })
        {
            Assert.True(ElevatedGameGuard.IsEscapeImage(name), name);
        }

        foreach (string name in new[] { "war3.exe", "iCCup Launcher.exe", "msedgewebview2.exe", "iCCup AntiHack.exe", "" })
        {
            Assert.False(ElevatedGameGuard.IsEscapeImage(name), name);
        }
    }

    [Fact]
    public void Iccups_files_are_never_carried_between_players()
    {
        Assert.True(GameSettingsPaths.HoldsCredentials(@"{installPath}\iCCup\login.cfg"));
        Assert.True(GameSettingsPaths.HoldsCredentials(@"G:\Warcraft III\iCCup Launcher.ini"));
        Assert.False(GameSettingsPaths.HoldsCredentials(@"{installPath}\CustomKeys.txt"));
    }
}
