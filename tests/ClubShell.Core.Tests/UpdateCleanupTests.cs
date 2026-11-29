using System.Text.Json;
using ClubShell.Contracts.Commands;
using ClubShell.Core.Configuration;
using ClubShell.Core.Updates;
using ClubShell.Core.Updates.Cleanup;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Tests;

/// <summary>
/// D-122: the automatic cleanup on a fake file system and a fake process list. Paths are written Unix-style and mapped to
/// the platform by <see cref="P"/> (<c>/data/ClubShell</c> is <c>C:\data\ClubShell</c> on Windows): the guard refuses a path
/// without a drive there, as it must.
/// </summary>
public sealed class UpdateCleanupTests
{
    private const string Data = "/data/ClubShell";
    private const string AgentExe = "/opt/ClubShell/Agent/ClubShellAgent.exe";
    private const string ShellExe = "/opt/ClubShell/Shell/clubshell-shell.exe";
    private const string Downloads = Data + "/cache/updates";
    private const string Pending = Data + "/pending-update";
    private const string Logs = Data + "/logs";
    private const long Mb = 1024 * 1024;

    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeFileSystem _fs = new();
    private readonly FakeProcesses _processes = new();
    private readonly FakeTasks _tasks = new();
    private readonly IUpdateApplier _applier = Substitute.For<IUpdateApplier>();
    private readonly AgentSettings _settings = new();

    public UpdateCleanupTests()
    {
        _settings.Paths.ProgramData = P(Data);
        _settings.Shell.ExePath = P(ShellExe);
        _fs.AddFile(AgentExe, 80 * Mb, Now.AddDays(-1));
        _fs.AddFile(ShellExe, 10 * Mb, Now.AddDays(-1));
        _fs.AddDir(Logs);
        _fs.AddDir(Downloads);
        _fs.AddDir(Pending);
    }

