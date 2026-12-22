using System.Net;
using ClubShell.Agent.Session;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Wallet;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;
using PlaySession = ClubShell.Contracts.Sessions.Session;

namespace ClubShell.Agent.Tests;

// ---------------------------------------------------------------------------------------------
// SessionTimer on a fake TimeProvider (monotonic timestamps and the 1 s PeriodicTimer are both driven
// by FakeTimeProvider.Advance; advances are whole seconds so the last tick lands on the target time).
// ---------------------------------------------------------------------------------------------

public sealed class SessionTimerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(T0);
    private readonly AgentSettings _settings = new();
    private readonly SessionTimer _timer;

    public SessionTimerTests()
    {
        _settings.Session.WarningMinutes = [15, 5, 1];
        _timer = new SessionTimer(new SystemClock(_time), TestSupport.Monitor(_settings), NullLogger<SessionTimer>.Instance);
    }

    public void Dispose()
    {
        _timer.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Start_CountsDownOnMonotonicTime()
    {
        _timer.IsRunning.Should().BeFalse();
        _timer.SecondsLeft.Should().Be(0);

        _timer.Start(600, openEnded: false);

        _timer.IsRunning.Should().BeTrue();
        _timer.IsPaused.Should().BeFalse();
        _timer.IsOpenEnded.Should().BeFalse();
        _timer.SecondsLeft.Should().Be(600);
        _timer.TimeLeft.Should().Be(TimeSpan.FromMinutes(10));
        _timer.SecondsUsed.Should().Be(0);

        _time.Advance(TimeSpan.FromSeconds(10));

        _timer.SecondsLeft.Should().Be(590);
        _timer.SecondsUsed.Should().Be(10);
        _timer.IsExpired.Should().BeFalse();
    }

    [Fact]
    public void PauseAndResume_FreezeAndContinueTheCountdown()
    {
        _timer.Start(600, openEnded: false);
        _time.Advance(TimeSpan.FromSeconds(10));

        _timer.Pause();
        _timer.IsPaused.Should().BeTrue();
        _time.Advance(TimeSpan.FromSeconds(30));
        _timer.SecondsLeft.Should().Be(590, "a paused timer does not count");
        _timer.SecondsUsed.Should().Be(10);
        _timer.Pause();
        _timer.SecondsLeft.Should().Be(590, "pausing twice is a no-op");

        _timer.Resume();
        _timer.IsPaused.Should().BeFalse();
        _time.Advance(TimeSpan.FromSeconds(5));
        _timer.SecondsLeft.Should().Be(585);
        _timer.SecondsUsed.Should().Be(15);
        _timer.Resume();
        _timer.SecondsLeft.Should().Be(585, "resuming a running timer is a no-op");
    }

    [Fact]
    public void Extend_AddsBudget_AndRearmsWarningsAboveTheNewRemainingTime()
    {
        _timer.Start(120, openEnded: false);
        _timer.WarningsSent.Should().Equal(15, 5);

        _timer.Extend(600);

        _timer.SecondsLeft.Should().Be(720);
        _timer.WarningsSent.Should().Equal(15);

        _timer.Extend(300);

        _timer.SecondsLeft.Should().Be(1020);
        _timer.WarningsSent.Should().BeEmpty();
    }

    [Fact]
    public void Extend_RejectsNonPositiveSeconds()
    {
        _timer.Start(60, openEnded: false);
        Action zero = () => _timer.Extend(0);
        Action negative = () => _timer.Extend(-5);

        zero.Should().Throw<ArgumentOutOfRangeException>();
        negative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Stop_ResetsEverything()
    {
        _timer.Start(600, openEnded: false);
        _time.Advance(TimeSpan.FromSeconds(5));

        _timer.Stop();

        _timer.IsRunning.Should().BeFalse();
        _timer.SecondsLeft.Should().Be(0);
        _timer.SecondsUsed.Should().Be(0);
        _timer.TimeLeft.Should().Be(TimeSpan.Zero);
        _timer.WarningsSent.Should().BeEmpty();
    }

    [Fact]
    public void OpenEnded_TakesTheServersMoneyMarks_AndTellsOnlyTheNewOneWithTheFewestMinutes()
    {
        _timer.Start(0, openEnded: true);

        _timer.AdoptServerWarnings([15]).Should().Be(15);
        _timer.AdoptServerWarnings([15]).Should().BeNull("a mark is warned once");
        _timer.AdoptServerWarnings([15, 5, 1]).Should().Be(1, "marks reached together warn once, with the fewer minutes");
        _timer.AdoptServerWarnings([]).Should().BeNull("a top-up took the marks back");
        _timer.WarningsSent.Should().BeEmpty();
        _timer.AdoptServerWarnings([15]).Should().Be(15, "a mark taken back warns again");

        _timer.Start(600, openEnded: false);
        _timer.AdoptServerWarnings([5]).Should().BeNull("a bounded countdown keeps its own marks");
    }

    [Fact]
    public void OpenEnded_CountsUsageOnly()
    {
        _timer.Start(0, openEnded: true);

        _timer.IsOpenEnded.Should().BeTrue();
        _timer.SecondsLeft.Should().Be(PlaySession.OpenEnded);
        _timer.TimeLeft.Should().Be(Timeout.InfiniteTimeSpan);

        _time.Advance(TimeSpan.FromSeconds(90));
        _timer.Extend(60);

        _timer.SecondsLeft.Should().Be(PlaySession.OpenEnded, "extend is meaningless for an open-ended session");
        _timer.SecondsUsed.Should().Be(90);
        _timer.IsExpired.Should().BeFalse();
    }

    [Fact]
    public void Resync_AdoptsTheServerFigureOnlyBeyondTheTolerance()
    {
        _timer.Start(600, openEnded: false);

        _timer.Resync(601, T0).Should().Be(0, "1 s drift is within tolerance");
        _timer.SecondsLeft.Should().Be(600);

        _timer.Resync(650, T0).Should().Be(50);
        _timer.SecondsLeft.Should().Be(650);

        _timer.Resync(500, T0 - TimeSpan.FromSeconds(10)).Should().Be(-160, "the server figure is aged by 10 s before comparison");
        _timer.SecondsLeft.Should().Be(490);
    }

    [Fact]
    public async Task Warnings_FireOnceEachAtTheConfiguredMarks_ThenExpiredOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var warnings = new List<int>();
        int expiredCount = 0;
        using var warned = new SemaphoreSlim(0);
        using var expired = new SemaphoreSlim(0);
        using var ticked = new SemaphoreSlim(0);
        _timer.Warning += (_, mark) =>
        {
            lock (warnings)
            {
                warnings.Add(mark);
            }

            warned.Release();
        };
        _timer.Expired += (_, _) =>
        {
            Interlocked.Increment(ref expiredCount);
            expired.Release();
        };
        _timer.Tick += (_, _) => ticked.Release();

        _timer.Start(20 * 60, openEnded: false);
        await _time.WaitForTimersAsync(1, cts.Token);

        _time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)); // 14:59 left
        await warned.WaitAsync(cts.Token);
        Snapshot(warnings).Should().Equal(15);

        _time.Advance(TimeSpan.FromMinutes(10)); // 4:59 left
        await warned.WaitAsync(cts.Token);
        Snapshot(warnings).Should().Equal(15, 5);

        _time.Advance(TimeSpan.FromMinutes(4)); // 0:59 left
        await warned.WaitAsync(cts.Token);
        Snapshot(warnings).Should().Equal(15, 5, 1);
        _timer.IsExpired.Should().BeFalse();

        _time.Advance(TimeSpan.FromMinutes(1)); // 0:00
        await expired.WaitAsync(cts.Token);

        // A few more ticks past zero: nothing fires twice.
        while (ticked.CurrentCount > 0)
        {
            await ticked.WaitAsync(cts.Token);
        }

        _time.Advance(TimeSpan.FromSeconds(3));
        await ticked.WaitAsync(cts.Token);

        Snapshot(warnings).Should().Equal(15, 5, 1);
        Volatile.Read(ref expiredCount).Should().Be(1);
        _timer.IsExpired.Should().BeTrue();
        _timer.SecondsLeft.Should().Be(0);
        _timer.SecondsUsed.Should().Be(20 * 60, "usage is capped at the purchased budget");
        _timer.WarningsSent.Should().Equal(15, 5, 1);
    }

    [Fact]
    public async Task Extend_AfterExpiry_ReArmsTheExpiredEvent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int expiredCount = 0;
        using var expired = new SemaphoreSlim(0);
        _timer.Expired += (_, _) =>
        {
            Interlocked.Increment(ref expiredCount);
            expired.Release();
        };
        _timer.Start(30, openEnded: false);
        await _time.WaitForTimersAsync(1, cts.Token);

        _time.Advance(TimeSpan.FromSeconds(30));
        await expired.WaitAsync(cts.Token);
        _timer.IsExpired.Should().BeTrue();

        _timer.Extend(60);
        _timer.IsExpired.Should().BeFalse();
        _timer.SecondsLeft.Should().Be(60);

        _time.Advance(TimeSpan.FromSeconds(60));
        await expired.WaitAsync(cts.Token);

        Volatile.Read(ref expiredCount).Should().Be(2);
    }

    private static int[] Snapshot(List<int> values)
    {
        lock (values)
        {
            return values.ToArray();
        }
    }
}

