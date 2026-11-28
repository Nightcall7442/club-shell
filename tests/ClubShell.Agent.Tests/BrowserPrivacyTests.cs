using System.Text.Json;
using ClubShell.Agent.Policy;
using ClubShell.Contracts.Pcs;
using ClubShell.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>D-112: browsers always private — the policy writer (over an in-memory registry), the launch switch and the setting.</summary>
public sealed class BrowserPrivacyTests
{
    private const string Chrome = BrowserPolicyWriter.ChromeKey;
    private const string Edge = BrowserPolicyWriter.EdgeKey;

    /// <summary>HKLM in memory: key → (name → value), keys compared case-insensitively like the registry.</summary>
    private sealed class MemoryStore : IPolicyValueStore
    {
        public Dictionary<string, Dictionary<string, PolicyValue>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public PolicyValue? Get(string key, string name) =>
            Keys.TryGetValue(key, out var values) && values.TryGetValue(name, out var v) ? v : null;

        public IReadOnlyList<string> Names(string key) => Keys.TryGetValue(key, out var values) ? values.Keys.ToList() : [];

        public void Set(string key, string name, PolicyValue value)
        {
            if (!Keys.TryGetValue(key, out var values))
            {
                values = new Dictionary<string, PolicyValue>(StringComparer.OrdinalIgnoreCase);
                Keys[key] = values;
            }

            values[name] = value;
        }

        public void Delete(string key, string name)
        {
            if (Keys.TryGetValue(key, out var values))
            {
                values.Remove(name);
            }
        }

        public bool DeleteKeyIfEmpty(string key)
        {
            bool hasChildren = Keys.Keys.Any(k => k.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase));
            if (!Keys.TryGetValue(key, out var values) || values.Count > 0 || hasChildren)
            {
                return false;
            }

            Keys.Remove(key);
            return true;
        }

