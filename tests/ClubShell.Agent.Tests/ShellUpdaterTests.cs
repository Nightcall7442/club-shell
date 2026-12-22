using System.IO.Compression;
using ClubShell.Agent.Updates;
using ClubShell.Agent.Users;
using ClubShell.Contracts.Commands;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Security;
using ClubShell.Core.Updates;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>A Shell update that fails, however it fails, leaves the previous Shell; its backup outlives an unfinished apply.</summary>
public sealed class ShellUpdaterTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly IProcessStarter _installer = Substitute.For<IProcessStarter>();
    private readonly IShellRelauncher _relauncher = Substitute.For<IShellRelauncher>();
    private readonly UpdateApplier _applier;
    private readonly ShellUpdater _updater;
    private readonly string _exe;

    public ShellUpdaterTests()
    {
        _exe = _dir.File("Shell/clubshell-shell.exe", "old");
        var settings = new AgentSettings();
        settings.Paths.ProgramData = _dir.Sub("data");
        settings.Shell.ExePath = _exe;
        var monitor = TestSupport.Monitor(settings);
        var clock = new SystemClock();
        _applier = new UpdateApplier(monitor, _installer, clock, NullLogger<UpdateApplier>.Instance);
        _updater = new ShellUpdater(_applier, _relauncher, Substitute.For<IUpdateEventSink>(), monitor, clock, NullLogger<ShellUpdater>.Instance);
    }

    public void Dispose()
    {
        _applier.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task An_installer_that_hangs_is_a_failed_update_and_the_old_shell_comes_back()
    {
        await StageAsync("2.0.0", _dir.File("shell.msi", "msi"));
        Installs(() =>
        {
            File.WriteAllText(_exe, "half");
            throw new TimeoutException("msiexec.exe did not exit");
        });

        await FluentActions.Awaiting(() => _updater.ApplyAsync(CancellationToken.None)).Should().ThrowAsync<UpdateException>();

        File.ReadAllText(_exe).Should().Be("old");
        (await _applier.IsMarkedFailedAsync(UpdateComponent.Shell, "2.0.0", CancellationToken.None)).Should().BeTrue();
        (await _applier.GetPendingAsync(UpdateComponent.Shell, CancellationToken.None)).Should().BeNull();
        (await _applier.GetRollbackMarkerAsync(UpdateComponent.Shell, CancellationToken.None)).Should().BeNull();
        await _relauncher.Received(1).RelaunchAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_apply_cut_off_keeps_the_backup_through_the_next_apply_and_rolls_back()
    {
        await StageAsync("2.0.0", _dir.File("shell.msi", "msi"));
        using var stop = new CancellationTokenSource();
        Installs(() =>
        {
            File.WriteAllText(_exe, "half");
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        await FluentActions.Awaiting(() => _updater.ApplyAsync(stop.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await _applier.GetRollbackMarkerAsync(UpdateComponent.Shell, CancellationToken.None)).Should().NotBeNull();

        // Tried again before the Agent restarted: "half" must not become the backup.
        Installs(() => throw new IOException("in use"));
        await FluentActions.Awaiting(() => _updater.ApplyAsync(CancellationToken.None)).Should().ThrowAsync<UpdateException>();

        File.ReadAllText(_exe).Should().Be("old");
        _updater.BackupVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_zip_is_applied_over_the_shell_and_a_broken_one_does_not_touch_it()
    {
        string broken = _dir.File("broken.zip");
        File.WriteAllBytes(broken, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4]);
        await StageAsync("2.0.0", broken);
        await FluentActions.Awaiting(() => _updater.ApplyAsync(CancellationToken.None)).Should().ThrowAsync<UpdateException>();
        File.ReadAllText(_exe).Should().Be("old");

        string good = Path.Combine(_dir.Root, "good.zip");
        using (ZipArchive zip = ZipFile.Open(good, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("clubshell-shell.exe").Open()))
        {
            writer.Write("new");
        }

        await StageAsync("2.0.1", good);
        (await _updater.ApplyAsync(CancellationToken.None)).Scheduled.Should().BeTrue();

        File.ReadAllText(_exe).Should().Be("new");
        (await _applier.GetRollbackMarkerAsync(UpdateComponent.Shell, CancellationToken.None)).Should().BeNull();
        Directory.EnumerateDirectories(Path.GetDirectoryName(_updater.BackupDirectory)!).Should().Equal(_updater.BackupDirectory);
    }

    private void Installs(Func<ProcessResult> install) =>
        _installer.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(_ => install());

    private async Task StageAsync(string version, string package) =>
        await _applier.StageAsync(await ManifestAsync(version, package), package, "1.0.0", CancellationToken.None);

    private static async Task<UpdateManifest> ManifestAsync(string version, string package) =>
        new(UpdateChannel.Stable, UpdateComponent.Shell, version, "https://club.test/shell", await Signing.Sha256FileAsync(package, CancellationToken.None), new FileInfo(package).Length, "", "", false, DateTimeOffset.UnixEpoch);
}
