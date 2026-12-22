using ClubShell.Agent.Server;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Errors;
using ClubShell.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

public sealed class HeartbeatTests
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 21, 10, 15, 30, TimeSpan.Zero);

    [Fact]
    public async Task Unknown_pending_command_is_acked_notFound_and_the_rest_of_the_batch_still_runs()
    {
        Guid pcId = Guid.NewGuid();
        var unknown = new ServerCommandEnvelope(Guid.NewGuid(), T0, "dance", null);
        var unlock = new ServerCommandEnvelope(Guid.NewGuid(), T0, "unlock", null);
        var server = Substitute.For<IServerClient>();
        server.GetCommandsAsync(pcId, Arg.Any<CancellationToken>()).Returns(new ServerCommandsResponse([unknown, unlock]));
        var sink = Substitute.For<IServerCommandSink>();
        sink.HandleAsync(Arg.Any<ServerCommand>(), Arg.Any<CancellationToken>()).Returns(CommandAck.Success());
        server.ServerNow.Returns(T0);

        await HeartbeatService.DrainCommandsAsync(server, sink, NullLogger.Instance, pcId, CancellationToken.None);

        await sink.Received(1).HandleAsync(Arg.Is<ServerCommand>(c => c.Id == unlock.Id && c.Type == ServerCommandType.Unlock), Arg.Any<CancellationToken>());
        await sink.Received(1).HandleAsync(Arg.Any<ServerCommand>(), Arg.Any<CancellationToken>());
        await server.Received(1).AckCommandAsync(pcId, unknown.Id, Arg.Is<CommandAck>(a => !a.Ok && a.Error!.Code == ErrorCode.NotFound), Arg.Any<CancellationToken>());
        await server.Received(1).AckCommandAsync(pcId, unlock.Id, Arg.Is<CommandAck>(a => a.Ok), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pending_command_expiry_is_judged_on_the_server_corrected_clock()
    {
        // The PC clock may lead by hours (local time stored as UTC); ServerNow = local + learned offset.
        Guid pcId = Guid.NewGuid();
        var envelope = new ServerCommandEnvelope(Guid.NewGuid(), T0, "unlock", null, ExpiresAt: T0.AddMinutes(10));
        var server = Substitute.For<IServerClient>();
        server.GetCommandsAsync(pcId, Arg.Any<CancellationToken>()).Returns(new ServerCommandsResponse([envelope]));
        var sink = Substitute.For<IServerCommandSink>();
        sink.HandleAsync(Arg.Any<ServerCommand>(), Arg.Any<CancellationToken>()).Returns(CommandAck.Success());

        server.ServerNow.Returns(T0.AddMinutes(1));
        await HeartbeatService.DrainCommandsAsync(server, sink, NullLogger.Instance, pcId, CancellationToken.None);

        await sink.Received(1).HandleAsync(Arg.Is<ServerCommand>(c => c.Id == envelope.Id), Arg.Any<CancellationToken>());
        await server.Received(1).AckCommandAsync(pcId, envelope.Id, Arg.Is<CommandAck>(a => a.Ok), Arg.Any<CancellationToken>());

        server.ServerNow.Returns(T0.AddMinutes(11));
        await HeartbeatService.DrainCommandsAsync(server, sink, NullLogger.Instance, pcId, CancellationToken.None);

        await sink.Received(1).HandleAsync(Arg.Any<ServerCommand>(), Arg.Any<CancellationToken>());
        await server.Received(1).AckCommandAsync(pcId, envelope.Id, Arg.Is<CommandAck>(a => !a.Ok && a.Error!.Code == ErrorCode.Timeout), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_version_whose_refresh_failed_is_asked_for_again_and_the_other_is_not()
    {
        var refresh = Substitute.For<IConfigRefresh>();
        var asked = new List<RefreshConfigCommand>();
        var answers = new Queue<string[]>([["games"], ["config"], ["games"]]);
        refresh.RefreshAsync(Arg.Do<RefreshConfigCommand>(asked.Add), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<string>>(answers.Dequeue()));
        var versions = new CacheVersions(refresh, NullLogger.Instance);
        static HeartbeatResponse Beat(int config, string catalog) => new(T0, ClubShell.Contracts.Pcs.PcStatus.Free, 1, config, catalog, 0);

        await versions.ApplyAsync(Beat(7, "c1"), CancellationToken.None);
        await versions.ApplyAsync(Beat(7, "c1"), CancellationToken.None);
        await versions.ApplyAsync(Beat(7, "c1"), CancellationToken.None);
        await versions.ApplyAsync(Beat(7, "c2"), CancellationToken.None);

        asked.Select(c => (c.Config, c.Games)).Should().Equal((true, true), (true, null), (null, true));
    }
}
