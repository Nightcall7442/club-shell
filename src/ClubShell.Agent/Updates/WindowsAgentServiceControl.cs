using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;
using ClubShell.Core.Updates;

namespace ClubShell.Agent.Updates;

/// <summary>
/// <see cref="IAgentServiceControl"/> over the SCM (<see cref="ServiceController"/>, <c>sc.exe</c>, <c>taskkill</c>) for
/// <see cref="AgentUpdateRunner"/> (D-119).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAgentServiceControl : IAgentServiceControl
{
    /// <summary>The Agent's service name.</summary>
    public const string ServiceName = "ClubShellAgent";

    private const string InstalledExe = @"C:\Program Files\ClubShell\Agent\ClubShellAgent.exe";

    private readonly Action<string> _log;

    /// <summary>Creates the control.</summary>
    public WindowsAgentServiceControl(Action<string>? log = null)
    {
        _log = log ?? (_ => { });
    }

    /// <inheritdoc />
    public AgentServiceState Query()
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            return controller.Status switch
            {
                ServiceControllerStatus.Stopped => AgentServiceState.Stopped,
                ServiceControllerStatus.StartPending => AgentServiceState.StartPending,
                ServiceControllerStatus.StopPending => AgentServiceState.StopPending,
                ServiceControllerStatus.Running => AgentServiceState.Running,
                _ => AgentServiceState.Paused,
            };
        }
        catch (InvalidOperationException)
        {
            return AgentServiceState.NotInstalled;
        }
    }

    /// <inheritdoc />
    public void RequestStop() => Sc("stop", ServiceName);

    /// <inheritdoc />
    public void RequestStart() => Sc("start", ServiceName);

    /// <inheritdoc />
    public bool Kill() => Run("taskkill.exe", "/F", "/FI", $"SERVICES eq {ServiceName}") == 0;

    /// <inheritdoc />
    public void EnsureAutoStart()
    {
        Sc("config", ServiceName, "start=", "auto");
        Sc("failureflag", ServiceName, "1");
    }

    /// <inheritdoc />
    public bool Register()
    {
        string exe = Environment.GetEnvironmentVariable("CLUBSHELL_HOME") is { Length: > 0 } home
            ? Path.Combine(home, "Agent", "ClubShellAgent.exe")
            : InstalledExe;
        if (!File.Exists(exe))
        {
            exe = InstalledExe;
        }

        if (!File.Exists(exe))
        {
            _log($"{exe} is missing: the Agent must be installed again (ClubShell MSI)");
            return false;
        }

        if (Run(exe, "--install") != 0)
        {
            return false;
        }

        // As the MSI's CA_ServicePrivileges: kiosk sessions, profiles and shutdown need them.
        Sc("privs", ServiceName, "SeTcbPrivilege/SeAssignPrimaryTokenPrivilege/SeIncreaseQuotaPrivilege/SeShutdownPrivilege/SeDebugPrivilege/SeBackupPrivilege/SeRestorePrivilege/SeTakeOwnershipPrivilege");
        return true;
    }

    private void Sc(params string[] arguments) => _ = Run("sc.exe", arguments);

    private int Run(string fileName, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info) ?? throw new InvalidOperationException($"{fileName} did not start");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromMinutes(1)))
            {
                process.Kill(entireProcessTree: true);
                _log($"{fileName} {string.Join(' ', arguments)}: timed out");
                return -1;
            }

            _log($"{fileName} {string.Join(' ', arguments)} -> {process.ExitCode} {(output.Result + error.Result).Trim().ReplaceLineEndings(" ")}");
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log($"{fileName} {string.Join(' ', arguments)} failed: {ex.Message}");
            return -1;
        }
    }
}
