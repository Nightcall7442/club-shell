using System.Xml.Linq;
using ClubShell.Contracts.Commands;
using ClubShell.Core.Configuration;
using ClubShell.Core.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Tests;

/// <summary>
/// D-119: the Agent update runs outside the service (<see cref="AgentUpdateRunner"/>, started by a SYSTEM scheduled task
/// from <see cref="UpdateApplier"/>) and, whatever the installer does, the service is started again. Up to 1.0.33 the Agent
/// ran msiexec as a child of its own service and a failed install left the PC with the service stopped.
/// </summary>
public sealed class AgentUpdateRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("clubshell-runner-").FullName;
    private readonly FakeService _service = new();
    private readonly IProcessStarter _processes = Substitute.For<IProcessStarter>();
    private readonly List<string> _calls = new();

    public AgentUpdateRunnerTests()
    {
        _service.Calls = _calls;
        File.WriteAllText(Package, "msi");
        Installer(0);
    }

    private string Package => Path.Combine(_root, "agent-1.0.34.msi");

    private string ResultPath => Path.Combine(_root, "agent-update-result.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void The_installer_runs_quietly_with_a_verbose_log_and_restart_manager_off()
    {
        var (file, args) = AgentUpdateRunner.InstallerCommand(Job());
        file.Should().Be("msiexec.exe");
        args.Should().Equal("/i", Package, "/qn", "/norestart", "/l*v", Path.Combine(_root, "update.log"), "MSIRESTARTMANAGERCONTROL=Disable");

        var (exe, exeArgs) = AgentUpdateRunner.InstallerCommand(Job() with { PackagePath = Path.Combine(_root, "setup.exe") });
        exe.Should().EndWith("setup.exe");
        exeArgs.Should().Equal("/quiet", "/norestart", "/log", Path.Combine(_root, "update.log"));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3010, true)]
    [InlineData(1641, true)]
    [InlineData(1603, false)]
    [InlineData(1618, false)]
    [InlineData(1921, false)]
    public void Success_codes(int code, bool success) => AgentUpdateRunner.IsSuccess(code).Should().Be(success);

    [Fact]
    public async Task The_service_is_stopped_before_the_install_and_started_after_it()
    {
        _service.State = AgentServiceState.Running;
        var result = await Runner().RunAsync(Job() with { TaskName = @"\ClubShell\AgentUpdate" }, CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.ExitCode.Should().Be(0);
        result.ServiceRunning.Should().BeTrue();
        _calls.Should().ContainInOrder("stop", "run msiexec.exe", "auto", "start");
        AgentUpdateRunner.ReadResult(ResultPath)!.Succeeded.Should().BeTrue();
        await _processes.Received(1).RunAsync("schtasks.exe", Arg.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "/Delete", "/TN", @"\ClubShell\AgentUpdate", "/F" })), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_install_still_starts_the_service_and_says_why()
    {
        // The rollback of 1.0.32 -> 1.0.33: Windows Installer restored the old Agent and left its service stopped.
        _service.State = AgentServiceState.Running;
        Installer(1603);
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.ExitCode.Should().Be(1603);
        result.Error.Should().Contain("1603").And.Contain("update.log");
        result.ServiceRunning.Should().BeTrue();
        _service.State.Should().Be(AgentServiceState.Running);
        AgentUpdateRunner.ReadResult(ResultPath)!.Error.Should().Contain("1603");
    }

    [Fact]
    public async Task A_stop_that_hangs_is_ended_before_the_install()
    {
        // The MSI's own stop waits 30 s (error 1921 and a rollback); the runner waits longer and then ends the process.
        _service.State = AgentServiceState.Running;
        _service.StopHangs = true;
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        _calls.Should().ContainInOrder("stop", "kill", "run msiexec.exe", "start");
        result.Succeeded.Should().BeTrue();
        result.ServiceRunning.Should().BeTrue();
    }

    [Fact]
    public async Task Another_install_in_progress_is_waited_for()
    {
        _service.State = AgentServiceState.Stopped;
        _processes.RunAsync("msiexec.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ProcessResult(1618, "", ""), new ProcessResult(1618, "", ""), new ProcessResult(0, "", ""));
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        await _processes.Received(3).RunAsync("msiexec.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_service_the_rollback_removed_is_registered_again()
    {
        _service.State = AgentServiceState.Running;
        _service.RemovedByInstall = true;
        Installer(1603);
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        _calls.Should().ContainInOrder("run msiexec.exe", "register", "auto", "start");
        result.ServiceRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_missing_package_installs_nothing_and_leaves_the_service_running()
    {
        File.Delete(Package);
        _service.State = AgentServiceState.Stopped;
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        result.ExitCode.Should().BeNull();
        result.Error.Should().Contain("missing");
        _calls.Should().NotContain("run msiexec.exe").And.Contain("start");
        result.ServiceRunning.Should().BeTrue();
    }

    [Fact]
    public async Task An_installer_that_cannot_start_still_leaves_the_service_running()
    {
        _service.State = AgentServiceState.Running;
        _processes.RunAsync("msiexec.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<ProcessResult>(_ => throw new InvalidOperationException("Could not start msiexec.exe"));
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        result.Error.Should().Contain("Could not start");
        result.ServiceRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_service_that_never_starts_is_reported()
    {
        _service.State = AgentServiceState.Running;
        _service.StartFails = true;
        var result = await Runner().RunAsync(Job(), CancellationToken.None);

        result.ServiceRunning.Should().BeFalse();
        _calls.Count(c => c == "start").Should().Be(3);
    }

    [Fact]
    public void The_job_round_trips()
    {
        var path = Path.Combine(_root, "job.json");
        AgentUpdateRunner.WriteJob(path, Job() with { TaskName = "t" });
        AgentUpdateRunner.ReadJob(path).Should().Be(Job() with { TaskName = "t" });
        AgentUpdateRunner.ReadJob(Path.Combine(_root, "none.json")).Should().BeNull();
        File.WriteAllText(path, "{");
        AgentUpdateRunner.ReadJob(path).Should().BeNull();
    }

    // ---- UpdateApplier: how the Agent hands its package over -------------------------------------------------------

    [Fact]
    public async Task The_agent_package_goes_to_the_runner_through_a_scheduled_task_never_to_msiexec_directly()
    {
        using var applier = Applier(out var runnerSource);
        _processes.RunAsync("schtasks.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(new ProcessResult(0, "", ""));
        await StageAgentAsync(applier);

        var response = await applier.ApplyAsync(UpdateComponent.Agent, CancellationToken.None);

        response.Scheduled.Should().BeTrue();
        var runnerExe = Path.Combine(applier.PendingDirectory, UpdateApplier.RunnerDirectoryName, Path.GetFileName(runnerSource));
        File.ReadAllText(runnerExe).Should().Be("exe");
        var job = AgentUpdateRunner.ReadJob(applier.AgentJobPath)!;
        job.Version.Should().Be("1.0.34");
        job.TaskName.Should().Be(UpdateApplier.AgentUpdateTaskName);
        job.LogPath.Should().EndWith("update-agent-1.0.34.log");
        Received.InOrder(() =>
        {
            _processes.RunAsync("schtasks.exe", Arg.Is<IReadOnlyList<string>>(a => a[0] == "/Create" && a.Contains("/XML") && a.Contains(UpdateApplier.AgentUpdateTaskName)), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            _processes.RunAsync("schtasks.exe", Arg.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "/Run", "/TN", UpdateApplier.AgentUpdateTaskName })), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        });
        _processes.DidNotReceiveWithAnyArgs().StartDetached(default!, default!, default);

        // The decision loop coming back before the service stopped does not start a second runner.
        (await applier.ApplyAsync(UpdateComponent.Agent, CancellationToken.None)).Scheduled.Should().BeTrue();
        await _processes.Received(2).RunAsync("schtasks.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_task_scheduler_the_runner_is_started_directly()
    {
        using var applier = Applier(out _);
        _processes.RunAsync("schtasks.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(new ProcessResult(1, "", "ERROR: Access is denied."));
        await StageAgentAsync(applier);

        await applier.ApplyAsync(UpdateComponent.Agent, CancellationToken.None);

        _processes.Received(1).StartDetached(
            Arg.Is<string>(f => f.Contains(UpdateApplier.RunnerDirectoryName)),
            Arg.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { AgentUpdateRunner.Switch, applier.AgentJobPath })),
            Arg.Any<string?>());
        AgentUpdateRunner.ReadJob(applier.AgentJobPath)!.TaskName.Should().BeNull();
    }

    [Fact]
    public async Task Without_the_agent_executable_msiexec_is_the_last_resort()
    {
        using var applier = Applier(out var runnerSource);
        File.Delete(runnerSource);
        await StageAgentAsync(applier);

        await applier.ApplyAsync(UpdateComponent.Agent, CancellationToken.None);

        _processes.Received(1).StartDetached("msiexec.exe", Arg.Is<IReadOnlyList<string>>(a => a[0] == "/i"), Arg.Any<string?>());
    }

    [Fact]
    public async Task The_runner_result_is_read_once()
    {
        using var applier = Applier(out _);
        Directory.CreateDirectory(applier.PendingDirectory);
        _service.State = AgentServiceState.Running;
        Installer(1603);
        await Runner().RunAsync(Job() with { ResultPath = applier.AgentResultPath }, CancellationToken.None);

        (await applier.TakeAgentUpdateResultAsync(CancellationToken.None))!.ExitCode.Should().Be(1603);
        (await applier.TakeAgentUpdateResultAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public void The_task_runs_as_system_on_demand_whatever_the_power_state()
    {
        var xml = UpdateApplier.BuildRunnerTaskXml(@"C:\ProgramData\ClubShell\pending-update\runner\ClubShellAgent.exe", @"C:\ProgramData\ClubShell\pending-update\agent-update-job.json", @"C:\ProgramData\ClubShell\pending-update\runner");
        xml.Should().StartWith("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        doc.Descendants(ns + "UserId").Single().Value.Should().Be("S-1-5-18");
        doc.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value.Should().Be("false");
        doc.Descendants(ns + "StopIfGoingOnBatteries").Single().Value.Should().Be("false");
        doc.Descendants(ns + "Triggers").Should().BeEmpty();
        doc.Descendants(ns + "Command").Single().Value.Should().EndWith(@"runner\ClubShellAgent.exe");
        doc.Descendants(ns + "Arguments").Single().Value.Should().Be(@"--run-update ""C:\ProgramData\ClubShell\pending-update\agent-update-job.json""");
    }

    private AgentUpdateJob Job() => new(Package, "1.0.34", Path.Combine(_root, "update.log"), ResultPath);

    private AgentUpdateRunner Runner() => new(_service, _processes, delay: (_, _) => Task.CompletedTask, log: _ => { })
    {
        InitialDelay = TimeSpan.Zero,
        StopTimeout = TimeSpan.FromSeconds(10),
        StartTimeout = TimeSpan.FromSeconds(5),
    };

    private void Installer(int exitCode)
    {
        _processes.RunAsync("msiexec.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("run msiexec.exe");
                if (_service.RemovedByInstall)
                {
                    _service.State = AgentServiceState.NotInstalled;
                }

                return new ProcessResult(exitCode, "", "");
            });
    }

    private UpdateApplier Applier(out string runnerSource)
    {
        var settings = new AgentSettings();
        settings.Paths.ProgramData = Path.Combine(_root, "data");
        var options = Substitute.For<IOptionsMonitor<AgentSettings>>();
        options.CurrentValue.Returns(settings);
        runnerSource = Path.Combine(_root, "ClubShellAgent.exe");
        File.WriteAllText(runnerSource, "exe");
        return new UpdateApplier(options, _processes, new FakeClock(DateTimeOffset.UtcNow), NullLogger<UpdateApplier>.Instance)
        {
            RunnerSourcePath = runnerSource,
            UpdaterHelperPath = Path.Combine(_root, "no-helper.exe"),
        };
    }

    private async Task StageAgentAsync(UpdateApplier applier)
    {
        var manifest = new UpdateManifest(UpdateChannel.Stable, UpdateComponent.Agent, "1.0.34", "/stable/1.0.34/ClubShell-1.0.34.msi", "00", 3, "sig", "", false, DateTimeOffset.UtcNow);
        await applier.StageAsync(manifest, Package, "1.0.32", CancellationToken.None);
    }

    /// <summary>The SCM as the runner sees it: a stop that may hang, an install that may remove the service, a start that may fail.</summary>
    private sealed class FakeService : IAgentServiceControl
    {
        public List<string> Calls { get; set; } = new();

        public AgentServiceState State { get; set; } = AgentServiceState.Running;

        public bool StopHangs { get; set; }

        public bool StartFails { get; set; }

        public bool RemovedByInstall { get; set; }

        public AgentServiceState Query() => State;

        public void RequestStop()
        {
            Calls.Add("stop");
            State = StopHangs ? AgentServiceState.StopPending : AgentServiceState.Stopped;
        }

        public void RequestStart()
        {
            Calls.Add("start");
            if (!StartFails)
            {
                State = AgentServiceState.Running;
            }
        }

        public bool Kill()
        {
            Calls.Add("kill");
            State = AgentServiceState.Stopped;
            return true;
        }

        public void EnsureAutoStart() => Calls.Add("auto");

        public bool Register()
        {
            Calls.Add("register");
            State = AgentServiceState.Stopped;
            return true;
        }
    }
}
