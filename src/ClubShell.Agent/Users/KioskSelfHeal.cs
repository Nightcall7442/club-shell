using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using ClubShell.Agent.Policy;
using ClubShell.Agent.Watchdog;
using ClubShell.Windows.Registry;
using ClubShell.Windows.Sessions;

namespace ClubShell.Agent.Users;

/// <summary>What <see cref="KioskSelfHeal"/> sees of kiosk mode on this PC.</summary>
/// <param name="ShellReplacementEnabled">The club's policy wants the Shell as the kiosk's Windows shell.</param>
/// <param name="KioskUser">The kiosk account.</param>
/// <param name="AutoLogon">Winlogon's auto-logon as the registry holds it.</param>
/// <param name="AutoLogonPausedForStaff">A staff member's Windows sign-in holds auto-logon paused (not a problem).</param>
/// <param name="ConsoleUser">User of the console session, or <see langword="null"/>.</param>
/// <param name="KioskSessionHasExplorer">explorer.exe runs in the kiosk's session (a desktop instead of the Shell).</param>
public sealed record KioskState(
    bool ShellReplacementEnabled,
    string KioskUser,
    AutoLogonState AutoLogon,
    bool AutoLogonPausedForStaff,
    string? ConsoleUser,
    bool KioskSessionHasExplorer);

/// <summary>The probe and the one repair <see cref="KioskSelfHeal"/> needs from Windows (tests fake it).</summary>
public interface IKioskHealHost
{
    /// <summary>Current state.</summary>
    KioskState Read();

    /// <summary>Closes explorer.exe in the kiosk's session; the number closed.</summary>
    int CloseKioskExplorer();

    /// <summary><see langword="true"/> while the kiosk account has a Windows session.</summary>
    bool KioskLoggedOn { get; }

    /// <summary>Writes every policy section again (into the kiosk's hive, now loaded by its logon).</summary>
    Task ReapplyPolicyAsync(CancellationToken cancellationToken);
}

/// <summary>
/// D-119: kiosk mode put right at Agent start, logged. While the Agent was down — a failed self-update up to 1.0.33 left
/// the service stopped — nothing kept kiosk mode: a kiosk profile reset at the end of the last session comes back from
/// Default without the Shell as its Windows shell, so the kiosk logged on to a plain desktop, and nobody watched the
/// auto-logon either. At start the policy is applied again (shell replacement in the kiosk hive, auto-logon of the kiosk,
/// <see cref="ShellReplacementPolicyModule"/>); this records what was wrong before that (<see cref="Assess"/>) and, after it,
/// closes the explorer.exe of a kiosk session that is already logged on with a desktop — the watchdog starts the Shell.
/// A non-kiosk account at the console (an administrator's desktop) is reported, never signed out: it may be a technician.
/// </summary>
public sealed class KioskSelfHeal
{
    private readonly IKioskHealHost _host;
    private readonly ILogger<KioskSelfHeal> _logger;
    private KioskState? _before;

