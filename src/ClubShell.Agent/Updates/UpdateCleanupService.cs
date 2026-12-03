using System.Diagnostics;
using System.Runtime.Versioning;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Sessions;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Updates.Cleanup;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Updates;

/// <summary>
/// When <see cref="UpdateCleanup"/> runs (D-122): once at every Agent start (two minutes in, after the updater's start-up
/// checks read the update runner's result — so also right after an Agent update), a minute after a Shell update was
/// applied (<see cref="Request"/>), when a session ends if a run had to leave the processes for later, and once a day.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UpdateCleanupService : BackgroundService, IUpdateCleanupTrigger
{
    /// <summary>Delay of the start-up run.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    /// <summary>Delay of a requested run (the new Shell settles first).</summary>
    public static readonly TimeSpan RequestDelay = TimeSpan.FromMinutes(1);

    /// <summary>Interval of the daily run.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly UpdateCleanup _cleanup;
    private readonly ISessionService _sessions;
    private readonly IClock _clock;
    private readonly ILogger<UpdateCleanupService> _logger;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private string? _requested;
    private bool _processesDeferred;

    /// <summary>Creates the service and wires the cleanup to this Agent (session state, Shell version).</summary>
    public UpdateCleanupService(UpdateCleanup cleanup, ISessionService sessions, IServerClient server, IOptionsMonitor<AgentSettings> settings, IClock clock, ILogger<UpdateCleanupService> logger)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _cleanup = cleanup;
        _sessions = sessions;
        _clock = clock;
        _logger = logger;
        _cleanup.SessionOpen = () => _sessions.State.IsOpen();
        _cleanup.ShellVersion = () => ShellVersionOf(server.ShellVersion, settings.CurrentValue.Shell.ExePath);
    }

    /// <summary>The last run that did something, for the heartbeat.</summary>
    public CleanupReport? LastReport => _cleanup.LastReport;

    /// <summary>Asks for a run in a minute (after a Shell update).</summary>
    public void Request(string reason)
    {
        _requested = reason;
        Release();
    }

    /// <summary>The Shell's version: what it said in <c>auth.hello</c>, else the product version of its executable.</summary>
    public static string? ShellVersionOf(string? reported, string exePath)
    {
        if (!string.IsNullOrEmpty(reported) && reported != "0.0.0")
        {
            return reported;
        }

        try
        {
            return File.Exists(exePath) ? FileVersionInfo.GetVersionInfo(exePath).ProductVersion?.Split('+')[0].Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _sessions.Changed -= OnSessionChanged;
        _signal.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _sessions.Changed += OnSessionChanged;
        try
        {
            await Task.Delay(StartDelay, _clock.Provider, stoppingToken).ConfigureAwait(false);
            await RunAsync("start", stoppingToken).ConfigureAwait(false);
            var next = _clock.UtcNow + Interval;
            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = next - _clock.UtcNow;
                var signalled = wait > TimeSpan.Zero && await _signal.WaitAsync(wait, stoppingToken).ConfigureAwait(false);
                if (signalled)
                {
                    await Task.Delay(RequestDelay, _clock.Provider, stoppingToken).ConfigureAwait(false);
                    await RunAsync(Interlocked.Exchange(ref _requested, null) ?? "sessionEnd", stoppingToken).ConfigureAwait(false);
                    continue;
                }

                await RunAsync("daily", stoppingToken).ConfigureAwait(false);
                next = _clock.UtcNow + Interval;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host stopping.
        }
        finally
        {
            _sessions.Changed -= OnSessionChanged;
        }
    }

    private async Task RunAsync(string reason, CancellationToken cancellationToken)
    {
        var report = await _cleanup.RunAsync(reason, cancellationToken).ConfigureAwait(false);
        _processesDeferred = report.ProcessesDeferred;
        if (report.Skipped is { } skipped && skipped.StartsWith("failed", StringComparison.Ordinal))
        {
            _logger.LogDebug("Cleanup ({Reason}) did not complete; the next run tries again", reason);
        }
    }

    private void OnSessionChanged(object? sender, SessionEvent e)
    {
        if (e.Type == SessionEventType.Ended && _processesDeferred)
        {
            Release();
        }
    }

    private void Release()
    {
        try
        {
            if (_signal.CurrentCount == 0)
            {
                _ = _signal.Release();
            }
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
            // Already signalled, or stopping.
        }
    }
}
