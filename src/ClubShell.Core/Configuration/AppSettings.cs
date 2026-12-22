using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Pcs;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Configuration;

/// <summary>Well-known locations under <c>C:\ProgramData\ClubShell</c> (ARCHITECTURE.md §9).</summary>
public static class ClubShellPaths
{
    /// <summary>Default root: <c>%ProgramData%\ClubShell</c> (<c>/usr/share/ClubShell</c> on non-Windows hosts, tests only).</summary>
    public static string ProgramData { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ClubShell");

    /// <summary><c>agent.json</c> file name.</summary>
    public const string AgentJsonFileName = "agent.json";

    /// <summary><c>shell.json</c> file name.</summary>
    public const string ShellJsonFileName = "shell.json";

    /// <summary><c>policies.json</c> file name.</summary>
    public const string PoliciesJsonFileName = "policies.json";

    /// <summary>Relative cache directory.</summary>
    public const string CacheDirName = "cache";

    /// <summary>Relative logs directory.</summary>
    public const string LogsDirName = "logs";

    /// <summary>Relative DPAPI secrets directory.</summary>
    public const string SecureDirName = "secure";

    /// <summary>Relative themes directory.</summary>
    public const string ThemesDirName = "themes";

    /// <summary>Relative staged-update directory.</summary>
    public const string PendingUpdateDirName = "pending-update";

    /// <summary>Relative downloaded-packages directory.</summary>
    public const string UpdatesCacheDirName = "cache\\updates";

    /// <summary>DPAPI-wrapped agent tokens file (<c>secure\agent.tokens</c>).</summary>
    public const string AgentTokensFileName = "agent.tokens";

    /// <summary>Persistent random hardware-id fallback (<c>secure\hwid.fallback</c>).</summary>
    public const string HwidFallbackFileName = "hwid.fallback";

    /// <summary>
    /// The hardware id the agent keeps once computed and the markers of the machine it was computed on (<c>secure\hwid.json</c>,
    /// D-110): a WMI query that times out at boot or another primary adapter no longer changes it.
    /// </summary>
    public const string HwidIdentityFileName = "hwid.json";

    /// <summary>DPAPI-wrapped club key (<c>secure\club.key</c>, SHELL_CHANGES 41).</summary>
    public const string ClubKeyFileName = "club.key";

    /// <summary>Default <c>agent.json</c> path.</summary>
    public static string AgentJson => Path.Combine(ProgramData, AgentJsonFileName);

    /// <summary>Default <c>shell.json</c> path.</summary>
    public static string ShellJson => Path.Combine(ProgramData, ShellJsonFileName);

    /// <summary>Default <c>policies.json</c> path.</summary>
    public static string PoliciesJson => Path.Combine(ProgramData, PoliciesJsonFileName);

    /// <summary>Default cache directory.</summary>
    public static string Cache => Path.Combine(ProgramData, CacheDirName);

    /// <summary>Default logs directory.</summary>
    public static string Logs => Path.Combine(ProgramData, LogsDirName);

    /// <summary>Default secrets directory.</summary>
    public static string Secure => Path.Combine(ProgramData, SecureDirName);

    /// <summary>Default themes directory.</summary>
    public static string Themes => Path.Combine(ProgramData, ThemesDirName);

    /// <summary>Default staged-update directory.</summary>
    public static string PendingUpdate => Path.Combine(ProgramData, PendingUpdateDirName);

    /// <summary>Shipped defaults next to the executable (<c>config\agent.default.json</c>, copied by the Agent csproj).</summary>
    public static string ShippedAgentDefaults => Path.Combine(AppContext.BaseDirectory, "config", "agent.default.json");

    /// <summary>Resolves <paramref name="path"/> against <paramref name="root"/> unless it is already rooted. Backslashes are normalized for the host OS.</summary>
    public static string Resolve(string root, string path)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(path);
        var normalized = path.Replace('\\', Path.DirectorySeparatorChar);
        return Path.IsPathRooted(normalized) ? normalized : Path.GetFullPath(Path.Combine(root, normalized));
    }
}

/// <summary>Root of <c>agent.json</c> (ARCHITECTURE.md §12.1). Property names mirror the JSON keys in camelCase.</summary>
public sealed class AgentSettings
{
    /// <summary>Schema version implemented by this build.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Schema version of the document.</summary>
    [Range(1, CurrentVersion)]
    public int Version { get; set; } = CurrentVersion;

    /// <summary>PC id assigned by the server at registration; persisted by the Agent.</summary>
    public Guid? PcId { get; set; }

    /// <summary>PC name; defaults to the machine name. Server value wins.</summary>
    public string? PcName { get; set; }

    /// <summary>Zone; server value wins.</summary>
    public string? Zone { get; set; }

    /// <summary>Central server connection.</summary>
    [Required]
    public ServerSettings Server { get; set; } = new();

    /// <summary>Named-pipe IPC.</summary>
    [Required]
    public IpcSettings Ipc { get; set; } = new();

    /// <summary>Shell process and kiosk user.</summary>
    [Required]
    public ShellHostSettings Shell { get; set; } = new();

    /// <summary>Session timer.</summary>
    [Required]
    public SessionSettings Session { get; set; } = new();

    /// <summary>Offline mode.</summary>
    [Required]
    public OfflineSettings Offline { get; set; } = new();

    /// <summary>Games library and launchers.</summary>
    [Required]
    public GamesSettings Games { get; set; } = new();

    /// <summary>Storage (games share).</summary>
    [Required]
    public StorageSettings Storage { get; set; } = new();

    /// <summary>Self-update.</summary>
    [Required]
    public UpdatesSettings Updates { get; set; } = new();

    /// <summary>Telemetry.</summary>
    [Required]
    public TelemetrySettings Telemetry { get; set; } = new();

    /// <summary>Anti-cheat checks (wire key <c>anticheat</c>).</summary>
    [Required]
    public AntiCheatSettings Anticheat { get; set; } = new();

    /// <summary>Remote administration.</summary>
    [Required]
    public RemoteAdminSettings RemoteAdmin { get; set; } = new();

    /// <summary>Power management.</summary>
    [Required]
    public PowerSettings Power { get; set; } = new();

    /// <summary>Logging.</summary>
    [Required]
    public LoggingSettings Logging { get; set; } = new();

    /// <summary>Directory layout (not part of the shipped file; defaults to <see cref="ClubShellPaths"/>).</summary>
    [Required]
    public PathsSettings Paths { get; set; } = new();