        /// <summary>A key that exists but is empty, as SOFTWARE\Policies\Google is when only Chrome lives under it.</summary>
        public void Touch(string key) => Keys.TryAdd(key, new Dictionary<string, PolicyValue>(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void On_forces_incognito_in_chrome_edge_and_yandex_and_the_profile_lockdown_around_it()
    {
        var store = new MemoryStore();
        var writer = new BrowserPolicyWriter(store);

        BrowserPolicyResult result = writer.Apply(enabled: true);

        result.Written.Should().Be(BrowserPolicyWriter.Rules.Count);
        store.Get(Chrome, "IncognitoModeAvailability").Should().Be(PolicyValue.Dword(2));
        store.Get(Edge, "InPrivateModeAvailability").Should().Be(PolicyValue.Dword(2));
        store.Get(BrowserPolicyWriter.YandexKey, "IncognitoModeAvailability").Should().Be(PolicyValue.Dword(2));
        store.Get(Chrome, "BrowserSignin").Should().Be(PolicyValue.Dword(0));
        store.Get(Chrome, "SyncDisabled").Should().Be(PolicyValue.Dword(1));
        store.Get(Chrome, "PasswordManagerEnabled").Should().Be(PolicyValue.Dword(0));
        store.Get(Chrome, "BrowserAddPersonEnabled").Should().Be(PolicyValue.Dword(0));
        store.Get(Chrome, "ForceEphemeralProfiles").Should().Be(PolicyValue.Dword(1));

        // A second round (the periodic check) finds everything in place and writes nothing.
        writer.Apply(enabled: true).Should().Be(new BrowserPolicyResult(0, 0, 0));
    }

    [Fact]
    public void A_value_someone_removed_or_changed_is_written_back_on_the_next_check()
    {
        var store = new MemoryStore();
        var writer = new BrowserPolicyWriter(store);
        writer.Apply(enabled: true);

        store.Delete(Chrome, "IncognitoModeAvailability");
        store.Set(Edge, "InPrivateModeAvailability", PolicyValue.Dword(0));

        writer.Apply(enabled: true).Written.Should().Be(2);
        store.Get(Chrome, "IncognitoModeAvailability").Should().Be(PolicyValue.Dword(2));
        store.Get(Edge, "InPrivateModeAvailability").Should().Be(PolicyValue.Dword(2));
    }

    [Fact]
    public void Off_removes_only_what_the_agent_wrote_and_gives_back_what_was_there_before()
    {
        var store = new MemoryStore();
        // The club's own values from before ClubShell: one the Agent overrides, one that already holds what it wants,
        // and an unrelated Chrome policy.
        store.Set(Chrome, "PasswordManagerEnabled", PolicyValue.Dword(1));
        store.Set(Chrome, "SyncDisabled", PolicyValue.Dword(1));
        store.Set(Chrome, "HomepageLocation", new PolicyValue(PolicyValueKind.String, Text: "https://club.example.uz"));
        var writer = new BrowserPolicyWriter(store);
        writer.Apply(enabled: true);
        store.Get(Chrome, "PasswordManagerEnabled").Should().Be(PolicyValue.Dword(0));
        // Someone edits one of the Agent's values afterwards: it is theirs now.
        store.Set(Edge, "BrowserSignin", PolicyValue.Dword(1));

        BrowserPolicyResult result = writer.Apply(enabled: false);

        store.Get(Chrome, "IncognitoModeAvailability").Should().BeNull();
        store.Get(Chrome, "PasswordManagerEnabled").Should().Be(PolicyValue.Dword(1), "the value from before the Agent comes back");
        store.Get(Chrome, "SyncDisabled").Should().Be(PolicyValue.Dword(1), "it was the club's before the Agent: not the Agent's to remove");
        store.Get(Chrome, "HomepageLocation")!.Text.Should().Be("https://club.example.uz");
        store.Get(Edge, "BrowserSignin").Should().Be(PolicyValue.Dword(1), "changed after the Agent: left alone");
        result.Left.Should().Be(1);
        result.Restored.Should().Be(BrowserPolicyWriter.Rules.Count - 2);
        store.Names(BrowserPolicyWriter.LedgerKey).Should().BeEmpty();
        store.Keys.Should().NotContainKey(BrowserPolicyWriter.LedgerKey);
        store.Names(Edge).Should().Equal(["BrowserSignin"], "the one value that is someone else's stays");
        store.Keys.Should().NotContainKey(BrowserPolicyWriter.YandexKey, "an emptied policy key goes");
        store.Keys.Should().ContainKey(Chrome, "the club's own values are still in it");

        // Off again: nothing to do.
        writer.Apply(enabled: false).Should().Be(new BrowserPolicyResult(0, 0, 0));
    }

    [Fact]
    public void Off_deletes_the_empty_vendor_key_above_the_browser_key_but_never_Policies()
    {
        var store = new MemoryStore();
        store.Touch(@"SOFTWARE\Policies");
        store.Touch(@"SOFTWARE\Policies\Google");
        var writer = new BrowserPolicyWriter(store, [new BrowserPolicyRule("Chrome", Chrome, "IncognitoModeAvailability", 2)]);
        writer.Apply(enabled: true);

        writer.Apply(enabled: false).Restored.Should().Be(1);

        store.Keys.Should().NotContainKey(Chrome).And.NotContainKey(@"SOFTWARE\Policies\Google");
        store.Keys.Should().ContainKey(@"SOFTWARE\Policies");
    }

    [Fact]
    public void A_rule_a_newer_build_dropped_is_given_back_while_the_switch_stays_on()
    {
        var store = new MemoryStore();
        new BrowserPolicyWriter(store).Apply(enabled: true);
        var fewer = BrowserPolicyWriter.Rules.Where(r => r.Name != "BrowserGuestModeEnabled").ToList();

        BrowserPolicyResult result = new BrowserPolicyWriter(store, fewer).Apply(enabled: true);

        result.Restored.Should().Be(2, "Chrome's and Edge's guest-mode values");
        store.Get(Chrome, "BrowserGuestModeEnabled").Should().BeNull();
        store.Get(Chrome, "IncognitoModeAvailability").Should().Be(PolicyValue.Dword(2));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", null, "--incognito")]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\CHROME.EXE", "https://club.example.uz", "--incognito https://club.example.uz")]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "--incognito https://x.uz", "--incognito https://x.uz")]
    [InlineData(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "", "--inprivate")]
    [InlineData(@"C:\Users\kiosk\AppData\Local\Yandex\YandexBrowser\Application\browser.exe", null, "--incognito")]
    [InlineData(@"C:\Tools\browser.exe", "-x", "-x")]
    [InlineData(@"C:\Program Files\Discord\Discord.exe", null, null)]
    [InlineData("", "a", "a")]
    public void A_browser_from_the_catalogue_opens_a_private_window(string exe, string? args, string? expected) =>
        BrowserLaunchArgs.WithPrivateWindow(exe, args).Should().Be(expected);

    [Fact]
    public void The_switch_is_on_by_default_and_the_server_config_can_turn_it_off()
    {
        var local = new AgentSettings();
        local.Games.Browser.Incognito.Should().BeTrue();
        local.Games.Browser.VerifyIntervalSec.Should().Be(300);

        using var games = JsonDocument.Parse("""{"accountPool":{"enabled":false},"browser":{"incognito":false}}""");
        var config = new AgentServerConfig(1, "", "", 1, Games: games.RootElement.Clone());
        var merged = SettingsJson.ToNode(local);
        SettingsJson.Merge(merged, SettingsJson.FromServerConfig(config));
        AgentSettings effective = SettingsJson.FromNode(merged);

        effective.Games.Browser.Incognito.Should().BeFalse();
        effective.Games.Browser.VerifyIntervalSec.Should().Be(300, "a partial section keeps the local values");

        // agent.json as shipped says the same as the code.
        string shipped = File.ReadAllText(Path.Combine(RepoRoot(), "config", "agent.default.json"));
        using var doc = JsonDocument.Parse(shipped);
        JsonElement browser = doc.RootElement.GetProperty("games").GetProperty("browser");
        browser.GetProperty("incognito").GetBoolean().Should().BeTrue();
        browser.GetProperty("verifyIntervalSec").GetInt32().Should().Be(300);
    }

    [Fact]
    public void The_service_follows_the_switch()
    {
        var settings = new AgentSettings();
        var store = new MemoryStore();
        using var service = new BrowserPrivacyService(store, TestSupport.Monitor(settings), NullLogger<BrowserPrivacyService>.Instance);

        service.ApplyNow()!.Written.Should().Be(BrowserPolicyWriter.Rules.Count);
        service.Enabled.Should().BeTrue();

        settings.Games.Browser.Incognito = false;
        service.ApplyNow()!.Restored.Should().Be(BrowserPolicyWriter.Rules.Count);
        service.Enabled.Should().BeFalse();
        store.Keys.Should().BeEmpty();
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

        throw new InvalidOperationException("repository root not found");
    }
}
