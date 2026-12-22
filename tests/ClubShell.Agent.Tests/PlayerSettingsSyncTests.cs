using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using ClubShell.Agent.Games.Accounts;
using ClubShell.Agent.Games.Saves;
using ClubShell.Agent.Ipc;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Users;
using ClubShell.Contracts.Wallet;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// When a player's game settings go to their account and come back (D-114), on temp folders standing for the kiosk
/// profile and an in-memory club server: restored before the launch, saved at the exit with the club's own put back,
/// saved during play only when they changed, saved at the session end after the games closed, kept on the PC and retried
/// when the server is away, never uploaded for a guest and never carrying a launcher's sign-in.
/// </summary>
public sealed class PlayerSettingsSyncTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeClubServer _club = new();
    private readonly IIpcEventPublisher _events = Substitute.For<IIpcEventPublisher>();
    private readonly ShellUserContext _users = new();
    private readonly Profile _pcA;
    private readonly Profile _pcB;
    private readonly User _member;
    private readonly HashSet<Guid> _running = [];

    public PlayerSettingsSyncTests()
    {
        _pcA = new Profile(_dir.Sub("pcA", "home"));
        _pcB = new Profile(_dir.Sub("pcB", "home"));
        _member = new User(Guid.NewGuid(), "an", "Anna", null, UserRole.Member, Money.Uzs(50_000), 0, 0, T0.AddDays(-10), T0, Locale.Ru, []);
        _users.Set(_member, T0.AddHours(8), ConnectivityState.Online);
    }

    public void Dispose() => _dir.Dispose();

    private sealed class Profile(string root) : IKioskProfilePaths
    {
        public string LocalAppData { get; } = Path.Combine(root, "AppData", "Local");
        public string RoamingAppData { get; } = Path.Combine(root, "AppData", "Roaming");
        public string UserProfile { get; } = root;
    }

    private PlayerSettingsSync Sync(Profile profile, string pc)
    {
        var settings = new AgentSettings { PcName = pc };
        settings.Paths.ProgramData = _dir.Sub(pc, "programdata");
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_club.Handler));
        return new PlayerSettingsSync(http, _club.Server, profile, DirectFileAccess.Instance, TestSupport.Monitor(settings), NullLogger<PlayerSettingsSync>.Instance, _events, _users, new SystemClock(TimeProvider.System))
        {
            RunningGames = () => _running.ToHashSet(),
            FlushPoll = TimeSpan.FromMilliseconds(20),
        };
    }

    private static Game Pubg() =>
        TestSupport.Game("PUBG: BATTLEGROUNDS", LauncherType.Steam, "578080") with { SettingsPaths = [@"%LOCALAPPDATA%\TslGame\Saved\Config\WindowsNoEditor"] };

    private static string Config(Profile p) => Path.Combine(p.LocalAppData, "TslGame", "Saved", "Config", "WindowsNoEditor", "GameUserSettings.ini");

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<bool> PublishedAsync(PlayerSyncState state)
    {
        await Task.Yield();
        return _events.ReceivedCalls().Any(c => c.GetArguments() is [string name, PlayerSyncStatus s, ..] && name == IpcMessages.Events.SyncStatus && s.State == state);
    }

    [Fact]
    public async Task Settings_saved_at_the_exit_on_one_pc_come_back_before_the_launch_on_another_and_the_club_gets_its_own()
    {
        Game game = Pubg();
        Write(Config(_pcA), "sens=50 (club)");
        PlayerSettingsSync a = Sync(_pcA, "pcA");

        (await a.RestoreAsync(game, _member.Id, CancellationToken.None)).Should().BeFalse("nothing is saved for the player yet");
        Write(Config(_pcA), "sens=12 (Anna)");
        (await a.SaveAsync(game, _member.Id, CancellationToken.None)).Should().NotBeNull();
        File.ReadAllText(Config(_pcA)).Should().Be("sens=50 (club)", "the next player starts from the club's defaults");
        (await PublishedAsync(PlayerSyncState.Saved)).Should().BeTrue();

        Write(Config(_pcB), "sens=50 (club B)");
        PlayerSettingsSync b = Sync(_pcB, "pcB");
        (await b.RestoreAsync(game, _member.Id, CancellationToken.None)).Should().BeTrue();
        File.ReadAllText(Config(_pcB)).Should().Be("sens=12 (Anna)");
        (await PublishedAsync(PlayerSyncState.Restored)).Should().BeTrue();
    }

    [Fact]
    public async Task An_exit_without_a_restore_uploads_nothing_so_the_clubs_files_are_never_anyones()
    {
        Write(Config(_pcA), "sens=50 (club)");
        PlayerSettingsSync a = Sync(_pcA, "pcA");
        (await a.SaveAsync(Pubg(), _member.Id, CancellationToken.None)).Should().BeNull();
        _club.Commits.Should().Be(0);
    }

    [Fact]
    public async Task During_play_a_change_is_saved_without_touching_the_files_and_an_unchanged_one_is_not_sent_again()
    {
        Game game = Pubg();
        PlayerSettingsSync a = Sync(_pcA, "pcA");
        await a.RestoreAsync(game, _member.Id, CancellationToken.None);
        _running.Add(game.Id);
        Write(Config(_pcA), "sens=20");

        await a.TickAsync(CancellationToken.None);
        _club.Commits.Should().Be(1);
        File.ReadAllText(Config(_pcA)).Should().Be("sens=20", "the game is running: its files stay");
        await a.TickAsync(CancellationToken.None);
        _club.Commits.Should().Be(1, "nothing changed since the last save");

        Write(Config(_pcA), "sens=21");
        await a.TickAsync(CancellationToken.None);
        _club.Commits.Should().Be(2);
        _club.Stored(_member.Id, game.Id).Should().NotBeNull();
    }

    [Fact]
    public async Task The_session_end_waits_for_the_game_to_close_then_saves_and_resets()
    {
        Game game = Pubg();
        Write(Config(_pcA), "club");
        PlayerSettingsSync a = Sync(_pcA, "pcA");
        await a.RestoreAsync(game, _member.Id, CancellationToken.None);
        _running.Add(game.Id);
        Write(Config(_pcA), "Anna on the way out");

        a.BeginFlush("timeUp");
        a.Busy.Should().BeTrue();
        await Task.Delay(100);
        _club.Commits.Should().Be(0, "the game still runs: it may write its settings as it closes");
        _running.Clear();
        (await a.WaitFlushedAsync(TimeSpan.FromSeconds(10), CancellationToken.None)).Should().BeTrue();

        _club.Commits.Should().Be(1);
        File.ReadAllText(Config(_pcA)).Should().Be("club");
        a.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_save_the_server_did_not_take_waits_on_the_pc_is_retried_and_restores_here_first()
    {
        Game game = Pubg();
        PlayerSettingsSync a = Sync(_pcA, "pcA");
        await a.RestoreAsync(game, _member.Id, CancellationToken.None);
        Write(Config(_pcA), "sens=33");
        _club.Down = true;
        (await a.SaveAsync(game, _member.Id, CancellationToken.None)).Should().BeNull();
        (await PublishedAsync(PlayerSyncState.Failed)).Should().BeTrue();
        File.Exists(Config(_pcA)).Should().BeFalse("the club had nothing there: its baseline is back");

        // The same player sits down here again while the server is still away: their newest settings come from the PC.
        (await a.RestoreAsync(game, _member.Id, CancellationToken.None)).Should().BeTrue();
        File.ReadAllText(Config(_pcA)).Should().Be("sens=33");

        _club.Down = false;
        await a.TickAsync(CancellationToken.None);
        _club.Stored(_member.Id, game.Id).Should().NotBeNull("the outbox went out once the server was back");
    }

    [Fact]
    public async Task A_guests_game_is_reset_and_never_uploaded()
    {
        User guest = _member with { Id = Guid.NewGuid(), Role = UserRole.Guest };
        _users.Set(guest, T0.AddHours(8), ConnectivityState.Online);
        Game game = Pubg();
        Write(Config(_pcA), "club");
        PlayerSettingsSync a = Sync(_pcA, "pcA");
        await a.RestoreAsync(game, guest.Id, CancellationToken.None);
        Write(Config(_pcA), "guest's");
        await a.SaveAsync(game, guest.Id, CancellationToken.None);

        _club.Commits.Should().Be(0);
        _club.Reads.Should().Be(0);
        File.ReadAllText(Config(_pcA)).Should().Be("club");
    }

    [Fact]
    public async Task An_agent_restart_keeps_whose_settings_are_out_and_saves_them_once_the_player_is_gone()
    {
        Game game = Pubg();
        Write(Config(_pcA), "club");
        await Sync(_pcA, "pcA").RestoreAsync(game, _member.Id, CancellationToken.None);
        Write(Config(_pcA), "Anna");

        // A new Agent process; the player has left meanwhile and the game is closed.
        _users.Clear();
        PlayerSettingsSync restarted = Sync(_pcA, "pcA");
        await restarted.TickAsync(CancellationToken.None);

        _club.Commits.Should().Be(1);
        File.ReadAllText(Config(_pcA)).Should().Be("club");
    }

    [Fact]
    public async Task A_launchers_sign_in_never_travels()
    {
        Game game = TestSupport.Game("Steam game", LauncherType.Steam, "1") with { SettingsPaths = [@"%LOCALAPPDATA%\Game", @"%LOCALAPPDATA%\Steam\local.vdf"] };
        PlayerSettingsSync a = Sync(_pcA, "pcA");
        await a.RestoreAsync(game, _member.Id, CancellationToken.None);
        Write(Path.Combine(_pcA.LocalAppData, "Game", "keys.cfg"), "bind mouse1 +attack");
        Write(Path.Combine(_pcA.LocalAppData, "Game", "launcher_accounts.json"), "{\"token\":\"secret\"}");
        Write(Path.Combine(_pcA.LocalAppData, "Steam", "local.vdf"), "refresh token");
        await a.SaveAsync(game, _member.Id, CancellationToken.None);

        string[] entries = _club.Entries(_member.Id, game.Id);
        entries.Should().ContainSingle(e => e.EndsWith("/d/keys.cfg", StringComparison.Ordinal));
        entries.Should().NotContain(e => e.Contains("launcher_accounts", StringComparison.Ordinal) || e.Contains("local.vdf", StringComparison.Ordinal));
    }

    /// <summary>The club server's player-settings endpoints and the links, in memory.</summary>
    private sealed class FakeClubServer
    {
        private readonly ConcurrentDictionary<string, byte[]> _uploads = new();
        private readonly ConcurrentDictionary<(Guid, Guid), byte[]> _stored = new();

        public FakeClubServer()
        {
            Server = Substitute.For<IServerClient>();
            Handler = new LinkHandler(this);
            Server.GetPlayerSettingsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                Reads++;
                ThrowIfDown();
                return _stored.TryGetValue((ci.ArgAt<Guid>(0), ci.ArgAt<Guid>(1)), out byte[]? bytes)
                    ? Task.FromResult<PlayerSettingsBundle?>(new PlayerSettingsBundle(ci.ArgAt<Guid>(1), $"http://club/dl/{ci.ArgAt<Guid>(0):N}/{ci.ArgAt<Guid>(1):N}", Sha(bytes), bytes.Length, T0))
                    : Task.FromResult<PlayerSettingsBundle?>(null);
            });
            Server.GetPlayerSettingsUploadTargetAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                ThrowIfDown();
                return new SaveUploadTarget($"http://club/up/{Guid.NewGuid():N}", T0.AddMinutes(10), 8 * 1024 * 1024);
            });
            Server.CommitPlayerSettingsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<PlayerSettingsCommitRequest>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                ThrowIfDown();
                var request = ci.ArgAt<PlayerSettingsCommitRequest>(2);
                byte[] bytes = _uploads[request.UploadUrl];
                Sha(bytes).Should().Be(request.Sha256);
                _stored[(ci.ArgAt<Guid>(0), ci.ArgAt<Guid>(1))] = bytes;
                Commits++;
                return new PlayerSettingsBundle(ci.ArgAt<Guid>(1), "http://club/dl/x", request.Sha256, request.SizeBytes, T0);
            });
        }

        public IServerClient Server { get; }

        public HttpMessageHandler Handler { get; }

        public bool Down { get; set; }

        public int Commits { get; private set; }

        public int Reads { get; private set; }

        public byte[]? Stored(Guid user, Guid game) => _stored.TryGetValue((user, game), out byte[]? bytes) ? bytes : null;

        public string[] Entries(Guid user, Guid game)
        {
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(Stored(user, game)!));
            return [.. zip.Entries.Select(e => e.FullName)];
        }

        private void ThrowIfDown()
        {
            if (Down)
            {
                throw new ServerApiException(ErrorCode.ServerUnavailable, HttpStatusCode.ServiceUnavailable, null, null, "connection refused");
            }
        }

        private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        private sealed class LinkHandler(FakeClubServer club) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri!.ToString();
                if (request.Method == HttpMethod.Put)
                {
                    club._uploads[url] = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                string[] parts = request.RequestUri.AbsolutePath.Split('/');
                byte[] bytes = club._stored[(Guid.Parse(parts[^2]), Guid.Parse(parts[^1]))];
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
        }
    }
}
