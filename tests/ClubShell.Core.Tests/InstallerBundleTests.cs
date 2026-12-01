using System.Xml.Linq;
using ClubShell.Contracts.Commands;
using ClubShell.Core.Updates;

namespace ClubShell.Core.Tests;

/// <summary>
/// D-125 (SHELL_CHANGES 100): <c>ClubShellSetup-1.0.33.exe /repair /quiet</c> failed with 0x80091007 because the bundle
/// downloaded the WebView2 bootstrapper from Microsoft's floating link and checked it against a hash pinned at build
/// time, and a repair from the release MSI only worked once it was renamed to the cached <c>agent-1.0.33.msi</c>. WiX
/// does not run on Linux, so the settings that matter are checked in the sources; the CI installer job builds them.
/// </summary>
public sealed class InstallerBundleTests
{
    private const string WebView2ClientKey = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";
    private static readonly XNamespace Util = "http://wixtoolset.org/schemas/v4/wxs/util";

    private static XDocument Bundle() => XDocument.Load(Path.Combine(DamagedStateFileTests.RepoRoot(), "installer", "wix", "Bundle.wxs"));

    private static XElement WebView2Package() => Bundle().Descendants(Wix + "ExePackage").Single(e => (string?)e.Attribute("Id") == "WebView2Runtime");

    [Fact]
    public void The_webview2_bootstrapper_is_embedded_never_downloaded()
    {
        var package = WebView2Package();
        package.Attribute("SourceFile")!.Value.Should().Be("$(var.WebView2Bootstrapper)");
        package.Attribute("Compressed")!.Value.Should().Be("yes");
        package.Attribute("DownloadUrl").Should().BeNull();
        package.Elements(Wix + "ExePackagePayload").Should().BeEmpty();
        Bundle().Descendants().Attributes("DownloadUrl").Should().BeEmpty("no payload of the bundle may come from a floating URL");
        Bundle().Descendants(Wix + "RemotePayload").Should().BeEmpty();
    }

    [Fact]
    public void A_repair_never_touches_webview2()
    {
        var package = WebView2Package();
        package.Attribute("RepairArguments").Should().BeNull("a repairable package is re-acquired on /repair");
        package.Attribute("Permanent")!.Value.Should().Be("yes");
        package.Attribute("InstallArguments")!.Value.Should().Be("/silent /install");
    }

    [Fact]
    public void An_installed_runtime_is_detected_in_every_documented_place()
    {
        var bundle = Bundle();
        var searches = bundle.Descendants(Util + "RegistrySearch").ToDictionary(e => e.Attribute("Variable")!.Value);
        var places = searches.Values
            .Where(s => s.Attribute("Key")!.Value.EndsWith(WebView2ClientKey, StringComparison.OrdinalIgnoreCase))
            .Select(s => (Root: s.Attribute("Root")!.Value, Key: s.Attribute("Key")!.Value, Value: s.Attribute("Value")!.Value, Variable: s.Attribute("Variable")!.Value))
            .ToList();

        places.Should().Contain(p => p.Root == "HKLM" && p.Key.StartsWith(@"SOFTWARE\WOW6432Node\", StringComparison.OrdinalIgnoreCase));
        places.Should().Contain(p => p.Root == "HKLM" && p.Key.StartsWith(@"SOFTWARE\Microsoft\", StringComparison.OrdinalIgnoreCase));
        places.Should().Contain(p => p.Root == "HKCU");
        places.Should().OnlyContain(p => p.Value == "pv");

        var detect = WebView2Package().Attribute("DetectCondition")!.Value;
        foreach (var (_, _, _, variable) in places)
        {
            detect.Should().Contain($"{variable} AND {variable} <> \"0.0.0.0\"");
        }

        detect.Should().Contain(" OR ");
        WebView2Package().Attribute("InstallCondition")!.Value.Should().Contain("INSTALLSHELL");
    }

    [Fact]
    public void The_msi_is_cached_under_its_release_name()
    {
        var msi = Bundle().Descendants(Wix + "MsiPackage").Single();
        msi.Attribute("Name")!.Value.Should().Be("ClubShell-$(var.ReleaseVersion).msi");

        var root = DamagedStateFileTests.RepoRoot();
        var wixproj = File.ReadAllText(Path.Combine(root, "installer", "wix", "ClubShell.Installer.wixproj"));
        wixproj.Should().Contain("ReleaseVersion=$(ReleaseVersion)").And.Contain("WebView2Bootstrapper=$(WebView2Bootstrapper)");
        wixproj.Should().NotContain("WebView2Sha512").And.NotContain("fwlink/p/?LinkId=2124703</WebView2Url>");

        // The release file the bundle's cached name must equal, and the name the Agent stages an update under.
        var package = File.ReadAllText(Path.Combine(root, "tools", "scripts", "package.ps1"));
        package.Should().Contain("$agentMsiName = \"ClubShell-$Version.msi\"").And.Contain("\"-p:ReleaseVersion=$Version\"");
        var manifest = new UpdateManifest(UpdateChannel.Stable, UpdateComponent.Agent, "1.0.34", "/stable/ClubShell-1.0.34.msi", "00", 3, "sig", "", false, DateTimeOffset.UtcNow);
        UpdateApplier.StagedFileName(manifest, "agent-1.0.34.msi").Should().Be("ClubShell-1.0.34.msi");
    }

    [Fact]
    public void The_bootstrapper_is_fetched_with_a_signature_check_and_cached_in_ci()
    {
        var root = DamagedStateFileTests.RepoRoot();
        var package = File.ReadAllText(Path.Combine(root, "tools", "scripts", "package.ps1"));
        package.Should().Contain("Get-AuthenticodeSignature").And.Contain("O=Microsoft Corporation");
        foreach (var workflow in new[] { "ci.yml", "release.yml" })
        {
            File.ReadAllText(Path.Combine(root, ".github", "workflows", workflow)).Should().Contain("installer/assets/MicrosoftEdgeWebView2Setup.exe");
        }
    }
}
