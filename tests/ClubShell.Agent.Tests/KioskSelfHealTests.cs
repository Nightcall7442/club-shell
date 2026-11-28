using ClubShell.Agent.Users;
using ClubShell.Windows.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-119: kiosk mode put right at Agent start. While the service was down after a failed self-update, a kiosk profile
/// reset at the end of the last session came back without the Shell as its shell (a Windows desktop), and auto-logon could
/// point at another account (the technician, an administrator).
/// </summary>
public sealed class KioskSelfHealTests
{
    private static readonly AutoLogonState KioskLogon = new(true, "player", true, null);

    private static KioskState State(AutoLogonState? logon = null, string? console = "player", bool explorer = false, bool paused = false, bool enabled = true) =>
        new(enabled, "player", logon ?? KioskLogon, paused, console, explorer);

    [Fact]
    public void A_healthy_kiosk_has_nothing_to_repair() => KioskSelfHeal.Assess(State()).Should().BeEmpty();

    [Fact]
    public void Each_broken_part_is_named()
    {
        KioskSelfHeal.Assess(State(logon: new AutoLogonState(false, "player", false, null))).Should().ContainSingle().Which.Should().Contain("auto-logon is off");
        KioskSelfHeal.Assess(State(logon: new AutoLogonState(true, "ClubTech", true, null), console: "ClubTech"))
            .Should().HaveCount(2).And.Contain(p => p.Contains("'ClubTech', not the kiosk")).And.Contain(p => p.Contains("logged on at the console"));
        KioskSelfHeal.Assess(State(logon: new AutoLogonState(true, "player", false, null))).Should().ContainSingle().Which.Should().Contain("ForceAutoLogon");
        KioskSelfHeal.Assess(State(explorer: true)).Should().ContainSingle().Which.Should().Contain("explorer.exe");
    }

    [Fact]
    public void A_staff_sign_in_and_a_club_without_shell_replacement_are_not_problems()
    {
        KioskSelfHeal.Assess(State(logon: new AutoLogonState(false, "ClubTech", false, null), console: "ClubTech", paused: true)).Should().BeEmpty();
        KioskSelfHeal.Assess(State(logon: new AutoLogonState(false, null, false, null), console: "Admin", explorer: true, enabled: false)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_kiosk_desktop_found_at_start_gets_the_policy_and_loses_explorer()
    {
        var host = Substitute.For<IKioskHealHost>();
        host.Read().Returns(State(explorer: true), State(explorer: true));
        host.KioskLoggedOn.Returns(true);
        var heal = new KioskSelfHeal(host, NullLogger<KioskSelfHeal>.Instance);

        heal.Inspect();
        await heal.HealAsync(CancellationToken.None);

        Received.InOrder(() =>
        {
            host.ReapplyPolicyAsync(Arg.Any<CancellationToken>());
            host.CloseKioskExplorer();
        });
    }

    [Fact]
    public async Task A_kiosk_that_logs_on_later_to_a_fresh_profile_is_sealed_then()
    {
        var host = Substitute.For<IKioskHealHost>();
        host.Read().Returns(State(console: null), State(explorer: true));
        host.KioskLoggedOn.Returns(false, false, true);
        var heal = new KioskSelfHeal(host, NullLogger<KioskSelfHeal>.Instance) { Delay = (_, _) => Task.CompletedTask };

        await heal.HealAsync(CancellationToken.None);
        await heal.Watch;

        await host.Received(1).ReapplyPolicyAsync(Arg.Any<CancellationToken>());
        host.Received(1).CloseKioskExplorer();
    }

    [Fact]
    public async Task A_kiosk_with_the_shell_is_left_alone()
    {
        var host = Substitute.For<IKioskHealHost>();
        host.Read().Returns(State());
        host.KioskLoggedOn.Returns(true);
        var heal = new KioskSelfHeal(host, NullLogger<KioskSelfHeal>.Instance);

        await heal.HealAsync(CancellationToken.None);

        host.DidNotReceive().CloseKioskExplorer();
        await host.DidNotReceive().ReapplyPolicyAsync(Arg.Any<CancellationToken>());
    }
}
