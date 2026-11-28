using ClubShell.Core.Configuration;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Policy;

/// <summary>
/// D-112: keeps the browsers private (<see cref="BrowserPolicyWriter"/>) as <c>games.browser</c> says: at start, after
/// every settings change (the owner's switch arrives with the server config) and every
/// <see cref="BrowserPrivacySettings.VerifyIntervalSec"/>, so a value someone removed is back within minutes. A failed
/// write is logged and retried on the next round; it never stops the Agent.
/// </summary>
public sealed class BrowserPrivacyService : IHostedService, IDisposable
{
    private readonly BrowserPolicyWriter _writer;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly ILogger<BrowserPrivacyService> _logger;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private IDisposable? _onChange;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool? _lastEnabled;
    private bool _disposed;

    /// <summary>Creates the service.</summary>
    public BrowserPrivacyService(IPolicyValueStore store, IOptionsMonitor<AgentSettings> settings, ILogger<BrowserPrivacyService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _writer = new BrowserPolicyWriter(store);
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Whether the last round found the switch on (<see langword="null"/> before the first round).</summary>
    public bool? Enabled => _lastEnabled;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ApplyNow();
        _onChange = _settings.OnChange((_, _) => Signal());
        _cts = new CancellationTokenSource();
        _loop = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>Leaves the policies in place: the browsers stay private while the Agent restarts or updates.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _onChange?.Dispose();
        _onChange = null;
        if (_cts is { } cts)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Loop cancelled or host stop timed out.
            }
        }
    }

    /// <summary>One round: writes or removes the policies as the settings say now. Returns what it did, <see langword="null"/> on failure.</summary>
    public BrowserPolicyResult? ApplyNow()
    {
        bool enabled = _settings.CurrentValue.Games.Browser.Incognito;
        lock (_gate)
        {
            try
            {
                BrowserPolicyResult result = _writer.Apply(enabled);
                if (_lastEnabled != enabled)
                {
                    _logger.LogInformation(
                        enabled
                            ? "Browsers always private (Chrome incognito, Edge InPrivate, Yandex incognito forced by policy): {Written} value(s) written"
                            : "Browser privacy switched off: {Restored} policy value(s) restored, {Left} changed by someone else left as they are",
                        enabled ? result.Written : result.Restored,
                        result.Left);
                }
                else if (result.Written > 0)
                {
                    _logger.LogWarning("{Written} browser policy value(s) were missing or changed and were written back", result.Written);
                }

                _lastEnabled = enabled;
                return result;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or PlatformNotSupportedException)
            {
                _logger.LogWarning(ex, "Browser policies could not be {Action}", enabled ? "written" : "removed");
                return null;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _onChange?.Dispose();
        _cts?.Dispose();
        _wake.Dispose();
    }

    private void Signal()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A round is already pending.
        }
        catch (ObjectDisposedException)
        {
            // Stopping.
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(30, _settings.CurrentValue.Games.Browser.VerifyIntervalSec));
            try
            {
                await _wake.WaitAsync(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            ApplyNow();
        }
    }
}
