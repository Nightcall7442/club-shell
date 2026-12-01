using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClubShell.Agent.Policy;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Users;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using Microsoft.Extensions.Options;
using PcPolicy = ClubShell.Contracts.Pcs.Policy;
using ShellClub = ClubShell.Contracts.Pcs.ShellClub;

namespace ClubShell.Agent.Ipc.Handlers;

/// <summary>
/// The UI-facing subset of <c>shell.json</c> (IPC_PROTOCOL.md §6.21), read and written by the Agent on behalf of the
/// Shell. Keys map onto the <c>shell.json</c> schema (<c>locale</c>, <c>theme</c>, <c>sound.*</c>, <c>idle.timeoutSec</c>,
/// <c>ui.showMetricsOverlay</c>, <c>kiosk.allowVirtualKeyboard</c>, <c>kiosk.adminPinHash</c>, <c>features.*</c>) so the
/// Shell reads the same file at start. Writes are atomic (temp file + rename); the parsed document is cached and
/// re-read when the file changes on disk.
/// </summary>
public sealed class ShellSettingsStore
{
    /// <summary>Theme id assumed when <c>shell.json</c> has none.</summary>
    public const string DefaultTheme = "default";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly ILogger<ShellSettingsStore> _logger;
    private readonly object _gate = new();
    private JsonObject? _document;
    private DateTime _documentWriteTimeUtc;
    private bool _warnedPinInShellJson;
    private UserPrefs? _account;

    /// <summary>Creates the store.</summary>
    public ShellSettingsStore(IOptionsMonitor<AgentSettings> settings, ILogger<ShellSettingsStore> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _logger = logger;
    }

    /// <summary><c>&lt;paths.programData&gt;\shell.json</c>.</summary>
    public string FilePath => _settings.CurrentValue.ResolvePath(ClubShellPaths.ShellJsonFileName);

    /// <summary>Defaults shipped next to the Agent (<c>config\shell.default.json</c>), used when <see cref="FilePath"/> is absent.</summary>
    public string ShippedDefaultsPath => Path.Combine(AppContext.BaseDirectory, "config", "shell.default.json");

    /// <summary>
    /// Raised after the signed-in member changed one of their account preferences (<see cref="Apply"/>,
    /// <see cref="SetVolume"/>, <see cref="SetLocale"/> while <see cref="Account"/> is set); not by <see cref="SetAccount"/>.
    /// </summary>
    public event EventHandler? AccountChanged;

    /// <summary>
    /// The signed-in member's account preferences laid over <c>shell.json</c> (D-86), or <see langword="null"/> with
    /// nobody or a guest signed in. While set, theme, locale, volume, muted, UI sounds and the metrics overlay read from
    /// it where the member chose them, and writes of those go to it, not to the file: the PC's own (club) values are
    /// back the moment it is cleared at sign-out.
    /// </summary>
    public UserPrefs? Account
    {
        get
        {
            lock (_gate)
            {
                return _account;
            }
        }
    }

    /// <summary>Lays <paramref name="prefs"/> over the PC's settings, or clears the overlay (<see langword="null"/>).</summary>
    public void SetAccount(UserPrefs? prefs)
    {
        lock (_gate)
        {
            _account = prefs;
        }
    }

