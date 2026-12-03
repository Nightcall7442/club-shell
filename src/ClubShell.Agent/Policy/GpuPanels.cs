using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using ClubShell.Agent.Games;
using ClubShell.Agent.Ipc;
using ClubShell.Agent.Ipc.Handlers;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Sessions;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Windows.Hardware;
using ClubShell.Windows.Processes;
using ClubShell.Windows.Sessions;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

namespace ClubShell.Agent.Policy;

/// <summary>How a video card control panel is installed (<see cref="IGpuPanelHost.FindInstall"/>).</summary>
/// <param name="Kind">The panel.</param>
/// <param name="Images">Image names (<c>nvcplui.exe</c>) of the panel's own processes.</param>
/// <param name="Folder">Install folder: every process running from it is the panel's too; <see langword="null"/> when unknown.</param>
/// <param name="Source">How it was found, for the log.</param>
public sealed record GpuPanelInstall(GpuPanelKind Kind, IReadOnlyList<string> Images, string? Folder, string Source);

/// <summary>A process as <see cref="IGpuPanelHost"/> sees it.</summary>
/// <param name="Pid">Process id.</param>
/// <param name="SessionId">WTS session.</param>
/// <param name="Name">Image name with extension (<c>nvcplui.exe</c>).</param>
/// <param name="Path">Full image path when readable.</param>
public sealed record PanelProcess(int Pid, int SessionId, string Name, string? Path);

/// <summary>Who opens a panel (<see cref="GpuPanelService.Authorize"/>).</summary>
/// <param name="ByAdmin">The administrator, with the PIN's token.</param>
/// <param name="Who">For the log: <c>administrator</c> or the player.</param>
public sealed record GpuPanelCaller(bool ByAdmin, string Who);

/// <summary>The Windows side of <see cref="GpuPanelService"/>: hardware, packages, processes, the session; replaced in tests.</summary>
public interface IGpuPanelHost
{
    /// <summary>The PC's video cards (hardware inventory).</summary>
    Task<IReadOnlyList<GpuInfo>> GetGpusAsync(CancellationToken cancellationToken);

    /// <summary>WTS session of the logged-on kiosk, or <see langword="null"/>.</summary>
    int? KioskSessionId { get; }

    /// <summary>A play session is open (active, paused or locked).</summary>
    bool SessionOpen { get; }

    /// <summary>The signed-in player for the log, or <see langword="null"/>.</summary>
    string? Player { get; }

    /// <summary>The club lets players open the panel (<c>features.gpuPanel</c> of shell.json).</summary>
    bool PlayersAllowed { get; }

    /// <summary>Players may open AMD's and Intel's panels too (<c>games.gpuPanel.otherVendorsForPlayers</c>: their settings are not rolled back).</summary>
    bool OtherVendorsForPlayers { get; }

    /// <summary>NVIDIA's settings are rolled back to the baseline at boot (<c>games.gpuPanel.rollbackAtBoot</c>).</summary>
    bool RollbackAtBoot { get; }

    /// <summary>The panel as installed for the account logged on to <paramref name="sessionId"/>, or <see langword="null"/> when it is not.</summary>
    GpuPanelInstall? FindInstall(GpuPanelKind kind, int? sessionId);

    /// <summary>Processes running in <paramref name="sessionId"/>.</summary>
    IReadOnlyList<PanelProcess> Processes(int sessionId);

    /// <summary><paramref name="pid"/>, or <see langword="null"/> when it is gone or unreadable.</summary>
    PanelProcess? Describe(int pid);

    /// <summary>Closes <paramref name="pid"/> (its windows first, then the process); <see langword="true"/> when it is gone.</summary>
    bool Close(int pid);
}

/// <summary>
/// D-127: the video card's control panel over the Shell — «Панель NVIDIA» / «Настройки AMD» in the administrator menu (the
/// PIN's token) and, while a session is open and the club allows it (<c>features.gpuPanel</c>, on by default), for the
/// player in «Этот ПК». A monitor that only does 60 Hz in 4:3 modes needs NVIDIA's «scaling on the GPU, override the
/// games' scaling mode» for CS2's 4:3 stretched. The Shell asks here first (<c>sys.openGpuPanel</c>), then starts the
/// panel itself as the kiosk account, never elevated. Here the caller is checked — not only the hidden button — and,
/// while the panel runs, its processes (by image name and install folder) are <see cref="IProtectedProcesses">protected</see>
/// from the process allow-list. The allowance ends when the panel has no process left, when it never showed one within
/// <see cref="StartGrace"/>, or when the session it was opened in ends (or one starts after an administrator opened it):
/// then the panel is closed, so the next player does not inherit it. Its display settings are the driver's, machine-wide,
/// and stay — the profile reset does not revert them.
/// </summary>
public sealed class GpuPanelService : IProtectedProcesses, IDisposable
{
    /// <summary>NVIDIA Control Panel's package name (the part of its full name before the version).</summary>
    public const string NvidiaPackageName = "NVIDIACorp.NVIDIAControlPanel";