    /// <summary>Resolves a path from the config (relative paths are relative to <see cref="PathsSettings.ProgramData"/>).</summary>
    public string ResolvePath(string path) => ClubShellPaths.Resolve(Paths.ProgramData, path);

    /// <summary>
    /// Resolves the path of state that must survive a reboot — the agent identity, the offline outbox, the power-command
    /// acks: relative to <see cref="PathsSettings.Persistent"/> when set, else like <see cref="ResolvePath"/>.
    /// </summary>
    public string ResolvePersistentPath(string path) =>
        string.IsNullOrWhiteSpace(Paths.Persistent) ? ResolvePath(path) : ClubShellPaths.Resolve(Paths.Persistent, path);

    /// <summary>Absolute cache directory.</summary>
    [JsonIgnore]
    public string CacheDir => ResolvePath(Paths.Cache);

    /// <summary>Absolute logs directory (<c>logging.directory</c>).</summary>
    [JsonIgnore]
    public string LogsDir => ResolvePath(Logging.Directory);

    /// <summary>Absolute secrets directory (under <see cref="PathsSettings.Persistent"/> when set).</summary>
    [JsonIgnore]
    public string SecureDir => ResolvePersistentPath(Paths.Secure);

    /// <summary>Absolute themes directory.</summary>
    [JsonIgnore]
    public string ThemesDir => ResolvePath(Paths.Themes);

    /// <summary>Absolute staged-update directory.</summary>
    [JsonIgnore]
    public string PendingUpdateDir => ResolvePath(Paths.PendingUpdate);

    /// <summary>Absolute update download directory (<c>updates.downloadDir</c>).</summary>
    [JsonIgnore]
    public string UpdatesDownloadDir => ResolvePath(Updates.DownloadDir);

    /// <summary>Absolute path of the shell token file (<c>ipc.shellTokenPath</c>).</summary>
    [JsonIgnore]
    public string ShellTokenPath => ResolvePath(Ipc.ShellTokenPath);

    /// <summary>Absolute path of the DPAPI-wrapped agent tokens file.</summary>
    [JsonIgnore]
    public string AgentTokensPath => Path.Combine(SecureDir, ClubShellPaths.AgentTokensFileName);

    /// <summary>Absolute path of the DPAPI-wrapped club key.</summary>
    [JsonIgnore]
    public string ClubKeyPath => Path.Combine(SecureDir, ClubShellPaths.ClubKeyFileName);
}

/// <summary><c>agent.json → server</c>.</summary>
public sealed class ServerSettings
{
    /// <summary>REST base URL including <c>/api/v1</c>.</summary>
    [Required]
    public string BaseUrl { get; set; } = "https://club.example.uz/api/v1";

    /// <summary>WebSocket URL (<c>wss://…/ws/agent</c>).</summary>
    [Required]
    public string WsUrl { get; set; } = "wss://club.example.uz/ws/agent";

    /// <summary>
    /// Club API key for registration as the installer writes it. The Agent moves it into <c>secure\club.key</c> at start and
    /// blanks it here (SHELL_CHANGES 41); a key written here later replaces the stored one.
    /// </summary>
    public string ClubApiKey { get; set; } = "";

    /// <summary>Per-request timeout in seconds.</summary>
    [Range(1, 600)]
    public int TimeoutSec { get; set; } = 15;

    /// <summary>Base64 SPKI SHA-256 pins; empty = system trust only.</summary>
    public string[] TlsPinSha256 { get; set; } = Array.Empty<string>();

    /// <summary>Retry policy.</summary>
    [Required]
    public RetrySettings Retry { get; set; } = new();

    /// <summary>Circuit breaker.</summary>
    [Required]
    public CircuitBreakerSettings CircuitBreaker { get; set; } = new();

    /// <summary>Accepted clock skew for request signatures, in seconds.</summary>
    [Range(0, 86400)]
    public int ClockSkewToleranceSec { get; set; } = 300;

    /// <summary>Send <c>X-Timestamp</c>/<c>X-Signature</c>; disable only against a mock server (<c>MOCK_SKIP_SIGNATURE</c>).</summary>
    public bool SigningEnabled { get; set; } = true;
}

/// <summary><c>agent.json → server.retry</c>.</summary>
public sealed class RetrySettings
{
    /// <summary>Total attempts including the first.</summary>
    [Range(1, 20)]
    public int MaxAttempts { get; set; } = 5;

    /// <summary>First backoff delay.</summary>
    [Range(1, 600000)]
    public int BaseDelayMs { get; set; } = 500;

    /// <summary>Backoff cap.</summary>
    [Range(1, 3600000)]
    public int MaxDelayMs { get; set; } = 15000;
}

/// <summary><c>agent.json → server.circuitBreaker</c>.</summary>
public sealed class CircuitBreakerSettings
{
    /// <summary>Failures within the sampling window that open the circuit.</summary>
    [Range(2, 1000)]
    public int Failures { get; set; } = 5;

    /// <summary>Seconds the circuit stays open (also the sampling window).</summary>
    [Range(1, 3600)]
    public int OpenSec { get; set; } = 30;
}

/// <summary><c>agent.json → ipc</c>.</summary>
public sealed class IpcSettings
{
    /// <summary>Pipe name without the <c>\\.\pipe\</c> prefix.</summary>
    [Required]
    public string PipeName { get; set; } = "clubshell-agent";

    /// <summary>Maximum frame size in bytes.</summary>
    [Range(1024, 64 * 1024 * 1024)]
    public int MaxMessageBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Expected <c>sys.ping</c> interval from the Shell.</summary>
    [Range(1, 300)]
    public int HeartbeatIntervalSec { get; set; } = 5;

    /// <summary>Missed pings before the Shell is killed and restarted.</summary>
    [Range(1, 100)]
    public int MissedHeartbeatsBeforeKill { get; set; } = 3;

    /// <summary>Maximum concurrent pipe clients.</summary>
    [Range(1, 64)]
    public int MaxConnections { get; set; } = 4;

    /// <summary>Per-connection request rate limit.</summary>
    [Range(1, 10000)]
    public int RequestsPerSecond { get; set; } = 50;

    /// <summary>Shell token file, relative to the ProgramData root.</summary>
    [Required]
    public string ShellTokenPath { get; set; } = "secure\\shell.token";
}