// ---------------------------------------------------------------------------------------------
// SessionManager state machine over a substituted IServerClient and a real (temp SQLite) offline store
// ---------------------------------------------------------------------------------------------

public sealed class SessionManagerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid PcId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid TariffId = Guid.NewGuid();

    private readonly TempDir _dir = new();
    private readonly AgentSettings _settings = new() { PcId = PcId, Zone = "vip" };
    private readonly FakeTimeProvider _time = new(T0);
    private readonly IServerClient _server = Substitute.For<IServerClient>();
    private readonly ISessionEventSink _sink = Substitute.For<ISessionEventSink>();
    private readonly List<SessionEvent> _events = new();
    private readonly OfflineSessionStore _store;
    private readonly SessionTimer _timer;
    private readonly SessionManager _manager;

    public SessionManagerTests()
    {
        AgentSettings settings = _settings;
        settings.Paths.ProgramData = _dir.Root;
        // Fake-time advances fire hundreds of ticks at once; a long persist interval keeps the background SQLite writes few.
        settings.Session.PersistIntervalSec = 600;
        var monitor = TestSupport.Monitor(settings);
        var clock = new SystemClock(_time);
        _store = new OfflineSessionStore(monitor, clock, NullLogger<OfflineSessionStore>.Instance);
        _timer = new SessionTimer(clock, monitor, NullLogger<SessionTimer>.Instance);
        _manager = new SessionManager(_server, _store, _timer, clock, monitor, [_sink], NullLogger<SessionManager>.Instance);
        _manager.Changed += (_, e) =>
        {
            lock (_events)
            {
                _events.Add(e);
            }
        };

        // The player signed in once online: their profile (and balance) is in the offline cache.
        _store.CacheUserAsync("player", null, Player(100_000), CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _manager.Dispose();
        _timer.Dispose();
        _store.Dispose();
        _dir.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- online -------------------------------------------------------------------------------

    [Fact]
    public async Task Start_CreatesOnTheServer_ActivatesTheTimer_AndPersists()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));

        PlaySession session = await _manager.StartAsync(Request(), CancellationToken.None);

        session.Id.Should().Be(id);
        session.State.Should().Be(SessionState.Active);
        session.SecondsLeft.Should().Be(3600);
        session.SecondsUsed.Should().Be(0);
        session.EndsAt.Should().Be(T0 + TimeSpan.FromHours(1));
        _manager.State.Should().Be(SessionState.Active);
        _manager.Current!.Id.Should().Be(id);
        _manager.TimeLeft.Should().Be(TimeSpan.FromHours(1));
        _manager.IsOfflineSession.Should().BeFalse();
        _timer.IsRunning.Should().BeTrue();
        Events().Should().ContainSingle().Which.Type.Should().Be(SessionEventType.Started);
        await _sink.Received(1).PublishAsync(Arg.Is<SessionEvent>(e => e.SessionId == id && e.Type == SessionEventType.Started), Arg.Any<CancellationToken>());
        await _sink.Received().PublishSessionUpdatedAsync(Arg.Is<PlaySession>(s => s.Id == id && s.State == SessionState.Active), Arg.Any<CancellationToken>());
        await _server.Received(1).CreateSessionAsync(Arg.Is<SessionCreateRequest>(r => r.PcId == PcId && r.UserId == UserId && r.Minutes == 60), Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        StoredSession? stored = await _store.LoadCurrentAsync(CancellationToken.None);
        stored!.Session.Id.Should().Be(id);
        stored.PendingCreate.Should().BeNull();
        (await _store.GetQueueStatsAsync(CancellationToken.None)).Pending.Should().Be(0, "online events are not queued");
    }

    [Fact]
    public async Task Start_WhileASessionIsOpen_IsSessionAlreadyActive()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        await _manager.StartAsync(Request(), CancellationToken.None);

        Func<Task> again = () => _manager.StartAsync(Request(), CancellationToken.None);

        (await again.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.SessionAlreadyActive);
        _manager.Current!.Id.Should().Be(id);
        await _server.Received(1).CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PauseAndResume_FreezeTheCountdown_AndConfirmWithTheServer()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        _server.PauseSessionAsync(id, Arg.Any<CancellationToken>()).Returns(ServerSession(id, state: SessionState.Paused));
        _server.ResumeSessionAsync(id, Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        await _manager.StartAsync(Request(), CancellationToken.None);

        PlaySession paused = await _manager.PauseAsync("break", CancellationToken.None);

        paused.State.Should().Be(SessionState.Paused);
        paused.PausedAt.Should().Be(T0);
        _manager.State.Should().Be(SessionState.Paused);
        _timer.IsPaused.Should().BeTrue();
        _time.Advance(TimeSpan.FromSeconds(30));
        _manager.Current!.SecondsLeft.Should().Be(3600, "a paused session does not consume time");

        Func<Task> pauseAgain = () => _manager.PauseAsync(null, CancellationToken.None);
        (await pauseAgain.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.Conflict);

        PlaySession resumed = await _manager.ResumeAsync(CancellationToken.None);

        resumed.State.Should().Be(SessionState.Active);
        resumed.PausedAt.Should().BeNull();
        _timer.IsPaused.Should().BeFalse();
        _time.Advance(TimeSpan.FromSeconds(10));
        _manager.Current!.SecondsLeft.Should().Be(3590);
        _manager.Current!.SecondsUsed.Should().Be(10);
        Events().Select(e => e.Type).Should().Equal(SessionEventType.Started, SessionEventType.Paused, SessionEventType.Resumed);
        await _server.Received(1).PauseSessionAsync(id, Arg.Any<CancellationToken>());
        await _server.Received(1).ResumeSessionAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task End_SettlesWithTheServer_AndReturnsToIdle()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>())
            .Returns(new SessionEndResult(ServerSession(id, state: SessionState.Ended) with { SecondsUsed = 600 }, Money.Uzs(10_000), Money.Zero));
        await _manager.StartAsync(Request(), CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(600));

        SessionEndResult result = await _manager.EndAsync(SessionEndReason.User, CancellationToken.None);

        result.Charged.Should().Be(Money.Uzs(10_000));
        result.Refunded.Should().Be(Money.Zero);
        result.Session.State.Should().Be(SessionState.Ended);
        result.Session.SecondsUsed.Should().Be(600);
        _manager.State.Should().Be(SessionState.Idle);
        _manager.Current.Should().BeNull();
        _manager.TimeLeft.Should().Be(TimeSpan.Zero);
        _timer.IsRunning.Should().BeFalse();
        Events().Last().Type.Should().Be(SessionEventType.Ended);
        await _server.Received(1).EndSessionAsync(id, Arg.Is<SessionEndReport>(r => r.Reason == SessionEndReason.User && r.SecondsUsed == 600), Arg.Any<CancellationToken>());
        await _sink.Received(1).PublishSessionEndedAsync(Arg.Is<SessionEndedEvent>(e => e.Session.Id == id && e.Reason == SessionEndReason.User && e.Charged == Money.Uzs(10_000)), Arg.Any<CancellationToken>());
        (await _store.LoadCurrentAsync(CancellationToken.None)).Should().BeNull("the persisted session is cleared");

        Func<Task> endAgain = () => _manager.EndAsync(SessionEndReason.User, CancellationToken.None);
        (await endAgain.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.SessionNotActive);
    }

    [Fact]
    public async Task End_WithAReasonFromANewerServer_IsReportedAsAdmin()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>())
            .Returns(new SessionEndResult(ServerSession(id, state: SessionState.Ended), Money.Zero, Money.Zero));
        await _manager.StartAsync(Request(), CancellationToken.None);

        await _manager.EndAsync(SessionEndReason.Unknown, CancellationToken.None);

        await _server.Received(1).EndSessionAsync(id, Arg.Is<SessionEndReport>(r => r.Reason == SessionEndReason.Admin), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_restart_past_the_end_gives_the_player_the_usual_grace_before_ending()
    {
        // D-99: an Agent that came back (an update, a crash) after the session's time ran out ended it at once, closing
        // the game without the last warning and its minute.
        Guid id = Guid.NewGuid();
        await _store.SaveSessionAsync(ServerSession(id, secondsLeft: 30), null, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(120));
        _server.GetCurrentSessionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>())
            .Returns(new SessionEndResult(ServerSession(id, state: SessionState.Ended), Money.Uzs(10_000), Money.Zero));

        await _manager.RestoreAsync(CancellationToken.None);

        _manager.State.Should().Be(SessionState.Ending, "the player gets session.graceSec first");
        Events().Should().Contain(e => e.Type == SessionEventType.Warning);
        await _server.DidNotReceive().EndSessionAsync(Arg.Any<Guid>(), Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(100);
        _manager.State.Should().Be(SessionState.Ending);

        _time.Advance(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 100 && _manager.State != SessionState.Idle; i++)
        {
            await Task.Delay(20);
        }

        _manager.State.Should().Be(SessionState.Idle);
        await _server.Received(1).EndSessionAsync(id, Arg.Is<SessionEndReport>(r => r.Reason == SessionEndReason.TimeUp), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Extend_AddsMinutes_AndAdoptsTheServerFigures()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        _server.ExtendSessionAsync(id, Arg.Is<SessionExtendRequest>(r => r.Minutes == 30 && r.TariffId == null), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(ServerSession(id, secondsLeft: 5400, cost: 15_000));
        await _manager.StartAsync(Request(), CancellationToken.None);

        PlaySession extended = await _manager.ExtendAsync(30, null, null, CancellationToken.None);

        extended.SecondsLeft.Should().Be(5400);
        extended.Cost.Should().Be(Money.Uzs(15_000));
        extended.EndsAt.Should().Be(T0 + TimeSpan.FromMinutes(90));
        _manager.TimeLeft.Should().Be(TimeSpan.FromMinutes(90));
        SessionEvent last = Events().Last();
        last.Type.Should().Be(SessionEventType.Extended);
        SessionExtendedData data = last.DataAs<SessionExtendedData>()!;
        data.Minutes.Should().Be(30);
        data.Cost.Should().Be(Money.Uzs(5_000), "the delta between the server cost before and after");

        Func<Task> zero = () => _manager.ExtendAsync(0, null, null, CancellationToken.None);
        (await zero.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.Validation);
    }

    // ---- offline ------------------------------------------------------------------------------

    [Fact]
    public async Task Start_WhenTheServerIsUnavailable_FallsBackToAnOfflineSession_AndQueuesEvents()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), "W/\"tariffs-1\"", false));

        PlaySession session = await _manager.StartAsync(Request(), CancellationToken.None);

        session.State.Should().Be(SessionState.Active);
        session.PcId.Should().Be(PcId);
        session.UserId.Should().Be(UserId);
        session.SecondsLeft.Should().Be(3600);
        session.IsPrepaid.Should().BeTrue();
        session.Cost.Should().Be(Money.Uzs(6_000), "60 minutes at 6 000 UZS/h from the cached tariff");
        _manager.IsOfflineSession.Should().BeTrue();
        _manager.State.Should().Be(SessionState.Active);

        StoredSession stored = (await _store.LoadCurrentAsync(CancellationToken.None))!;
        stored.Session.Id.Should().Be(session.Id);
        stored.PendingCreate.Should().NotBeNull("the create call is still owed to the server");
        stored.PendingCreate!.Request.ClientSessionId.Should().Be(session.Id);
        stored.PendingCreate.Request.Minutes.Should().Be(60);
        (await _store.GetQueueStatsAsync(CancellationToken.None)).Pending.Should().Be(1, "session.started is queued for replay");

        await _manager.PauseAsync("offline break", CancellationToken.None);

        _manager.State.Should().Be(SessionState.Paused);
        await _server.DidNotReceive().PauseSessionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        (await _store.GetQueueStatsAsync(CancellationToken.None)).Pending.Should().Be(2);
    }

    [Fact]
    public async Task Start_Offline_IsRefusedWhenOfflineSessionsAreDisabled()
    {
        var settings = new AgentSettings { PcId = PcId };
        settings.Paths.ProgramData = _dir.Root;
        settings.Session.PersistIntervalSec = 600;
        settings.Offline.AllowNewSessions = false;
        var clock = new SystemClock(_time);
        using var timer = new SessionTimer(clock, TestSupport.Monitor(settings), NullLogger<SessionTimer>.Instance);
        using var manager = new SessionManager(_server, _store, timer, clock, TestSupport.Monitor(settings), [], NullLogger<SessionManager>.Instance);
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());

        Func<Task> start = () => manager.StartAsync(Request(), CancellationToken.None);

        (await start.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.AgentOffline);
        manager.State.Should().Be(SessionState.Idle);
    }

    [Fact]
    public async Task Flush_PostsTheQueuedEventsAsOneBatch_WhenTheServerIsBack()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        PlaySession session = await _manager.StartAsync(Request(), CancellationToken.None);
        await _manager.PauseAsync(null, CancellationToken.None);
        await _manager.ResumeAsync(CancellationToken.None);

        OfflineFlushResult flush = await _store.FlushAsync(_server, CancellationToken.None);

        flush.Sent.Should().Be(3);
        flush.Remaining.Should().Be(0);
        flush.DeadLettered.Should().Be(0);
        await _server.Received(1).PostSessionEventsAsync(
            session.Id,
            Arg.Is<SessionEventsBatch>(b => b.Events.Count == 3
                && b.Events[0].Type == SessionEventType.Started
                && b.Events[1].Type == SessionEventType.Paused
                && b.Events[2].Type == SessionEventType.Resumed
                && b.Events[0].SessionId == session.Id),
            Arg.Any<Guid>(),
            Arg.Any<CancellationToken>());
        (await _store.GetQueueStatsAsync(CancellationToken.None)).Pending.Should().Be(0);
    }

    [Fact]
    public async Task A_session_played_and_ended_offline_is_replayed_as_create_then_end_when_the_server_is_back()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        PlaySession local = await _manager.StartAsync(Request(), CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(40));
        await _manager.EndAsync(SessionEndReason.User, CancellationToken.None);

        // Kept for the server instead of dropped: one owed replay, its queued events superseded by it.
        (await _store.PendingFinishedAsync(CancellationToken.None)).Should().ContainSingle();
        (await _store.GetQueueStatsAsync(CancellationToken.None)).Pending.Should().Be(1);

        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(local.Id, cost: 6_000));
        OfflineFlushResult flush = await _store.FlushAsync(_server, CancellationToken.None);

        flush.Sent.Should().Be(1);
        await _server.Received().CreateSessionAsync(Arg.Is<SessionCreateRequest>(r => r.ClientSessionId == local.Id), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _server.Received(1).EndSessionAsync(local.Id, Arg.Is<SessionEndReport>(r => r.Reason == SessionEndReason.User && r.SecondsUsed >= 2400), Arg.Any<CancellationToken>());
        await _server.DidNotReceive().PostSessionEventsAsync(Arg.Any<Guid>(), Arg.Any<SessionEventsBatch>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        (await _store.PendingFinishedAsync(CancellationToken.None)).Should().BeEmpty();
        (await _store.GetQueueStatsAsync(CancellationToken.None)).Pending.Should().Be(0);
    }

    [Fact]
    public async Task Flush_StopsAndBacksOff_WhileTheServerIsStillDown()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        _server.PostSessionEventsAsync(Arg.Any<Guid>(), Arg.Any<SessionEventsBatch>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        await _manager.StartAsync(Request(), CancellationToken.None);

        OfflineFlushResult flush = await _store.FlushAsync(_server, CancellationToken.None);

        flush.Sent.Should().Be(0);
        flush.Remaining.Should().Be(1, "the event stays queued");
        _store.FlushBackoffRemaining.Should().BePositive();
    }

    [Fact]
    public async Task Sync_ReplaysTheOfflineCreate_AdoptsTheServerId_AndFlushesUnderIt()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        PlaySession local = await _manager.StartAsync(Request(), CancellationToken.None);
        Guid serverId = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(serverId, cost: 6_000));
        _server.GetCurrentSessionAsync(PcId, Arg.Any<CancellationToken>()).Returns(ServerSession(serverId, cost: 6_000));

        await _manager.SyncWithServerAsync(CancellationToken.None);

        _manager.IsOfflineSession.Should().BeFalse();
        _manager.Current!.Id.Should().Be(serverId);
        _manager.State.Should().Be(SessionState.Active);
        await _server.Received(1).CreateSessionAsync(Arg.Is<SessionCreateRequest>(r => r.ClientSessionId == local.Id), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _server.Received(1).PostSessionEventsAsync(
            serverId,
            Arg.Is<SessionEventsBatch>(b => b.Events.Count == 1 && b.Events[0].Type == SessionEventType.Started && b.Events[0].SessionId == serverId),
            Arg.Any<Guid>(),
            Arg.Any<CancellationToken>());
        StoredSession stored = (await _store.LoadCurrentAsync(CancellationToken.None))!;
        stored.Session.Id.Should().Be(serverId);
        stored.PendingCreate.Should().BeNull();
    }

    [Fact]
    public async Task Sync_DefersTheOfflineReplay_WhileTheServerStillHasThePcsPreviousSessionOpen()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        PlaySession local = await _manager.StartAsync(Request(), CancellationToken.None);

        // The previous session's `ended` is still queued: the server answers 409 until the outbox is flushed.
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ServerApiException(ErrorCode.SessionAlreadyActive, HttpStatusCode.Conflict, null, null, "An open session already exists"));
        await _manager.SyncWithServerAsync(CancellationToken.None);

        _manager.State.Should().Be(SessionState.Active, "the running game is kept, not ended as error");
        _manager.IsOfflineSession.Should().BeTrue("the replay is still owed");
        _manager.Current!.Id.Should().Be(local.Id);
        await _server.DidNotReceive().GetCurrentSessionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // ---- offline rules (G7) and the server's cost (G14) ------------------------------------------

    [Fact]
    public async Task Offline_pay_as_you_go_is_refused_even_when_the_server_drops_mid_start()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));

        Func<Task> start = () => _manager.StartAsync(new SessionCreateRequest(PcId, UserId, TariffId, null, Prepaid: false), CancellationToken.None);

        var error = (await start.Should().ThrowAsync<IpcException>()).Which.Error;
        error.Code.Should().Be(ErrorCode.Conflict);
        error.DetailsAs<ReasonDetails>()!.Reason.Should().Be("offlineUnavailable");
        _manager.State.Should().Be(SessionState.Idle);
    }

    [Fact]
    public async Task Offline_prepaid_start_is_checked_against_the_cached_balance_and_takes_from_it()
    {
        await _store.CacheUserAsync("player", null, Player(8_000), CancellationToken.None);
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));

        Func<Task> tooMuch = () => _manager.StartAsync(new SessionCreateRequest(PcId, UserId, TariffId, 120, Prepaid: true), CancellationToken.None);
        (await tooMuch.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.InsufficientFunds, "12 000 for 2 h > 8 000 cached; no going negative offline");

        await _manager.StartAsync(Request(), CancellationToken.None);

        (await _store.GetCachedUserAsync(UserId, CancellationToken.None))!.Balance.Should().Be(Money.Uzs(2_000), "6 000 for the hour was taken from the cached 8 000");
        Func<Task> extend = () => _manager.ExtendAsync(30, null, null, CancellationToken.None);
        (await extend.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.InsufficientFunds, "3 000 for 30 min > the 2 000 left");
        _manager.Current!.SecondsLeft.Should().Be(3600);
    }

    [Fact]
    public async Task Offline_time_takes_the_cached_bonus_first_then_the_balance()
    {
        // D-106: the bonus account pays play time first, offline as on the server.
        await _store.CacheUserAsync("player", null, Player(2_000) with { Bonus = Money.Uzs(5_000) }, CancellationToken.None);
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));

        await _manager.StartAsync(Request(), CancellationToken.None);

        var cached = (await _store.GetCachedUserAsync(UserId, CancellationToken.None))!;
        cached.Bonus.Should().Be(Money.Uzs(0), "the hour's 6 000 took the whole 5 000 bonus first");
        cached.Balance.Should().Be(Money.Uzs(1_000), "and the remaining 1 000 from the balance");
        Func<Task> extend = () => _manager.ExtendAsync(30, null, null, CancellationToken.None);
        (await extend.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.InsufficientFunds, "3 000 for 30 min > the 1 000 left");
    }

    [Fact]
    public void Offline_curfew_holds_minors_and_players_without_a_date_of_birth()
    {
        // D-108 from the cached player and the server's offline.minorCurfew, on the PC's local clock.
        var curfew = new MinorCurfewSettings { Enabled = true, MinorAge = 18, From = "22:00", To = "06:00" };
        var today = DateTime.Today;
        DateTimeOffset At(int hour, int minute) =>
            new(today.AddHours(hour).AddMinutes(minute), TimeZoneInfo.Local.GetUtcOffset(today.AddHours(hour)));
        var minor = Player(0) with { BirthDate = today.AddYears(-15).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) };
        var adult = Player(0) with { BirthDate = "1990-01-01" };

        SessionManager.MinorCurfewMinutes(minor, curfew, At(21, 30)).Should().Be(30);
        SessionManager.MinorCurfewMinutes(minor, curfew, At(23, 0)).Should().Be(0, "inside the forbidden hours");
        SessionManager.MinorCurfewMinutes(minor, curfew, At(5, 59)).Should().Be(0);
        SessionManager.MinorCurfewMinutes(Player(0), curfew, At(21, 0)).Should().Be(60, "no date of birth is never taken for an adult");
        SessionManager.MinorCurfewMinutes(adult, curfew, At(23, 0)).Should().BeNull();
        SessionManager.MinorCurfewMinutes(minor, new MinorCurfewSettings(), At(23, 0)).Should().BeNull("an agent the server told nothing enforces nothing");
        SessionManager.MinorCurfewMinutes(minor with { Role = Contracts.Users.UserRole.Guest }, curfew, At(23, 0)).Should().BeNull();
    }

    [Fact]
    public async Task Offline_start_without_a_known_balance_or_tariff_is_refused()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());

        Func<Task> unknownTariff = () => _manager.StartAsync(Request(), CancellationToken.None);
        (await unknownTariff.Should().ThrowAsync<IpcException>()).Which.Code.Should().Be(ErrorCode.NotFound, "an unknown tariff has no price: it was a free session before");

        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        _time.Advance(TimeSpan.FromMinutes(16));
        Func<Task> stranger = () => _manager.StartAsync(new SessionCreateRequest(PcId, Guid.NewGuid(), TariffId, 60, Prepaid: true), CancellationToken.None);
        var error = (await stranger.Should().ThrowAsync<IpcException>()).Which.Error;
        error.Code.Should().Be(ErrorCode.Conflict);
        error.DetailsAs<ReasonDetails>()!.Reason.Should().Be("offlineUnavailable", "no balance is known for a player never cached here");
    }

    [Fact]
    public async Task Offline_start_applies_the_tariffs_zone_rule_like_the_server()
    {
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        var bootcamp = StandardTariff() with { Zones = ["bootcamp"] };
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([bootcamp], T0), null, false));

        Func<Task> start = () => _manager.StartAsync(Request(), CancellationToken.None);

        var error = (await start.Should().ThrowAsync<IpcException>()).Which.Error;
        error.Code.Should().Be(ErrorCode.PolicyDenied);
        error.DetailsAs<PolicyDeniedDetails>()!.Rule.Should().Be("tariffZone", "this PC is in zone vip");
    }

    [Fact]
    public async Task Offline_start_after_a_restart_prices_from_the_tariffs_kept_on_disk()
    {
        var settings = new AgentSettings { PcId = PcId, Zone = "vip" };
        settings.Paths.ProgramData = _dir.Root;
        Directory.CreateDirectory(settings.CacheDir);
        await File.WriteAllBytesAsync(Path.Combine(settings.CacheDir, SessionManager.TariffsCacheFileName), Contracts.Serialization.JsonDefaults.SerializeToUtf8Bytes(new TariffsResponse([StandardTariff()], T0)));
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());

        PlaySession session = await _manager.StartAsync(Request(), CancellationToken.None);

        session.Cost.Should().Be(Money.Uzs(6_000));
        _manager.IsOfflineSession.Should().BeTrue();
    }

    [Fact]
    public async Task Pay_as_you_go_tells_the_shell_when_the_server_reaches_a_money_mark_once_and_again_after_a_top_up()
    {
        // D-109: the server counts the minutes the money still pays for; the PC shows its marks as session.warning.
        Guid id = Guid.NewGuid();
        PlaySession postpaid = ServerSession(id, secondsLeft: PlaySession.OpenEnded, cost: 0) with { IsPrepaid = false, EndsAt = null };
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(postpaid);
        await _manager.StartAsync(new SessionCreateRequest(PcId, UserId, TariffId, null, Prepaid: false), CancellationToken.None);

        List<int> Warned() => Events().Where(e => e.Type == SessionEventType.Warning).Select(e => e.DataAs<SessionWarningData>()!.MinutesLeft).ToList();

        await _manager.ApplyServerSessionAsync(postpaid with { WarningsSent = [10] }, CancellationToken.None);
        await _manager.ApplyServerSessionAsync(postpaid with { WarningsSent = [10] }, CancellationToken.None);
        Warned().Should().Equal(10);

        await _manager.ApplyServerSessionAsync(postpaid with { WarningsSent = [10, 7] }, CancellationToken.None);
        Warned().Should().Equal(10, 7);

        // A top-up: the server takes the marks back, and the next time the money runs low it warns again.
        await _manager.ApplyServerSessionAsync(postpaid with { WarningsSent = [] }, CancellationToken.None);
        await _manager.ApplyServerSessionAsync(postpaid with { WarningsSent = [10] }, CancellationToken.None);
        Warned().Should().Equal(10, 7, 10);

        // The server counted these itself: none is queued for it again.
        (await _store.DequeueBatchAsync(100, CancellationToken.None)).Should().NotContain(q => q.Event.Type == SessionEventType.Warning);
    }

    [Fact]
    public async Task Online_pay_as_you_go_keeps_the_servers_cost_instead_of_adding_the_list_price()
    {
        Guid id = Guid.NewGuid();
        PlaySession postpaid = ServerSession(id, secondsLeft: PlaySession.OpenEnded, cost: 0) with { IsPrepaid = false, EndsAt = null };
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(postpaid);
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([StandardTariff()], T0), null, false));
        _manager.PostpaidChargeIntervalMinutes = 1;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _manager.StartAsync(new SessionCreateRequest(PcId, UserId, TariffId, null, Prepaid: false), CancellationToken.None);
        await _time.WaitForTimersAsync(1, cts.Token);

        for (int i = 0; i < 180; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        await Task.Delay(200, cts.Token);
        _manager.Current!.Cost.Should().Be(Money.Uzs(0), "the cost of a session the server knows comes from the server only");
        Events().Should().NotContain(e => e.Type == SessionEventType.Charged);

        await _manager.ApplyServerSessionAsync(postpaid with { Cost = Money.Uzs(270), SecondsUsed = 180 }, CancellationToken.None);
        _manager.Current!.Cost.Should().Be(Money.Uzs(270), "the server's figure, with its day rate and the player's discount");
    }

    // ---- an end always ends, a purchase is one purchase, the outbox speaks before the server's view ------------

    [Fact]
    public async Task End_goes_on_without_the_caller_that_asked_for_it()
    {
        Guid id = await StartOnlineAsync();
        var answer = new TaskCompletionSource<SessionEndResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            seen = call.Arg<CancellationToken>();
            return answer.Task.WaitAsync(seen);
        });
        using var pipe = new CancellationTokenSource();

        Task<SessionEndResult> end = _manager.EndAsync(SessionEndReason.User, pipe.Token);
        await pipe.CancelAsync(); // the Shell died mid-request
        await FluentActions.Awaiting(() => end).Should().ThrowAsync<OperationCanceledException>();
        seen.IsCancellationRequested.Should().BeFalse("the end is not the caller's to cancel");
        answer.SetResult(new SessionEndResult(ServerSession(id, state: SessionState.Ended), Money.Uzs(10_000), Money.Zero));

        await _manager.FinishEndingAsync(CancellationToken.None); // takes the gate: the end is through
        _manager.State.Should().Be(SessionState.Idle);
        _manager.Current.Should().BeNull();
        await _sink.Received(1).PublishSessionEndedAsync(Arg.Any<SessionEndedEvent>(), Arg.Any<CancellationToken>());
        (await _store.LoadCurrentAsync(CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task End_the_server_answers_with_anything_unexpected_is_settled_through_the_outbox(bool transport)
    {
        Guid id = await StartOnlineAsync();
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>()).ThrowsAsync(
            transport ? new IOException("connection reset in the body") : new ServerApiException(ErrorCode.NotFound, HttpStatusCode.NotFound, null, null, "no such session"));

        await _manager.EndAsync(SessionEndReason.User, CancellationToken.None);

        _manager.State.Should().Be(SessionState.Idle);
        (await _store.DequeueBatchAsync(10, CancellationToken.None)).Should().ContainSingle(q => q.SessionId == id && q.Event.Type == SessionEventType.Ended);
    }

    [Fact]
    public async Task An_end_left_half_way_is_finished_by_the_maintenance_tick()
    {
        Guid id = Guid.NewGuid();
        await _store.SaveSessionAsync(ServerSession(id, secondsLeft: 30), null, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(120));
        _server.GetCurrentSessionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>())
            .Returns(new SessionEndResult(ServerSession(id, state: SessionState.Ended), Money.Uzs(10_000), Money.Zero));
        _sink.PublishAsync(Arg.Is<SessionEvent>(e => e.Type == SessionEventType.Warning), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new OperationCanceledException()));

        // The time is up, but the grace never starts: the warning failed.
        await FluentActions.Awaiting(() => _manager.RestoreAsync(CancellationToken.None)).Should().ThrowAsync<OperationCanceledException>();
        _manager.State.Should().Be(SessionState.Ending);

        await _manager.FinishEndingAsync(CancellationToken.None);
        await _manager.FinishEndingAsync(CancellationToken.None);

        _manager.State.Should().Be(SessionState.Idle);
        await _server.Received(1).EndSessionAsync(id, Arg.Is<SessionEndReport>(r => r.Reason == SessionEndReason.TimeUp), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FinishEnding_leaves_a_running_session_and_a_running_grace_alone()
    {
        Guid id = Guid.NewGuid();
        await _store.SaveSessionAsync(ServerSession(id, secondsLeft: 30), null, CancellationToken.None);
        _server.GetCurrentSessionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        await _manager.RestoreAsync(CancellationToken.None);
        await _manager.FinishEndingAsync(CancellationToken.None);
        _manager.State.Should().Be(SessionState.Active);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _time.WaitForTimersAsync(1, cts.Token);
        _time.Advance(TimeSpan.FromSeconds(31));
        await UntilAsync(() => _manager.State == SessionState.Ending);
        await _manager.FinishEndingAsync(CancellationToken.None);

        _manager.State.Should().Be(SessionState.Ending, "the player still has the grace");
    }

    [Fact]
    public async Task Extend_repeated_with_the_same_key_waits_for_the_first_and_buys_once()
    {
        Guid id = await StartOnlineAsync();
        Guid key = Guid.NewGuid();
        var answer = new TaskCompletionSource<PlaySession>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.ExtendSessionAsync(id, Arg.Any<SessionExtendRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(answer.Task);

        Task<PlaySession> first = _manager.ExtendAsync(30, null, key, CancellationToken.None);
        Task<PlaySession> second = _manager.ExtendAsync(30, null, key, CancellationToken.None);
        second.IsCompleted.Should().BeFalse();
        answer.SetResult(ServerSession(id, secondsLeft: 5400, cost: 15_000));

        (await first).SecondsLeft.Should().Be(5400);
        (await second).SecondsLeft.Should().Be(5400);
        await _server.Received(1).ExtendSessionAsync(id, Arg.Any<SessionExtendRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _server.Received(1).ExtendSessionAsync(id, Arg.Is<SessionExtendRequest>(r => r.IdempotencyKey == null), key, Arg.Any<CancellationToken>());
        Events().Should().ContainSingle(e => e.Type == SessionEventType.Extended);
    }

    [Fact]
    public async Task Extend_applied_offline_is_not_bought_again_by_a_repeat_and_carries_its_key_to_the_server()
    {
        Guid id = await StartOnlineAsync();
        Tariffs(StandardTariff());
        Guid key = Guid.NewGuid();
        _server.ExtendSessionAsync(id, Arg.Any<SessionExtendRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());

        await _manager.ExtendAsync(30, null, key, CancellationToken.None);
        PlaySession again = await _manager.ExtendAsync(30, null, key, CancellationToken.None);

        again.SecondsLeft.Should().Be(5400);
        (await _store.GetCachedUserAsync(UserId, CancellationToken.None))!.Balance.Should().Be(Money.Uzs(97_000), "3 000 taken once");
        var queued = (await _store.DequeueBatchAsync(10, CancellationToken.None)).Should().ContainSingle(q => q.Event.Type == SessionEventType.Extended).Which;
        queued.Event.DataAs<SessionExtendedData>().Should().Be(new SessionExtendedData(30, Money.Uzs(3_000), TariffId, key));

        (await _manager.ExtendAsync(30, null, null, CancellationToken.None)).SecondsLeft.Should().Be(7200, "an old Shell sends no key: every request is a purchase");
    }

    [Fact]
    public async Task Extend_offline_keeps_to_the_limits_of_an_offline_start()
    {
        Offline();
        Tariffs(StandardTariff() with { MaxMinutes = 180 });
        await _manager.StartAsync(Request(), CancellationToken.None);
        (await Refused(121)).Code.Should().Be(ErrorCode.Validation, "60 + 121 > the tariff's 180");

        _settings.Offline.MaxOfflineMinutes = 100;
        IpcError cap = await Refused(60);
        cap.Code.Should().Be(ErrorCode.Conflict);
        cap.DetailsAs<ReasonDetails>()!.Reason.Should().Be("offlineUnavailable");

        _settings.Offline.MaxOfflineMinutes = 240;
        DateTime local = _time.GetUtcNow().LocalDateTime;
        _settings.Offline.MinorCurfew = new MinorCurfewSettings { Enabled = true, MinorAge = 18, From = local.AddMinutes(90).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), To = local.AddMinutes(300).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) };
        IpcError curfew = await Refused(31);
        curfew.Code.Should().Be(ErrorCode.PolicyDenied, "no date of birth: 60 + 31 min would run into the curfew");
        (await _manager.ExtendAsync(30, null, null, CancellationToken.None)).SecondsLeft.Should().Be(5400);

        _settings.Offline.Enabled = false;
        (await Refused(1)).Code.Should().Be(ErrorCode.AgentOffline);

        async Task<IpcError> Refused(int minutes) =>
            (await FluentActions.Awaiting(() => _manager.ExtendAsync(minutes, null, null, CancellationToken.None)).Should().ThrowAsync<IpcException>()).Which.Error;
    }

    [Fact]
    public async Task Extend_offline_with_a_package_adds_the_packages_minutes()
    {
        Offline();
        Tariffs(StandardTariff() with { IsPackage = true, PackageMinutes = 60, PackagePrice = Money.Uzs(5_000) });
        await _manager.StartAsync(Request(), CancellationToken.None);

        PlaySession extended = await _manager.ExtendAsync(600, null, null, CancellationToken.None);

        extended.SecondsLeft.Should().Be(7200, "one package price buys one package");
        extended.Cost.Should().Be(Money.Uzs(10_000));
    }

    [Fact]
    public async Task A_session_ended_offline_does_not_come_back_from_the_servers_older_view()
    {
        Guid id = await StartOnlineAsync();
        _server.EndSessionAsync(id, Arg.Any<SessionEndReport>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        await _manager.EndAsync(SessionEndReason.User, CancellationToken.None);
        int started = Events().Count(e => e.Type == SessionEventType.Started);

        // Still undelivered: a push and a sync both show the session open.
        _server.PostSessionEventsAsync(Arg.Any<Guid>(), Arg.Any<SessionEventsBatch>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        _server.GetCurrentSessionAsync(PcId, Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        await _manager.ApplyServerSessionAsync(ServerSession(id), CancellationToken.None);
        await _manager.SyncWithServerAsync(CancellationToken.None);
        _manager.State.Should().Be(SessionState.Idle);

        // The server is back: the end goes out before the server is asked what is open.
        bool ended = false;
        _server.PostSessionEventsAsync(id, Arg.Any<SessionEventsBatch>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            ended = true;
            return Task.CompletedTask;
        });
        _server.GetCurrentSessionAsync(PcId, Arg.Any<CancellationToken>()).Returns(_ => ended ? null : ServerSession(id));
        _time.Advance(TimeSpan.FromMinutes(6));
        await _manager.SyncWithServerAsync(CancellationToken.None);

        ended.Should().BeTrue();
        _manager.State.Should().Be(SessionState.Idle);
        Events().Count(e => e.Type == SessionEventType.Started).Should().Be(started);
    }

    [Fact]
    public async Task Time_bought_offline_is_not_wiped_by_a_server_that_has_not_heard_of_it()
    {
        Guid id = await StartOnlineAsync();
        Tariffs(StandardTariff());
        _server.ExtendSessionAsync(id, Arg.Any<SessionExtendRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        await _manager.ExtendAsync(60, null, null, CancellationToken.None);

        await _manager.ApplyServerSessionAsync(ServerSession(id, secondsLeft: 600), CancellationToken.None);

        _manager.Current!.SecondsLeft.Should().Be(7200, "the extension is still in the outbox");

        _server.GetCurrentSessionAsync(PcId, Arg.Any<CancellationToken>()).Returns(ServerSession(id, secondsLeft: 7000));
        await _manager.SyncWithServerAsync(CancellationToken.None);
        _manager.Current!.SecondsLeft.Should().Be(7000, "delivered: the server's figure counts again");
    }

    [Fact]
    public async Task A_finished_offline_session_waits_while_another_one_is_open_and_is_never_given_up_for_it()
    {
        Offline();
        Tariffs(StandardTariff());
        PlaySession local = await _manager.StartAsync(Request(), CancellationToken.None);
        await _manager.EndAsync(SessionEndReason.User, CancellationToken.None);
        Guid other = Guid.NewGuid();
        await _store.EnqueueEventAsync(SessionEvent.Ended(other, T0, SessionEndReason.User), CancellationToken.None);
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ServerApiException(ErrorCode.SessionAlreadyActive, HttpStatusCode.Conflict, null, null, "An open session already exists"));
        _server.ClearReceivedCalls();

        for (int i = 0; i < 40; i++)
        {
            await _store.FlushAsync(_server, CancellationToken.None);
            _time.Advance(TimeSpan.FromSeconds(15));
        }

        (await _store.PendingFinishedAsync(CancellationToken.None)).Should().ContainSingle().Which.Attempts.Should().Be(0);
        await _server.Received(1).PostSessionEventsAsync(other, Arg.Any<SessionEventsBatch>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        _server.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IServerClient.CreateSessionAsync)).Should().BeLessThan(10, "it backs off");

        _time.Advance(TimeSpan.FromMinutes(6));
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(local.Id));
        (await _store.FlushAsync(_server, CancellationToken.None)).Sent.Should().Be(1);
    }

    [Fact]
    public async Task A_finished_offline_session_the_server_refuses_for_good_is_reported_as_dead_lettered()
    {
        Offline();
        Tariffs(StandardTariff());
        await _manager.StartAsync(Request(), CancellationToken.None);
        await _manager.EndAsync(SessionEndReason.User, CancellationToken.None);
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ServerApiException(ErrorCode.Validation, HttpStatusCode.BadRequest, null, null, "bad"));

        int dead = 0;
        for (int i = 0; i < OfflineSessionStore.MaxDeliveryAttempts; i++)
        {
            dead += (await _store.FlushAsync(_server, CancellationToken.None)).DeadLettered;
        }

        dead.Should().Be(1, "it goes to the server with offlineQueueFlushed");
    }

    // ---- helpers --------------------------------------------------------------------------------

    private async Task<Guid> StartOnlineAsync()
    {
        Guid id = Guid.NewGuid();
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ServerSession(id));
        await _manager.StartAsync(Request(), CancellationToken.None);
        return id;
    }

    private void Offline() =>
        _server.CreateSessionAsync(Arg.Any<SessionCreateRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());

    private void Tariffs(Tariff tariff) =>
        _server.GetTariffsAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new EtagResponse<TariffsResponse>(new TariffsResponse([tariff], T0), null, false));

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        condition().Should().BeTrue();
    }

    private static Contracts.Users.User Player(long balance) =>
        new(UserId, "player", "Player", null, Contracts.Users.UserRole.Member, Money.Uzs(balance), 0, 0, T0.AddDays(-30), T0, Contracts.Users.Locale.Ru, []);

    private List<SessionEvent> Events()
    {
        lock (_events)
        {
            return new List<SessionEvent>(_events);
        }
    }

    private static SessionCreateRequest Request() => new(PcId, UserId, TariffId, 60, Prepaid: true);

    private static PlaySession ServerSession(Guid id, int secondsLeft = 3600, SessionState state = SessionState.Active, long cost = 10_000) =>
        new(id, UserId, PcId, state, T0, T0 + TimeSpan.FromSeconds(secondsLeft), state == SessionState.Paused ? T0 : null, TariffId, secondsLeft, 0, Money.Uzs(cost), true, []);

    private static Tariff StandardTariff() => new(TariffId, "Standard", Money.Uzs(6_000), 30, null, [], [], false);

    private static ServerApiException Unavailable() =>
        new(ErrorCode.ServerUnavailable, HttpStatusCode.ServiceUnavailable, null, null, "connection refused");
}