    /// <summary>NVIDIA's publisher id (the last part of the package full name).</summary>
    public const string NvidiaPublisherId = "56jybvy8sckqj";

    /// <summary>Intel Graphics Command Center's package name.</summary>
    public const string IntelPackageName = "AppUp.IntelGraphicsExperience";

    /// <summary>Intel's publisher id.</summary>
    public const string IntelPublisherId = "8j3eq9eme6ctt";

    /// <summary>NVIDIA's panel process.</summary>
    public const string NvidiaImage = "nvcplui.exe";

    /// <summary>AMD Software's process.</summary>
    public const string AmdImage = "RadeonSoftware.exe";

    /// <summary>Intel Graphics Command Center's process.</summary>
    public const string IntelImage = "IGCC.exe";

    /// <summary>A panel that never showed a process is given up after this long.</summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(60);

    /// <summary>How often the running panel is looked for.</summary>
    public static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(2);

    private readonly IGpuPanelHost _host;
    private readonly IClock _clock;
    private readonly ILogger<GpuPanelService> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly bool _watch;
    private readonly object _gate = new();
    private Allowance? _open;
    private string? _lastList;
    private bool _disposed;

    /// <summary>
    /// Creates the service. <paramref name="delay"/> replaces <see cref="Task.Delay(TimeSpan, CancellationToken)"/>, and
    /// <paramref name="watch"/> = <see langword="false"/> leaves the close check to <see cref="Tick"/> (tests).
    /// </summary>
    public GpuPanelService(IGpuPanelHost host, IClock clock, ILogger<GpuPanelService> logger, Func<TimeSpan, CancellationToken, Task>? delay = null, bool watch = true)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _host = host;
        _clock = clock;
        _logger = logger;
        _delay = delay ?? Task.Delay;
        _watch = watch;
    }

    /// <summary>The panel opened and still allowed, or <see langword="null"/>.</summary>
    public GpuPanelKind? OpenKind => _open?.Install.Kind;

    /// <summary>The vendor whose control panel serves a video card named <paramref name="name"/>, or <see langword="null"/>.</summary>
    public static GpuPanelKind? VendorOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (Has(name, "NVIDIA") || Has(name, "GeForce") || Has(name, "Quadro"))
        {
            return GpuPanelKind.Nvidia;
        }

        if (Has(name, "Radeon") || name.StartsWith("AMD ", StringComparison.OrdinalIgnoreCase) || Has(name, "Advanced Micro Devices"))
        {
            return GpuPanelKind.Amd;
        }

        // «Intel(R) UHD Graphics 770», «Intel(R) Arc(TM) A770»; not a «Microsoft Basic Display Adapter».
        return name.StartsWith("Intel", StringComparison.OrdinalIgnoreCase) ? GpuPanelKind.Intel : null;

        static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The panels the video cards in <paramref name="gpus"/> call for, NVIDIA first, each once.</summary>
    public static IReadOnlyList<GpuPanelKind> VendorsOf(IEnumerable<GpuInfo> gpus)
    {
        ArgumentNullException.ThrowIfNull(gpus);
        var found = gpus.Select(g => VendorOf(g.Model)).OfType<GpuPanelKind>().ToHashSet();
        return Enum.GetValues<GpuPanelKind>().Where(found.Contains).ToArray();
    }

    /// <summary>
    /// Whether <paramref name="packageFullName"/> (<c>NVIDIACorp.NVIDIAControlPanel_8.1.964.0_x64__56jybvy8sckqj</c>) is the
    /// Store package of <paramref name="kind"/>'s panel.
    /// </summary>
    public static bool IsPanelPackage(GpuPanelKind kind, string? packageFullName)
    {
        (string name, string publisher) = kind switch
        {
            GpuPanelKind.Nvidia => (NvidiaPackageName, NvidiaPublisherId),
            GpuPanelKind.Intel => (IntelPackageName, IntelPublisherId),
            _ => (string.Empty, string.Empty),
        };
        return name.Length > 0 && packageFullName is not null
            && packageFullName.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)
            && packageFullName.EndsWith("_" + publisher, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The Store package of <paramref name="kind"/>'s panel and how it was found, or <see langword="null"/>: registered for the
    /// kiosk account (<paramref name="userPackages"/>, its AppxAllUserStore key), else provisioned for every account
    /// (<paramref name="provisioned"/>: AppxAllUserStore\Applications — the kiosk profile is reset after every session and a
    /// fresh profile gets the provisioned apps registered only some time after the logon, or not at all when the profile was
    /// deleted under Windows' feet), else staged on the machine (<paramref name="staged"/>), else a package folder under
    /// WindowsApps that holds the panel's executable (<paramref name="folderHasImage"/>). A provisioned or staged package is
    /// installed as far as the player is concerned: the Shell registers it for the kiosk account before it starts it.
    /// </summary>
    public static (string Package, string Source)? FindStorePackage(
        GpuPanelKind kind,
        IEnumerable<string>? userPackages,
        IEnumerable<string>? provisioned,
        IEnumerable<string>? staged,
        string? folder,
        bool folderHasImage,
        string? who = null)
    {
        if (userPackages?.FirstOrDefault(n => IsPanelPackage(kind, n)) is { } registered)
        {
            return (registered, $"package {registered} registered for {who ?? "the kiosk account"}");
        }

        if (provisioned?.FirstOrDefault(n => IsPanelPackage(kind, n)) is { } forAll)
        {
            return (forAll, $"package {forAll} provisioned for all users (not registered for {who ?? "the kiosk account"} yet)");
        }

        if (staged?.FirstOrDefault(n => IsPanelPackage(kind, n)) is { } onMachine)
        {
            return (onMachine, $"package {onMachine} staged on the PC (not registered for {who ?? "the kiosk account"} yet)");
        }

        return folder is not null && folderHasImage
            ? (Path.GetFileName(folder.TrimEnd('\\', '/')), $"package folder {folder}")
            : null;
    }

    /// <summary>Image name of <paramref name="kind"/>'s panel process.</summary>
    public static string ImageOf(GpuPanelKind kind) => kind switch
    {
        GpuPanelKind.Nvidia => NvidiaImage,
        GpuPanelKind.Amd => AmdImage,
        _ => IntelImage,
    };

    /// <summary>Whether a process named <paramref name="name"/> at <paramref name="path"/> belongs to <paramref name="install"/>.</summary>
    public static bool IsPanelProcess(GpuPanelInstall install, string? name, string? path)
    {
        ArgumentNullException.ThrowIfNull(install);
        string image = !string.IsNullOrEmpty(name) ? name : Path.GetFileName(path ?? string.Empty);
        if (image.Length > 0 && install.Images.Any(i => string.Equals(i, image, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (install.Folder is not { Length: > 0 } folder || string.IsNullOrEmpty(path))
        {
            return false;
        }

        string dir = folder.Replace('/', '\\').TrimEnd('\\') + "\\";
        return path.Replace('/', '\\').StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Who may open the panel: the administrator with a valid <paramref name="adminToken"/>; without a token, a player while a
    /// session is open and the club allows it — AMD's and Intel's panels only with <paramref name="otherVendorsAllowed"/>
    /// too, as their settings are not rolled back (<paramref name="kind"/> <see langword="null"/>: the list, any panel). A
    /// token that is given and wrong is refused, never taken for a player.
    /// </summary>
    public static GpuPanelCaller Authorize(
        string? adminToken,
        Func<string?, bool> adminTokenValid,
        bool sessionOpen,
        bool playersAllowed,
        string? player,
        GpuPanelKind? kind = null,
        bool otherVendorsAllowed = false)
    {
        ArgumentNullException.ThrowIfNull(adminTokenValid);
        if (!string.IsNullOrEmpty(adminToken))
        {
            return adminTokenValid(adminToken)
                ? new GpuPanelCaller(true, "the administrator")
                : throw IpcError.Unauthorized("invalid or expired admin token").ToException();
        }

        if (!sessionOpen)
        {
            throw IpcError.Forbidden("A session must be open to open the video card panel", "noSession").ToException();
        }

        if (!playersAllowed)
        {
            throw IpcError.PolicyDenied("features.gpuPanel").ToException();
        }

        if (kind is { } k && k != GpuPanelKind.Nvidia && !otherVendorsAllowed)
        {
            throw IpcError.PolicyDenied("games.gpuPanel.otherVendorsForPlayers").ToException();
        }

        return new GpuPanelCaller(false, string.IsNullOrEmpty(player) ? "the player" : $"player {player}");
    }

    /// <summary>
    /// <c>sys.gpuPanels</c>: the panels of this PC's video card vendors, whether each is installed and open. Each answer that
    /// differs from the last one is logged at Information (vendors, how each install was found, what players may open, or
    /// why the player's list is refused), so a missing «Панель NVIDIA» button can be explained from the Agent log.
    /// </summary>
    public async Task<SysGpuPanelsResponse> ListAsync(SysGpuPanelsRequest request, Func<string?, bool> adminTokenValid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            _ = Authorize(request.AdminToken, adminTokenValid, _host.SessionOpen, _host.PlayersAllowed, _host.Player);
        }
        catch (IpcException ex)
        {
            LogListOnce($"Video card panels refused to {(string.IsNullOrEmpty(request.AdminToken) ? "the player" : "the administrator")}: {ex.Error.Code} {ex.Error.Message} (session open={_host.SessionOpen}, features.gpuPanel={_host.PlayersAllowed})");
            throw;
        }

        IReadOnlyList<GpuInfo> gpus = await _host.GetGpusAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<GpuPanelKind> vendors = VendorsOf(gpus);
        int? session = _host.KioskSessionId;
        GpuPanelKind? open = OpenKind;
        bool players = _host.SessionOpen && _host.PlayersAllowed;
        var installs = vendors.ToDictionary(kind => kind, kind => FindInstallSafe(kind, session));
        var items = vendors.Select(kind => new GpuPanelState(
            kind,
            installs[kind] is not null,
            open == kind,
            players && (kind == GpuPanelKind.Nvidia || _host.OtherVendorsForPlayers),
            kind == GpuPanelKind.Nvidia && _host.RollbackAtBoot)).ToArray();
        LogListOnce(items.Length == 0
            ? $"Video card panels: none (cards: {(gpus.Count == 0 ? "none found" : string.Join("; ", gpus.Select(g => g.Model)))}; no NVIDIA, AMD or Intel card)"
            : $"Video card panels (kiosk session {session?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, cards: {string.Join("; ", gpus.Select(g => g.Model))}): "
                + string.Join(", ", items.Select(i => $"{i.Kind} installed={i.Installed} ({installs[i.Kind]?.Source ?? "not found"}) open={i.Open} players={i.Players}")));
        return new SysGpuPanelsResponse(items);
    }

    private void LogListOnce(string message)
    {
        lock (_gate)
        {
            if (string.Equals(_lastList, message, StringComparison.Ordinal))
            {
                return;
            }

            _lastList = message;
        }

        _logger.LogInformation("{Panels}", message);
    }

    /// <summary>
    /// <c>sys.openGpuPanel</c>: checks the caller, the card and the install, and protects the panel's processes from now on;
    /// the Shell starts it next (or brings it forward when it runs already).
    /// </summary>
    public async Task<SysOpenGpuPanelResponse> OpenAsync(SysOpenGpuPanelRequest request, Func<string?, bool> adminTokenValid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        GpuPanelKind kind = request.Kind;
        if (!Enum.IsDefined(kind))
        {
            throw IpcError.Validation("kind", "unknown").ToException();
        }

        GpuPanelCaller caller = Authorize(request.AdminToken, adminTokenValid, _host.SessionOpen, _host.PlayersAllowed, _host.Player, kind, _host.OtherVendorsForPlayers);

        IReadOnlyList<GpuPanelKind> vendors = VendorsOf(await _host.GetGpusAsync(cancellationToken).ConfigureAwait(false));
        if (!vendors.Contains(kind))
        {
            _logger.LogWarning("{Kind} panel refused to {Who}: the PC has no {Kind} video card", kind, caller.Who, kind);
            throw IpcError.Of(ErrorCode.NotFound, $"No {kind} video card", new ReasonDetails("noGpu")).ToException();
        }

        if (_host.KioskSessionId is not { } session || session <= 0)
        {
            throw IpcError.Conflict("Nobody is logged on to the kiosk", "noKioskSession").ToException();
        }

        if (FindInstallSafe(kind, session) is not { } install)
        {
            _logger.LogWarning("{Kind} panel refused to {Who}: not installed for the kiosk account", kind, caller.Who);
            throw IpcError.Of(ErrorCode.NotFound, $"The {kind} panel is not installed", new ReasonDetails("notInstalled")).ToException();
        }

        List<int> running = PanelPids(install, session);
        Begin(install, session, caller, running.Count > 0);
        _logger.LogWarning(
            "{Kind} panel opened by {Who} in session {Session} ({Source}){Running}; allowed while it runs: {Images}{Folder}",
            kind,
            caller.Who,
            session,
            install.Source,
            running.Count > 0 ? $", running already as {string.Join(",", running)}" : string.Empty,
            string.Join(", ", install.Images),
            install.Folder is null ? string.Empty : $", everything in {install.Folder}");
        return new SysOpenGpuPanelResponse(kind, running.Count > 0, running, caller.ByAdmin);
    }

    /// <summary>
    /// One close check: ends the allowance once the panel has no process left (or never showed one within
    /// <see cref="StartGrace"/>), or closes the panel when the session it was opened in ended (or one started) or the kiosk
    /// session changed. <see langword="true"/> while it stays.
    /// </summary>
    public bool Tick()
    {
        Allowance? open = _open;
        if (open is null)
        {
            return false;
        }

        if (_host.KioskSessionId != open.SessionId)
        {
            End(open, "the kiosk session changed");
            return false;
        }

        List<int> pids = PanelPids(open.Install, open.SessionId);
        if (_host.SessionOpen != open.SessionWasOpen)
        {
            int closed = pids.Count(_host.Close);
            End(open, $"{(open.SessionWasOpen ? "the session ended" : "a session started")}: closed {closed} of its {pids.Count} process(es) for the next player");
            return false;
        }

        if (pids.Count > 0)
        {
            lock (_gate)
            {
                if (!open.EverSeen)
                {
                    _logger.LogInformation("{Kind} panel runs: pid(s) {Pids}", open.Install.Kind, string.Join(",", pids));
                }

                open.EverSeen = true;
            }

            return true;
        }

        if (open.EverSeen)
        {
            End(open, "it was closed");
            return false;
        }

        if (_clock.UtcNow - open.StartedAt >= StartGrace)
        {
            End(open, $"no process of it appeared within {(int)StartGrace.TotalSeconds} s");
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public bool IsProtected(int pid)
    {
        Allowance? open = _open;
        if (open is null || pid <= 4 || _host.Describe(pid) is not { } process || process.SessionId != open.SessionId)
        {
            return false;
        }

        if (!IsPanelProcess(open.Install, process.Name, process.Path))
        {
            return false;
        }

        _logger.LogInformation("{Kind} panel's process {Name} ({Pid}) allowed: {Who} opened the panel", open.Install.Kind, process.Name, pid, open.Caller.Who);
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Allowance? open;
        lock (_gate)
        {
            _disposed = true;
            open = _open;
        }

        if (open is not null)
        {
            End(open, "the Agent is stopping");
        }

        GC.SuppressFinalize(this);
    }

    private GpuPanelInstall? FindInstallSafe(GpuPanelKind kind, int? session)
    {
        try
        {
            return _host.FindInstall(kind, session);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or Win32Exception or IdentityNotMappedException)
        {
            _logger.LogWarning(ex, "{Kind} panel install could not be checked", kind);
            return null;
        }
    }

    private List<int> PanelPids(GpuPanelInstall install, int session) =>
        _host.Processes(session).Where(p => p.SessionId == session && IsPanelProcess(install, p.Name, p.Path)).Select(p => p.Pid).ToList();

    private void Begin(GpuPanelInstall install, int session, GpuPanelCaller caller, bool running)
    {
        var allowance = new Allowance(install, session, caller, _host.SessionOpen, _clock.UtcNow) { EverSeen = running };
        Allowance? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _open;
            _open = allowance;
        }

        if (previous is not null)
        {
            previous.Cts.Cancel();
            _logger.LogInformation("{Kind} panel allowance replaced by a new one ({New})", previous.Install.Kind, install.Kind);
        }

        if (_watch)
        {
            _ = WatchAsync(allowance);
        }
    }

    private void End(Allowance allowance, string why)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_open, allowance))
            {
                return;
            }

            _open = null;
        }

        allowance.Cts.Cancel();
        _logger.LogWarning(
            "{Kind} panel allowance ended after {Seconds} s: {Why}; its processes are no longer exempt from the process allow-list",
            allowance.Install.Kind,
            (int)(_clock.UtcNow - allowance.StartedAt).TotalSeconds,
            why);
    }

    private async Task WatchAsync(Allowance allowance)
    {
        try
        {
            while (!allowance.Cts.IsCancellationRequested)
            {
                await _delay(WatchInterval, allowance.Cts.Token).ConfigureAwait(false);
                if (!ReferenceEquals(_open, allowance) || !Tick())
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ended or replaced
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Kind} panel watch failed; the allowance ends", allowance.Install.Kind);
            End(allowance, "its watch failed");
        }
    }

    private sealed class Allowance(GpuPanelInstall install, int sessionId, GpuPanelCaller caller, bool sessionWasOpen, DateTimeOffset startedAt)
    {
        public GpuPanelInstall Install { get; } = install;

        public int SessionId { get; } = sessionId;

        public GpuPanelCaller Caller { get; } = caller;

        public bool SessionWasOpen { get; } = sessionWasOpen;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public bool EverSeen { get; set; }

        public CancellationTokenSource Cts { get; } = new();
    }
}

