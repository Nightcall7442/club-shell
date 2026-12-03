using System.Text.Json;
using System.Text.Json.Nodes;
using ClubShell.Contracts.Commands;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using ClubShell.Core.Updates;
using ClubShell.Core.Updates.Cleanup;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Tests;

/// <summary>
/// D-124 (SHELL_CHANGES 98): a power cut during or right after an Agent update left <c>appsettings.json</c>,
/// <c>policies.json</c>, <c>crash-history.json</c>, <c>pending-update\shell.json</c> and the themes as zero bytes of the
/// right length, and the service never started again. Writes now go through a flushed temporary file, and every reader
/// moves a damaged file aside and carries on.
/// </summary>
public sealed class DamagedStateFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("clubshell-damaged-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>What a power cut leaves (NTFS kept the length, not the data), what a crash mid-write leaves, and an empty file.</summary>
    public static TheoryData<string> Damage => new() { "zeros", "truncated", "empty" };

    private static byte[] Damaged(string kind, string good) => kind switch
    {
        "zeros" => new byte[good.Length],
        "truncated" => System.Text.Encoding.UTF8.GetBytes(good[..(good.Length / 2)]),
        _ => [],
    };

    private string[] Quarantined(string path) =>
        Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + StateFile.CorruptInfix + "*");

    // ---- AtomicFile ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Atomic_writes_replace_the_file_and_leave_no_temporary_file()
    {
        var path = Path.Combine(_root, "sub", "state.json");
        AtomicFile.WriteAllText(path, "{\"v\":1}");
        await AtomicFile.WriteAllBytesAsync(path, "{\"v\":2}"u8.ToArray());
        File.ReadAllText(path).Should().Be("{\"v\":2}");
        await AtomicFile.WriteAllLinesAsync(path, ["a", "b"]);
        File.ReadAllLines(path).Should().Equal("a", "b");
        AtomicFile.Copy(path, path + ".copy");
        File.ReadAllText(path + ".copy").Should().Be(File.ReadAllText(path));
        Directory.GetFiles(Path.GetDirectoryName(path)!).Should().HaveCount(2, "no temporary file is left behind");
        AtomicFile.Flush(path).Should().BeTrue();
    }

    [Fact]
    public void Atomic_text_has_no_byte_order_mark_unless_the_encoding_asks()
    {
        var path = Path.Combine(_root, "a.txt");
        AtomicFile.WriteAllText(path, "x");
        File.ReadAllBytes(path).Should().Equal((byte)'x');
        AtomicFile.WriteAllText(path, "x", System.Text.Encoding.Unicode);
        File.ReadAllBytes(path).Should().Equal(0xFF, 0xFE, (byte)'x', 0);
    }

    // ---- StateFile ----------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Damage))]
    public void A_damaged_state_file_is_moved_aside_and_reads_as_empty(string kind)
    {
        var path = Path.Combine(_root, "crash-history.json");
        File.WriteAllBytes(path, Damaged(kind, "[{\"at\":\"2026-11-27T22:18:00Z\",\"exitCode\":1}]"));

        StateFile.ReadJson<List<JsonObject>>(path).Should().BeNull();

        File.Exists(path).Should().BeFalse();
        Quarantined(path).Should().ContainSingle();
    }

    [Fact]
    public void A_missing_file_is_not_damage_and_a_good_one_is_read()
    {
        var path = Path.Combine(_root, "policies.json");
        StateFile.ReadJson<JsonObject>(path).Should().BeNull();
        File.WriteAllText(path, "{\"version\":3}");
        StateFile.ReadJson<JsonObject>(path)!["version"]!.GetValue<int>().Should().Be(3);
        Quarantined(path).Should().BeEmpty();
    }

    [Fact]
    public void Only_the_newest_quarantined_copies_are_kept()
    {
        var path = Path.Combine(_root, "index.json");
        for (var i = 0; i < 6; i++)
        {
            File.WriteAllBytes(path, new byte[10]);
            StateFile.Quarantine(path, "test", now: new DateTimeOffset(2026, 12, 1, 10, i, 0, TimeSpan.Zero)).Should().NotBeNull();
        }

        Quarantined(path).Select(Path.GetFileName).Should().BeEquivalentTo(
            "index.json.corrupt-20261201T100500Z", "index.json.corrupt-20261201T100400Z", "index.json.corrupt-20261201T100300Z");
    }

    [Fact]
    public void Binary_files_are_damaged_only_when_empty_or_zero_or_unreadable()
    {
        var path = Path.Combine(_root, "club.key");
        File.WriteAllBytes(path, [1, 0, 2, 0]);
        StateFile.ReadBinary(path, static b => b.Length).Should().Be(4, "ciphertext may hold NUL bytes");
        File.WriteAllBytes(path, new byte[64]);
        StateFile.ReadBinary(path, static b => b.Length).Should().Be(0);
        Quarantined(path).Should().ContainSingle();
    }

    [Fact]
    public void Damage_detection()
    {
        StateFile.LooksDamaged(new byte[210]).Should().BeTrue();
        StateFile.LooksDamaged([]).Should().BeTrue();
        StateFile.LooksDamaged(" \r\n"u8).Should().BeTrue();
        StateFile.LooksDamaged("{\"a\":1}\0\0"u8).Should().BeTrue();
        StateFile.LooksDamaged("{\"a\":1}"u8).Should().BeFalse();
    }

    // ---- agent.json / agent.default.json --------------------------------------------------------------------------------

    private SettingsLoaderOptions LoaderOptions(string? defaults = null) => new()
    {
        ConfigPath = Path.Combine(_root, "agent.json"),
        DefaultsPath = defaults ?? Path.Combine(_root, "missing.default.json"),
        Watch = false,
        EnvironmentOverride = new Dictionary<string, string?>(),
    };

    private string AgentJson(string baseUrl) => new JsonObject
    {
        ["server"] = new JsonObject { ["baseUrl"] = baseUrl },
        ["paths"] = new JsonObject { ["programData"] = _root },
    }.ToJsonString();

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task A_damaged_agent_json_comes_back_from_its_last_good_copy(string kind)
    {
        var options = LoaderOptions();
        await File.WriteAllTextAsync(options.ConfigPath, AgentJson("https://club.test/api/v1"));
        using (var first = new SettingsLoader(options))
        {
            (await first.LoadAsync(CancellationToken.None)).Server.BaseUrl.Should().Be("https://club.test/api/v1");
        }

        File.Exists(options.ConfigPath + SettingsLoader.LastGoodSuffix).Should().BeTrue();
        await File.WriteAllBytesAsync(options.ConfigPath, Damaged(kind, File.ReadAllText(options.ConfigPath)));

        using var loader = new SettingsLoader(options);
        var settings = await loader.LoadAsync(CancellationToken.None);

        settings.Server.BaseUrl.Should().Be("https://club.test/api/v1", "the club's server address survives the power cut");
        Quarantined(options.ConfigPath).Should().ContainSingle();
        JsonNode.Parse(File.ReadAllText(options.ConfigPath))!["server"]!["baseUrl"]!.GetValue<string>().Should().Be("https://club.test/api/v1");
    }

    [Fact]
    public async Task A_zeroed_agent_json_without_a_last_good_copy_is_recreated_from_the_defaults()
    {
        var options = LoaderOptions();
        await File.WriteAllBytesAsync(options.ConfigPath, new byte[300]);

        using var loader = new SettingsLoader(options);
        var settings = await loader.LoadAsync(CancellationToken.None);

        settings.Should().NotBeNull();
        Quarantined(options.ConfigPath).Should().ContainSingle();
        JsonNode.Parse(File.ReadAllText(options.ConfigPath)).Should().BeOfType<JsonObject>();
    }

    [Fact]
    public async Task A_syntax_error_on_a_reload_keeps_the_previous_settings_and_the_file()
    {
        var options = LoaderOptions();
        await File.WriteAllTextAsync(options.ConfigPath, AgentJson("https://club.test/api/v1"));
        using var loader = new SettingsLoader(options);
        await loader.LoadAsync(CancellationToken.None);

        await File.WriteAllTextAsync(options.ConfigPath, "{ \"server\": ");
        var reload = () => loader.ReloadAsync(CancellationToken.None);

        await reload.Should().ThrowAsync<Exception>();
        loader.Current.Server.BaseUrl.Should().Be("https://club.test/api/v1");
        File.ReadAllText(options.ConfigPath).Should().Be("{ \"server\": ", "an administrator may still be editing it");
    }

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task Damaged_shipped_defaults_fall_back_to_the_built_in_copy(string kind)
    {
        var defaults = Path.Combine(_root, "agent.default.json");
        var shipped = File.ReadAllText(Path.Combine(RepoRoot(), "config", "agent.default.json"));
        await File.WriteAllBytesAsync(defaults, Damaged(kind, shipped));
        var options = LoaderOptions(defaults);
        options.CreateConfigIfMissing = false;
        await File.WriteAllTextAsync(options.ConfigPath, new JsonObject { ["paths"] = new JsonObject { ["programData"] = _root } }.ToJsonString());

        using var loader = new SettingsLoader(options);
        var settings = await loader.LoadAsync(CancellationToken.None);

        var embedded = SettingsLoader.EmbeddedDefaults()!;
        settings.Server.BaseUrl.Should().Be(embedded["server"]!["baseUrl"]!.GetValue<string>());
        File.Exists(defaults).Should().BeTrue("the MSI's file is not moved, only skipped");
    }

    [Fact]
    public void The_built_in_defaults_are_the_shipped_file()
    {
        var shipped = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "config", "agent.default.json")));
        JsonNode.DeepEquals(SettingsLoader.EmbeddedDefaults(), shipped).Should().BeTrue();
    }

    // ---- Update state ------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task A_damaged_pending_update_file_is_moved_aside(string kind)
    {
        using var applier = Applier(out var settings);
        var pending = Path.Combine(settings.PendingUpdateDir, "shell.json");
        Directory.CreateDirectory(settings.PendingUpdateDir);
        await File.WriteAllBytesAsync(pending, Damaged(kind, "{\"component\":\"shell\",\"version\":\"1.0.34\"}"));

        (await applier.GetPendingAsync(UpdateComponent.Shell, CancellationToken.None)).Should().BeNull();
        Quarantined(pending).Should().ContainSingle();
    }

    [Fact]
    public void A_staged_agent_msi_takes_its_release_name()
    {
        var manifest = new UpdateManifest(UpdateChannel.Stable, UpdateComponent.Agent, "1.0.35-beta.1", "/beta/ClubShell-1.0.35-beta.1.msi", "00", 3, "sig", "", false, DateTimeOffset.UtcNow);
        UpdateApplier.StagedFileName(manifest, "/x/agent-1.0.35-beta.1.msi").Should().Be("ClubShell-1.0.35-beta.1.msi");
        UpdateApplier.StagedFileName(manifest, "/x/agent-1.0.35-beta.1.exe").Should().Be("ClubShellSetup-1.0.35-beta.1.exe");
        UpdateApplier.StagedFileName(manifest with { Component = UpdateComponent.Shell }, "/x/shell-1.0.35.zip").Should().Be("shell-1.0.35.zip");

        UpdateCleanup.TryParsePackage("/p/agent/ClubShell-1.0.35.msi", out var component, out var version, out _).Should().BeTrue();
        component.Should().Be(UpdateComponent.Agent);
        version.ToString().Should().Be("1.0.35");
    }

    [Fact]
    public async Task An_update_is_in_flight_until_the_new_version_confirms_it()
    {
        using var applier = Applier(out _);
        applier.Describe().Should().BeNull();
        var manifest = new UpdateManifest(UpdateChannel.Stable, UpdateComponent.Shell, "1.0.34", "/stable/shell-1.0.34.zip", "00", 3, "sig", "", false, DateTimeOffset.UtcNow);
        var package = Path.Combine(_root, "shell-1.0.34.zip");
        File.WriteAllText(package, "zip");
        await applier.StageAsync(manifest, package, "1.0.33", CancellationToken.None);
        AtomicFile.WriteAllText(Path.Combine(applier.PendingDirectory, "rollback-agent.json"), "{}");

        applier.Describe().Should().Contain("agent");

        File.Delete(Path.Combine(applier.PendingDirectory, "rollback-agent.json"));
        applier.Describe().Should().BeNull();
        AgentUpdateRunner.WriteJob(applier.AgentJobPath, new AgentUpdateJob(package, "1.0.34", "log", applier.AgentResultPath));
        applier.Describe().Should().Contain("runner");
    }

    // ---- AgentUpdateRunner: the installed files after the install --------------------------------------------------------

    [Fact]
    public async Task Installed_files_damaged_after_the_install_get_one_repair()
    {
        var processes = Substitute.For<IProcessStarter>();
        processes.RunAsync(default!, default!, default, default).ReturnsForAnyArgs(new ProcessResult(0, "", ""));
        var files = Substitute.For<IInstalledFiles>();
        files.FindDamaged().Returns(["C:/Program Files/ClubShell/Agent/appsettings.json"], Array.Empty<string>());
        var package = Path.Combine(_root, "ClubShell-1.0.34.msi");
        File.WriteAllText(package, "msi");
        var job = new AgentUpdateJob(package, "1.0.34", Path.Combine(_root, "update.log"), Path.Combine(_root, "result.json"), InstalledDirectories: [_root]);
        var runner = new AgentUpdateRunner(new StoppedService(), processes, delay: (_, _) => Task.CompletedTask, installedFiles: _ => files) { InitialDelay = TimeSpan.Zero };

        var result = await runner.RunAsync(job, CancellationToken.None);

        result.Succeeded.Should().BeTrue();
        result.Error.Should().BeNull();
        files.Received(2).Flush();
        await processes.Received(1).RunAsync("msiexec.exe", Arg.Is<IReadOnlyList<string>>(a => a[0] == "/fvamus" && a[1] == package), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Installed_files_still_damaged_after_the_repair_are_reported()
    {
        var processes = Substitute.For<IProcessStarter>();
        processes.RunAsync(default!, default!, default, default).ReturnsForAnyArgs(new ProcessResult(0, "", ""));
        var files = Substitute.For<IInstalledFiles>();
        files.FindDamaged().Returns(["appsettings.json"]);
        var package = Path.Combine(_root, "ClubShell-1.0.34.msi");
        File.WriteAllText(package, "msi");
        var job = new AgentUpdateJob(package, "1.0.34", Path.Combine(_root, "update.log"), Path.Combine(_root, "result.json"));
        var runner = new AgentUpdateRunner(new StoppedService(), processes, delay: (_, _) => Task.CompletedTask, installedFiles: _ => files) { InitialDelay = TimeSpan.Zero };

        var result = await runner.RunAsync(job, CancellationToken.None);

        result.Error.Should().Contain("appsettings.json").And.Contain("repair");
        result.ServiceRunning.Should().BeTrue("the service is started whatever happened");
    }

    [Fact]
    public void The_installed_files_check_finds_zeroed_and_truncated_files()
    {
        var agent = Directory.CreateDirectory(Path.Combine(_root, "Agent", "config")).Parent!.FullName;
        File.WriteAllBytes(Path.Combine(agent, "appsettings.json"), new byte[210]);
        File.WriteAllText(Path.Combine(agent, "config", "agent.default.json"), "{ \"version\": 1, \"server\": {");
        File.WriteAllText(Path.Combine(agent, "config", "shell.default.json"), "{ // comment\n \"a\": 1, }");
        File.WriteAllBytes(Path.Combine(agent, "update-public.pem"), new byte[451]);
        File.WriteAllBytes(Path.Combine(agent, "ClubShellAgent.exe"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(agent, "e_sqlite3.dll"), "MZ\x90\0"u8.ToArray());
        File.WriteAllBytes(Path.Combine(agent, "appsettings.json.corrupt-20261201T000000Z"), new byte[10]);

        var check = new InstalledFiles([agent, Path.Combine(_root, "missing")]);

        check.FindDamaged().Select(Path.GetFileName).Should().BeEquivalentTo("appsettings.json", "agent.default.json", "update-public.pem", "ClubShellAgent.exe");
        check.Flush().Should().Be(6);
    }

    private UpdateApplier Applier(out AgentSettings settings)
    {
        settings = new AgentSettings();
        settings.Paths.ProgramData = Path.Combine(_root, "data");
        var options = Substitute.For<IOptionsMonitor<AgentSettings>>();
        options.CurrentValue.Returns(settings);
        return new UpdateApplier(options, Substitute.For<IProcessStarter>(), new FakeClock(DateTimeOffset.UtcNow), NullLogger<UpdateApplier>.Instance);
    }

    internal static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ClubShell.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("ClubShell.sln not found above " + AppContext.BaseDirectory);
    }

    /// <summary>A service that is stopped and starts on request.</summary>
    private sealed class StoppedService : IAgentServiceControl
    {
        private AgentServiceState _state = AgentServiceState.Stopped;

        public AgentServiceState Query() => _state;

        public void RequestStop() => _state = AgentServiceState.Stopped;

        public void RequestStart() => _state = AgentServiceState.Running;

        public bool Kill() => false;

        public void EnsureAutoStart()
        {
        }

        public bool Register() => true;
    }
}