    [Fact]
    public async Task Off_deletes_nothing_and_ends_nothing()
    {
        _settings.Storage.Cleanup.Enabled = false;
        _fs.AddFile(Downloads + "/agent-1.0.20.msi", 50 * Mb, Now.AddDays(-30));
        _fs.AddFile(Logs + "/agent-20260101.json", Mb, Now.AddDays(-300));
        _tasks.Existing.Add(UpdateApplier.AgentUpdateTaskName);
        _processes.Add(new CleanupProcess(500, 1, "clubshell-shell.exe", "/opt/ClubShell/OldShell/clubshell-shell.exe", null, 1, Now.AddHours(-3)));

        var report = await Cleanup().RunAsync("start", CancellationToken.None);

        report.Skipped.Should().Be("disabled");
        _fs.Deleted.Should().BeEmpty();
        _processes.Ended.Should().BeEmpty();
        _tasks.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Packages_of_versions_up_to_the_running_one_go_newer_ones_stay_until_stale()
    {
        _fs.AddFile(Downloads + "/agent-1.0.33.msi", 50 * Mb, Now.AddMinutes(-5));
        _fs.AddFile(Downloads + "/agent-1.0.34.msi", 50 * Mb, Now.AddMinutes(-5));
        _fs.AddFile(Downloads + "/agent-1.0.35.msi", 50 * Mb, Now.AddDays(-1));
        _fs.AddFile(Downloads + "/agent-1.0.36.msi", 50 * Mb, Now.AddDays(-8));
        _fs.AddFile(Downloads + "/agent-1.0.37.tmp", 20 * Mb, Now.AddHours(-3));
        _fs.AddFile(Downloads + "/agent-1.0.38.tmp", 20 * Mb, Now.AddDays(-3));
        _fs.AddFile(Downloads + "/shell-1.0.30.zip", 10 * Mb, Now.AddMinutes(-1));
        _fs.AddFile(Downloads + "/shell-1.0.31.tmp", 10 * Mb, Now.AddMinutes(-1));
        _fs.AddFile(Downloads + "/notes.bin", 1, Now.AddDays(-8));
        _fs.AddFile(Downloads + "/recent.bin", 1, Now.AddDays(-1));

        var report = await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Deleted.Should().BeEquivalentTo(
            Downloads + "/agent-1.0.33.msi", Downloads + "/agent-1.0.34.msi", Downloads + "/agent-1.0.36.msi",
            Downloads + "/agent-1.0.38.tmp", Downloads + "/shell-1.0.30.zip", Downloads + "/shell-1.0.31.tmp", Downloads + "/notes.bin");
        report.BytesFreed.Should().Be((50 + 50 + 50 + 20 + 10 + 10) * Mb + 1);
        report.Summary().Should().Contain("MB freed");
    }

    [Fact]
    public async Task The_staged_package_stays_and_its_download_copy_goes_only_when_the_disk_is_low()
    {
        const string staged = Pending + "/agent/agent-1.0.35.msi";
        _fs.AddFile(staged, 50 * Mb, Now.AddDays(-10));
        _fs.AddFile(Downloads + "/agent-1.0.35.msi", 50 * Mb, Now.AddDays(-10));
        Stage(UpdateComponent.Agent, "1.0.35", staged);

        await Cleanup().RunAsync("start", CancellationToken.None);
        _fs.Deleted.Should().BeEmpty();

        _fs.Free = 2L * 1024 * Mb;
        var report = await Cleanup().RunAsync("start", CancellationToken.None);
        report.LowDisk.Should().BeTrue();
        _fs.Deleted.Should().Equal(Downloads + "/agent-1.0.35.msi");
        _fs.Exists(staged).Should().BeTrue();
    }

    [Fact]
    public async Task Superseded_staged_files_go_an_hour_after_they_were_written()
    {
        const string staged = Pending + "/shell/shell-1.0.36.zip";
        Stage(UpdateComponent.Shell, "1.0.36", staged);
        _fs.AddFile(staged, 10 * Mb, Now.AddDays(-2));
        _fs.AddFile(Pending + "/shell/shell-1.0.35.zip", 10 * Mb, Now.AddDays(-2));
        _fs.AddFile(Pending + "/agent/agent-1.0.35.msi", 10 * Mb, Now.AddMinutes(-10));
        _fs.AddFile(Pending + "/shell/shell-1.0.34.zip", 10 * Mb, Now.AddMinutes(-2));

        await Cleanup().RunAsync("shellUpdate", CancellationToken.None);

        // 1.0.34 runs: its package goes at once; 1.0.35 of the Agent was staged ten minutes ago and may still be in use.
        _fs.Deleted.Should().BeEquivalentTo(Pending + "/shell/shell-1.0.35.zip", Pending + "/shell/shell-1.0.34.zip");
    }

    [Fact]
    public async Task The_runner_copy_and_its_task_go_once_no_update_is_under_way()
    {
        _fs.AddFile(Pending + "/runner/ClubShellAgent.exe", 80 * Mb, Now.AddDays(-1));
        _fs.AddFile(Pending + "/runner/agent-update-task.xml", 1000, Now.AddDays(-1));
        _tasks.Existing.Add(UpdateApplier.AgentUpdateTaskName);

        var report = await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Exists(Pending + "/runner").Should().BeFalse();
        _tasks.Deleted.Should().Equal(UpdateApplier.AgentUpdateTaskName);
        report.TasksDeleted.Should().Be(1);
        report.DirectoriesDeleted.Should().Be(1);
    }

    [Fact]
    public async Task A_fresh_job_keeps_the_runner_its_task_and_its_package()
    {
        const string package = Pending + "/agent/agent-1.0.35.msi";
        _fs.AddFile(Pending + "/runner/ClubShellAgent.exe", 80 * Mb, Now.AddMinutes(-3));
        _fs.AddFile(package, 50 * Mb, Now.AddHours(-3));
        _fs.AddFile(Pending + "/agent-update-job.json", 300, Now.AddMinutes(-3), text: JobJson(package));
        _tasks.Existing.Add(UpdateApplier.AgentUpdateTaskName);
        _processes.Add(new CleanupProcess(700, 1, "ClubShellAgent.exe", Pending + "/runner/ClubShellAgent.exe", "--run-update", 0, Now.AddHours(-2)));

        await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Deleted.Should().BeEmpty();
        _tasks.Deleted.Should().BeEmpty();
        _processes.Ended.Should().BeEmpty();
    }

    [Fact]
    public async Task A_job_no_runner_finished_goes_with_the_runner_and_a_stuck_runner_is_ended()
    {
        _fs.AddFile(Pending + "/runner/ClubShellAgent.exe", 80 * Mb, Now.AddHours(-5));
        _fs.AddFile(Pending + "/agent-update-job.json", 300, Now.AddHours(-5), text: JobJson(Pending + "/agent/agent-1.0.35.msi"));
        _tasks.Existing.Add(UpdateApplier.AgentUpdateTaskName);
        _processes.Add(new CleanupProcess(700, 1, "ClubShellAgent.exe", Pending + "/runner/ClubShellAgent.exe", "--run-update", 0, Now.AddHours(-5)));

        var report = await Cleanup().RunAsync("start", CancellationToken.None);

        _processes.Ended.Should().Equal(700);
        _fs.Exists(Pending + "/agent-update-job.json").Should().BeFalse();
        _fs.Exists(Pending + "/runner").Should().BeFalse();
        _tasks.Deleted.Should().Equal(UpdateApplier.AgentUpdateTaskName);
        report.ProcessesEnded.Should().Be(1);
    }

    [Fact]
    public async Task A_runner_that_cannot_be_ended_keeps_its_task_and_its_copy()
    {
        _fs.AddFile(Pending + "/runner/ClubShellAgent.exe", 80 * Mb, Now.AddHours(-5));
        _tasks.Existing.Add(UpdateApplier.AgentUpdateTaskName);
        _processes.Add(new CleanupProcess(700, 1, "ClubShellAgent.exe", Pending + "/runner/ClubShellAgent.exe", "--run-update", 0, Now.AddHours(-5)));
        _processes.Refuse.Add(700);

        await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Exists(Pending + "/runner/ClubShellAgent.exe").Should().BeTrue();
        _tasks.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task The_shell_backup_goes_only_once_it_holds_the_running_version()
    {
        _fs.AddFile(Downloads + "/shell-backup/clubshell-shell.exe", 10 * Mb, Now.AddDays(-3));
        _fs.AddFile(Downloads + "/shell-backup/.version", 6, Now.AddDays(-3), text: "1.0.33\n");

        await Cleanup().RunAsync("start", CancellationToken.None);
        _fs.Exists(Downloads + "/shell-backup").Should().BeTrue("1.0.33 is the previous Shell, kept for rollback");

        _fs.SetText(Downloads + "/shell-backup/.version", "1.0.34");
        await Cleanup().RunAsync("start", CancellationToken.None);
        _fs.Exists(Downloads + "/shell-backup").Should().BeFalse();
    }

    [Fact]
    public async Task Logs_go_by_age_then_by_size_and_the_newest_always_stay()
    {
        for (var day = 1; day <= 30; day++)
        {
            _fs.AddFile($"{Logs}/agent-{day:00}.json", 5 * Mb, Now.AddDays(-day));
        }

        _fs.AddFile(Logs + "/update-agent-1.0.30.log", 40 * Mb, Now.AddDays(-20));
        _fs.AddFile(Logs + "/update-agent-1.0.30.log.runner.txt", 1000, Now.AddDays(-20));
        _fs.AddFile(Logs + "/shell-crash.dmp", 200 * Mb, Now.AddDays(-6).AddHours(-12));
        _fs.AddFile(Logs + "/readme.md", 1000, Now.AddDays(-200));
        _fs.AddFile(Logs + "/sub/old.log", 1000, Now.AddDays(-200));
        _settings.Storage.Cleanup.LogsMaxMb = 100;

        await Cleanup().RunAsync("start", CancellationToken.None);

        // Age: day 15..30, the update log and its runner log; then size: oldest first (day 14 .. 7, the dump) down to 100 MB.
        _fs.Exists(Logs + "/update-agent-1.0.30.log").Should().BeFalse();
        _fs.Exists(Logs + "/update-agent-1.0.30.log.runner.txt").Should().BeFalse();
        Enumerable.Range(15, 16).Should().OnlyContain(day => !_fs.Exists($"{Logs}/agent-{day:00}.json"));
        Enumerable.Range(1, 5).Should().OnlyContain(day => _fs.Exists($"{Logs}/agent-{day:00}.json"), "the newest five stay");
        _fs.Exists(Logs + "/shell-crash.dmp").Should().BeFalse();
        _fs.Exists(Logs + "/agent-06.json").Should().BeTrue("the folder is under the cap once the dump is gone");
        _fs.Exists(Logs + "/readme.md").Should().BeTrue("not a log extension");
        _fs.Exists(Logs + "/sub/old.log").Should().BeTrue("only the logs folder itself");
        _fs.Files(Logs).Where(f => f.EndsWith(".json", StringComparison.Ordinal)).Sum(f => _fs.Length(f)).Should().BeLessOrEqualTo(100 * Mb);
    }

    [Fact]
    public async Task A_low_disk_keeps_logs_a_week()
    {
        _fs.AddFile(Logs + "/agent-a.json", Mb, Now.AddDays(-1));
        _fs.AddFile(Logs + "/agent-b.json", Mb, Now.AddDays(-2));
        _fs.AddFile(Logs + "/agent-c.json", Mb, Now.AddDays(-3));
        _fs.AddFile(Logs + "/agent-d.json", Mb, Now.AddDays(-4));
        _fs.AddFile(Logs + "/agent-e.json", Mb, Now.AddDays(-5));
        _fs.AddFile(Logs + "/agent-f.json", Mb, Now.AddDays(-9));
        _fs.AddFile(Logs + "/agent-g.json", Mb, Now.AddDays(-10));

        await Cleanup().RunAsync("start", CancellationToken.None);
        _fs.Deleted.Should().BeEmpty();

        _fs.Free = 1024 * Mb;
        await Cleanup().RunAsync("start", CancellationToken.None);
        _fs.Deleted.Should().BeEquivalentTo(Logs + "/agent-f.json", Logs + "/agent-g.json");
    }

    [Fact]
    public async Task Nothing_is_deleted_through_a_junction()
    {
        _fs.AddDir(Logs, link: true, replace: true);
        _fs.AddFile(Logs + "/agent-01.json", Mb, Now.AddDays(-100));
        _fs.AddFile(Logs + "/agent-02.json", Mb, Now.AddDays(-100));
        _fs.AddFile(Logs + "/agent-03.json", Mb, Now.AddDays(-100));
        _fs.AddFile(Logs + "/agent-04.json", Mb, Now.AddDays(-100));
        _fs.AddFile(Logs + "/agent-05.json", Mb, Now.AddDays(-100));
        _fs.AddFile(Logs + "/agent-06.json", Mb, Now.AddDays(-100));
        _fs.AddDir(Pending + "/runner/evil", link: true);
        _fs.AddFile(Pending + "/runner/ClubShellAgent.exe", Mb, Now.AddDays(-1));

        await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Deleted.Where(p => p.StartsWith(Logs, StringComparison.Ordinal)).Should().BeEmpty();
        _fs.Listed.Should().NotContain(Pending + "/runner/evil", "a link inside a folder is removed as a link, never entered");
        _fs.Exists(Pending + "/runner").Should().BeFalse();
    }

    [Fact]
    public async Task Configured_paths_outside_ClubShell_folders_are_left_alone()
    {
        _settings.Logging.Directory = P(Data + "/../../etc");
        _settings.Updates.DownloadDir = P("/tmp/updates");
        _fs.AddFile("/etc/agent-01.json", Mb, Now.AddDays(-100));
        for (var i = 0; i < 6; i++)
        {
            _fs.AddFile($"/etc/x{i}.log", Mb, Now.AddDays(-100 - i));
        }

        _fs.AddFile("/tmp/updates/agent-1.0.1.msi", Mb, Now.AddDays(-100));

        await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_data_root_that_is_not_a_ClubShell_folder_is_refused()
    {
        _settings.Paths.ProgramData = P("/data");
        _fs.AddFile("/data/logs/x.log", Mb, Now.AddDays(-100));
        for (var i = 0; i < 6; i++)
        {
            _fs.AddFile($"/data/logs/y{i}.log", Mb, Now.AddDays(-100 - i));
        }

        await Cleanup().RunAsync("start", CancellationToken.None);

        _fs.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Old_ClubShell_processes_are_ended_and_everything_else_is_left()
    {
        var old = Now.AddHours(-3);
        _processes.Add(new CleanupProcess(100, 1, "ClubShellAgent.exe", AgentExe, null, 0, old));                                  // this Agent
        _processes.Add(new CleanupProcess(101, 1, "ClubShellAgent.exe", AgentExe, "--check-config", 1, old));                     // a CLI run
        _processes.Add(new CleanupProcess(102, 1, "ClubShellAgent.exe", "/opt/ClubShell/AgentOld/ClubShellAgent.exe", null, 0, old)); // old path
        _processes.Add(new CleanupProcess(200, 50, "clubshell-shell.exe", ShellExe, null, 1, old));                               // kiosk's Shell
        _processes.Add(new CleanupProcess(201, 50, "clubshell-shell.exe", "/opt/ClubShell/Shell-1.0.20/clubshell-shell.exe", null, 1, old));
        _processes.Add(new CleanupProcess(202, 60, "clubshell-shell.exe", ShellExe, null, 2, old));                               // stale session
        _processes.Add(new CleanupProcess(203, 60, "clubshell-shell.exe", ShellExe, null, 3, Now.AddMinutes(-5)));                // logging on
        _processes.Add(new CleanupProcess(204, 60, "clubshell-shell.exe", "/home/dev/clubshell-shell.exe", null, 1, old));        // not ours
        _processes.Add(new CleanupProcess(205, 60, "clubshell-shell.exe", null, null, 1, old));                                   // no path
        _processes.Add(new CleanupProcess(206, 60, "clubshell-shell.exe", "/opt/ClubShell/X/clubshell-shell.exe", null, 1, null)); // no start time
        _processes.Add(new CleanupProcess(300, 1, "ClubShell.Updater.exe", "/opt/ClubShell/Agent/ClubShell.Updater.exe", null, 0, old));
        _processes.Add(new CleanupProcess(301, 1, "ClubDisklessHelper.exe", "/opt/ClubShell/ClubDisklessHelper.exe", null, 0, old));
        _processes.Add(new CleanupProcess(302, 1, "notepad.exe", "/opt/ClubShell/Shell/notepad.exe", null, 1, old));
        // The game and what it started (even a copy of a ClubShell exe from an old path) are never touched.
        _processes.Add(new CleanupProcess(400, 1, "game.exe", "/games/game.exe", null, 1, old));
        _processes.Add(new CleanupProcess(401, 400, "clubshell-shell.exe", "/opt/ClubShell/Old/clubshell-shell.exe", null, 1, old.AddMinutes(1)));
        _processes.Protected.Add(400);
        _processes.Kiosk = 1;

        var report = await Cleanup().RunAsync("start", CancellationToken.None);

        _processes.Ended.Should().BeEquivalentTo(new[] { 102, 201, 202, 300 });
        report.ProcessesEnded.Should().Be(4);
    }

    [Fact]
    public async Task Orphaned_webview_of_the_shell_is_ended_with_its_children()
    {
        var old = Now.AddHours(-1);
        const string webView = "/pf/Microsoft/EdgeWebView/msedgewebview2.exe";
        const string flag = "--webview-exe-name=clubshell-shell.exe --embedded-browser-webview=1";
        _processes.Add(new CleanupProcess(200, 50, "clubshell-shell.exe", ShellExe, null, 1, old));
        _processes.Add(new CleanupProcess(210, 200, "msedgewebview2.exe", webView, flag, 1, old.AddSeconds(5)));             // live Shell's
        _processes.Add(new CleanupProcess(220, 999, "msedgewebview2.exe", webView, flag, 1, old));                          // orphan
        _processes.Add(new CleanupProcess(221, 220, "msedgewebview2.exe", webView, "--type=renderer", 1, old.AddSeconds(1)));
        _processes.Add(new CleanupProcess(230, 998, "msedgewebview2.exe", webView, "--webview-exe-name=SomeApp.exe", 1, old)); // someone else's
        _processes.Add(new CleanupProcess(240, 997, "msedgewebview2.exe", webView, flag, 1, Now.AddSeconds(-30)));          // just started
        _processes.Add(new CleanupProcess(250, 200, "msedgewebview2.exe", webView, flag, 1, old.AddMinutes(-5)));          // parent id reused
        _processes.Kiosk = 1;

        await Cleanup().RunAsync("start", CancellationToken.None);

        _processes.Ended.Should().BeEquivalentTo(new[] { 220, 221, 250 });
    }

    [Fact]
    public async Task With_a_session_open_processes_wait_for_the_next_run()
    {
        _processes.Add(new CleanupProcess(201, 50, "clubshell-shell.exe", "/opt/ClubShell/Old/clubshell-shell.exe", null, 1, Now.AddHours(-3)));
        var cleanup = Cleanup();
        cleanup.SessionOpen = () => true;

        var report = await cleanup.RunAsync("start", CancellationToken.None);

        _processes.Ended.Should().BeEmpty();
        report.ProcessesDeferred.Should().BeTrue();
    }

    [Theory]
    [InlineData("/x/agent-1.0.34.msi", UpdateComponent.Agent, "1.0.34", false)]
    [InlineData("/x/shell-1.0.34.zip", UpdateComponent.Shell, "1.0.34", false)]
    [InlineData("/x/agent-1.0.35-beta.1.tmp", UpdateComponent.Agent, "1.0.35-beta.1", true)]
    [InlineData("/x/shell-2.0.0.exe", UpdateComponent.Shell, "2.0.0", false)]
    public void Package_names_parse(string path, UpdateComponent component, string version, bool partial)
    {
        UpdateCleanup.TryParsePackage(path, out var c, out var v, out var p).Should().BeTrue();
        c.Should().Be(component);
        SemanticVersion.TryParse(version, out var expected).Should().BeTrue();
        v.Should().Be(expected);
        p.Should().Be(partial);
    }

    [Theory]
    [InlineData("/x/agent.msi")]
    [InlineData("/x/other-1.0.0.msi")]
    [InlineData("/x/agent-latest.msi")]
    [InlineData("/x/agent-1.0.0.json")]
    public void Other_names_are_not_packages(string path) =>
        UpdateCleanup.TryParsePackage(path, out _, out _, out _).Should().BeFalse();

    [Theory]
    [InlineData("/", false)]
    [InlineData("/data", false)]
    [InlineData("data/ClubShell", false)]
    [InlineData("/data/ClubShell", true)]
    [InlineData("/opt/ClubShell/Shell", true)]
    [InlineData("/data/ClubShell/..", false)]
    public void Roots_must_be_ClubShell_folders(string root, bool acceptable) =>
        CleanupGuard.IsAcceptableRoot(P(root)).Should().Be(acceptable);

    [Fact]
    public void Paths_without_a_drive_are_refused_on_Windows()
    {
        // Rooted on the current drive, or relative to a drive's current folder: neither is a full path on Windows.
        CleanupGuard.IsAcceptableRoot(@"\data\ClubShell").Should().BeFalse();
        CleanupGuard.IsAcceptableRoot(@"C:data\ClubShell").Should().BeFalse();
        CleanupGuard.IsInside(@"\data\ClubShell", @"\data\ClubShell\logs\a.log").Should().BeFalse();
        CleanupGuard.Normalize(@"\data\ClubShell").Should().BeNull();

        // A Unix path has no drive: refused on Windows, a full path elsewhere.
        CleanupGuard.IsAcceptableRoot("/data/ClubShell").Should().Be(!OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData("/data/ClubShell", "/data/ClubShell/logs/a.log", true)]
    [InlineData("/data/ClubShell", "/data/ClubShell", false)]
    [InlineData("/data/ClubShell", "/data/ClubShellX/a.log", false)]
    [InlineData("/data/ClubShell", "/data/ClubShell/../etc/passwd", false)]
    [InlineData("/data/ClubShell", "/DATA/clubshell/logs/a.log", true)]
    public void Inside_is_checked_after_normalisation(string root, string path, bool inside) =>
        CleanupGuard.IsInside(P(root), P(path)).Should().Be(inside);

    [Fact]
    public void Cim_dates_parse_to_utc()
    {
        CleanupParsing.ParseCimDateTime("20261129153015.123456+300").Should().Be(new DateTimeOffset(2026, 11, 29, 10, 30, 15, 123, TimeSpan.Zero).AddTicks(4560));
        CleanupParsing.ParseCimDateTime("20261129153015.000000-060").Should().Be(new DateTimeOffset(2026, 11, 29, 16, 30, 15, TimeSpan.Zero));
        CleanupParsing.ParseCimDateTime("garbage").Should().BeNull();
        CleanupParsing.ParseCimDateTime(null).Should().BeNull();
    }

    [Fact]
    public void On_the_real_disk_a_link_is_removed_as_a_link()
    {
        var temp = Path.Combine(Path.GetTempPath(), "cleanup-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "ClubShell");
        var outside = Path.Combine(temp, "outside");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "pending-update", "runner"));
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "precious.txt"), "keep me");
            File.WriteAllText(Path.Combine(root, "pending-update", "runner", "ClubShellAgent.exe"), "copy");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "pending-update", "runner", "link"), outside);
                File.CreateSymbolicLink(Path.Combine(root, "pending-update", "runner", "file-link"), Path.Combine(outside, "precious.txt"));
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
            {
                // Windows creates symbolic links only with the privilege (an administrator or developer mode): nothing to test.
                return;
            }

            var guard = new CleanupGuard(new PhysicalCleanupFileSystem(), [root]);

            guard.TryDeleteTree(Path.Combine(root, "pending-update", "runner")).Should().BeTrue();
            guard.TryDeleteFile(new CleanupEntry(Path.Combine(outside, "precious.txt"), false, false, 7, Now)).Should().BeFalse("outside the root");

            Directory.Exists(Path.Combine(root, "pending-update", "runner")).Should().BeFalse();
            File.ReadAllText(Path.Combine(outside, "precious.txt")).Should().Be("keep me");
            guard.BytesFreed.Should().Be(4);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private UpdateCleanup Cleanup()
    {
        var options = Substitute.For<IOptionsMonitor<AgentSettings>>();
        options.CurrentValue.Returns(_settings);
        return new UpdateCleanup(options, _applier, _fs, _tasks, new FakeClock(Now), NullLogger<UpdateCleanup>.Instance, _processes)
        {
            AgentExePath = P(AgentExe),
            CurrentPid = 100,
            AgentVersion = "1.0.34",
            ShellVersion = () => "1.0.34",
            SystemDrivePath = P("/"),
        };
    }

    private void Stage(UpdateComponent component, string version, string path) =>
        _applier.GetPendingAsync(component, Arg.Any<CancellationToken>())
            .Returns(new PendingUpdate(component, version, P(path), "00", false, Now.AddDays(-1), "1.0.34", 0));

    private static string JobJson(string package) => JsonSerializer.Serialize(new
    {
        packagePath = P(package),
        version = "1.0.35",
        logPath = P(Data + "/logs/update-agent-1.0.35.log"),
        resultPath = P(Data + "/pending-update/agent-update-result.json"),
        taskName = UpdateApplier.AgentUpdateTaskName,
    });

    /// <summary>A Unix-style test path on this platform: <c>/a/b</c> is <c>C:\a\b</c> on Windows. Idempotent.</summary>
    private static string P(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        var windows = path.Replace('/', '\\');
        return windows.StartsWith('\\') && !windows.StartsWith(@"\\", StringComparison.Ordinal) ? "C:" + windows : windows;
    }

    /// <summary>The Unix-style form of a platform path, as the tests write their expectations.</summary>
    private static string U(string path) =>
        OperatingSystem.IsWindows() && path.StartsWith("C:", StringComparison.OrdinalIgnoreCase) ? path[2..].Replace('\\', '/') : path;

    private sealed class FakeFileSystem : ICleanupFileSystem
    {
        private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

        public List<string> Deleted { get; } = [];

        public List<string> Listed { get; } = [];

        public long? Free { get; set; } = 100L * 1024 * Mb;

        public void AddFile(string path, long length, DateTimeOffset written, string? text = null)
        {
            path = P(path);
            EnsureParents(path);
            _nodes[path] = new Node(false, false, length, written, text);
        }

        public void AddDir(string path, bool link = false, bool replace = false)
        {
            path = P(path);
            EnsureParents(path);
            if (replace || !_nodes.ContainsKey(path))
            {
                _nodes[path] = new Node(true, link, 0, Now.AddDays(-1), null);
            }
        }

        public void SetText(string path, string text) => _nodes[P(path)] = _nodes[P(path)] with { Text = text };

        public bool Exists(string path) => _nodes.ContainsKey(P(path));

        public long Length(string path) => _nodes[P(path)].Length;

        public IEnumerable<string> Files(string directory) => _nodes.Where(n => !n.Value.Dir && Path.GetDirectoryName(n.Key) == P(directory)).Select(n => n.Key);

        public CleanupEntry? Stat(string path) => _nodes.TryGetValue(path, out var node) ? ToEntry(path, node) : null;

        public IReadOnlyList<CleanupEntry> List(string directory)
        {
            Listed.Add(U(directory));
            var full = Path.GetFullPath(directory);
            return [.. _nodes.Where(n => Path.GetDirectoryName(n.Key) == full).Select(n => ToEntry(n.Key, n.Value))];
        }

        public void DeleteFile(string path)
        {
            if (!_nodes.TryGetValue(path, out var node) || node.Dir)
            {
                throw new IOException("not a file");
            }

            _nodes.Remove(path);
            Deleted.Add(U(path));
        }

        public void DeleteEmptyDirectory(string path)
        {
            if (!_nodes.TryGetValue(path, out var node) || !node.Dir)
            {
                throw new IOException("not a folder");
            }

            if (!node.Link && _nodes.Keys.Any(k => Path.GetDirectoryName(k) == path))
            {
                throw new IOException("not empty");
            }

            _nodes.Remove(path);
        }

        public string? ReadAllText(string path) => _nodes.TryGetValue(path, out var node) ? node.Text : null;

        public long? FreeBytes(string path) => Free;

        private void EnsureParents(string path)
        {
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent) && Path.GetPathRoot(parent) != parent; parent = Path.GetDirectoryName(parent))
            {
                _nodes.TryAdd(parent, new Node(true, false, 0, Now.AddDays(-1), null));
            }
        }