/// <summary><c>agent.json → shell</c>.</summary>
public sealed class ShellHostSettings
{
    /// <summary>Shell executable launched by the watchdog.</summary>
    [Required]
    public string ExePath { get; set; } = "C:\\Program Files\\ClubShell\\Shell\\clubshell-shell.exe";

    /// <summary>Kiosk user provisioning.</summary>
    [Required]
    public KioskUserSettings KioskUser { get; set; } = new();

    /// <summary>The wait for the games disks before a player is let in (SHELL_CHANGES 86).</summary>
    [Required]
    public ReadinessSettings Readiness { get; set; } = new();

    /// <summary>WTS enumeration interval.</summary>
    [Range(100, 60000)]
    public int WatchdogIntervalMs { get; set; } = 2000;

    /// <summary>Delay before restarting a crashed Shell.</summary>
    [Range(0, 60000)]
    public int RestartDelayMs { get; set; } = 1500;

    /// <summary>Crash-loop guard.</summary>
    [Range(1, 60)]
    public int MaxRestartsPerMinute { get; set; } = 5;

    /// <summary>Seconds to wait for <c>auth.hello</c> after launch.</summary>
    [Range(1, 600)]
    public int LaunchTimeoutSec { get; set; } = 30;

    /// <summary>
    /// After a crash loop (<see cref="MaxRestartsPerMinute"/>), start <c>explorer.exe</c> in the kiosk session instead of
    /// retrying the Shell after <see cref="SafeModeRetrySec"/>. Off on club PCs: a game or mod that kills the Shell five
    /// times would otherwise hand the player a Windows desktop.
    /// </summary>
    public bool SafeModeExplorer { get; set; }

    /// <summary>Pause before the Shell is tried again after a crash loop (the screen stays empty meanwhile).</summary>
    [Range(5, 3600)]
    public int SafeModeRetrySec { get; set; } = 60;
}

/// <summary><c>agent.json → shell.kioskUser</c>.</summary>
public sealed class KioskUserSettings
{
    /// <summary>Local account name.</summary>
    [Required]
    public string Name { get; set; } = "player";

    /// <summary>Create the account when missing.</summary>
    public bool CreateIfMissing { get; set; } = true;

    /// <summary>
    /// An existing account of this name that is a member of Administrators or another privileged local group is refused
    /// (the kiosk would run with those rights): the Agent leaves it untouched and reports <c>privilegedAccount</c> in the
    /// log and the heartbeat. <see langword="true"/> takes it over and removes it from those groups instead.
    /// </summary>
    public bool RemoveFromPrivilegedGroups { get; set; }

    /// <summary>
    /// Rotate the password at every Agent start. While Windows auto-logon still has to log the kiosk on, the rotation
    /// waits until the kiosk session exists, so it never races the logon.
    /// </summary>
    public bool RotatePasswordOnStart { get; set; } = true;

    /// <summary>Maximum age of the kiosk password in days before the Agent rotates it.</summary>
    [Range(1, 3650)]
    public int PasswordRotationDays { get; set; } = 7;

    /// <summary>Redirection of the kiosk user's Desktop, Documents, Downloads, Pictures, Videos and Saved Games to another drive.</summary>
    [Required]
    public FolderRedirectSettings FolderRedirect { get; set; } = new();

    /// <summary>Reset the profile after each session.</summary>
    public bool ResetProfileOnLogout { get; set; } = true;

    /// <summary>
    /// How the profile is reset after a session (SHELL_CHANGES 78): <c>logoff</c> signs the kiosk out and deletes its
    /// profile; <c>reboot</c> reboots the PC instead, for a PC whose system disk comes back clean at every boot (a diskless
    /// seat); <c>auto</c> (default) follows the server's <c>pcs.stateless</c> (heartbeat answer) and, before a server has
    /// said, reboots when the system disk is on iSCSI, else signs out.
    /// </summary>
    [AllowedValues("auto", "logoff", "reboot")]
    public string ResetMode { get; set; } = "auto";

    /// <summary>
    /// Profile-relative directories carried across a profile reset; <see langword="null"/> keeps the built-in
    /// anti-cheat and shader-cache list (<c>ProfileReset.PreservedDirectories</c>), an empty array preserves nothing. Wiping these
    /// makes FACEIT and Riot bootstrap from scratch every session, which costs the player a grace period and the
    /// club a stream of false <c>serviceStopped</c> reports.
    /// </summary>
    public string[]? PreserveOnReset { get; set; }
}

/// <summary>
/// <c>agent.json → shell.readiness</c> (SHELL_CHANGES 86): where the diskless helper attaches the games disks, the
/// sign-in screen waits for them (at most <see cref="TimeoutSec"/>), so a player never signs in to an empty library.
/// </summary>
public sealed class ReadinessSettings
{
    /// <summary>Wait for the disks at all; off lets players in at once, as before.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Longest wait: from the start of the wait when the helper reports its disks, else from Windows' start (an Agent
    /// restarted during the day does not wait again).
    /// </summary>
    [Range(10, 3600)]
    public int TimeoutSec { get; set; } = 180;
}

/// <summary><c>agent.json → shell.kioskUser.folderRedirect</c>.</summary>
public sealed class FolderRedirectSettings
{
    /// <summary>Redirect the shell folders at all; <see langword="false"/> keeps them in the profile on C:.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Base directory; the folders go to <c>&lt;root&gt;\&lt;kiosk user&gt;\Desktop</c>, ... <see langword="null"/> picks
    /// <c>&lt;non-system fixed drive with the most free space&gt;\ClubShell\Users</c> at every start and after every
    /// profile reset, which on a club PC may well be the games drive: set it, or turn redirection off, when that matters.
    /// </summary>
    public string? Root { get; set; }

    /// <summary>Empty the redirected folders when the profile is reset, so the next player does not get the previous player's files.</summary>
    public bool ClearOnReset { get; set; } = true;
}

/// <summary><c>agent.json → session</c>.</summary>
public sealed class SessionSettings
{
    /// <summary>
    /// Remaining-minute marks at which <c>session.warning</c> is emitted (D-109): by default 10, 7 and 5 minutes left. The
    /// owner sets the club's own list in the admin console (<c>limits.warningMinutes</c>), which the server sends here
    /// (<c>AgentServerConfig.session.warningMinutes</c>, without the last minute). The last minute is always warned too.
    /// Read through <see cref="EffectiveWarningMinutes"/>.
    /// </summary>
    public int[] WarningMinutes { get; set; } = DefaultWarningMinutes.ToArray();

