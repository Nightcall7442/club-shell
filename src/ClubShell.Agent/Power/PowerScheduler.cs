using System.Net.Sockets;
using System.Runtime.Versioning;
using ClubShell.Agent.Ipc;
using ClubShell.Agent.Watchdog;
using ClubShell.Contracts.Sessions;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Windows.Power;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Power;

/// <summary>
/// Interactive-session idle state as seen by the Agent. The Session module declares its own idle signal
/// (<c>ClubShell.Agent.Session.IIdleSignal</c>) with the same shape; the DI layer registers one implementation
/// for both so this module has no compile-time dependency on the Session module.
/// </summary>
public interface IIdleMonitor
{
    /// <summary><see langword="true"/> while no input has been seen for longer than the configured threshold.</summary>
    bool IsIdle { get; }

    /// <summary>Time since the last input.</summary>
    TimeSpan Idle { get; }

    /// <summary>Raised when <see cref="IsIdle"/> flips.</summary>
    event EventHandler<bool>? IdleChanged;
}

/// <summary>
/// Implements <c>PowerPolicy</c>: a daily scheduled shutdown at <c>power.scheduledShutdown</c> (deferred while a
/// session is open and fired as soon as it ends, within <see cref="ScheduledShutdownWindow"/>; re-armed the next
/// day), an idle shutdown after <c>power.idleShutdownMin</c> since the last session, signed-in player,
/// sign-in attempt or staff maintenance, and the Wake-on-LAN relay for the
/// server <c>wake</c> command.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PowerScheduler : BackgroundService
{
    /// <summary>How long after <c>scheduledShutdown</c> a deferred shutdown may still fire.</summary>
    public static TimeSpan ScheduledShutdownWindow { get; } = TimeSpan.FromHours(3);

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);

    private readonly PowerCommands _commands;
    private readonly ISessionService _sessions;
    private readonly IIdleMonitor _idle;
    private readonly IPolicyEnforcer _policies;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IClock _clock;
    private readonly ILogger<PowerScheduler> _logger;
    private readonly ShellUserContext _users;
    private readonly AdminMaintenance _maintenance;
    private readonly MessageDispatcher _ipc;
    private DateOnly? _lastScheduledDate;
    private bool _deferralLogged;

    /// <summary>Local time this scheduler started: a scheduled shutdown is due only if its moment came after it.</summary>
    private readonly DateTime _startedLocal;

    /// <summary>When the PC was last seen in use (<see cref="TimeProvider.GetTimestamp"/>: a clock correction is not idle time).</summary>
    private long _lastUse;
    private int _signInAttempts;

    /// <summary>Creates the scheduler.</summary>
    public PowerScheduler(PowerCommands commands, ISessionService sessions, IIdleMonitor idle, IPolicyEnforcer policies, IOptionsMonitor<AgentSettings> settings, IClock clock, ILogger<PowerScheduler> logger, ShellUserContext users, AdminMaintenance maintenance, MessageDispatcher ipc)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(idle);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(maintenance);
        ArgumentNullException.ThrowIfNull(ipc);
        _commands = commands;
        _sessions = sessions;
        _idle = idle;
        _policies = policies;
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _users = users;
        _maintenance = maintenance;
        _ipc = ipc;
        _startedLocal = clock.LocalNow.DateTime;
        _lastUse = clock.Provider.GetTimestamp();
    }

    /// <summary>
    /// Whether the daily shutdown at <paramref name="scheduled"/> is due at <paramref name="localNow"/>: its moment today
    /// has passed by less than <see cref="ScheduledShutdownWindow"/>, it has not fired today, and it came while this agent
    /// was running (<paramref name="runningSince"/>). The last condition is what keeps a PC switched on — or rebooted —
    /// after 05:00 from turning itself off ~30 s after boot until the window closes: the fired date lives in memory only.
    /// </summary>
    public static bool IsScheduledShutdownDue(TimeOnly scheduled, DateTime localNow, DateTime runningSince, DateOnly? lastFired)
    {
        var today = DateOnly.FromDateTime(localNow);
        var moment = today.ToDateTime(scheduled);
        return localNow >= moment && localNow - moment < ScheduledShutdownWindow && lastFired != today && moment >= runningSince;
    }

    /// <summary>Local date on which the scheduled shutdown last fired.</summary>
    public DateOnly? LastScheduledShutdownDate => _lastScheduledDate;

    /// <summary>Sends a Wake-on-LAN magic packet for <paramref name="targetMac"/> (server <c>wake</c> command); <see langword="false"/> when disabled or the send failed.</summary>
    public async Task<bool> WakeAsync(string targetMac, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetMac);
        if (!_settings.CurrentValue.Power.WolEnabled)
        {
            _logger.LogWarning("Wake-on-LAN relay for {Mac} refused: power.wolEnabled is false", targetMac);
            return false;
        }

        try
        {
            await WakeOnLan.SendAsync(targetMac, cancellationToken: cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Wake-on-LAN packet sent to {Mac}", targetMac);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or SocketException)
        {
            _logger.LogWarning(ex, "Wake-on-LAN packet to {Mac} failed", targetMac);
            return false;
        }
    }

    /// <summary>
    /// How long nobody has used the PC: no session, signed-in player, sign-in attempt or staff maintenance as of the calls so
    /// far (one every 30 s). The input detector alone counts from the boot (session 0 never sees the player), so it would
    /// switch the PC off the moment a session ends.
    /// </summary>
    public TimeSpan MeasureIdle()
    {
        var attempts = _ipc.SignInAttempts;
        if (_sessions.State.IsOpen() || _users.IsAuthenticated || _maintenance.IsActive || attempts != _signInAttempts)
        {
            _signInAttempts = attempts;
            _lastUse = _clock.Provider.GetTimestamp();
        }

        var free = _clock.Provider.GetElapsedTime(_lastUse);
        return _idle.Idle < free ? _idle.Idle : free;
    }

    /// <summary>Evaluates the power policy once (called every 30 s by the service loop; public for tests and diagnostics).</summary>
    public async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        var idle = MeasureIdle();
        var policy = _policies.Current?.Power;
        if (policy is null || _commands.IsPending)
        {
            return;
        }

        var sessionOpen = _sessions.State.IsOpen();
        var localNow = _clock.LocalNow.DateTime;

        if (policy.ScheduledShutdown is { } scheduled)
        {
            var today = DateOnly.FromDateTime(localNow);
            if (IsScheduledShutdownDue(scheduled, localNow, _startedLocal, _lastScheduledDate))
            {
                if (sessionOpen)
                {
                    if (!_deferralLogged)
                    {
                        _deferralLogged = true;
                        _logger.LogInformation("Scheduled shutdown at {Time} deferred: a session is open", scheduled);
                    }

                    return;
                }

                _lastScheduledDate = today;
                _deferralLogged = false;
                _ = await _commands.ShutdownAsync(null, "Scheduled shutdown", force: true, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (policy.IdleShutdownMin is int minutes && minutes > 0 && idle >= TimeSpan.FromMinutes(minutes))
        {
            _logger.LogInformation("PC idle for {Idle} without a session; idle shutdown after {Minutes} min", idle, minutes);
            _ = await _commands.ShutdownAsync(null, $"Idle for {minutes} minutes", force: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval, _clock.Provider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await EvaluateAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Power policy evaluation failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }
}