        private static CleanupEntry ToEntry(string path, Node node) => new(path, node.Dir, node.Link, node.Length, node.Written);

        private sealed record Node(bool Dir, bool Link, long Length, DateTimeOffset Written, string? Text);
    }

    private sealed class FakeProcesses : ICleanupProcessSource
    {
        private readonly List<CleanupProcess> _list = [];

        public HashSet<int> Protected { get; } = [];

        public HashSet<int> Refuse { get; } = [];

        public List<int> Ended { get; } = [];

        public int? Kiosk { get; set; }

        public void Add(CleanupProcess process) => _list.Add(process.ImagePath is { } image ? process with { ImagePath = P(image) } : process);

        public Task<IReadOnlyList<CleanupProcess>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CleanupProcess>>(_list.ToList());

        public bool End(CleanupProcess process)
        {
            if (Refuse.Contains(process.Pid))
            {
                return false;
            }

            Ended.Add(process.Pid);
            _list.RemoveAll(p => p.Pid == process.Pid);
            return true;
        }

        public IReadOnlySet<int> ProtectedPids(IReadOnlyList<CleanupProcess> processes) => Protected;

        public int? KioskSessionId() => Kiosk;
    }

    private sealed class FakeTasks : ICleanupTaskScheduler
    {
        public HashSet<string> Existing { get; } = [];

        public List<string> Deleted { get; } = [];

        public Task<bool?> ExistsAsync(string taskName, CancellationToken cancellationToken) => Task.FromResult<bool?>(Existing.Contains(taskName));

        public Task<bool> DeleteAsync(string taskName, CancellationToken cancellationToken)
        {
            Existing.Remove(taskName);
            Deleted.Add(taskName);
            return Task.FromResult(true);
        }
    }
}
