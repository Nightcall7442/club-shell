using ClubShell.Core.Security;

namespace ClubShell.Agent.Tests;

/// <summary>
/// The kept hardware id (D-110, <c>secure\hwid.json</c>): a component missing at one boot or another primary adapter no
/// longer changes the id the PC registers with; a disk cloned to another machine (no marker in common) computes its own and
/// tells the agent to drop the credentials it carried.
/// </summary>
public sealed class HwidIdentityTests : IDisposable
{
    private const string Uuid = "uuid:4C4C4544-0042-3510-8051-B4C04F4E3732";
    private const string Board = "board:/7N2B3K2/CN1296372G0023/";
    private const string Cpu = "cpu:BFEBFBFF000906EA";
    private const string Disk = "disk:S4EWNX0R123456";
    private const string Mac = "mac:A8:A1:59:12:34:56";

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task The_first_id_is_kept_when_a_component_is_missing_at_a_later_boot()
    {
        var first = await HwidOf([Uuid, Board, Cpu, Disk, Mac]).GetAsync(CancellationToken.None);

        // The CPU and disk queries timed out while Windows started, and the route took the Wi-Fi card.
        var later = HwidOf([Uuid, Board, "mac:A8:A1:59:AA:BB:CC"]);
        (await later.GetAsync(CancellationToken.None)).Should().Be(first);
        later.ForeignIdentityDiscarded.Should().BeFalse();

        // Without a kept id the same components give another id: what made the server see a new PC before D-110.
        Hwid.Compute([Uuid, Board, "mac:A8:A1:59:AA:BB:CC"]).Should().NotBe(first);
    }

    [Fact]
    public async Task A_nic_swap_keeps_the_id_and_a_board_swap_with_the_old_nic_too()
    {
        var first = await HwidOf([Uuid, Board, Cpu, Disk, Mac]).GetAsync(CancellationToken.None);
        (await HwidOf([Uuid, Board, Cpu, Disk, "mac:00:1B:21:00:00:01"]).GetAsync(CancellationToken.None)).Should().Be(first);

        // The markers seen since are kept too: the new NIC now names the machine, so a motherboard swap that keeps it does as well.
        (await HwidOf(["uuid:11111111-2222-3333-4444-555555555555", "board:NEWBOARD01", Cpu, "mac:00:1B:21:00:00:01"]).GetAsync(CancellationToken.None))
            .Should().Be(first);
    }

    [Fact]
    public async Task A_disk_cloned_to_another_machine_computes_its_own_id_and_reports_the_foreign_one()
    {
        var reference = await HwidOf([Uuid, Board, Cpu, Disk, Mac]).GetAsync(CancellationToken.None);

        // The same CPU model (ProcessorId is per model, not per unit) and the copied hwid.json, nothing else in common.
        string[] clone = ["uuid:9A8B7C6D-0000-1111-2222-333344445555", "board:OTHERBOARD7", Cpu, "disk:S4EWNX0R999999", "mac:A8:A1:59:65:43:21"];
        var hwid = HwidOf(clone);
        var id = await hwid.GetAsync(CancellationToken.None);

        id.Should().NotBe(reference).And.Be(Hwid.Compute(clone));
        hwid.ForeignIdentityDiscarded.Should().BeTrue();

        // The clone keeps its own id from now on.
        var again = HwidOf(clone);
        (await again.GetAsync(CancellationToken.None)).Should().Be(id);
        again.ForeignIdentityDiscarded.Should().BeFalse();
    }

    [Fact]
    public async Task An_unreadable_kept_id_is_computed_anew_and_without_the_file_nothing_is_kept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IdentityPath)!);
        File.WriteAllText(IdentityPath, "{ not json");
        var id = await HwidOf([Uuid, Board, Mac]).GetAsync(CancellationToken.None);
        id.Should().Be(Hwid.Compute([Uuid, Board, Mac]));

        var source = Substitute.For<IHardwareIdSource>();
        source.GetComponentsAsync(Arg.Any<CancellationToken>()).Returns([Uuid, Mac]);
        (await new Hwid(source, Path.Combine(_dir.Root, "other.fallback")).GetAsync(CancellationToken.None)).Should().Be(Hwid.Compute([Uuid, Mac]));
    }

    [Theory]
    [InlineData("A8-A1-59-12-34-56", "Intel(R) Ethernet Connection I219-V", true)]
    [InlineData("00-E0-4C-68-01-02", "Realtek PCIe GbE Family Controller", true)]
    [InlineData("02-50-41-00-00-01", "Realtek PCIe GbE Family Controller", false)] // locally administered: a virtual or random address
    [InlineData("7A-79-19-00-00-01", "LogMeIn Hamachi Virtual Ethernet Adapter", false)]
    [InlineData("00-FF-3C-2A-11-22", "TAP-Windows Adapter V9", false)]
    [InlineData("00-15-5D-01-02-03", "Hyper-V Virtual Ethernet Adapter", false)]
    [InlineData("00-00-00-00-00-00", "Ethernet", false)]
    [InlineData("01-00-5E-00-00-01", "Ethernet", false)] // multicast
    public void Only_a_physical_card_names_the_machine(string mac, string description, bool identity) =>
        MachineIdentity.IsIdentityMac(Convert.FromHexString(mac.Replace("-", "", StringComparison.Ordinal)), description).Should().Be(identity);

    private string IdentityPath => Path.Combine(_dir.Root, "secure", "hwid.json");

    private Hwid HwidOf(string[] components)
    {
        var source = Substitute.For<IHardwareIdSource>();
        source.GetComponentsAsync(Arg.Any<CancellationToken>()).Returns(components);
        Directory.CreateDirectory(Path.GetDirectoryName(IdentityPath)!);
        return new Hwid(source, Path.Combine(_dir.Root, "secure", "hwid.fallback"), identityFilePath: IdentityPath);
    }
}