    /// <summary>The shipped marks: 10, 7 and 5 minutes left (D-109).</summary>
    public static readonly IReadOnlyList<int> DefaultWarningMinutes = [10, 7, 5];

    /// <summary>The final warning every session gets, whatever the club's list: the last minute.</summary>
    public const int LastMinuteWarning = 1;

    /// <summary>
    /// The marks of earlier releases that the installer copied into every PC's <c>agent.json</c> (<c>[10, 5, 1]</c> before
    /// 1.0.25, <c>[15, 12, 9, 6, 3, 1]</c> until D-109). The server never sends a list with the last minute in it, so these
    /// can only come from an untouched file.
    /// </summary>
    private static readonly int[][] LegacyWarningMinutes = [[10, 5, 1], [15, 12, 9, 6, 3, 1]];

    /// <summary>
    /// The marks in force, descending and distinct: <see cref="WarningMinutes"/> (an untouched legacy default means the
    /// current default) and always the last minute.
    /// </summary>
    public int[] EffectiveWarningMinutes()
    {
        var marks = WarningMinutes is { } own && !Array.Exists(LegacyWarningMinutes, legacy => own.SequenceEqual(legacy))
            ? own
            : DefaultWarningMinutes.ToArray();
        return [.. marks.Append(LastMinuteWarning).Where(m => m > 0).Distinct().OrderDescending()];
    }

    /// <summary>Server heartbeat interval.</summary>
    [Range(5, 3600)]
    public int HeartbeatSec { get; set; } = 30;

    /// <summary>Grace period after <c>endsAt</c> before the forced lock.</summary>
    [Range(0, 3600)]
    public int GraceSec { get; set; } = 60;

    /// <summary>
    /// Idle auto-lock by an Agent-side idle signal; 0 = disabled (policy wins when set). No such signal is registered (D-99):
    /// the Shell's <c>idleTimeoutSec</c> locks an idle player, and nothing locks one while a game runs.
    /// </summary>
    [Range(0, 86400)]
    public int AutoLockOnIdleSec { get; set; }

    /// <summary>Interval at which session state is persisted to <c>cache\session.json</c>.</summary>
    [Range(1, 600)]
    public int PersistIntervalSec { get; set; } = 5;

    /// <summary>
    /// Files deleted and folders emptied after every session (environment variables expanded), for what games and launchers
    /// leave outside the player's profile: on the games disks, which are reset only at boot (SHELL_CHANGES 85) — e.g.
    /// <c>H:\Games\Half-Life\cstrike\config.cfg</c> (CS 1.6 nick and binds).
    /// </summary>
    public string[] CleanupPaths { get; set; } = [];

    /// <summary>
    /// Also delete Steam's <c>config\loginusers.vdf</c> (next to <c>games.launchers.steam.exePath</c>) after every session:
    /// it lists the Steam accounts that signed in on this PC, for the next player to see.
    /// </summary>
    public bool CleanSteamLoginUsers { get; set; } = true;
}

/// <summary><c>agent.json → offline</c>.</summary>
public sealed class OfflineSettings
{
    /// <summary>Offline mode enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Allow new sessions while offline.</summary>
    public bool AllowNewSessions { get; set; } = true;

    /// <summary>Maximum minutes of offline play.</summary>
    [Range(0, 100000)]
    public int MaxOfflineMinutes { get; set; } = 240;

    /// <summary>Outbox capacity.</summary>
    [Range(1, 10000000)]
    public int MaxQueue { get; set; } = 10000;

    /// <summary>SQLite outbox path (relative to ProgramData).</summary>
    [Required]
    public string StorePath { get; set; } = "cache\\offline.db";

    /// <summary>Cached user TTL.</summary>
    [Range(1, 100000)]
    public int UserCacheTtlHours { get; set; } = 168;

    /// <summary>
    /// The minors' night curfew (D-108) as the club server sends it (<c>offline.minorCurfew</c>): enforced on an offline
    /// purchase with the date of birth of the cached player. Off until the server says.
    /// </summary>
    [Required]
    public MinorCurfewSettings MinorCurfew { get; set; } = new();
}

/// <summary><c>agent.json → offline.minorCurfew</c> (D-108): the forbidden hours of the PC's local clock.</summary>
public sealed class MinorCurfewSettings
{
    /// <summary>The club's curfew is on.</summary>
    public bool Enabled { get; set; }

    /// <summary>A player younger than this is a minor.</summary>
    [Range(0, 120)]
    public int MinorAge { get; set; } = 18;

    /// <summary>The forbidden hours start, <c>HH:mm</c>.</summary>
    [RegularExpression(@"^\d{2}:\d{2}$")]
    public string From { get; set; } = "22:00";

    /// <summary>The forbidden hours end, <c>HH:mm</c>.</summary>
    [RegularExpression(@"^\d{2}:\d{2}$")]
    public string To { get; set; } = "06:00";
}

/// <summary><c>agent.json → games</c>.</summary>
public sealed class GamesSettings
{
    /// <summary>Library roots scanned for installs.</summary>
    public string[] LibraryRoots { get; set; } = new[] { "D:\\Games", "G:\\Games", "H:\\Games" };

    /// <summary>Library rescan interval.</summary>
    [Range(10, 86400)]
    public int ScanIntervalSec { get; set; } = 900;

    /// <summary>Default launch timeout.</summary>
    [Range(1, 3600)]
    public int LaunchTimeoutSec { get; set; } = 90;

    /// <summary>Graceful-close wait before a forced kill.</summary>
    [Range(0, 600)]
    public int KillGraceSec { get; set; } = 10;

    /// <summary>Account pool.</summary>
    [Required]
    public AccountPoolSettings AccountPool { get; set; } = new();

    /// <summary>Cloud saves.</summary>
    [Required]
    public CloudSaveSettings CloudSave { get; set; } = new();

    /// <summary>A player's own game settings carried from PC to PC.</summary>
    [Required]
    public PlayerSettingsSyncSettings PlayerSettings { get; set; } = new();

    /// <summary>A player's game saves on any PC of the club, through the diskless helper (SHELL_CHANGES 23).</summary>
    [Required]
    public PlayerSavesSettings PlayerSaves { get; set; } = new();

