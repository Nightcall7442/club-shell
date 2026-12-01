using System.Text.Json.Nodes;
using ClubShell.Agent.Policy;
using ClubShell.Agent.Storage;
using ClubShell.Contracts.Ipc;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-124 (SHELL_CHANGES 98): a power cut right after an Agent update zeroed what the MSI had just written —
/// <c>appsettings.json</c> (the host then threw before its logger existed and the service never started), the themes —
/// and the Agent's own <c>policies.json</c>. The Agent now runs on built-in copies and writes the shipped files back.
/// </summary>
public sealed class DamagedShippedFilesTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose()
    {
        _dir.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> Damage => new() { "zeros", "truncated" };

    private static byte[] Damaged(string kind, byte[] good) => kind == "zeros" ? new byte[good.Length] : good[..(good.Length / 2)];

    private static IEnumerable<string> Quarantined(string directory) =>
        Directory.EnumerateFiles(directory, "*" + StateFile.CorruptInfix + "*").Select(Path.GetFileName)!;

    [Theory]
    [MemberData(nameof(Damage))]
    public void A_damaged_appsettings_json_is_skipped_and_the_built_in_defaults_apply(string kind)
    {
        var builtIn = ShippedFiles.ReadResource(ShippedFiles.AppSettingsResource)!;
        File.WriteAllBytes(Path.Combine(_dir.Root, "appsettings.json"), Damaged(kind, builtIn));
        var builder = new ConfigurationBuilder().SetBasePath(_dir.Root).AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);

        AppSettingsFallback.Apply(builder);
        var configuration = builder.Build();

        configuration["Serilog:MinimumLevel:Default"].Should().Be("Information");
        configuration["ClubShell:Dev"].Should().Be("False");
    }

    [Fact]
    public void Without_the_fallback_a_zeroed_appsettings_json_stops_the_host()
    {
        // The 1.0.33 failure, kept as the reason for the fallback.
        File.WriteAllBytes(Path.Combine(_dir.Root, "appsettings.json"), new byte[210]);
        var build = () => new ConfigurationBuilder().SetBasePath(_dir.Root).AddJsonFile("appsettings.json", optional: true).Build();
        build.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void A_good_appsettings_json_still_overrides_the_built_in_defaults()
    {
        File.WriteAllText(Path.Combine(_dir.Root, "appsettings.json"), "{ \"Serilog\": { \"MinimumLevel\": { \"Default\": \"Debug\" } } }");
        var builder = new ConfigurationBuilder().SetBasePath(_dir.Root).AddJsonFile("appsettings.json", optional: true);
        AppSettingsFallback.Apply(builder);
        builder.Build()["Serilog:MinimumLevel:Default"].Should().Be("Debug");
    }

    [Theory]
    [MemberData(nameof(Damage))]
    public void Damaged_themes_and_shipped_configs_are_written_back_from_the_built_in_copies(string kind)
    {
        var settings = new AgentSettings();
        settings.Paths.ProgramData = _dir.Sub("data");
        var themes = settings.ThemesDir;
        Directory.CreateDirectory(themes);
        var neon = ShippedFiles.ReadResource("config/themes/neon.json")!;
        File.WriteAllBytes(Path.Combine(themes, "default.json"), Damaged(kind, ShippedFiles.ReadResource("config/themes/default.json")!));
        File.WriteAllBytes(Path.Combine(themes, "neon.json"), Damaged(kind, neon));
        File.WriteAllText(Path.Combine(themes, "club.json"), "{ \"name\": \"club\" }");
        var agent = _dir.Sub("Agent");
        Directory.CreateDirectory(Path.Combine(agent, "config"));
        File.WriteAllBytes(Path.Combine(agent, "appsettings.json"), Damaged(kind, ShippedFiles.ReadResource("appsettings.json")!));
        File.WriteAllBytes(Path.Combine(agent, "config", "agent.default.json"), Damaged(kind, ShippedFiles.ReadResource("config/agent.default.json")!));
        File.WriteAllText(Path.Combine(agent, "config", "shell.default.json"), "{ \"theme\": \"neon\" }");

        var restored = new ShippedFiles(TestSupport.Monitor(settings), NullLogger<ShippedFiles>.Instance) { AgentDirectory = agent }.Repair();

        restored.Select(Path.GetFileName).Should().BeEquivalentTo("default.json", "neon.json", "light.json", "appsettings.json", "agent.default.json");
        File.ReadAllBytes(Path.Combine(themes, "neon.json")).Should().Equal(neon);
        File.Exists(Path.Combine(themes, "light.json")).Should().BeTrue("a missing built-in theme is written too");
        File.ReadAllText(Path.Combine(themes, "club.json")).Should().Contain("club", "a club's own theme is left alone");
        File.ReadAllText(Path.Combine(agent, "config", "shell.default.json")).Should().Contain("neon", "a good file is never replaced");
        File.Exists(Path.Combine(agent, "config", "games.example.json")).Should().BeFalse("only files the MSI installed are written back");
        Quarantined(themes).Should().HaveCount(2);
        Quarantined(agent).Should().ContainSingle();
    }

    [Fact]
    public void The_built_in_themes_are_the_shipped_ones()
    {
        ShippedFiles.BuiltInThemes().Should().Equal("default", "light", "neon");
        foreach (var theme in ShippedFiles.BuiltInThemes())
        {
            ShippedFiles.IsUsableJson(ShippedFiles.ReadResource($"config/themes/{theme}.json")).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("zeros")]
    [InlineData("empty")]
    public async Task A_zeroed_policy_cache_and_shipped_policy_fall_back_to_the_built_in_policy(string kind)
    {
        var cache = Path.Combine(_dir.Root, "policies.json");
        var shipped = Path.Combine(_dir.Root, "policies.example.json");
        await File.WriteAllBytesAsync(cache, kind == "zeros" ? new byte[1439] : []);
        await File.WriteAllBytesAsync(shipped, new byte[2048]);
        var server = Substitute.For<IServerClient>();
        using var store = new PolicyStore(server, TestSupport.Monitor(new AgentSettings()), NullLogger<PolicyStore>.Instance, cachePath: cache, shippedDefaultsPath: shipped);

        var (policy, source) = await store.LoadAsync(force: false, CancellationToken.None);

        source.Should().Be(PolicySource.File);
        PolicyStore.Validate(policy).Should().BeEmpty();
        File.Exists(cache).Should().BeFalse("the Agent's own cache is moved aside");
        Quarantined(_dir.Root).Should().ContainSingle().Which.Should().StartWith("policies.json.corrupt-");
        File.Exists(shipped).Should().BeTrue("the MSI's file is only skipped");
    }

    [Fact]
    public void The_built_in_policy_is_the_shipped_example()
    {
        var shipped = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "config", "policies.example.json")));
        JsonNode.DeepEquals(JsonNode.Parse(ShippedFiles.ReadResource(PolicyStore.EmbeddedDefaultsResource)!), shipped).Should().BeTrue();
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ClubShell.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("ClubShell.sln not found");
    }
}
