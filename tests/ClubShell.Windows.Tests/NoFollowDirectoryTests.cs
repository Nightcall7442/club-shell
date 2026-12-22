using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using ClubShell.Windows.Storage;
using ClubShell.Windows.Users;

namespace ClubShell.Windows.Tests;

/// <summary>
/// The Agent works as LocalSystem in folders a player controls: a junction there (which needs no right to create) must
/// never make it empty, or hand the player, a directory outside.
/// </summary>
public sealed class NoFollowDirectoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("clubshell-nofollow-");
    private readonly string _outside;
    private readonly List<string> _junctions = [];

    public NoFollowDirectoryTests()
    {
        _outside = Path.Combine(_root.FullName, "outside");
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "kiosk.cred"), "x");
    }

    public void Dispose()
    {
        // The junctions first: a recursive delete removes one it meets, but then fails with "The parameter is incorrect".
        foreach (string junction in _junctions.Where(Directory.Exists))
        {
            if (File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(junction);
            }
        }

        _root.Delete(recursive: true);
    }

    [Fact]
    public void Contents_go_with_nested_read_only_files_and_the_directory_stays()
    {
        string dir = Dir("cache");
        string deep = Dir(@"cache\a\b\c");
        File.WriteAllText(Path.Combine(deep, "f.txt"), "12345");
        File.SetAttributes(Path.Combine(deep, "f.txt"), FileAttributes.ReadOnly);
        for (int i = 0; i < 3000; i++)
        {
            File.WriteAllText(Path.Combine(dir, $"some rather long file name so that one listing buffer is not enough {i:D5}.tmp"), "1");
        }

        using NoFollowDirectory opened = NoFollowDirectory.Open(dir, LinkAction.Refuse)!;
        DeleteContentsResult result = opened.DeleteContents((path, ex) => throw new InvalidOperationException(path, ex));

        result.Should().Be(new DeleteContentsResult(3005, 0));
        Directory.EnumerateFileSystemEntries(dir).Should().BeEmpty();
    }

    [Fact]
    public void A_file_in_use_is_reported_and_the_rest_deleted()
    {
        string dir = Dir("cache");
        string locked = Path.Combine(Dir(@"cache\sub"), "locked.bin");
        File.WriteAllText(Path.Combine(dir, "free.bin"), "x");
        using FileStream hold = new(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var errors = new List<string>();

        using NoFollowDirectory opened = NoFollowDirectory.Open(dir, LinkAction.Refuse)!;
        opened.DeleteContents((path, _) => errors.Add(path)).Failed.Should().Be(1);

        errors.Should().Equal(locked);
        Directory.EnumerateFileSystemEntries(dir).Should().Equal(Path.Combine(dir, "sub"));
    }

    [Fact]
    public void A_junction_in_place_of_a_cache_folder_is_removed_and_its_target_kept()
    {
        Dir("player");
        Junction(@"player\Downloads", _outside);
        long freed = 0;
        var errors = new List<string>();

        using NoFollowDirectory profiles = NoFollowDirectory.OpenTrusted(_root.FullName);
        ProfileReset.CleanDirectory(profiles, @"player\Downloads", ref freed, errors).Should().BeTrue();

        errors.Should().BeEmpty();
        Directory.Exists(Path.Combine(_root.FullName, "player", "Downloads")).Should().BeFalse();
        OutsideIsUntouched();
    }

    [Fact]
    public void A_junction_above_a_cache_folder_is_refused()
    {
        Dir(@"outside\Temp");
        File.WriteAllText(Path.Combine(_outside, "Temp", "keep.txt"), "x");
        Dir(@"player\AppData");
        Junction(@"player\AppData\Local", _outside);
        long freed = 0;
        var errors = new List<string>();

        using NoFollowDirectory profiles = NoFollowDirectory.OpenTrusted(_root.FullName);
        ProfileReset.CleanDirectory(profiles, @"player\AppData\Local\Temp", ref freed, errors).Should().BeFalse();

        errors.Should().ContainSingle();
        File.Exists(Path.Combine(_outside, "Temp", "keep.txt")).Should().BeTrue();
    }

    [Fact]
    public void Clearing_redirected_folders_does_not_follow_a_junction_in_place_of_one()
    {
        Dir(@"base\Desktop");
        Junction(@"base\Documents", _outside);

        new FolderRedirect().Clear(Path.Combine(_root.FullName, "base")).Should().Be(0);

        Directory.Exists(Path.Combine(_root.FullName, "base", "Documents")).Should().BeFalse();
        OutsideIsUntouched();
    }

    [Fact]
    public void Preparing_redirected_folders_replaces_a_planted_junction_and_corrects_the_old_rights()
    {
        SecurityIdentifier player = new("S-1-5-21-1-2-3-1001");
        string target = Path.Combine(_root.FullName, "base");
        Dir(@"base\Desktop");
        File.WriteAllText(Path.Combine(target, "Desktop", "mine.txt"), "x");
        var old = new DirectoryInfo(target).GetAccessControl();
        old.AddAccessRule(new FileSystemAccessRule(player, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(target).SetAccessControl(old);
        Junction(@"base\Documents", _outside);

        FolderRedirect.PrepareFolders(target, player, FolderRedirect.AllFolders).Should().HaveCount(6);

        new DirectoryInfo(Path.Combine(target, "Documents")).Attributes.Should().NotHaveFlag(FileAttributes.ReparsePoint);
        RightsOf(player, _outside).Should().Be(default(FileSystemRights), "the junction's target is not the player's");
        OutsideIsUntouched();
        const FileSystemRights replace = FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.CreateDirectories | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        (RightsOf(player, target) & replace).Should().Be(default(FileSystemRights));
        FileSystemRights onDocuments = RightsOf(player, Path.Combine(target, "Documents"));
        (onDocuments & (FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership)).Should().Be(default(FileSystemRights));
        onDocuments.Should().HaveFlag(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.DeleteSubdirectoriesAndFiles);

        string made = Dir(@"base\Documents\My Games");
        RightsOf(player, made).Should().Be(FileSystemRights.FullControl, "what is inside is the player's");
        File.ReadAllText(Path.Combine(target, "Desktop", "mine.txt")).Should().Be("x");
    }

    [Fact]
    public void A_link_on_the_path_of_a_preserved_folder_is_seen()
    {
        Dir(@"player\AppData\Local\FACEIT");
        Junction(@"player\AppData\Roaming", _outside);
        string player = Path.Combine(_root.FullName, "player");

        ProfileReset.CrossesLink(player, @"AppData\Local\FACEIT").Should().BeFalse();
        ProfileReset.CrossesLink(player, @"AppData\Local\missing\x").Should().BeFalse();
        ProfileReset.CrossesLink(player, @"AppData\Roaming\FACEIT").Should().BeTrue();
    }

    private void OutsideIsUntouched() => File.ReadAllText(Path.Combine(_outside, "kiosk.cred")).Should().Be("x");

    private string Dir(string relative) => Directory.CreateDirectory(Path.Combine(_root.FullName, relative)).FullName;

    private void Junction(string relative, string target)
    {
        using Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(_root.FullName, relative)}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        mklink.WaitForExit();
        mklink.ExitCode.Should().Be(0);
        _junctions.Add(Path.Combine(_root.FullName, relative));
    }

    private static FileSystemRights RightsOf(SecurityIdentifier user, string directory)
    {
        FileSystemRights rights = default;
        foreach (FileSystemAccessRule rule in new DirectoryInfo(directory).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.IdentityReference.Equals(user) && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
            {
                rights |= rule.FileSystemRights;
            }
        }

        return rights;
    }
}
