using ClubShell.Agent.Ipc;
using ClubShell.Agent.Power;
using ClubShell.Agent.Watchdog;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Users;
using ClubShell.Contracts.Wallet;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Windows.Power;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// When the daily <c>power.scheduledShutdown</c> is due (<see cref="PowerScheduler.IsScheduledShutdownDue"/>). The pilot PC
/// with 05:00 turned itself off ~30 s after every boot between 05:00 and 08:00: the fired date is kept in memory only,
/// so a fresh agent saw the shutdown as still due.
/// </summary>
public sealed class PowerSchedulerTests
{
    private static readonly TimeOnly FiveAm = new(5, 0);
    private static readonly DateTime Day = new(2026, 10, 2);

    [Fact]
    public void Due_when_the_moment_passes_while_the_agent_runs()
    {
        PowerScheduler.IsScheduledShutdownDue(FiveAm, Day.AddHours(5).AddMinutes(1), runningSince: Day.AddHours(1), lastFired: null)
            .Should().BeTrue();
    }

    [Fact]
    public void Not_due_after_a_boot_past_the_scheduled_time()
    {
        PowerScheduler.IsScheduledShutdownDue(FiveAm, Day.AddHours(5).AddMinutes(31), runningSince: Day.AddHours(5).AddMinutes(30), lastFired: null)
            .Should().BeFalse();
    }

    [Fact]
    public void Not_due_before_the_moment_after_the_window_or_once_fired_today()
    {
        var since = Day.AddHours(1);
        PowerScheduler.IsScheduledShutdownDue(FiveAm, Day.AddHours(4).AddMinutes(59), since, null).Should().BeFalse();
        PowerScheduler.IsScheduledShutdownDue(FiveAm, Day.AddHours(8), since, null).Should().BeFalse();
        PowerScheduler.IsScheduledShutdownDue(FiveAm, Day.AddHours(6), since, DateOnly.FromDateTime(Day)).Should().BeFalse();
    }

    [Fact]
    public void A_session_that_deferred_it_still_fires_when_it_ends_within_the_window()
    {
        // Running since 22:00 the day before, a session kept the PC busy past 05:00; it ends at 06:30.
        PowerScheduler.IsScheduledShutdownDue(FiveAm, Day.AddHours(6).AddMinutes(30), runningSince: Day.AddHours(-2), lastFired: null)
            .Should().BeTrue();
    }

    /// <summary>
    /// The idle shutdown counts from the last use of the PC. The input detector of session 0 counts from the boot, so a PC up
    /// for longer than <c>idleShutdownMin</c> was switched off within 30 s of every session end.
    /// </summary>
    [Fact]
    public async Task Idle_time_counts_from_the_end_of_the_last_use()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var clock = new SystemClock(time);
        var settings = TestSupport.Monitor(new AgentSettings());
        var sessions = Substitute.For<ISessionService>();
        sessions.State.Returns(SessionState.Active);
        var idle = Substitute.For<IIdleMonitor>();
        idle.Idle.Returns(TimeSpan.FromHours(9));
        var users = new ShellUserContext();
        using var maintenance = new AdminMaintenance(clock, NullLogger<AdminMaintenance>.Instance);
        var dispatcher = new MessageDispatcher([], clock, NullLogger<MessageDispatcher>.Instance);
        dispatcher.RegisterNoPayload(IpcMessages.Auth.Login, (_, _) => Task.FromResult("refused"), IpcAuthLevel.None);
        using var commands = new PowerCommands(new PowerControl(NullLogger<PowerControl>.Instance, clock), sessions, Substitute.For<IPowerNotifier>(), settings, clock, NullLogger<PowerCommands>.Instance);
        using var scheduler = new PowerScheduler(commands, sessions, idle, Substitute.For<IPolicyEnforcer>(), settings, clock, NullLogger<PowerScheduler>.Instance, users, maintenance, dispatcher);

        TimeSpan IdleAfter(double minutes)
        {
            time.Advance(TimeSpan.FromMinutes(minutes));
            return scheduler.MeasureIdle();
        }

        IdleAfter(180).Should().Be(TimeSpan.Zero, "a session is open");
        sessions.State.Returns(SessionState.Ended);
        IdleAfter(0.5).Should().Be(TimeSpan.FromMinutes(0.5), "the session has just ended");
        users.Set(new User(Guid.NewGuid(), "an", "Anna", null, UserRole.Member, Money.Uzs(0), 0, 0, clock.UtcNow, clock.UtcNow, Locale.Ru, []), clock.UtcNow.AddHours(1), ConnectivityState.Online);
        IdleAfter(25).Should().Be(TimeSpan.Zero, "a player is signed in");
        users.Clear();
        maintenance.Begin(TimeSpan.FromMinutes(30), sessionId: null);
        IdleAfter(25).Should().Be(TimeSpan.Zero, "staff are at the PC");
        maintenance.End("done");
        IdleAfter(5).Should().Be(TimeSpan.FromMinutes(5));
        await dispatcher.DispatchAsync(new IpcContext(Guid.NewGuid(), IpcAuthLevel.Hello, null, null, 1, 1, (_, _, _) => { }), IpcEnvelope.Request(IpcMessages.Auth.Login), CancellationToken.None);
        IdleAfter(1).Should().Be(TimeSpan.Zero, "someone tried to sign in");
        IdleAfter(20).Should().Be(TimeSpan.FromMinutes(20));
    }
}
