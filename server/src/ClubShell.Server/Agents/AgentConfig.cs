using System.Text.Json;
using ClubShell.Contracts.Pcs;
using ClubShell.Server.Infrastructure;

namespace ClubShell.Server.Agents;

/// <summary><c>Agents:*</c> (DESIGN §2.5).</summary>
public sealed class AgentOptions
{
    /// <summary>→ <c>AgentServerConfig.session.heartbeatSec</c>.</summary>
    public int HeartbeatSec { get; set; } = 30;

    /// <summary>No live socket and no heartbeat for this long → <c>offline</c> (§6.6).</summary>
    public int OfflineAfterSec { get; set; } = 90;

    /// <summary><c>expiresAt</c> of every command v1 sends (§6.4).</summary>
    public int CommandTtlMin { get; set; } = 10;

    /// <summary>How long <c>adminCommand</c> waits for the agent's ack before answering <c>timeout</c> (§6.4 step 4).</summary>
    public int AckWaitSec { get; set; } = 30;

    /// <summary>
    /// What a re-registration of an approved PC needs besides the club key and the HWID (D-78): a signature with the PC's
    /// current signing secret. Not sent to the agent.
    /// </summary>
    public RegisterProofMode RegisterProof { get; set; } = RegisterProofMode.Audit;

    /// <summary>How long the owner's <c>maintenance:true</c> lets an offline PC re-enroll without proof (D-78).</summary>
    public int ReenrollWindowMin { get; set; } = 60;

    /// <summary>
    /// How long after a <c>reboot</c>/<c>shutdown</c> command, or after the agent closed its socket itself, a PC that goes
    /// offline is a planned stop and not a <c>pcOffline</c> incident (SHELL_CHANGES 44).
    /// </summary>
    public int PlannedOfflineMin { get; set; } = 15;
}

/// <summary><c>Agents:RegisterProof</c> (D-78).</summary>
public enum RegisterProofMode
{
    /// <summary>The proof is not looked at: credentials are re-issued on the club key and the HWID alone.</summary>
    Off,

    /// <summary>As <see cref="Off"/>, but a re-registration without a valid proof is logged as a warning.</summary>
    Audit,

    /// <summary>
    /// Without a valid proof nothing is written and the agent gets <c>403 pendingApproval</c>, unless the owner opened the
    /// re-enroll window (<c>maintenance:true</c>) and the PC is offline.
    /// </summary>
    Enforce,
}

/// <summary><c>Sessions:*</c> (DESIGN §2.5): the agent config carries grace and the offline budget; the rest is billing (§5.10).</summary>
public sealed class SessionsOptions
{
    /// <summary>Free time after <c>ends_at</c> before the tick ends a prepaid session with <c>timeUp</c> (D-12).</summary>
    public int GraceSec { get; set; } = 60;

    /// <summary>The agent's offline budget (sent in its config); silence after which the tick ends a session of an offline PC.</summary>
    public int MaxOfflineMinutes { get; set; } = 240;

    /// <summary>
    /// Oldest accepted offline <c>startedAt</c> of a replay. Longer than <see cref="MaxOfflineMinutes"/> on purpose: a game
    /// played while the club's internet was down for an evening reaches the server only when it is back, and refusing it
    /// would make that play free.
    /// </summary>
    public int MaxReplayHours { get; set; } = 72;

    public int TickMs { get; set; } = 1000;

    /// <summary>Every this many seconds an open session is pushed to its PC again (<c>sessionUpdated</c>).</summary>
    public int ResyncSec { get; set; } = 30;
}

/// <summary>
/// <c>AgentServerConfig</c> of a PC (DESIGN §5.9; port of club-server <c>AgentEndpoints.BuildConfig</c>). Every feature
/// whose operations answer 501 is sent as an explicit <c>false</c>: an agent treats a missing flag as <c>true</c>
/// (SHELL_CHANGES п. 4), and a feature left on would drive the agent into 501s and its circuit breaker — whatever the owner
/// chose in <c>settings.features</c> (stored and shown to the console, OQ-10). The owner decides <c>gpuPanel</c> (on unless
/// switched off since D-127) and, since cash desk part 3, <c>callAdmin</c> (on unless switched off, D-62: the route and the desk's inbox
/// exist). <c>shell.club</c> comes from <c>clubs.settings</c> (S5): <c>branding</c> (the club's name when unset), the banners
/// live today and <c>rulesText</c>.
/// </summary>
public static class AgentConfig
{
    private static readonly Dictionary<string, bool> ServedFeatures = new()
    {
        ["shop"] = false,
        ["chat"] = false,
        ["booking"] = false,
        ["tournaments"] = false,
        ["profile"] = true,
        ["topup"] = false,
        ["apps"] = false,

        // No route confirms a scanned code yet (D-18): the lock screen opens on the password tab.
        ["qrLogin"] = false,
    };