    /// <summary>Themes installed under <c>paths.themes</c> (file names without extension) plus the PC's configured theme.</summary>
    public IReadOnlyList<string> AvailableThemes
    {
        get
        {
            string configured;
            lock (_gate)
            {
                configured = Map(Load()).Theme;
            }

            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { configured };
            try
            {
                string dir = _settings.CurrentValue.ThemesDir;
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
                    {
                        names.Add(Path.GetFileNameWithoutExtension(file));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Themes directory could not be listed");
            }

            return names.ToList();
        }
    }

    /// <summary>The admin PIN file: <c>secure\admin-pin</c> (SYSTEM and Administrators only), written by <c>set-admin-pin.ps1</c>.</summary>
    public string AdminPinPath => _settings.CurrentValue.ResolvePath(Path.Combine(ClubShellPaths.SecureDirName, "admin-pin"));

    /// <summary>
    /// The admin PIN hash (<c>pbkdf2$…</c>) from <see cref="AdminPinPath"/>, or <see langword="null"/> when no admin PIN is
    /// set. <c>shell.json → kiosk.adminPinHash</c> is ignored: the kiosk account can read shell.json, and a short PIN
    /// falls to an offline guess against its hash in seconds.
    /// </summary>
    public string? AdminPinHash
    {
        get
        {
            try
            {
                if (File.Exists(AdminPinPath))
                {
                    string hash = File.ReadAllText(AdminPinPath).Trim();
                    return hash.Length > 0 ? hash : null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Admin PIN file {Path} could not be read", AdminPinPath);
                return null;
            }

            lock (_gate)
            {
                if (GetString(Load()["kiosk"]?["adminPinHash"]) is not null && !_warnedPinInShellJson)
                {
                    _warnedPinInShellJson = true;
                    _logger.LogWarning("shell.json kiosk.adminPinHash is ignored (players can read shell.json); set the PIN with set-admin-pin.ps1");
                }
            }

            return null;
        }
    }

    /// <summary>Feature toggles (<c>features.*</c>; shop, chat, booking, tournaments and topup default off, the rest on).</summary>
    public ShellFeatures Features => Get().Features;

    /// <summary>Current settings: the PC's, with the signed-in member's account preferences over them.</summary>
    public ShellSettings Get()
    {
        lock (_gate)
        {
            return Overlay(Map(Load()));
        }
    }

    /// <summary>The PC's own settings (<c>shell.json</c>), whoever is signed in.</summary>
    public ShellSettings GetDevice()
    {
        lock (_gate)
        {
            return Map(Load()) with { Favorites = Array.Empty<string>() };
        }
    }

    /// <summary>
    /// Merges <paramref name="patch"/> (callers validate first) and returns the result: into the member's account
    /// preferences for the keys they carry while <see cref="Account"/> is set, into <c>shell.json</c> for the rest.
    /// </summary>
    public ShellSettings Apply(SettingsSetRequest patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        bool accountChanged;
        ShellSettings result;
        lock (_gate)
        {
            accountChanged = _account is { } account && SetAccountCore(account with
            {
                Theme = patch.Theme ?? account.Theme,
                Locale = patch.Locale ?? account.Locale,
                Volume = patch.Volume ?? account.Volume,
                Muted = patch.Muted ?? account.Muted,
                UiSounds = patch.UiSounds ?? account.UiSounds,
                ShowMetricsOverlay = patch.ShowMetricsOverlay ?? account.ShowMetricsOverlay,
                Favorites = patch.Favorites ?? account.Favorites,
                Mouse = patch.Mouse ?? account.Mouse,
            });
            SettingsSetRequest device = _account is null
                ? patch with { Favorites = null, Mouse = null }
                : new SettingsSetRequest(IdleTimeoutSec: patch.IdleTimeoutSec, AllowVirtualKeyboard: patch.AllowVirtualKeyboard);
            result = device.IsEmpty ? Get() : ApplyDevice(device);
        }

        if (accountChanged)
        {
            AccountChanged?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    /// <summary>Replaces the overlay with <paramref name="next"/>; <see langword="true"/> when that changed it. Under <see cref="_gate"/>.</summary>
    private bool SetAccountCore(UserPrefs next)
    {
        bool changed = _account is not { } current || !SamePrefs(current, next);
        _account = next;
        return changed;
    }

    /// <summary>Field by field, the favourites by their sequence (record equality compares the list by reference).</summary>
    public static bool SamePrefs(UserPrefs a, UserPrefs b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return a with { Favorites = null } == b with { Favorites = null }
               && (a.Favorites ?? Array.Empty<string>()).SequenceEqual(b.Favorites ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    /// <summary>
    /// <paramref name="device"/> with the account's choices over it. A theme this PC does not have keeps the PC's own
    /// (the member chose it on another PC); the favourites are empty without an account.
    /// </summary>
    private ShellSettings Overlay(ShellSettings device)
    {
        if (_account is not { } account)
        {
            return device with { Favorites = Array.Empty<string>(), AccountPrefs = false };
        }

        string theme = account.Theme is { } chosen && !string.Equals(chosen, device.Theme, StringComparison.OrdinalIgnoreCase)
                       && AvailableThemes.Contains(chosen, StringComparer.OrdinalIgnoreCase)
            ? chosen
            : device.Theme;
        return device with
        {
            Theme = theme,
            Locale = account.Locale is { } locale && locale != Locale.Unknown ? locale : device.Locale,
            Volume = account.Volume is { } volume ? Math.Clamp(volume, 0, 100) : device.Volume,
            Muted = account.Muted ?? device.Muted,
            UiSounds = account.UiSounds ?? device.UiSounds,
            ShowMetricsOverlay = account.ShowMetricsOverlay ?? device.ShowMetricsOverlay,
            Favorites = account.Favorites ?? Array.Empty<string>(),
            Mouse = account.Mouse,
            AccountPrefs = true,
        };
    }

    private ShellSettings ApplyDevice(SettingsSetRequest patch) =>
        Mutate(root =>
        {
            if (patch.Locale is { } locale)
            {
                root["locale"] = WireName(locale);
            }

            if (patch.Theme is { } theme)
            {
                root["theme"] = theme;
            }

            if (patch.Volume is { } volume)
            {
                Section(root, "sound")["volume"] = volume;
            }

            if (patch.Muted is { } muted)
            {
                Section(root, "sound")["muted"] = muted;
            }

            if (patch.IdleTimeoutSec is { } idle)
            {
                Section(root, "idle")["timeoutSec"] = idle;
            }

            if (patch.ShowMetricsOverlay is { } overlay)
            {
                Section(root, "ui")["showMetricsOverlay"] = overlay;
            }

            if (patch.AllowVirtualKeyboard is { } keyboard)
            {
                Section(root, "kiosk")["allowVirtualKeyboard"] = keyboard;
            }

            if (patch.UiSounds is { } sounds)
            {
                Section(root, "sound")["uiSounds"] = sounds;
            }
        });

    /// <summary>
    /// Merges the server's <c>shell</c> block from <c>GET /config</c> into <c>shell.json</c>. Only the keys the server
    /// sent are touched, so a player's own volume and locale survive. A feature the server turns off reaches the UI as
    /// <c>features.&lt;name&gt; = false</c>, which hides its tab and stops the screen behind it calling an endpoint the
    /// server does not implement. The running Shell re-reads the file at its next start; there is no live push.
    /// </summary>
    public ShellSettings ApplyServerOverride(ClubShell.Contracts.Pcs.ShellConfigOverride shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        return Mutate(root =>
        {
            if (shell.Locale is { } locale && locale != Locale.Unknown)
            {
                root["locale"] = WireName(locale);
            }

            if (!string.IsNullOrWhiteSpace(shell.Theme))
            {
                root["theme"] = shell.Theme;
            }

            MergeSection(root, "features", shell.Features);
            MergeSection(root, "ads", shell.Ads);
            MergeSection(root, "idle", shell.Idle);
            if (shell.Club is { } club)
            {
                // Replaced as a whole: a banner the owner deleted must disappear, not linger from the last merge.
                root["club"] = JsonSerializer.SerializeToNode(club, JsonDefaults.TypeInfo<ShellClub>());
            }
        });
    }

    /// <summary>Copies the top-level keys of <paramref name="element"/> into <paramref name="name"/>; anything that is not an object is ignored.</summary>
    private static void MergeSection(JsonObject root, string name, JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value)
        {
            return;
        }

        JsonObject section = Section(root, name);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            section[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
    }

    /// <summary>Persists the volume (<c>sound.volume</c> / <c>sound.muted</c>, or the member's account while signed in).</summary>
    public VolumeState SetVolume(int level, bool? muted)
    {
        ShellSettings result = Apply(new SettingsSetRequest(Volume: Math.Clamp(level, 0, 100), Muted: muted));
        return new VolumeState(result.Volume, result.Muted);
    }

    /// <summary>Persists the UI locale (to the member's account while signed in).</summary>
    public Locale SetLocale(Locale locale) => Apply(new SettingsSetRequest(Locale: locale)).Locale;

    /// <summary>Wire form of a locale (<c>en</c>, <c>ru</c>, <c>uz</c>).</summary>
    public static string WireName(Locale locale) => locale.ToString().ToLowerInvariant();

    private static JsonObject Section(JsonObject root, string name)
    {
        if (root[name] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        root[name] = created;
        return created;
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static int GetInt(JsonNode? node, int fallback)
    {
        if (node is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue(out int i))
        {
            return i;
        }

        return value.TryGetValue(out double d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : fallback;
    }

    private static bool GetBool(JsonNode? node, bool fallback) =>
        node is JsonValue value && value.TryGetValue(out bool b) ? b : fallback;

    private static ShellSettings Map(JsonObject root)
    {
        JsonNode? sound = root["sound"];
        JsonNode? features = root["features"];
        string localeText = GetString(root["locale"]) ?? "ru";
        Locale locale = Enum.TryParse(localeText, ignoreCase: true, out Locale parsed) && parsed != Locale.Unknown ? parsed : Locale.Ru;
        return new ShellSettings(
            locale,
            GetString(root["theme"]) ?? DefaultTheme,
            Array.Empty<string>(),
            Math.Clamp(GetInt(sound?["volume"], GetInt(sound?["defaultVolume"], 60)), 0, 100),
            GetBool(sound?["muted"], false),
            Math.Max(0, GetInt(root["idle"]?["timeoutSec"], 300)),
            GetBool(root["ui"]?["showMetricsOverlay"], false),
            GetBool(root["kiosk"]?["allowVirtualKeyboard"], true),
            GetBool(sound?["uiSounds"], true),
            // Server-backed sections stay off until shell.json (the server's config) turns them on.
            new ShellFeatures(
                GetBool(features?["shop"], false),
                GetBool(features?["chat"], false),
                GetBool(features?["booking"], false),
                GetBool(features?["tournaments"], false),
                GetBool(features?["profile"], true),
                GetBool(features?["topup"], false),
                GetBool(features?["apps"], true),
                GetBool(features?["callAdmin"], true),
                GetBool(features?["qrLogin"], false),
                GetBool(features?["gpuPanel"], false),
                GetBool(features?["lockScreenPower"], true)),
            MapClub(root["club"]));
    }

    /// <summary>Reads <c>shell.json → club</c>; anything malformed reads as "no club branding" rather than failing settings.</summary>
    private static ShellClub? MapClub(JsonNode? node)
    {
        if (node is not JsonObject)
        {
            return null;
        }

        try
        {
            return node.Deserialize(JsonDefaults.TypeInfo<ShellClub>());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ShellSettings Mutate(Action<JsonObject> mutate)
    {
        lock (_gate)
        {
            JsonObject root = Load();
            mutate(root);
            Save(root);
            return Overlay(Map(root));
        }
    }

    private JsonObject Load()
    {
        string path = FilePath;
        DateTime writeTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (_document is not null && writeTime == _documentWriteTimeUtc)
        {
            return _document;
        }

        JsonObject? loaded = TryRead(path, ownFile: true) ?? TryRead(ShippedDefaultsPath, ownFile: false);
        _document = loaded ?? new JsonObject { ["version"] = 1 };
        _documentWriteTimeUtc = writeTime;
        return _document;
    }

    /// <summary>
    /// Reads a settings document. D-124: <paramref name="ownFile"/> (<c>shell.json</c> in ProgramData) zeroed by a power cut
    /// is moved aside to <c>shell.json.corrupt-&lt;time&gt;</c>; a hand-edited one with a syntax error is only reported.
    /// </summary>
    private JsonObject? TryRead(string path, bool ownFile)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            byte[] bytes = File.ReadAllBytes(path);
            if (StateFile.LooksDamaged(bytes))
            {
                if (ownFile)
                {
                    _ = StateFile.Quarantine(path, "empty or zero bytes", _logger);
                }
                else
                {
                    _logger.LogWarning("Shipped shell settings {Path} are damaged (empty or zero bytes); ignored", path);
                }

                return null;
            }

            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "shell settings at {Path} could not be read", path);
            return null;
        }
    }

    private void Save(JsonObject root)
    {
        string path = FilePath;
        AtomicFile.WriteAllText(path, root.ToJsonString(WriteOptions));
        _documentWriteTimeUtc = File.GetLastWriteTimeUtc(path);
        _document = root;
        _logger.LogDebug("shell.json saved");
    }
}

/// <summary><c>policy.*</c> and <c>settings.*</c> requests (IPC_PROTOCOL.md §7.11, §7.13).</summary>
public sealed class PolicyHandlers : IIpcHandlerGroup
{
    /// <summary>Longest accepted <c>idleTimeoutSec</c> (24 h); 0 disables idle handling.</summary>
    public const int MaxIdleTimeoutSec = 86_400;

    private readonly PolicyStore _store;
    private readonly IPolicyEnforcer _enforcer;
    private readonly ShellSettingsStore _shellSettings;
    private readonly ILogger<PolicyHandlers> _logger;

    /// <summary>Creates the group.</summary>
    public PolicyHandlers(PolicyStore store, IPolicyEnforcer enforcer, ShellSettingsStore shellSettings, ILogger<PolicyHandlers> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(enforcer);
        ArgumentNullException.ThrowIfNull(shellSettings);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _enforcer = enforcer;
        _shellSettings = shellSettings;
        _logger = logger;
    }

    /// <inheritdoc />
    public void Register(MessageDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.RegisterNoPayload<PcPolicy>(IpcMessages.Policy.Get, GetPolicyAsync);
        dispatcher.RegisterOptional<PolicyReloadRequest, PolicyReloadResponse>(IpcMessages.Policy.Reload, ReloadAsync);
        dispatcher.RegisterNoPayload<ShellSettings>(IpcMessages.Settings.Get, (_, _) => Task.FromResult(Effective(_shellSettings.Get())));
        dispatcher.Register<SettingsSetRequest, ShellSettings>(IpcMessages.Settings.Set, SetAsync);
    }

    /// <summary>Effective settings: the stored ones with policy locks and the theme list applied.</summary>
    public ShellSettings Effective(ShellSettings stored) => Effective(stored, _shellSettings, _enforcer);

    /// <summary>Effective settings (see <see cref="Effective(ShellSettings)"/>) for the ones outside this group that push them.</summary>
    public static ShellSettings Effective(ShellSettings stored, ShellSettingsStore shellSettings, IPolicyEnforcer enforcer)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(shellSettings);
        ArgumentNullException.ThrowIfNull(enforcer);
        bool keyboardAllowed = enforcer.Current?.Kiosk.AllowVirtualKeyboard ?? true;
        return stored with
        {
            AvailableThemes = shellSettings.AvailableThemes,
            AllowVirtualKeyboard = stored.AllowVirtualKeyboard && keyboardAllowed,
            Favorites = stored.Favorites ?? Array.Empty<string>(),
        };
    }

    private async Task<PcPolicy> GetPolicyAsync(IpcContext context, CancellationToken cancellationToken)
    {
        if (_enforcer.Current is { } current)
        {
            return current;
        }

        if (_store.Last is { } last)
        {
            return last;
        }

        try
        {
            return (await _store.LoadAsync(force: false, cancellationToken).ConfigureAwait(false)).Policy;
        }
        catch (InvalidOperationException ex)
        {
            throw IpcError.ServerUnavailable(ex.Message).ToException();
        }
    }

    private async Task<PolicyReloadResponse> ReloadAsync(IpcContext context, PolicyReloadRequest? request, CancellationToken cancellationToken)
    {
        bool force = request?.Force ?? false;
        PcPolicy policy;
        PolicySource source;
        try
        {
            (policy, source) = await _store.LoadAsync(force, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "policy.reload (force={Force}) found no policy", force);
            throw IpcError.ServerUnavailable("No policy available from the server or the cache").ToException();
        }

        PolicyApplyResult result = await _enforcer.ApplyAsync(policy, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("policy.reload: v{Version} from {Source}, applied={Applied}, changed={Changed}", policy.Version, source, result.Applied, string.Join(",", result.Changed));
        return new PolicyReloadResponse(policy, source, result.Applied, result.Changed);
    }

    private Task<ShellSettings> SetAsync(IpcContext context, SettingsSetRequest request, CancellationToken cancellationToken)
    {
        if (request.IsEmpty)
        {
            throw IpcError.Validation("payload", "empty", "At least one setting must be given").ToException();
        }

        if (request.Volume is { } volume && volume is < 0 or > 100)
        {
            throw IpcError.Validation("volume", "range").ToException();
        }

        if (request.IdleTimeoutSec is { } idle && idle is < 0 or > MaxIdleTimeoutSec)
        {
            throw IpcError.Validation("idleTimeoutSec", "range").ToException();
        }

        if (request.Theme is { } theme)
        {
            if (string.IsNullOrWhiteSpace(theme) || theme.Length > 64 || theme.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw IpcError.Validation("theme", "format").ToException();
            }

            if (!_shellSettings.AvailableThemes.Contains(theme, StringComparer.OrdinalIgnoreCase))
            {
                throw IpcError.Validation("theme", "unknown", $"Theme '{theme}' is not installed").ToException();
            }
        }

        if (request.AllowVirtualKeyboard == true && _enforcer.Current is { Kiosk.AllowVirtualKeyboard: false })
        {
            throw IpcError.PolicyDenied("kiosk.allowVirtualKeyboard", "allowVirtualKeyboard").ToException();
        }

        if (request.Favorites is { } favorites)
        {
            // Favourites live on the member's account (D-86): a guest or an empty PC has nowhere to keep them.
            if (context.User is not { Role: not UserRole.Guest } || _shellSettings.Account is null)
            {
                throw IpcError.Forbidden("Favourites need a member's account", "noAccount").ToException();
            }

            if (UserPrefs.Check(new UserPrefs(Favorites: favorites)) is var (field, reason))
            {
                throw IpcError.Validation(field, reason).ToException();
            }
        }

        if (request.Mouse is { } mouse)
        {
            // The pointer settings follow the member's account (D-114); the PC's own are the club's, put back by the Shell.
            if (context.User is not { Role: not UserRole.Guest } || _shellSettings.Account is null)
            {
                throw IpcError.Forbidden("Mouse settings need a member's account", "noAccount").ToException();
            }

            if (UserPrefs.Check(new UserPrefs(Mouse: mouse)) is var (field, reason))
            {
                throw IpcError.Validation(field, reason).ToException();
            }
        }

        ShellSettings stored = _shellSettings.Apply(request);
        _logger.LogInformation("settings.set applied: {Fields}", DescribeFields(request));
        return Task.FromResult(Effective(stored));
    }

    private static string DescribeFields(SettingsSetRequest request)
    {
        var fields = new List<string>(8);
        if (request.Locale is not null)
        {
            fields.Add("locale");
        }

        if (request.Theme is not null)
        {
            fields.Add("theme");
        }

        if (request.Volume is not null)
        {
            fields.Add("volume");
        }

        if (request.Muted is not null)
        {
            fields.Add("muted");
        }

        if (request.IdleTimeoutSec is not null)
        {
            fields.Add("idleTimeoutSec");
        }

        if (request.ShowMetricsOverlay is not null)
        {
            fields.Add("showMetricsOverlay");
        }

        if (request.AllowVirtualKeyboard is not null)
        {
            fields.Add("allowVirtualKeyboard");
        }

        if (request.UiSounds is not null)
        {
            fields.Add("uiSounds");
        }

        if (request.Favorites is not null)
        {
            fields.Add("favorites");
        }

        if (request.Mouse is not null)
        {
            fields.Add("mouse");
        }

        return string.Join(",", fields);
    }
}
