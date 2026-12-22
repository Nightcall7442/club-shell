using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-110: a subsystem that fails to start or faults is restarted on its own with a backoff; the host — the Windows service,
/// the pipe the Shell talks to, the server link — keeps running instead of exiting into an SCM restart loop.
/// </summary>
public sealed class SupervisedHostedServiceTests
{
    [Fact]
    public async Task A_faulted_worker_is_started_again_and_the_host_keeps_running()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-28T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var worker = new FlakyWorker(failRuns: 2);
        var supervised = new SupervisedHostedService(worker, NullLogger.Instance, time);

        await supervised.StartAsync(CancellationToken.None);
        await WaitUntil(() => worker.Runs == 3, time);

        worker.Runs.Should().Be(3);
        supervised.Failures.Should().Be(2);
        await supervised.StopAsync(CancellationToken.None);
        worker.Stopped.Should().BeTrue();
    }

    [Fact]
    public async Task A_long_run_forgets_the_failures_before_it()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var worker = new FlakyWorker(failRuns: 5);
        var supervised = new SupervisedHostedService(worker, NullLogger.Instance, time);
        await supervised.StartAsync(CancellationToken.None);
        await WaitUntil(() => worker.Runs == 6, time);
        supervised.Failures.Should().Be(5);

        time.Advance(SupervisedHostedService.StableAfter);
        worker.Break();
        await WaitUntil(() => worker.Runs == 7, time);

        supervised.Failures.Should().Be(1, "the next restart waits 5 s again, not minutes");
        await supervised.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_start_that_throws_does_not_fail_the_host_start_and_is_retried()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var service = new FailingStart(failures: 1);
        var supervised = new SupervisedHostedService(service, NullLogger.Instance, time);

        await supervised.StartAsync(CancellationToken.None); // no throw
        service.Started.Should().BeFalse();
        await WaitUntil(() => service.Started, time);
        await supervised.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void Every_hosted_service_is_wrapped_in_order_and_the_backoff_is_capped()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHostedService(_ => new FailingStart(0));
        services.AddHostedService<FlakyWorkerNoFail>();
        services.SuperviseHostedServices();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IHostedService>().Select(s => ((SupervisedHostedService)s).Inner.GetType())
            .Should().Equal(typeof(FailingStart), typeof(FlakyWorkerNoFail));
        SupervisedHostedService.DelayFor(1).Should().Be(TimeSpan.FromSeconds(5));
        SupervisedHostedService.DelayFor(3).Should().Be(TimeSpan.FromSeconds(20));
        SupervisedHostedService.DelayFor(50).Should().Be(SupervisedHostedService.MaxDelay);
    }

    /// <summary>Polls <paramref name="condition"/>, letting the backoff waits pass as they are armed.</summary>
    private static async Task WaitUntil(Func<bool> condition, FakeTimeProvider time)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
            time.Advance(TimeSpan.FromSeconds(30));
        }

        condition().Should().BeTrue();
    }

    private sealed class FlakyWorker(int failRuns) : BackgroundService
    {
        private int _runs;
        private TaskCompletionSource _broken = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Runs => Volatile.Read(ref _runs);

        public bool Stopped { get; private set; }

        /// <summary>Faults the current run.</summary>
        public void Break() => Interlocked.Exchange(ref _broken, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetException(new InvalidOperationException("late boom"));

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;
            await base.StopAsync(cancellationToken);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            if (Interlocked.Increment(ref _runs) <= failRuns)
            {
                throw new InvalidOperationException("boom");
            }

            await _broken.Task.WaitAsync(stoppingToken);
        }
    }

    private sealed class FlakyWorkerNoFail : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private sealed class FailingStart(int failures) : IHostedService
    {
        private int _left = failures;

        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (_left-- > 0)
            {
                throw new IOException("config unreadable");
            }

            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
