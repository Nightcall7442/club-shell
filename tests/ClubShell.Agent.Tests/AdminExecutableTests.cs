using ClubShell.Agent.Games;
using ClubShell.Windows.Native;

namespace ClubShell.Agent.Tests;

/// <summary>«Запускать с правами администратора» is refused for an executable a player could replace.</summary>
public sealed class AdminExecutableTests
{
    private const string Exe = @"D:\Games\Warcraft III\iCCup Launcher.exe";
    private const uint Modify = 0x001301BF;
    private const uint Full = 0x001F01FF;
    private const uint Read = 0x001200A9;

    [Fact]
    public void Nothing_a_player_can_change_is_allowed_and_a_disk_root_with_the_default_rights_does_not_matter()
    {
        Refusal((@"D:\", Modify)).Should().BeNull();
        AdminExecutable.Refusal(@"C:\Program Files (x86)\iCCup\iCCup Launcher.exe", (_, _) => NativeConst.ERROR_WRITE_PROTECT, _ => null).Should().BeNull();
    }

    [Fact]
    public void A_games_folder_with_the_default_rights_is_refused_with_what_to_do()
    {
        string? refusal = Refusal((@"D:\", Modify), (@"D:\Games", Modify), (@"D:\Games\Warcraft III", Modify), (Exe, Modify));

        refusal.Should().Contain(@"icacls ""D:\Games\Warcraft III"" /inheritance:r").And.Contain(@"icacls ""D:\Games"" /deny *S-1-5-32-545:(DE,DC)").And.NotContain(@"icacls D:\ ");
    }

    [Theory]
    [InlineData(Exe, NativeConst.FILE_WRITE_DATA)]
    [InlineData(Exe, NativeConst.WRITE_DAC)]
    [InlineData(@"D:\Games\Warcraft III", NativeConst.FILE_WRITE_DATA)]
    [InlineData(@"D:\Games\Warcraft III", NativeConst.FILE_DELETE_CHILD)]
    [InlineData(@"D:\Games", NativeConst.DELETE)]
    [InlineData(@"D:\Games", NativeConst.WRITE_OWNER)]
    [InlineData(@"D:\", NativeConst.FILE_DELETE_CHILD)]
    public void One_right_too_many_anywhere_on_the_path_is_enough(string path, uint right) =>
        Refusal((path, Read | right)).Should().Contain($"icacls {(path == @"D:\" ? path : $"\"{path}\"")} ");

    [Fact]
    public void Adding_files_above_the_exes_folder_is_no_reason() =>
        Refusal((@"D:\Games", Read | NativeConst.FILE_WRITE_DATA | NativeConst.FILE_APPEND_DATA)).Should().BeNull();

    [Fact]
    public void The_target_of_a_link_on_the_path_is_checked_too()
    {
        string? Links(string path) => path == @"D:\Games" ? @"..\Library" : null;

        AdminExecutable.Refusal(Exe, Rights((@"D:\Library\Warcraft III", Full)), Links).Should().Contain(@"""D:\Library\Warcraft III""");
        AdminExecutable.Refusal(Exe, Rights((@"D:\Games", Read | NativeConst.FILE_WRITE_DATA)), Links).Should().Contain(@"""D:\Games""", "the link itself could be pointed elsewhere");
        AdminExecutable.Refusal(Exe, Rights(), Links).Should().BeNull();
        AdminExecutable.Refusal(Exe, Rights(), path => path == @"D:\Games" ? @"D:\Games" : null).Should().Contain("too many links");
    }

    [Fact]
    public void What_cannot_be_checked_is_refused()
    {
        AdminExecutable.Refusal(Exe, (_, _) => 2, _ => null).Should().Contain("Win32 error 2");
        AdminExecutable.Refusal(@"\\nas\games\a.exe", Rights(), _ => null).Should().NotBeNull();
    }

    private static string? Refusal(params (string Path, uint Rights)[] granted) => AdminExecutable.Refusal(Exe, Rights(granted), _ => null);

    private static Func<string, uint, int> Rights(params (string Path, uint Rights)[] granted) => (path, right) =>
        ((granted.FirstOrDefault(g => g.Path == path).Rights is var rights and not 0 ? rights : Read) & right) == right ? 0 : NativeConst.ERROR_ACCESS_DENIED;
}
