using System.IO.Compression;
using ClubShell.Agent.Games.Saves;
using ClubShell.Agent.Users;

namespace ClubShell.Agent.Tests;

/// <summary>The zip of a pooled account's saves: bounded once unpacked, and never through a player's link.</summary>
public sealed class CloudSaveBundleTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Saves_come_back_as_they_were_packed()
    {
        _dir.File("saves/slot1/a.sav", "one");
        _dir.File("saves/b.sav", "two");
        _dir.Sub("saves", "empty");
        string zip = Path.Combine(_dir.Root, "x.zip");

        CloudSaveBundle.Pack(DirectFileAccess.Instance, _dir.Sub("saves"), zip, 100, 10, CancellationToken.None);
        string other = Path.Combine(_dir.Root, "other", "saves");
        CloudSaveBundle.Unpack(DirectFileAccess.Instance, zip, other, 100, 10, CancellationToken.None);

        File.ReadAllText(Path.Combine(other, "slot1", "a.sav")).Should().Be("one");
        File.ReadAllText(Path.Combine(other, "b.sav")).Should().Be("two");
        Directory.Exists(Path.Combine(other, "empty")).Should().BeTrue();
    }

    [Fact]
    public void A_bundle_that_expands_beyond_the_limits_writes_nothing()
    {
        string bomb = Zip(("a.bin", new string('0', 5_000_000)));
        new FileInfo(bomb).Length.Should().BeLessThan(100_000);
        string saves = Path.Combine(_dir.Root, "saves");

        FluentActions.Invoking(() => CloudSaveBundle.Unpack(DirectFileAccess.Instance, bomb, saves, 1_000_000, 10, CancellationToken.None)).Should().Throw<InvalidDataException>();
        string many = Zip([.. Enumerable.Range(0, 11).Select(i => ($"{i}.sav", "x"))]);
        FluentActions.Invoking(() => CloudSaveBundle.Unpack(DirectFileAccess.Instance, many, saves, 1_000_000, 10, CancellationToken.None)).Should().Throw<InvalidDataException>();

        Directory.Exists(saves).Should().BeFalse();
    }

    [Fact]
    public void An_entry_outside_the_save_directory_refuses_the_whole_bundle()
    {
        string slip = Zip(("ok.sav", "x"), ("../evil.txt", "x"));
        string saves = Path.Combine(_dir.Root, "saves");

        FluentActions.Invoking(() => CloudSaveBundle.Unpack(DirectFileAccess.Instance, slip, saves, 1000, 10, CancellationToken.None)).Should().Throw<InvalidDataException>();

        File.Exists(Path.Combine(_dir.Root, "evil.txt")).Should().BeFalse();
        Directory.Exists(saves).Should().BeFalse();
    }

    [Fact]
    public void Packing_leaves_links_out_and_stops_at_the_limit()
    {
        _dir.File("system/secret.txt", "secret");
        string saves = _dir.Sub("saves");
        _dir.File("saves/a.sav", "0123456789");
        Directory.CreateSymbolicLink(Path.Combine(saves, "link"), Path.Combine(_dir.Root, "system"));
        string zip = Path.Combine(_dir.Root, "x.zip");

        CloudSaveBundle.Pack(DirectFileAccess.Instance, saves, zip, 100, 10, CancellationToken.None);
        using (ZipArchive packed = ZipFile.OpenRead(zip))
        {
            packed.Entries.Select(e => e.FullName).Should().Equal("a.sav");
        }

        FluentActions.Invoking(() => CloudSaveBundle.Pack(DirectFileAccess.Instance, saves, Path.Combine(_dir.Root, "y.zip"), 9, 10, CancellationToken.None)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Without_the_kiosk_users_rights_nothing_is_read_or_written()
    {
        string saves = _dir.Sub("saves");
        string zip = Zip(("a.sav", "x"));
        IKioskFileAccess refusing = Substitute.For<IKioskFileAccess>();
        refusing.Run(Arg.Any<Func<bool>>()).Returns(_ => throw new UnauthorizedAccessException());

        FluentActions.Invoking(() => CloudSaveBundle.Unpack(refusing, zip, saves, 100, 10, CancellationToken.None)).Should().Throw<UnauthorizedAccessException>();

        Directory.EnumerateFileSystemEntries(saves).Should().BeEmpty();
    }

    private string Zip(params (string Name, string Text)[] entries)
    {
        string path = Path.Combine(_dir.Root, Guid.NewGuid().ToString("N") + ".zip");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, string text) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }

        return path;
    }
}
