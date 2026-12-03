using ClubShell.Agent.Policy;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-127: the video card panel over the Shell — for the administrator (the PIN's token) and, while a session is open and
/// the club allows it, for the player. The Agent checks the caller (not only the hidden button), the card and the install,
/// and lets only the panel's processes past the process allow-list while it runs.
/// </summary>
public sealed class GpuPanelServiceTests
{
    private const string Token = "admin-token";
    private const int Session = 3;
    private static readonly string NvidiaFolder = @"C:\Program Files\WindowsApps\NVIDIACorp.NVIDIAControlPanel_8.1.964.0_x64__56jybvy8sckqj";

    private readonly FakeHost _host = new();
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.Zero));
    private readonly GpuPanelService _service;

    public GpuPanelServiceTests() =>
        _service = new GpuPanelService(_host, new SystemClock(_time), NullLogger<GpuPanelService>.Instance, watch: false);

    private static bool Valid(string? token) => token == Token;

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4070", GpuPanelKind.Nvidia)]
    [InlineData("NVIDIA Quadro P2000", GpuPanelKind.Nvidia)]
    [InlineData("AMD Radeon RX 6600", GpuPanelKind.Amd)]
    [InlineData("Radeon RX 580 Series", GpuPanelKind.Amd)]
    [InlineData("Intel(R) UHD Graphics 770", GpuPanelKind.Intel)]
    [InlineData("Microsoft Basic Display Adapter", null)]
    [InlineData("", null)]
    public void The_vendor_comes_from_the_card_name(string name, GpuPanelKind? vendor) => GpuPanelService.VendorOf(name).Should().Be(vendor);

    [Fact]
    public void Each_vendor_once_nvidia_first()
    {
        GpuPanelService.VendorsOf([new GpuInfo("Intel(R) UHD Graphics 770", 0, "1"), new GpuInfo("NVIDIA GeForce RTX 4070", 12288, "1"), new GpuInfo("NVIDIA GeForce RTX 4070", 12288, "1")])
            .Should().Equal(GpuPanelKind.Nvidia, GpuPanelKind.Intel);
        GpuPanelService.VendorsOf([]).Should().BeEmpty();
    }

    [Fact]
    public void Store_packages_are_told_by_name_and_publisher()
    {
        GpuPanelService.IsPanelPackage(GpuPanelKind.Nvidia, "NVIDIACorp.NVIDIAControlPanel_8.1.964.0_x64__56jybvy8sckqj").Should().BeTrue();
        GpuPanelService.IsPanelPackage(GpuPanelKind.Nvidia, "nvidiacorp.nvidiacontrolpanel_8.1.964.0_x64__56JYBVY8SCKQJ").Should().BeTrue();
        GpuPanelService.IsPanelPackage(GpuPanelKind.Nvidia, "NVIDIACorp.NVIDIAControlPanel_8.1.964.0_x64__otherpublisher").Should().BeFalse();
        GpuPanelService.IsPanelPackage(GpuPanelKind.Nvidia, "NVIDIACorp.NVIDIAControlPanelX_1_x64__56jybvy8sckqj").Should().BeFalse();
        GpuPanelService.IsPanelPackage(GpuPanelKind.Intel, "AppUp.IntelGraphicsExperience_1.100.5_x64__8j3eq9eme6ctt").Should().BeTrue();
        GpuPanelService.IsPanelPackage(GpuPanelKind.Amd, "AMD_whatever").Should().BeFalse();
    }

    [Fact]
    public void A_package_provisioned_for_all_users_counts_as_installed_before_the_kiosk_has_it_registered()
    {
        const string Nvcp = "NVIDIACorp.NVIDIAControlPanel_8.1.969.0_x64__56jybvy8sckqj";
        string[] other = ["Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe"];

        // The fresh kiosk profile has its own store key, without NVIDIA's panel in it yet: Install-NVCP.ps1 provisioned it.
        var provisioned = GpuPanelService.FindStorePackage(GpuPanelKind.Nvidia, other, [Nvcp], null, null, false, "S-1-5-21-1");
        provisioned.Should().NotBeNull();
        provisioned!.Value.Package.Should().Be(Nvcp);
        provisioned.Value.Source.Should().Contain("provisioned for all users");

        // Registered for the account wins and says so.
        GpuPanelService.FindStorePackage(GpuPanelKind.Nvidia, [Nvcp], [Nvcp], null, null, false)!.Value.Source.Should().Contain("registered for");

        // Only staged on the PC, or only its folder under WindowsApps with nvcplui.exe in it: installed too.
        GpuPanelService.FindStorePackage(GpuPanelKind.Nvidia, other, other, [Nvcp], null, false)!.Value.Source.Should().Contain("staged");
        GpuPanelService.FindStorePackage(GpuPanelKind.Nvidia, other, null, null, NvidiaFolder, true)!.Value.Source.Should().Contain("package folder");

        // Nothing anywhere (or a folder without the panel in it, or another vendor's package): not installed.
        GpuPanelService.FindStorePackage(GpuPanelKind.Nvidia, other, other, other, NvidiaFolder, false).Should().BeNull();
        GpuPanelService.FindStorePackage(GpuPanelKind.Nvidia, null, null, null, null, false).Should().BeNull();
        GpuPanelService.FindStorePackage(GpuPanelKind.Intel, [Nvcp], [Nvcp], [Nvcp], null, false).Should().BeNull();
    }

    [Fact]
    public async Task The_players_list_says_installed_and_allowed_for_a_provisioned_panel()
    {
        _host.SessionOpen = true;
        _host.Source = "package NVIDIACorp.NVIDIAControlPanel_8.1.969.0_x64__56jybvy8sckqj provisioned for all users";
        SysGpuPanelsResponse list = await _service.ListAsync(new SysGpuPanelsRequest(), Valid, CancellationToken.None);
        list.Items.Should().ContainSingle().Which.Should().Match<GpuPanelState>(s => s.Kind == GpuPanelKind.Nvidia && s.Installed && s.Players);

        // Asked again with the same answer: logged once (no exception either way); the club switching it off is a refusal.
        _ = await _service.ListAsync(new SysGpuPanelsRequest(), Valid, CancellationToken.None);
        _host.PlayersAllowed = false;
        Func<Task> act = () => _service.ListAsync(new SysGpuPanelsRequest(), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.PolicyDenied);
    }

    [Fact]
    public void Panel_processes_by_image_or_install_folder_only()
    {
        var install = new GpuPanelInstall(GpuPanelKind.Nvidia, ["nvcplui.exe"], NvidiaFolder, "test");
        GpuPanelService.IsPanelProcess(install, "NVCPLUI.EXE", null).Should().BeTrue();
        GpuPanelService.IsPanelProcess(install, "helper.exe", NvidiaFolder + @"\helper.exe").Should().BeTrue();
        GpuPanelService.IsPanelProcess(install, "cmd.exe", @"C:\Windows\System32\cmd.exe").Should().BeFalse();
        GpuPanelService.IsPanelProcess(install, "evil.exe", NvidiaFolder + @"x\evil.exe").Should().BeFalse("a sibling folder with the same prefix is not the package");
        GpuPanelService.IsPanelProcess(install, "explorer.exe", @"C:\Windows\explorer.exe").Should().BeFalse();
    }

    [Fact]
    public async Task Without_the_pin_or_a_session_nothing_opens()
    {
        // No token, no session: the lock screen.
        Func<Task> act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.Forbidden);

        // A wrong or expired token is refused, never taken for a player — even in a session.
        _host.SessionOpen = true;
        act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, "expired"), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.Unauthorized);
        Func<Task> list = () => _service.ListAsync(new SysGpuPanelsRequest("expired"), Valid, CancellationToken.None);
        (await list.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.Unauthorized);

        // In a session, but the club turned it off for players.
        _host.PlayersAllowed = false;
        act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.PolicyDenied);
        _service.OpenKind.Should().BeNull();
        _service.IsProtected(100).Should().BeFalse();
    }

    [Fact]
    public async Task The_administrator_opens_it_without_a_session_and_the_player_in_one()
    {
        var admin = await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);
        admin.Should().Match<SysOpenGpuPanelResponse>(r => r.Kind == GpuPanelKind.Nvidia && !r.AlreadyOpen && r.Pids.Count == 0 && r.ByAdmin);
        _service.OpenKind.Should().Be(GpuPanelKind.Nvidia);

        _host.SessionOpen = true;
        var player = await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia), Valid, CancellationToken.None);
        player.ByAdmin.Should().BeFalse();
        (await _service.ListAsync(new SysGpuPanelsRequest(), Valid, CancellationToken.None)).Items
            .Should().Equal(new GpuPanelState(GpuPanelKind.Nvidia, true, true, Players: true, RolledBack: true));
    }

    [Fact]
    public async Task Amd_and_intel_panels_are_the_administrators_unless_the_owner_lets_players_in()
    {
        // Their settings are not rolled back at boot: players need the owner's second switch.
        _host.Gpus = [new GpuInfo("AMD Radeon RX 6600", 8192, "1"), new GpuInfo("NVIDIA GeForce RTX 4070", 12288, "1")];
        _host.SessionOpen = true;
        (await _service.ListAsync(new SysGpuPanelsRequest(), Valid, CancellationToken.None)).Items.Should().Equal(
            new GpuPanelState(GpuPanelKind.Nvidia, true, false, Players: true, RolledBack: true),
            new GpuPanelState(GpuPanelKind.Amd, true, false, Players: false, RolledBack: false));
        Func<Task> act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Amd), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.PolicyDenied);

        (await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Amd, Token), Valid, CancellationToken.None)).ByAdmin.Should().BeTrue();

        _host.OtherVendorsForPlayers = true;
        (await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Amd), Valid, CancellationToken.None)).ByAdmin.Should().BeFalse();
    }

    [Fact]
    public async Task No_card_of_the_vendor_or_no_install_is_a_clear_refusal()
    {
        Func<Task> act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Amd, Token), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Should().Match<IpcError>(e => e.Code == ErrorCode.NotFound && e.DetailsAs<ReasonDetails>()!.Reason == "noGpu");

        _host.Installed = false;
        act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Should().Match<IpcError>(e => e.Code == ErrorCode.NotFound && e.DetailsAs<ReasonDetails>()!.Reason == "notInstalled");
        (await _service.ListAsync(new SysGpuPanelsRequest(Token), Valid, CancellationToken.None)).Items
            .Should().Equal(new GpuPanelState(GpuPanelKind.Nvidia, false, false, Players: false, RolledBack: true));

        _host.Gpus = [new GpuInfo("Microsoft Basic Display Adapter", 0, "1")];
        (await _service.ListAsync(new SysGpuPanelsRequest(Token), Valid, CancellationToken.None)).Items.Should().BeEmpty();
        _service.OpenKind.Should().BeNull();
    }

    [Fact]
    public async Task The_allowance_covers_the_panel_while_it_runs_and_ends_when_it_closes()
    {
        _host.Running.Add(new PanelProcess(200, Session, "cmd.exe", @"C:\Windows\System32\cmd.exe"));
        _service.IsProtected(300).Should().BeFalse();
        await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);

        _host.Running.Add(new PanelProcess(300, Session, "nvcplui.exe", NvidiaFolder + @"\nvcplui.exe"));
        _host.Running.Add(new PanelProcess(301, Session + 1, "nvcplui.exe", NvidiaFolder + @"\nvcplui.exe"));
        _service.IsProtected(300).Should().BeTrue();
        _service.IsProtected(301).Should().BeFalse("another session's process is not the kiosk's panel");
        _service.IsProtected(200).Should().BeFalse("only the panel's processes are let through");
        _service.Tick().Should().BeTrue();

        // Open again while it runs: nothing new is started, its pids come back.
        var again = await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);
        again.Should().Match<SysOpenGpuPanelResponse>(r => r.AlreadyOpen && r.Pids.SequenceEqual(new[] { 300 }));

        _host.Running.RemoveAll(p => p.Pid == 300);
        _service.Tick().Should().BeFalse();
        _service.OpenKind.Should().BeNull();
        _host.Running.Add(new PanelProcess(300, Session, "nvcplui.exe", null));
        _service.IsProtected(300).Should().BeFalse("closed: the allow-list applies again");
        _host.Closed.Should().BeEmpty("a panel the administrator closed is not killed");
    }

    [Fact]
    public async Task A_panel_that_never_starts_is_given_up()
    {
        await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);
        _time.Advance(GpuPanelService.StartGrace - TimeSpan.FromSeconds(1));
        _service.Tick().Should().BeTrue();
        _time.Advance(TimeSpan.FromSeconds(1));
        _service.Tick().Should().BeFalse();
        _service.OpenKind.Should().BeNull();
    }

    [Fact]
    public async Task The_next_player_does_not_inherit_the_panel()
    {
        _host.SessionOpen = true;
        await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia), Valid, CancellationToken.None);
        _host.Running.Add(new PanelProcess(300, Session, "nvcplui.exe", null));
        _service.Tick().Should().BeTrue();

        _host.SessionOpen = false;
        _service.Tick().Should().BeFalse();
        _host.Closed.Should().Equal(300);
        _service.IsProtected(300).Should().BeFalse();

        // Opened by the administrator on a free PC, it closes when a player's session starts.
        _host.Closed.Clear();
        await _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);
        _host.Running.Add(new PanelProcess(300, Session, "nvcplui.exe", null));
        _service.Tick().Should().BeTrue();
        _host.SessionOpen = true;
        _service.Tick().Should().BeFalse();
        _host.Closed.Should().Equal(300);
    }

    [Fact]
    public async Task Nobody_logged_on_to_the_kiosk_is_a_conflict()
    {
        _host.KioskSessionId = null;
        Func<Task> act = () => _service.OpenAsync(new SysOpenGpuPanelRequest(GpuPanelKind.Nvidia, Token), Valid, CancellationToken.None);
        (await act.Should().ThrowAsync<IpcException>()).Which.Error.Code.Should().Be(ErrorCode.Conflict);
    }

    private sealed class FakeHost : IGpuPanelHost
    {
        public IReadOnlyList<GpuInfo> Gpus { get; set; } = [new GpuInfo("NVIDIA GeForce RTX 4070", 12288, "566.36")];

        public bool Installed { get; set; } = true;

        public string Source { get; set; } = "test";

        public List<PanelProcess> Running { get; } = [];

        public List<int> Closed { get; } = [];

        public int? KioskSessionId { get; set; } = Session;

        public bool SessionOpen { get; set; }

        public string? Player => SessionOpen ? "ivan" : null;

        public bool PlayersAllowed { get; set; } = true;

        public bool OtherVendorsForPlayers { get; set; }

        public bool RollbackAtBoot { get; set; } = true;

        public Task<IReadOnlyList<GpuInfo>> GetGpusAsync(CancellationToken cancellationToken) => Task.FromResult(Gpus);

        public GpuPanelInstall? FindInstall(GpuPanelKind kind, int? sessionId) =>
            Installed ? new GpuPanelInstall(kind, [GpuPanelService.ImageOf(kind)], kind == GpuPanelKind.Nvidia ? NvidiaFolder : null, Source) : null;

        public IReadOnlyList<PanelProcess> Processes(int sessionId) => Running.Where(p => p.SessionId == sessionId).ToList();

        public PanelProcess? Describe(int pid) => Running.FirstOrDefault(p => p.Pid == pid);

        public bool Close(int pid)
        {
            Closed.Add(pid);
            Running.RemoveAll(p => p.Pid == pid);
            return true;
        }
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
