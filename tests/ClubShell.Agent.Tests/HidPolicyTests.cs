using ClubShell.Contracts.Pcs;
using ClubShell.Windows.Registry;

namespace ClubShell.Agent.Tests;

/// <summary><c>usb.allowHid = false</c> names the device class Windows knows; a mistyped one blocked nothing.</summary>
public sealed class HidPolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_block_names_the_hid_class_and_leaves_installed_devices_alone(bool allowed)
    {
        // GUID_DEVCLASS_HIDCLASS, devguid.h.
        PolicyRegistry.HidClassGuid.Should().Be("{745a17a0-74d3-11d0-b6fe-00a0c90f57da}");
        IReadOnlyList<PolicyRegistryRule> rules = PolicyRegistry.RulesFor(PolicyFactory.Create(usb: new UsbPolicy(false, allowed)), null);

        rules.Single(r => r.Name == "1").Value.Should().Be(allowed ? null : PolicyRegistry.HidClassGuid);
        rules.Single(r => r.Name == "DenyDeviceClassesRetroactive").Value.Should().Be(0);
    }
}