    /// <summary>
    /// Values games keep in the player's registry, written into the kiosk's HKCU before every launch where they are
    /// missing (SHELL_CHANGES 82): the club's defaults for a profile that is fresh after every reset. GoldSrc (Counter-Strike
    /// 1.6) keeps its display mode only in <c>HKCU\Software\Valve\Half-Life\Settings</c>. A value the player changed in
    /// the session is left as it is.
    /// </summary>
    public List<GameRegistryDefault> RegistryDefaults { get; set; } = new();

    /// <summary>Launcher clients.</summary>
    [Required]
    public LaunchersSettings Launchers { get; set; } = new();

    /// <summary>The PC's web browsers: always private (D-112).</summary>
    [Required]
    public BrowserPrivacySettings Browser { get; set; } = new();

    /// <summary>The video card control panel over the Shell (D-127).</summary>
    [Required]
    public GpuPanelSettings GpuPanel { get; set; } = new();
}

/// <summary>
/// <c>agent.json → games.gpuPanel</c> (D-127). Players open NVIDIA's panel when the club allows it (shell.json
/// <c>features.gpuPanel</c>); its settings are rolled back to the club's baseline at the first Agent start after every
/// boot. AMD's and Intel's panels have no documented way to roll their settings back, so players see them only when the
/// owner also turns <see cref="OtherVendorsForPlayers"/> on («Игроки могут открывать панели AMD и Intel»; the server
/// sends it); the administrator menu always offers them.
/// </summary>
public sealed class GpuPanelSettings
{
    /// <summary>Players may open AMD's and Intel's panels too (their settings are not rolled back).</summary>
    public bool OtherVendorsForPlayers { get; set; }

    /// <summary>Roll NVIDIA's settings back to the baseline at the first Agent start after a boot.</summary>
    public bool RollbackAtBoot { get; set; } = true;
}

/// <summary>
/// <c>agent.json → games.browser</c> (D-112): players share the PC, so a browser must never keep history, cookies or
/// sign-ins from one player to the next. While <see cref="Incognito"/> is on, the Agent writes the browsers' enterprise
/// policies under <c>HKLM\SOFTWARE\Policies</c> (Chrome incognito forced, Edge InPrivate forced, Yandex Browser
/// incognito forced; browser sign-in, sync, the password manager and new profiles off) — whatever starts the browser —
/// and re-checks them every <see cref="VerifyIntervalSec"/>; a browser started from the catalogue also gets its private
/// switch. Off, it removes the values it wrote (only those). The server sends the owner's switch
/// («Браузер всегда в режиме инкогнито», on unless switched off).
/// </summary>
public sealed class BrowserPrivacySettings
{
    /// <summary>Browsers always private.</summary>
    public bool Incognito { get; set; } = true;

    /// <summary>How often the policies are checked and written back if something changed them.</summary>
    [Range(30, 86400)]
    public int VerifyIntervalSec { get; set; } = 300;
}

/// <summary><c>agent.json → games.accountPool</c>.</summary>
public sealed class AccountPoolSettings
{
    /// <summary>Use pooled accounts. Off until the server config turns it on: the pool needs server endpoints.</summary>
    public bool Enabled { get; set; }

    /// <summary>Lease TTL.</summary>
    [Range(60, 604800)]
    public int LeaseTtlSec { get; set; } = 14400;

    /// <summary>Release the lease when the game exits.</summary>
    public bool ReleaseOnExit { get; set; } = true;

    /// <summary>
    /// Last resort: put the pooled account's password on the launcher command line (Steam <c>-login</c>, Epic
    /// <c>-AUTH_PASSWORD</c>) when the lease has no session files or exchange code. Every process in the kiosk session
    /// can read it, so it is off by default and logged as a warning on every use.
    /// </summary>
    public bool AllowPasswordOnCommandLine { get; set; }
}

/// <summary><c>agent.json → games.cloudSave</c>.</summary>
public sealed class CloudSaveSettings
{
    /// <summary>Cloud saves enabled. Off until the server config turns it on: saves need server endpoints.</summary>
    public bool Enabled { get; set; }

    /// <summary>Local bundle directory (relative to ProgramData).</summary>
    [Required]
    public string Root { get; set; } = "cache\\saves";

    /// <summary>Maximum bundle size.</summary>
    [Range(1, 100000)]
    public int MaxMb { get; set; } = 512;
}

/// <summary><c>agent.json → games.playerSettings</c>.</summary>
public sealed class PlayerSettingsSyncSettings
{
    /// <summary>Carry each player's game settings (<c>Game.SettingsPaths</c>) between PCs.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Local bundle directory (relative to ProgramData).</summary>
    [Required]
    public string Root { get; set; } = "cache\\player-settings";

    /// <summary>
    /// Maximum bundle size; settings are small, anything bigger is a misconfigured path. The club server keeps at most
    /// <c>PlayerSettings:MaxBundleBytes</c> (8 MB by default) and says so in every upload target.
    /// </summary>
    [Range(1, 1000)]
    public int MaxMb { get; set; } = 8;

    /// <summary>
    /// D-114: how often the settings of a game the player is playing are saved to their account while it runs (only when
    /// they changed), so a crash, a power cut or a profile wiped before the end of the session loses at most this much.
    /// </summary>
    [Range(30, 3600)]
    public int UploadIntervalSec { get; set; } = 300;

    /// <summary>At the end of a session, how long the final save waits for the player's games to close before it packs anyway.</summary>
    [Range(5, 600)]
    public int FlushWaitSec { get; set; } = 90;

    /// <summary>How long a save the server did not take is kept on the PC and retried.</summary>
    [Range(1, 168)]
    public int OutboxMaxAgeHours { get; set; } = 24;
}

/// <summary>
/// <c>agent.json → games.playerSaves</c> (SHELL_CHANGES 23): the club server keeps a player's saves, the diskless helper
/// (<c>ClubDisklessHelper</c> 1.7.0+) lays them out in the kiosk profile at sign-in and collects them at the end of the
/// session; the Agent only tells it when.
/// </summary>
public sealed class PlayerSavesSettings
{
    /// <summary>
    /// <c>auto</c> (default): on where the <c>ClubDisklessHelper</c> service is installed; <c>on</c>: always (a missing
    /// helper shows the player "saves unavailable"); <c>off</c>: never.
    /// </summary>
    [AllowedValues("auto", "on", "off")]
    public string Mode { get; set; } = "auto";