    /// <summary>Creates the self-heal.</summary>
    public KioskSelfHeal(IKioskHealHost host, ILogger<KioskSelfHeal> logger)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(logger);
        _host = host;
        _logger = logger;
    }

    /// <summary>What is wrong with kiosk mode in <paramref name="state"/> (empty when nothing is).</summary>
    public static IReadOnlyList<string> Assess(KioskState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var problems = new List<string>();
        if (!state.ShellReplacementEnabled)
        {
            return problems;
        }

        bool kioskAutoLogon = state.AutoLogon.UserName is { } user && string.Equals(user, state.KioskUser, StringComparison.OrdinalIgnoreCase);
        if (!state.AutoLogonPausedForStaff)
        {
            if (!state.AutoLogon.Enabled)
            {
                problems.Add("auto-logon is off");
            }
            else if (!kioskAutoLogon)
            {
                problems.Add($"auto-logon logs on '{state.AutoLogon.UserName ?? "-"}', not the kiosk '{state.KioskUser}'");
            }
            else if (!state.AutoLogon.Forced)
            {
                problems.Add("ForceAutoLogon is off (the kiosk does not come back after a sign-out)");
            }
        }

        if (state.ConsoleUser is { } console && !string.Equals(console, state.KioskUser, StringComparison.OrdinalIgnoreCase) && !state.AutoLogonPausedForStaff)
        {
            problems.Add($"'{console}' is logged on at the console instead of the kiosk");
        }

        if (state.KioskSessionHasExplorer)
        {
            problems.Add("the kiosk session runs explorer.exe (a Windows desktop instead of the Shell)");
        }

        return problems;
    }

    /// <summary>Before the policy is applied at start: remembers and logs what is wrong.</summary>
    public void Inspect()
    {
        try
        {
            _before = _host.Read();
            var problems = Assess(_before);
            if (problems.Count > 0)
            {
                _logger.LogWarning("Kiosk mode found broken at Agent start: {Problems}; repairing", string.Join("; ", problems));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Kiosk mode could not be inspected");
        }
    }

    /// <summary>How long after the start a kiosk logon is still watched for a desktop.</summary>
    public TimeSpan LogonWatch { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Polling interval of the logon watch.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Delay used by the logon watch (tests replace it).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>The logon watch <see cref="HealAsync"/> started, if any.</summary>
    public Task Watch { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// After the policy is applied: closes a kiosk desktop and logs what is still wrong. When the kiosk is not logged on yet
    /// (the Agent starts before Winlogon's auto-logon), its logon is watched for <see cref="LogonWatch"/> (<see cref="Watch"/>):
    /// a profile reset just before the Agent went down leaves no hive to write the shell into until the kiosk logs on to
    /// Default's copy of it.
    /// </summary>
    public async Task HealAsync(CancellationToken cancellationToken)
    {
        try
        {
            var after = _host.Read();
            if (after.ShellReplacementEnabled && after.KioskSessionHasExplorer)
            {
                await SealAsync(cancellationToken).ConfigureAwait(false);
                after = after with { KioskSessionHasExplorer = false };
            }
            else if (after.ShellReplacementEnabled && !_host.KioskLoggedOn)
            {
                Watch = WatchLogonAsync(cancellationToken);
            }

            var remaining = Assess(after);
            if (remaining.Count > 0)
            {
                _logger.LogError("Kiosk mode still not right after the repair: {Problems}", string.Join("; ", remaining));
            }
            else if (_before is { } before && Assess(before).Count > 0)
            {
                _logger.LogWarning("Kiosk mode repaired (shell replacement and auto-logon of {User} re-applied)", after.KioskUser);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Kiosk mode could not be repaired");
        }
    }

    private async Task WatchLogonAsync(CancellationToken cancellationToken)
    {
        try
        {
            var waited = TimeSpan.Zero;
            while (waited < LogonWatch && !_host.KioskLoggedOn)
            {
                await Delay(Poll, cancellationToken).ConfigureAwait(false);
                waited += Poll;
            }

            // Userinit starts the shell a moment after the logon: look for a desktop for half a minute.
            for (var seen = TimeSpan.Zero; _host.KioskLoggedOn && seen <= TimeSpan.FromSeconds(30); seen += Poll)
            {
                if (_host.Read() is { ShellReplacementEnabled: true, KioskSessionHasExplorer: true })
                {
                    await SealAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                await Delay(Poll, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Agent stopping.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Kiosk logon watch failed");
        }
    }

    private async Task SealAsync(CancellationToken cancellationToken)
    {
        // The hive is loaded now: the shell replacement and the lockdown go into it, then the desktop is closed.
        await _host.ReapplyPolicyAsync(cancellationToken).ConfigureAwait(false);
        int closed = _host.CloseKioskExplorer();
        _logger.LogWarning("Kiosk session had a Windows desktop (explorer.exe, {Count} closed): policies re-applied to its profile, the Shell takes over", closed);
    }
}

/// <summary><see cref="IKioskHealHost"/> over Winlogon, WTS and the process list.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsKioskHealHost : IKioskHealHost
{
    private readonly TempUserProvisioner _kiosk;
    private readonly PolicyEnforcer _policy;
    private readonly AdminMaintenance? _maintenance;

    /// <summary>Creates the host.</summary>
    public WindowsKioskHealHost(TempUserProvisioner kiosk, PolicyEnforcer policy, AdminMaintenance? maintenance = null)
    {
        _kiosk = kiosk;
        _policy = policy;
        _maintenance = maintenance;
    }

    /// <inheritdoc />
    public KioskState Read()
    {
        string kiosk = _kiosk.UserName;
        uint console = WtsSessions.GetActiveConsoleSessionId();
        string? consoleUser = console == uint.MaxValue ? null : WtsSessions.Get(console)?.UserName;
        return new KioskState(
            _policy.Current?.ShellReplacement.Enabled == true,
            kiosk,
            ShellRegistry.GetAutoLogon(),
            _maintenance?.AutoLogonPaused == true,
            string.IsNullOrEmpty(consoleUser) ? null : consoleUser,
            KioskExplorers().Count > 0);
    }

    /// <inheritdoc />
    public bool KioskLoggedOn => !string.IsNullOrWhiteSpace(_kiosk.UserName) && WtsSessions.FindByUser(_kiosk.UserName) is { HasUser: true };

    /// <inheritdoc />
    public Task ReapplyPolicyAsync(CancellationToken cancellationToken) => _policy.ReapplyAllAsync(cancellationToken);

    /// <inheritdoc />
    public int CloseKioskExplorer()
    {
        int closed = 0;
        foreach (Process explorer in KioskExplorers())
        {
            using (explorer)
            {
                try
                {
                    explorer.Kill(entireProcessTree: false);
                    closed++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Gone already or not ours to close.
                }
            }
        }

        return closed;
    }

    private List<Process> KioskExplorers()
    {
        var result = new List<Process>();
        if (string.IsNullOrWhiteSpace(_kiosk.UserName) || WtsSessions.FindByUser(_kiosk.UserName) is not { } session)
        {
            return result;
        }

        foreach (Process process in Process.GetProcessesByName("explorer"))
        {
            if (process.SessionId == (int)session.Id)
            {
                result.Add(process);
            }
            else
            {
                process.Dispose();
            }
        }

        return result;
    }
}
