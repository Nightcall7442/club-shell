using System.Globalization;
using System.Runtime.Versioning;
using ClubShell.Agent.Updates;
using ClubShell.Core.Updates;

namespace ClubShell.Agent;

/// <summary>
/// <c>ClubShellAgent.exe --run-update &lt;job.json&gt;</c> (D-119): runs <see cref="AgentUpdateRunner"/> with the real service
/// control, writing its steps to <c>&lt;installer log&gt;.runner.txt</c> next to the MSI log.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class UpdateRunnerCli
{
    public static async Task<int> RunAsync(string? jobPath)
    {
        if (string.IsNullOrEmpty(jobPath) || AgentUpdateRunner.ReadJob(jobPath) is not { } job)
        {
            Console.Error.WriteLine($"{AgentUpdateRunner.Switch}: job file '{jobPath}' is missing or unreadable");
            return 2;
        }

        string logFile = job.LogPath + ".runner.txt";
        object gate = new();
        void Log(string line)
        {
            string text = $"{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} {line}{Environment.NewLine}";
            lock (gate)
            {
                try
                {
                    File.AppendAllText(logFile, text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Logging must never stop the update.
                }
            }
        }

        var runner = new AgentUpdateRunner(new WindowsAgentServiceControl(Log), new ProcessStarter(), log: Log);
        AgentUpdateResult result = await runner.RunAsync(job, CancellationToken.None).ConfigureAwait(false);
        return result.Succeeded ? 0 : 1;
    }
}