/// <summary><see cref="IGpuPanelHost"/> over the hardware inventory, the AppX registry, the process list and the session.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsGpuPanelHost : IGpuPanelHost
{
    private const string AppxUserStore = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore";
    private const string AmdKey = @"SOFTWARE\AMD\CN";
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(3);

    private readonly HardwareInventory _hardware;
    private readonly IKioskSessionLocator _kiosk;
    private readonly ShellUserContext _users;
    private readonly ShellSettingsStore _settings;
    private readonly ProcessKiller _killer;
    private readonly IServiceProvider _services;
    private readonly IOptionsMonitor<AgentSettings> _agent;
    private readonly ILogger<WindowsGpuPanelHost> _logger;

    /// <summary>
    /// Creates the host. The session service and the kiosk account are resolved from <paramref name="services"/> when
    /// used: the allow-list module that protects through this host sits under both.
    /// </summary>
    public WindowsGpuPanelHost(
        HardwareInventory hardware,
        IKioskSessionLocator kiosk,
        ShellUserContext users,
        ShellSettingsStore settings,
        ProcessKiller killer,
        IServiceProvider services,
        IOptionsMonitor<AgentSettings> agent,
        ILogger<WindowsGpuPanelHost> logger)
    {
        _agent = agent;
        _hardware = hardware;
        _kiosk = kiosk;
        _users = users;
        _settings = settings;
        _killer = killer;
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc />
    public int? KioskSessionId => _kiosk.ActiveSessionId;

    /// <inheritdoc />
    public bool SessionOpen => _services.GetService(typeof(ISessionService)) is ISessionService sessions && sessions.State.IsOpen();

    /// <inheritdoc />
    public string? Player => _users.User is { } user ? user.Username : null;

    /// <inheritdoc />
    public bool PlayersAllowed => _settings.Features.GpuPanel;

    /// <inheritdoc />
    public bool OtherVendorsForPlayers => _agent.CurrentValue.Games.GpuPanel.OtherVendorsForPlayers;

    /// <inheritdoc />
    public bool RollbackAtBoot => _agent.CurrentValue.Games.GpuPanel.RollbackAtBoot;

    /// <inheritdoc />
    public async Task<IReadOnlyList<GpuInfo>> GetGpusAsync(CancellationToken cancellationToken) =>
        (await _hardware.GetAsync(cancellationToken).ConfigureAwait(false)).Gpu;

    /// <inheritdoc />
    public GpuPanelInstall? FindInstall(GpuPanelKind kind, int? sessionId)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string image = GpuPanelService.ImageOf(kind);
        if ((kind is GpuPanelKind.Nvidia or GpuPanelKind.Intel) && FindPackage(kind, sessionId, image) is { } package)
        {
            return package;
        }

        // Classic installs: NVIDIA's «Standard» drivers, AMD Software (its folder from the registry first).
        var folders = new List<(string Dir, string Source)>();
        if (kind == GpuPanelKind.Amd)
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? cn = hklm.OpenSubKey(AmdKey);
            if (cn?.GetValue("InstallDir") is string dir && dir.Length > 0)
            {
                folders.Add((Environment.ExpandEnvironmentVariables(dir), @"HKLM\" + AmdKey + " InstallDir"));
            }

            folders.Add((Path.Combine(programFiles, "AMD", "CNext", "CNext"), "Program Files"));
        }
        else if (kind == GpuPanelKind.Nvidia)
        {
            folders.Add((Path.Combine(programFiles, "NVIDIA Corporation", "Control Panel Client"), "classic driver"));
        }

        foreach ((string folder, string source) in folders)
        {
            if (File.Exists(Path.Combine(folder, image)))
            {
                return new GpuPanelInstall(kind, [image], folder, $"{source}: {folder}");
            }
        }

        return null;
    }

    /// <inheritdoc />
    public IReadOnlyList<PanelProcess> Processes(int sessionId)
    {
        var result = new List<PanelProcess>();
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == sessionId)
                    {
                        result.Add(new PanelProcess(process.Id, sessionId, process.ProcessName + ".exe", ProcessLauncher.ImagePathOf(process.Id)));
                    }
                }
                catch (InvalidOperationException)
                {
                    // exited meanwhile
                }
            }
        }

        return result;
    }

    /// <inheritdoc />
    public PanelProcess? Describe(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return new PanelProcess(pid, process.SessionId, process.ProcessName + ".exe", ProcessLauncher.ImagePathOf(pid));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public bool Close(int pid)
    {
        try
        {
            return _killer.KillProcess(pid, CloseGrace) is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Panel process {Pid} could not be closed", pid);
            return false;
        }
    }

    /// <summary>
    /// The Store package for the account of <paramref name="sessionId"/> (the kiosk account's when nobody is logged on),
    /// with its folder under WindowsApps: registered for the account, provisioned for all users or staged on the PC, or
    /// a package folder with the panel's executable (<see cref="GpuPanelService.FindStorePackage"/>).
    /// </summary>
    private GpuPanelInstall? FindPackage(GpuPanelKind kind, int? sessionId, string image)
    {
        string? folder = PackageFolder(kind);
        string? kioskSid = (_services.GetService(typeof(IKioskCredentials)) as IKioskCredentials)?.Sid;
        string? sid = SessionSid(sessionId) ?? (string.IsNullOrWhiteSpace(kioskSid) ? null : kioskSid);
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        string[]? user = sid is null ? null : SubKeys(hklm, AppxUserStore + "\\" + sid);
        string[]? provisioned = SubKeys(hklm, AppxUserStore + "\\Applications");
        string[]? staged = SubKeys(hklm, AppxUserStore + "\\Staged");
        bool folderHasImage = folder is not null && FolderHasImage(folder, image);
        (string Package, string Source)? found = GpuPanelService.FindStorePackage(kind, user, provisioned, staged, folder, folderHasImage, sid);
        return found is { } f ? new GpuPanelInstall(kind, [image], folder, f.Source) : null;
    }

    private static string[]? SubKeys(RegistryKey root, string path)
    {
        using RegistryKey? key = root.OpenSubKey(path);
        return key?.GetSubKeyNames();
    }

    private static bool FolderHasImage(string folder, string image)
    {
        try
        {
            return Directory.EnumerateFiles(folder, image, SearchOption.AllDirectories).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // SYSTEM can list WindowsApps; when it cannot, the package folder itself is the evidence.
            return Directory.Exists(folder);
        }
    }

    private static string? PackageFolder(GpuPanelKind kind)
    {
        try
        {
            string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            string name = kind == GpuPanelKind.Intel ? GpuPanelService.IntelPackageName : GpuPanelService.NvidiaPackageName;
            return Directory.Exists(apps)
                ? Directory.EnumerateDirectories(apps, name + "_*").Where(d => GpuPanelService.IsPanelPackage(kind, Path.GetFileName(d))).Order(StringComparer.OrdinalIgnoreCase).LastOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SessionSid(int? sessionId)
    {
        if (sessionId is not { } id || id <= 0 || WtsSessions.Get((uint)id) is not { UserName: { Length: > 0 } user } session)
        {
            return null;
        }

        try
        {
            string domain = string.IsNullOrEmpty(session.Domain) ? Environment.MachineName : session.Domain;
            return new NTAccount(domain, user).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }
}