    /// <summary>How long the first game launch waits for the saves to be laid out.</summary>
    [Range(5, 600)]
    public int AttachTimeoutSec { get; set; } = 60;

    /// <summary>How long the end of a session waits for the saves to be collected, retries included, before the profile is reset.</summary>
    [Range(5, 600)]
    public int DetachTimeoutSec { get; set; } = 120;
}

/// <summary>One launcher client (<c>agent.json → games.launchers.*</c>).</summary>
public sealed class LauncherSettings
{
    /// <summary>Launcher executable.</summary>
    [Required]
    public string ExePath { get; set; } = "";
}

/// <summary><c>agent.json → games.launchers</c>.</summary>
public sealed class LaunchersSettings
{
    /// <summary>Steam.</summary>
    public LauncherSettings? Steam { get; set; } = new() { ExePath = "C:\\Program Files (x86)\\Steam\\steam.exe" };

    /// <summary>Epic Games Launcher.</summary>
    public LauncherSettings? Epic { get; set; } = new() { ExePath = "C:\\Program Files (x86)\\Epic Games\\Launcher\\Portal\\Binaries\\Win32\\EpicGamesLauncher.exe" };

    /// <summary>Battle.net (wire key <c>battleNet</c>).</summary>
    public LauncherSettings? BattleNet { get; set; } = new() { ExePath = "C:\\Program Files (x86)\\Battle.net\\Battle.net Launcher.exe" };

    /// <summary>Riot Client.</summary>
    public LauncherSettings? Riot { get; set; } = new() { ExePath = "C:\\Riot Games\\Riot Client\\RiotClientServices.exe" };

    /// <summary>EA app.</summary>
    public LauncherSettings? Ea { get; set; } = new() { ExePath = "C:\\Program Files\\Electronic Arts\\EA Desktop\\EA Desktop\\EADesktop.exe" };

    /// <summary>Ubisoft Connect.</summary>
    public LauncherSettings? Ubisoft { get; set; } = new() { ExePath = "C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\UbisoftConnect.exe" };

    /// <summary>Settings for <paramref name="launcher"/>; <see langword="null"/> for <see cref="LauncherType.Exe"/> or when not configured.</summary>
    public LauncherSettings? ForLauncher(LauncherType launcher) => launcher switch
    {
        LauncherType.Steam => Steam,
        LauncherType.Epic => Epic,
        LauncherType.BattleNet => BattleNet,
        LauncherType.Riot => Riot,
        LauncherType.Ea => Ea,
        LauncherType.Ubisoft => Ubisoft,
        _ => null,
    };
}

/// <summary><c>agent.json → storage</c>.</summary>
public sealed class StorageSettings
{
    /// <summary>Games network share.</summary>
    [Required]
    public GamesShareSettings GamesShare { get; set; } = new();

    /// <summary>Local copies of the catalogue's art and trailers.</summary>
    [Required]
    public MediaCacheSettings MediaCache { get; set; } = new();

    /// <summary>Automatic cleanup of what old versions left behind (D-122).</summary>
    [Required]
    public CleanupSettings Cleanup { get; set; } = new();
}

/// <summary>
/// <c>agent.json → storage.cleanup</c> (D-122, the owner's «Автоочистка» on the admin console's updates page, delivered as
/// <c>storage.cleanup.enabled</c> of the server config): at every Agent start, after a Shell update and once a day the
/// Agent ends ClubShell processes of an old version or path, deletes update packages, the update runner's copy and its
/// scheduled task once they are done with, and ClubShell logs past their age or over the size cap. Off — nothing is
/// deleted (not even the stale-package pruning of earlier versions).
/// </summary>
public sealed class CleanupSettings
{
    /// <summary>On unless the owner turned «Автоочистка» off.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Logs older than this many days are deleted.</summary>
    [Range(1, 3650)]
    public int LogRetainDays { get; set; } = 14;

    /// <summary>Log age kept while the system drive is low on space (<see cref="LowDiskFreeGb"/>).</summary>
    [Range(1, 3650)]
    public int LowDiskLogRetainDays { get; set; } = 7;

    /// <summary>Total size of the logs folder; the oldest go first above it.</summary>
    [Range(10, 1_000_000)]
    public int LogsMaxMb { get; set; } = 500;

    /// <summary>The newest log files that are never deleted, whatever their age or size.</summary>
    [Range(1, 1000)]
    public int KeepNewestLogs { get; set; } = 5;

    /// <summary>Below this much free space on the system drive the cleanup is more aggressive.</summary>
    [Range(0, 10_000)]
    public int LowDiskFreeGb { get; set; } = 5;
}

/// <summary>
/// <c>agent.json → storage.mediaCache</c> (SHELL_CHANGES 46): the Agent downloads the catalogue's covers and wide art (and,
/// with <see cref="Videos"/>, the trailers) into <c>cache\media</c> and gives the Shell those files, so they show without
/// the internet and from a club server on plain http, which the Shell's CSP would not load.
/// </summary>
public sealed class MediaCacheSettings
{
    /// <summary>Cache the catalogue's art; off = the Shell loads every URL itself.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Cache the trailers too. Off by default: tens of MB per game, fetched by every PC from the same uplink.</summary>
    public bool Videos { get; set; }

    /// <summary>Size of <c>cache\media</c>; the least recently used files go first.</summary>
    [Range(64, 65536)]
    public int MaxMb { get; set; } = 4096;
}

/// <summary><c>agent.json → storage.gamesShare</c>.</summary>
public sealed class GamesShareSettings
{
    /// <summary>Mount the share at startup.</summary>
    public bool Enabled { get; set; }

    /// <summary>UNC path.</summary>
    public string UncPath { get; set; } = "\\\\nas01\\games";

    /// <summary>Drive letter to map.</summary>
    [StringLength(1, MinimumLength = 1)]
    public string DriveLetter { get; set; } = "G";

    /// <summary>DPAPI file with <c>{ username, password }</c> (relative to ProgramData).</summary>
    public string CredentialsRef { get; set; } = "secure\\share.cred";

    /// <summary>Mount attempts.</summary>
    [Range(1, 20)]
    public int MountRetries { get; set; } = 3;

    /// <summary>
    /// Legacy iSCSI target. The Agent no longer mounts iSCSI: the games library volume over iSCSI is
    /// ClubDisklessHelper's job (docs/DISKLESS.md). The key still parses so old files validate, but a non-null value
    /// makes the Agent mount nothing (fail closed) and log an error.
    /// </summary>
    public IscsiSettings? Iscsi { get; set; }
}

