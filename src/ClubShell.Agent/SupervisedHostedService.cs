using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClubShell.Agent;

/// <summary>
/// One subsystem of the Agent that may fail without taking the service down (D-110). Before it a hosted service that threw
/// from <c>StartAsync</c> stopped the host start, and a <see cref="BackgroundService"/> that faulted stopped the whole host
/// (<see cref="BackgroundServiceExceptionBehavior.StopHost"/>): the service exited, the SCM restarted it after 5 s, and
/// the loop repeated while the fault did. Meanwhile the Shell showed «Потеряна связь со службой клуба», billing, lock and
/// watchdog were gone, and every start recomputed the hardware id — which, when it drifted, made the server see a new PC.
/// Now a failed start is logged and retried, and a faulted worker is logged and started again, each with a backoff from
/// <see cref="MinDelay"/> doubling to <see cref="MaxDelay"/>; the other subsystems keep running.
/// </summary>
public sealed class SupervisedHostedService : IHostedService, IDisposable
{
    /// <summary>First wait before a failed subsystem is started again.</summary>
    public static readonly TimeSpan MinDelay = TimeSpan.FromSeconds(5);

    /// <summary>Longest wait between restarts of a subsystem.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);

    /// <summary>A run this long clears the failures before it: an error once a day must not wait <see cref="MaxDelay"/> in the end.</summary>
    public static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(10);

    private readonly IHostedService _inner;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private Task _supervisor = Task.CompletedTask;
    private int _failures;

    /// <summary>Supervises <paramref name="inner"/>.</summary>
    public SupervisedHostedService(IHostedService inner, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(logger);
        _inner = inner;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The supervised service.</summary>
    public IHostedService Inner => _inner;

    /// <summary>How many times the subsystem failed (start or run) since it last ran for <see cref="StableAfter"/>.</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>The delay before restart number <paramref name="failures"/>: 5 s, 10 s, 20 s … at most 5 min.</summary>
    public static TimeSpan DelayFor(int failures)
    {
        var ticks = MinDelay.Ticks * Math.Pow(2, Math.Clamp(failures - 1, 0, 16));
        return ticks >= MaxDelay.Ticks ? MaxDelay : TimeSpan.FromTicks((long)ticks);
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await TryStartAsync(cancellationToken).ConfigureAwait(false))
        {
            Watch();
        }
        else
        {
            Restart();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _inner.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Service} failed to stop", Name);
        }

        Task supervisor;
        lock (_gate)
        {
            supervisor = _supervisor;
        }

        await supervisor.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <inheritdoc />
    public void Dispose() => _stopping.Dispose();

    private string Name => _inner.GetType().Name;

    private async Task<bool> TryStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _inner.StartAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failures);
            _logger.LogError(ex, "{Service} failed to start; the Agent keeps running and starts it again in {Delay}", Name, DelayFor(Failures));
            return false;
        }
    }

    /// <summary>A worker that faults is logged and started again; the host never sees the fault.</summary>
    private void Watch()
    {
        if (_inner is not BackgroundService { ExecuteTask: { } task })
        {
            return;
        }

        lock (_gate)
        {
            _supervisor = WatchAsync(task);
        }
    }

    private async Task WatchAsync(Task execute)
    {
        var started = _time.GetTimestamp();
        try
        {
            await execute.ConfigureAwait(false);
        }
        catch (Exception ex) when (!_stopping.IsCancellationRequested && ex is not OperationCanceledException)
        {
            if (_time.GetElapsedTime(started) >= StableAfter)
            {
                Volatile.Write(ref _failures, 0);
            }

            Interlocked.Increment(ref _failures);
            _logger.LogError(ex, "{Service} stopped with an error; the Agent keeps running and starts it again in {Delay}", Name, DelayFor(Failures));
            await RestartAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled on the way down.
        }
    }

    private void Restart()
    {
        lock (_gate)
        {
            _supervisor = RestartAsync();
        }
    }

    private async Task RestartAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(DelayFor(Failures), _time, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                // A BackgroundService that faulted is stopped first so its next StartAsync runs ExecuteAsync afresh.
                await _inner.StopAsync(_stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (await TryStartAsync(_stopping.Token).ConfigureAwait(false))
                {
                    _logger.LogInformation("{Service} started again after {Failures} failure(s)", Name, Failures);
                    if (_inner is BackgroundService { ExecuteTask: { } task })
                    {
                        await WatchAsync(task).ConfigureAwait(false);
                    }

                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>Registration of <see cref="SupervisedHostedService"/>.</summary>
public static class SupervisedHostedServiceExtensions
{
    /// <summary>
    /// Wraps every <see cref="IHostedService"/> registered so far in a <see cref="SupervisedHostedService"/>, keeping their
    /// order and how each is created (type, factory or instance).
    /// </summary>
    public static IServiceCollection SuperviseHostedServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(IHostedService) || descriptor.IsKeyedService)
            {
                continue;
            }

            services[i] = ServiceDescriptor.Singleton<IHostedService>(sp =>
            {
                var inner = descriptor.ImplementationInstance as IHostedService
                    ?? (descriptor.ImplementationFactory is { } factory
                        ? (IHostedService)factory(sp)
                        : (IHostedService)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!));
                return new SupervisedHostedService(
                    inner, sp.GetRequiredService<ILoggerFactory>().CreateLogger(inner.GetType().FullName ?? nameof(SupervisedHostedService)),
                    sp.GetService<TimeProvider>());
            });
        }

        return services;
    }
}