    /// <summary>
    /// <see cref="ServedFeatures"/> plus the owner's <c>features.gpuPanel</c> («Игроки могут открывать панель видеокарты»;
    /// on unless switched off, D-127: the agent rolls NVIDIA's settings back to the PC's baseline at every boot) and
    /// <c>features.callAdmin</c> (on unless switched off: the desk rings for it, D-62) and <c>features.lockScreenPower</c>
    /// (on unless switched off: «Выключить» / «Перезагрузить» on the lock screen, SHELL_CHANGES 93).
    /// </summary>
    /// <summary>The bundled shell themes the owner may pick as the club's default (D-93).</summary>
    public static readonly string[] ShellThemes = ["default", "light", "neon"];

    /// <summary>
    /// <c>branding.theme</c>: the shell theme of the club's PCs (D-93; until then always <c>default</c>). A player's own
    /// choice, saved to their account (D-86), still lies over it while they are signed in.
    /// </summary>
    public static string ThemeOf(string? settingsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(settingsJson) ? "{}" : settingsJson);
        return doc.RootElement.TryGetProperty("branding", out var b) && b.ValueKind == JsonValueKind.Object
            && b.TryGetProperty("theme", out var t) && t.ValueKind == JsonValueKind.String && ShellThemes.Contains(t.GetString())
            ? t.GetString()!
            : "default";
    }

    public static JsonElement FeaturesOf(string? settingsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(settingsJson) ? "{}" : settingsJson);
        var features = doc.RootElement.TryGetProperty("features", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
        var gpuPanel = !(features.ValueKind == JsonValueKind.Object && features.TryGetProperty("gpuPanel", out var g) && g.ValueKind == JsonValueKind.False);
        var callAdmin = !(features.ValueKind == JsonValueKind.Object && features.TryGetProperty("callAdmin", out var a) && a.ValueKind == JsonValueKind.False);
        var power = !(features.ValueKind == JsonValueKind.Object && features.TryGetProperty("lockScreenPower", out var p) && p.ValueKind == JsonValueKind.False);
        return JsonSerializer.SerializeToElement(new Dictionary<string, bool>(ServedFeatures)
        {
            ["callAdmin"] = callAdmin, ["gpuPanel"] = gpuPanel, ["lockScreenPower"] = power,
        });
    }

    /// <summary>
    /// D-112: the owner's «Браузер всегда в режиме инкогнито» (<c>limits.browserIncognito</c>, beyond the contract; on
    /// unless switched off).
    /// </summary>
    public static bool BrowserIncognitoOf(string? settingsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(settingsJson) ? "{}" : settingsJson);
        return !(doc.RootElement.TryGetProperty("limits", out var l) && l.ValueKind == JsonValueKind.Object
            && l.TryGetProperty("browserIncognito", out var b) && b.ValueKind == JsonValueKind.False);
    }

    /// <summary>
    /// D-127: the owner's «Игроки могут открывать панели AMD и Intel» (<c>limits.gpuPanelOtherVendors</c>, beyond the
    /// contract; off unless switched on): their settings, unlike NVIDIA's, are not rolled back at boot.
    /// </summary>
    public static bool GpuPanelOtherVendorsOf(string? settingsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(settingsJson) ? "{}" : settingsJson);
        return doc.RootElement.TryGetProperty("limits", out var l) && l.ValueKind == JsonValueKind.Object
            && l.TryGetProperty("gpuPanelOtherVendors", out var b) && b.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// <c>games</c> of the agent config: the account pool and cloud saves off (no route serves them), D-112's
    /// <c>browser.incognito</c> (agent.json → games.browser) and D-127's <c>gpuPanel.otherVendorsForPlayers</c> (agent.json →
    /// games.gpuPanel) — both beyond the contract; an agent that does not know them ignores them.
    /// </summary>
    public static JsonElement GamesOf(string? settingsJson) => JsonSerializer.SerializeToElement(new
    {
        accountPool = new { enabled = false },
        cloudSave = new { enabled = false },
        browser = new { incognito = BrowserIncognitoOf(settingsJson) },
        gpuPanel = new { otherVendorsForPlayers = GpuPanelOtherVendorsOf(settingsJson) },
    });

    /// <summary>
    /// D-122: <c>storage.cleanup.enabled</c> (agent.json → storage.cleanup, beyond the contract's recommended shape; an agent
    /// that does not know it ignores it) — the owner's «Автоочистка». Nothing else of <c>storage</c> is sent: the agent's own
    /// <c>gamesShare</c> and <c>mediaCache</c> stay as they are (the overlay is merged key by key).
    /// </summary>
    public static JsonElement StorageOf(bool autoCleanup) => JsonSerializer.SerializeToElement(new { cleanup = new { enabled = autoCleanup } });

    // anticheat/report is implemented (S3): violations queued while offline still reach the server.
    private static readonly JsonElement Anticheat = JsonSerializer.SerializeToElement(new { reportViolations = true });

    /// <summary>
    /// D-108: the minors' curfew as the agent enforces it while the PC is offline (<c>offline.minorCurfew</c> of agent.json,
    /// beyond the contract): on, the age of majority and the forbidden hours, club-local (the PC's own clock is the club's).
    /// An agent that does not know the key ignores it.
    /// </summary>
    public static object MinorCurfewOf(ClubAgentView club)
    {
        var pricing = Sessions.Billing.ClubPricing.Parse(club.TimeZone, club.Settings);
        return new { enabled = pricing.CurfewEnabled, minorAge = pricing.MinorAge, from = pricing.MinorCurfew, to = pricing.MinorCurfewEnd };
    }

    public static AgentServerConfig Build(PcRow pc, ClubAgentView club, AgentOptions agents, SessionsOptions sessions) => new(
        Version: club.ConfigVersion,
        PcName: pc.Name,
        Zone: pc.Zone,
        Number: pc.Number,
        // D-109: the owner's low-time marks (the agent adds the last minute itself).
        Session: JsonSerializer.SerializeToElement(new
        {
            heartbeatSec = agents.HeartbeatSec, graceSec = sessions.GraceSec, warningMinutes = Sessions.Billing.ClubPricing.WarningMinutesOf(club.Settings),
        }),
        Offline: JsonSerializer.SerializeToElement(new { maxOfflineMinutes = sessions.MaxOfflineMinutes, minorCurfew = MinorCurfewOf(club) }),
        Games: GamesOf(club.Settings),
        Storage: StorageOf(club.AutoCleanup),
        // The scheduled update check only where the owner turned on automatic updates (UPDATES.md §8); the admin console's
        // «Обновить ClubShell» works without it.
        Updates: new UpdatesConfigOverride(Enabled: club.AutoUpdate),
        Anticheat: Anticheat,
        Shell: new ShellConfigOverride(Theme: ThemeOf(club.Settings), Features: FeaturesOf(club.Settings), Club: club.Club),
        Themes: []);

    /// <summary>
    /// <c>shell.club</c> of a club: <c>branding</c> (name falls back to the club's, empty URLs are left out), the live
    /// <c>banners</c> (<see cref="LiveBanners"/>; left out when none) and <c>rulesText</c> (left out when unset).
    /// </summary>
    public static ShellClub ShellClubOf(string clubName, string? settingsJson, DateOnly today)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(settingsJson) ? "{}" : settingsJson);
        var settings = doc.RootElement;
        var branding = settings.TryGetProperty("branding", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        var banners = LiveBanners(settingsJson, today);
        ClubRules? rules = null;
        if (settings.TryGetProperty("rulesText", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            rules = new ClubRules(Text(r, "ru"), Text(r, "uz"), Text(r, "en"));
        }

        // Only once the owner saved one: a club that never did keeps the shell's own idle screen.
        var screensaver = settings.TryGetProperty("screensaver", out var ss) && ss.ValueKind == JsonValueKind.Object
            ? Admin.Screensaver.Read(ss.GetRawText()).ToShell()
            : null;
        var look = Admin.BrandingLook.ToShell(branding);
        return new ShellClub(
            Name: Text(branding, "clubName") ?? clubName,
            Accent: Text(branding, "accent"),
            LogoUrl: Text(branding, "logoUrl"),
            WallpaperUrl: look is null ? Text(branding, "wallpaperUrl") : Admin.BrandingLook.AnchorWallpaper(branding, look),
            Banners: banners.Count > 0 ? banners : null,
            Rules: rules,
            Screensaver: screensaver,
            SelfSignup: Auth.SelfSignup.Enabled(settings),
            PcLabel: Admin.PcLabel.ToShell(branding),
            Look: look);
    }

    /// <summary>
    /// Banners shown on <paramref name="today"/> (the club's local date), in the owner's order: enabled, with an image, and
    /// <c>from</c> ≤ today ≤ <c>to</c> where set. The <see cref="Admin.ClubTickWorker"/> hashes this set daily (OQ-21).
    /// </summary>
    public static IReadOnlyList<ClubBanner> LiveBanners(string? settingsJson, DateOnly today)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(settingsJson) ? "{}" : settingsJson);
        if (!doc.RootElement.TryGetProperty("banners", out var banners) || banners.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var live = new List<ClubBanner>();
        foreach (var banner in banners.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
        {
            var image = Text(banner, "imageUrl");
            if (!(banner.TryGetProperty("enabled", out var on) && on.ValueKind == JsonValueKind.True) || image is null
                || (Date(banner, "from") is { } from && from > today) || (Date(banner, "to") is { } to && to < today))
            {
                continue;
            }

            live.Add(new ClubBanner(Text(banner, "id") ?? "", Text(banner, "title") ?? "", image));
        }

        return live;
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static DateOnly? Date(JsonElement parent, string name) =>
        DateOnly.TryParseExact(Text(parent, name), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
}