/// <summary><c>agent.json → storage.gamesShare.iscsi</c> (legacy, refused; see <see cref="GamesShareSettings.Iscsi"/>). Other old keys such as <c>readOnly</c> are skipped.</summary>
public sealed class IscsiSettings
{
    /// <summary>Portal <c>host:port</c> (only logged).</summary>
    public string Portal { get; set; } = "";

    /// <summary>Target IQN (only logged).</summary>
    public string TargetIqn { get; set; } = "";
}

/// <summary><c>agent.json → updates</c>.</summary>
public sealed class UpdatesSettings
{
    /// <summary>Check for updates on a schedule; <see langword="false"/> leaves only explicit checks (IPC <c>update.check</c>, the server's <c>update</c> command).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Channel (policy overrides).</summary>
    public UpdateChannel Channel { get; set; } = UpdateChannel.Stable;

    /// <summary>Manifest check interval.</summary>
    [Range(60, 604800)]
    public int CheckIntervalSec { get; set; } = 3600;

    /// <summary>Apply staged updates automatically when idle.</summary>
    public bool AutoInstall { get; set; } = true;

    /// <summary>Local-time window for non-mandatory updates; <see langword="null"/> = any time when idle.</summary>
    public UpdateApplyWindowSettings? ApplyWindow { get; set; } = new();

    /// <summary>PEM public key used to verify package signatures.</summary>
    [Required]
    public string PublicKeyPath { get; set; } = "C:\\Program Files\\ClubShell\\Agent\\update-public.pem";

    /// <summary>
    /// Refuse a package whose manifest carries no publisher signature (<c>manifestSignature</c>). Off while club servers that
    /// do not pass it on are still in use; one that is there and wrong is refused either way. Local only: the server cannot
    /// change it.
    /// </summary>
    public bool RequireManifestSignature { get; set; }

    /// <summary>Download directory (relative to ProgramData).</summary>
    [Required]
    public string DownloadDir { get; set; } = "cache\\updates";
}

/// <summary><c>agent.json → updates.applyWindow</c>; <see cref="To"/> &lt; <see cref="From"/> wraps midnight.</summary>
public sealed class UpdateApplyWindowSettings
{
    /// <summary>Window start (local <c>HH:mm</c>).</summary>
    public TimeOnly From { get; set; } = new(4, 0);

    /// <summary>Window end (local <c>HH:mm</c>).</summary>
    public TimeOnly To { get; set; } = new(7, 0);

    /// <summary>Contract form.</summary>
    public TimeWindow ToTimeWindow() => new(From, To);

    /// <summary><see langword="true"/> when <paramref name="time"/> falls inside the window (midnight wrap supported).</summary>
    public bool Contains(TimeOnly time) => From <= To ? time >= From && time < To : time >= From || time < To;
}

/// <summary><c>agent.json → telemetry</c>.</summary>
public sealed class TelemetrySettings
{
    /// <summary>Telemetry enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Local sampling / <c>sys.metrics</c> interval.</summary>
    [Range(1, 3600)]
    public int MetricsIntervalSec { get; set; } = 5;

    /// <summary>Batch upload interval.</summary>
    [Range(5, 86400)]
    public int UploadIntervalSec { get; set; } = 60;

    /// <summary>Hardware inventory rescan interval.</summary>
    [Range(60, 604800)]
    public int HardwareRescanSec { get; set; } = 3600;
}

/// <summary><c>agent.json → anticheat</c>.</summary>
public sealed class AntiCheatSettings
{
    /// <summary>Check interval.</summary>
    [Range(5, 86400)]
    public int CheckIntervalSec { get; set; } = 30;

    /// <summary>Require Secure Boot.</summary>
    public bool RequireSecureBoot { get; set; }

    /// <summary>Require a TPM.</summary>
    public bool RequireTpm { get; set; }

    /// <summary>
    /// Require hypervisor-enforced code integrity. Off by default because VBS costs frames and many clubs disable it;
    /// clubs whose titles are checked for it (FACEIT, Vanguard) turn it on and get <c>hvciOff</c> as a violation
    /// instead of a log line, including when the hypervisor itself is off in the boot configuration.
    /// </summary>
    public bool RequireHvci { get; set; }

    /// <summary>Report violations to the server.</summary>
    public bool ReportViolations { get; set; } = true;
}

/// <summary><c>agent.json → remoteAdmin</c>.</summary>
public sealed class RemoteAdminSettings
{
    /// <summary>Allow screenshots.</summary>
    public bool AllowScreenCapture { get; set; } = true;

    /// <summary>Allow remote input (never while a game with an anti-cheat runs). Off until the server config turns it on.</summary>
    public bool AllowRemoteInput { get; set; }

    /// <summary>Capture frame rate.</summary>
    [Range(1, 60)]
    public int CaptureFps { get; set; } = 5;

    /// <summary>JPEG quality.</summary>
    [Range(1, 100)]
    public int CaptureQuality { get; set; } = 60;

    /// <summary>Show the on-screen indicator during remote control.</summary>
    public bool ShowIndicator { get; set; } = true;
}

/// <summary><c>agent.json → power</c>.</summary>
public sealed class PowerSettings
{
    /// <summary>Send/accept Wake-on-LAN.</summary>
    public bool WolEnabled { get; set; } = true;

    /// <summary>Grace period before shutdown/reboot.</summary>
    [Range(0, 3600)]
    public int ShutdownGraceSec { get; set; } = 20;

    /// <summary>Allow the Shell to request a reboot.</summary>
    public bool AllowShellReboot { get; set; } = true;
}

/// <summary><c>agent.json → logging</c>.</summary>
public sealed class LoggingSettings
{
    /// <summary>Minimum level: <c>Verbose|Debug|Information|Warning|Error|Fatal</c>.</summary>
    [Required]
    [RegularExpression("^(Verbose|Debug|Information|Warning|Error|Fatal)$")]
    public string Level { get; set; } = "Information";

    /// <summary>Log directory (relative to ProgramData).</summary>
    [Required]
    public string Directory { get; set; } = "logs";

    /// <summary>Retention in days.</summary>
    [Range(1, 3650)]
    public int RetainDays { get; set; } = 14;

    /// <summary>Per-file size cap.</summary>
    [Range(1, 10240)]
    public int MaxFileMb { get; set; } = 20;

