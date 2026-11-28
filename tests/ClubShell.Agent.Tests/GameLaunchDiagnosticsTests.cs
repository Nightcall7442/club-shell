using ClubShell.Agent.Games;
using ClubShell.Contracts.Games;
using ClubShell.Windows.Native;
using ClubShell.Windows.Processes;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-117 («GTA V запускается, но выходит ошибка»): a launcher that starts the real game and exits (PlayGTAV.exe →
/// GTAVLauncher.exe → GTA5.exe, and Ubisoft/EA/Battle.net bootstrappers alike). The game's job lets a launcher's child
/// leave it, the hand-off is followed to a child outside the job and past helpers, and the log says what the game's
/// processes did, with which token and environment.
/// </summary>
public sealed class GameLaunchDiagnosticsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);

    private static Game Exe(string exe, params string[] images) => new(
        Guid.Parse("6a8e3a3c-1f0e-4b7e-9d32-0b5c1f1e7a11"), "GTA V", LauncherType.Exe, null, exe, null, null, true, [], [], "", null, null, "", 12, 0, null,
        false, AntiCheatKind.None, null, 1.5, GameProcessNames: images.Length == 0 ? null : images);

    private static readonly Game Gta = Exe(@"G:\Games\GTA V\PlayGTAV.exe");

    [Fact]
    public void A_game_job_lets_a_launcher_start_its_game_outside_it_and_never_kills_on_close()
    {
        uint flags = JobObject.LimitFlags(killOnClose: false, GameLaunchService.GameJobLimits);
        Assert.Equal(NativeConst.JOB_OBJECT_LIMIT_BREAKAWAY_OK, flags & NativeConst.JOB_OBJECT_LIMIT_BREAKAWAY_OK);
        Assert.Equal(0u, flags & NativeConst.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);

        // Only a child that asks leaves: never silently.
        Assert.Equal(0u, flags & NativeConst.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK);

        // Other jobs keep what they had.
        Assert.Equal(NativeConst.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JobObject.LimitFlags(killOnClose: true, null));
        Assert.Equal(
            NativeConst.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | NativeConst.JOB_OBJECT_LIMIT_JOB_MEMORY,
            JobObject.LimitFlags(killOnClose: true, new JobLimits(JobMemoryBytes: 1 << 30)));
    }

    [Fact]
    public void The_hand_off_skips_crash_handlers_and_console_hosts()
    {
        // PlayGTAV.exe exited; left in the job: a console host, a crash handler, the real launcher.
        Assert.Equal(300, GameImages.ChooseInJob([(100, "conhost"), (200, "crashpad_handler"), (300, "GTAVLauncher")], Gta));

        // Only helpers left: the first, as before (the tracker keeps following something of the game's).
        Assert.Equal(100, GameImages.ChooseInJob([(100, "conhost"), (200, "WerFault")], Gta));
        Assert.True(GameImages.IsHelperImage("SocialClubHelper.exe"));
        Assert.True(GameImages.IsHelperImage(@"C:\Windows\System32\WerFault.exe"));
        Assert.False(GameImages.IsHelperImage("GTA5.exe"));
        Assert.False(GameImages.IsHelperImage(null));
    }

    [Fact]
    public void A_child_started_outside_the_job_is_the_successor_a_game_image_first()
    {
        (int, int, string?)[] processes =
        [
            (10, 1, "explorer.exe"),
            (500, 400, "crashpad_handler.exe"),
            (510, 400, "GTAVLauncher.exe"),
            (520, 400, "GTA5.exe"),
            (530, 999, "GTA5.exe"),
        ];

        // Nothing configured: the first child that is not a helper.
        Assert.Equal(510, GameImages.ChooseChild(processes, 400, Gta, _ => false));

        // «Процессы игры» = GTA5.exe: that one, even listed after the launcher.
        Assert.Equal(520, GameImages.ChooseChild(processes, 400, Exe(@"G:\Games\GTA V\PlayGTAV.exe", "GTA5.exe"), _ => false));

        // Followed already or rejected: the next; none left: null.
        Assert.Equal(520, GameImages.ChooseChild(processes, 400, Gta, p => p == 510));
        Assert.Null(GameImages.ChooseChild(processes, 400, Gta, p => p is 510 or 520));
        Assert.Null(GameImages.ChooseChild(processes, 401, Gta, _ => false));
    }

    [Fact]
    public void The_journal_tells_which_process_failed_and_how()
    {
        var journal = new GameProcessJournal();
        Assert.Equal("no process recorded", journal.Summary());
        Assert.True(journal.Started(1200, null, "PlayGTAV.exe", T0));
        Assert.False(journal.Started(1200, null, "PlayGTAV.exe", T0));
        Assert.True(journal.Started(1300, 1200, @"G:\Games\GTA V\GTAVLauncher.exe", T0.AddSeconds(1)));
        Assert.True(journal.Started(1400, 1300, "GTA5", T0.AddSeconds(3)));
        journal.Exited(1200, 0, T0.AddSeconds(2));
        journal.Exited(1300, unchecked((int)0xC0000135), T0.AddSeconds(5));
        journal.Exited(1300, 0, T0.AddSeconds(9)); // a second report of the same exit changes nothing

        Assert.Equal(
            "PlayGTAV#1200 exit 0 after 2s; GTAVLauncher#1300 (parent 1200) exit 0xC0000135 (a DLL it needs is missing (Visual C++ / DirectX runtime, "
            + "or a file of the game)) after 4s; GTA5#1400 (parent 1300) still running",
            journal.Summary());
        Assert.True(journal.Contains(1400));
        Assert.Equal(3, journal.Count);
    }

    [Fact]
    public void The_journal_is_bounded()
    {
        var journal = new GameProcessJournal();
        for (int pid = 1; pid <= GameProcessJournal.MaxEntries + 10; pid++)
        {
            _ = journal.Started(pid, null, "loop.exe", T0);
        }

        Assert.Equal(GameProcessJournal.MaxEntries, journal.Count);
    }

    [Fact]
    public void An_exit_within_two_minutes_is_early()
    {
        Assert.True(GameProcessJournal.IsEarlyExit(TimeSpan.FromSeconds(14)));
        Assert.False(GameProcessJournal.IsEarlyExit(TimeSpan.FromMinutes(40)));
    }

    [Theory]
    [InlineData(0, "0", null)]
    [InlineData(1, "1", "generic failure (the program reported an error itself)")]
    [InlineData(-1, "-1 (unknown)", null)]
    [InlineData(unchecked((int)0xC0000005), "0xC0000005", "access violation: the program crashed")]
    [InlineData(unchecked((int)0xC0000142), "0xC0000142", "a DLL failed to initialize (often a desktop/session or runtime problem)")]
    [InlineData(unchecked((int)0xE0434352), "0xE0434352", "unhandled .NET exception")]
    [InlineData(1234, "1234", null)]
    public void Exit_codes_read_as_the_log_writes_them(int code, string text, string? meaning)
    {
        Assert.Equal(text, ExitCodes.Format(code));
        Assert.Equal(meaning, ExitCodes.Describe(code));
    }

    [Fact]
    public void The_launch_log_names_the_token_and_the_profile_variables()
    {
        var player = new ProcessStartSpec { Exe = @"G:\Games\GTA V\PlayGTAV.exe", SessionId = 2 };
        Assert.Equal("the player's own token (UAC-filtered, medium integrity) in session 2", ProcessLauncher.TokenOf(player, null));
        Assert.Equal("LocalSystem in the player's session", ProcessLauncher.TokenOf(player with { Elevated = true }, ClubShell.Windows.Sessions.ElevatedTokenKind.LocalSystem));
        Assert.Equal("the Agent's own (LocalSystem, session 0)", ProcessLauncher.TokenOf(new ProcessStartSpec { Exe = "x.exe" }, null));

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERNAME"] = "kiosk",
            ["USERPROFILE"] = @"C:\Users\kiosk",
            ["APPDATA"] = @"C:\Users\kiosk\AppData\Roaming",
            ["TEMP"] = @"C:\Users\kiosk\AppData\Local\Temp",
            ["Path"] = @"C:\Windows;C:\Windows\System32",
            [ProcessEnvironment.CompatLayer] = "RunAsInvoker",
        };
        Assert.Equal(
            @"USERNAME=kiosk USERPROFILE=C:\Users\kiosk APPDATA=C:\Users\kiosk\AppData\Roaming LOCALAPPDATA=(unset) TEMP=C:\Users\kiosk\AppData\Local\Temp "
            + "TMP=(unset) SystemRoot=(unset) PATH=30 chars __COMPAT_LAYER=RunAsInvoker",
            ProcessEnvironment.Describe(env));
    }
}