    /// <summary>Mirror Warning+ to the Windows Event Log.</summary>
    public bool EventLog { get; set; } = true;
}

/// <summary>Directory layout; every relative entry is resolved against <see cref="ProgramData"/>.</summary>
public sealed class PathsSettings
{
    /// <summary>Root directory.</summary>
    [Required]
    public string ProgramData { get; set; } = ClubShellPaths.ProgramData;

    /// <summary>Cache directory.</summary>
    [Required]
    public string Cache { get; set; } = ClubShellPaths.CacheDirName;

    /// <summary>Logs directory (informational; <c>logging.directory</c> is authoritative).</summary>
    [Required]
    public string Logs { get; set; } = ClubShellPaths.LogsDirName;

    /// <summary>Secrets directory.</summary>
    [Required]
    public string Secure { get; set; } = ClubShellPaths.SecureDirName;

    /// <summary>
    /// Directory that survives a reboot on a PC whose system drive is reset at every boot (a diskless seat): when set,
    /// <see cref="Secure"/> (agent tokens, signing secret, kiosk password, HWID fallback), <c>agent-identity.json</c>, the
    /// offline outbox (<c>offline.storePath</c>) and the power-command acks live under it instead of
    /// <see cref="ProgramData"/>, so the PC neither registers anew nor loses unsent events at every boot. The Agent
    /// creates it accessible to SYSTEM and Administrators only. <see langword="null"/>: everything under <see cref="ProgramData"/>.
    /// </summary>
    public string? Persistent { get; set; }

    /// <summary>Themes directory.</summary>
    [Required]
    public string Themes { get; set; } = ClubShellPaths.ThemesDirName;

    /// <summary>Staged-update directory.</summary>
    [Required]
    public string PendingUpdate { get; set; } = ClubShellPaths.PendingUpdateDirName;
}

/// <summary>One key of <see cref="GamesSettings.RegistryDefaults"/>.</summary>
public sealed class GameRegistryDefault
{
    private static readonly string[] PolicyKeys = [@"Software\Policies", @"Software\Microsoft\Windows\CurrentVersion\Policies"];

    /// <summary>Key under the player's HKCU, e.g. <c>Software\Valve\Half-Life\Settings</c> (an <c>HKCU\</c> prefix is accepted).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>REG_DWORD values by name.</summary>
    public Dictionary<string, int> Dwords { get; set; } = new();

    /// <summary>REG_SZ values by name.</summary>
    public Dictionary<string, string> Strings { get; set; } = new();

    /// <summary>
    /// <paramref name="key"/> relative to HKCU (<c>Software\…</c>), or <see langword="null"/> when it is not under
    /// <c>Software</c> or lies in the policy keys the kiosk lockdown writes.
    /// </summary>
    public static string? NormalizeKey(string? key)
    {
        string k = (key ?? string.Empty).Trim().Replace('/', '\\').Trim('\\');
        foreach (string prefix in new[] { @"HKCU\", @"HKEY_CURRENT_USER\" })
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                k = k[prefix.Length..].TrimStart('\\');
            }
        }

        string[] parts = k.Split('\\');
        if (parts.Length < 2 || !parts[0].Equals("Software", StringComparison.OrdinalIgnoreCase) || parts.Any(p => p.Length == 0 || p is "." or ".."))
        {
            return null;
        }

        foreach (string policy in PolicyKeys)
        {
            if (k.Equals(policy, StringComparison.OrdinalIgnoreCase) || k.StartsWith(policy + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return k;
    }
}

/// <summary>
/// Validates <see cref="AgentSettings"/>: DataAnnotations on every nested settings object plus semantic checks
/// (absolute <c>http(s)</c>/<c>ws(s)</c> URLs, retry bounds). Registered as <see cref="IValidateOptions{TOptions}"/>.
/// </summary>
public sealed class AgentSettingsValidator : IValidateOptions<AgentSettings>
{
    /// <summary>Validates <paramref name="settings"/> and returns the list of problems (empty when valid).</summary>
    public static IReadOnlyList<string> Check(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<string>();
        ValidateObject(settings, "", errors);

        if (!Uri.TryCreate(settings.Server?.BaseUrl, UriKind.Absolute, out var baseUrl) || (baseUrl.Scheme != Uri.UriSchemeHttps && baseUrl.Scheme != Uri.UriSchemeHttp))
        {
            errors.Add("server.baseUrl: must be an absolute http(s) URL");
        }

        if (!Uri.TryCreate(settings.Server?.WsUrl, UriKind.Absolute, out var wsUrl) || (wsUrl.Scheme != Uri.UriSchemeWss && wsUrl.Scheme != Uri.UriSchemeWs))
        {
            errors.Add("server.wsUrl: must be an absolute ws(s) URL");
        }

        if (settings.Server?.Retry is { } retry && retry.MaxDelayMs < retry.BaseDelayMs)
        {
            errors.Add("server.retry.maxDelayMs: must be >= baseDelayMs");
        }

        if (settings.Session?.WarningMinutes is { } marks && Array.Exists(marks, m => m <= 0))
        {
            errors.Add("session.warningMinutes: every mark must be > 0");
        }

        for (int i = 0; i < (settings.Games?.RegistryDefaults?.Count ?? 0); i++)
        {
            if (GameRegistryDefault.NormalizeKey(settings.Games!.RegistryDefaults[i].Key) is null)
            {
                errors.Add($"games.registryDefaults[{i}].key: must be a key under HKCU\\Software, outside the policy keys");
            }
        }

        return errors;
    }

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, AgentSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = Check(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void ValidateObject(object instance, string path, List<string> errors)
    {
        var results = new List<ValidationResult>();
        if (!Validator.TryValidateObject(instance, new ValidationContext(instance), results, validateAllProperties: true))
        {
            foreach (var result in results)
            {
                var members = string.Join(", ", result.MemberNames.Select(m => JsonNamingPolicy.CamelCase.ConvertName(m)));
                errors.Add($"{path}{members}: {result.ErrorMessage}");
            }
        }

        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0 || property.PropertyType.Namespace != typeof(AgentSettings).Namespace)
            {
                continue;
            }

            if (property.GetValue(instance) is { } child)
            {
                ValidateObject(child, $"{path}{JsonNamingPolicy.CamelCase.ConvertName(property.Name)}.", errors);
            }
        }
    }
}
