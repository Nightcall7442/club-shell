using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClubShell.Contracts.Errors;
using ClubShell.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace ClubShell.Core.Http;

/// <summary>
/// Resilience pipeline of the server <see cref="HttpClient"/> (ARCHITECTURE.md §5.1, SERVER_API.md §1 "Retry"):
/// total timeout → retry (exponential backoff with jitter, <c>Retry-After</c> honoured) → circuit breaker → per-attempt
/// timeout → <see cref="RequestSigningHandler"/> (so every attempt is signed afresh). Only <c>GET</c>/<c>PUT</c>/<c>DELETE</c>
/// and <c>POST</c>s carrying an <c>Idempotency-Key</c> are retried.
/// </summary>
public static class RetryPolicy
{
    /// <summary>Named client used by <see cref="ServerClient"/>.</summary>
    public const string HttpClientName = "ClubShell.Server";

    /// <summary>Named client used for package/theme downloads (Bearer, long timeout, no retry pipeline: resume handles it).</summary>
    public const string DownloadHttpClientName = "ClubShell.Download";

    /// <summary>Host-configuration key (<c>ClubShell:Dev</c>) that relaxes TLS pinning / accepts self-signed certificates (<c>--dev</c>).</summary>
    public const string DevConfigurationKey = "ClubShell:Dev";

    /// <summary>Header that marks a POST as idempotent (retryable).</summary>
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    private const long MaxRetryDelayMs = 3_600_000;

    /// <summary>
    /// <see langword="true"/> for transient outcomes: connection errors, per-attempt timeouts, HTTP 408/425/429/5xx except
    /// 501 (<see cref="ErrorCode.NotImplemented"/> will not change on a retry and must not trip the circuit breaker).
    /// Mirrors <see cref="ErrorCodes.IsRetryable"/> at the HTTP layer.
    /// </summary>
    public static bool IsTransient(HttpResponseMessage? response, Exception? exception)
    {
        if (exception is HttpRequestException or TimeoutRejectedException)
        {
            return true;
        }

        if (response is null)
        {
            return false;
        }

        var status = (int)response.StatusCode;
        return status is 408 or 425 or 429 || (status >= 500 && status != 501);
    }

    /// <summary>
    /// D-118: what opens the circuit breaker — <see cref="IsTransient"/> but a <c>429</c>. A rate limit (Railway's edge
    /// answers one now and then) is a reason to wait as <c>Retry-After</c> says, not to declare the server down: with the
    /// breaker open every request of the PC — the player's sign-in, the start of their time — failed at once for
    /// <see cref="CircuitBreakerSettings.OpenSec"/>.
    /// </summary>
    public static bool OpensCircuit(HttpResponseMessage? response, Exception? exception) =>
        IsTransient(response, exception) && response?.StatusCode != HttpStatusCode.TooManyRequests;

    /// <summary><see langword="true"/> when <paramref name="request"/> may be replayed safely.</summary>
    public static bool IsIdempotent(HttpRequestMessage? request)
    {
        if (request is null)
        {
            return true;
        }

        if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Put || request.Method == HttpMethod.Delete || request.Method == HttpMethod.Head)
        {
            return true;
        }

        return request.Headers.Contains(IdempotencyKeyHeader);
    }

    /// <summary>
    /// Adds the strategies to <paramref name="builder"/> from <paramref name="server"/> settings; <paramref name="circuit"/>
    /// (D-118) lets the agent close the breaker the moment the server is reachable again (<see cref="ServerCircuit"/>).
    /// </summary>
    public static void ConfigurePipeline(ResiliencePipelineBuilder<HttpResponseMessage> builder, ServerSettings server, ServerCircuit? circuit = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(server);

        var attempts = Math.Max(1, server.Retry.MaxAttempts);
        var attemptTimeout = TimeSpan.FromSeconds(Math.Max(1, server.TimeoutSec));
        var baseDelay = TimeSpan.FromMilliseconds(Math.Clamp(server.Retry.BaseDelayMs, 1, MaxRetryDelayMs));
        var maxDelay = TimeSpan.FromMilliseconds(Math.Clamp(Math.Max(server.Retry.MaxDelayMs, server.Retry.BaseDelayMs), 1, MaxRetryDelayMs));
        var totalTimeout = attemptTimeout * attempts + maxDelay * Math.Max(0, attempts - 1);
        var breakDuration = TimeSpan.FromSeconds(Math.Max(1, server.CircuitBreaker.OpenSec));

        builder.AddTimeout(new HttpTimeoutStrategyOptions
        {
            Name = "total-timeout",
            Timeout = totalTimeout,
        });

        if (attempts > 1)
        {
            builder.AddRetry(new HttpRetryStrategyOptions
            {
                Name = "retry",
                MaxRetryAttempts = attempts - 1,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = baseDelay,
                MaxDelay = maxDelay,
                ShouldRetryAfterHeader = true,
                ShouldHandle = args =>
                {
                    _ = args.Context.Properties.TryGetValue(new ResiliencePropertyKey<HttpRequestMessage>("Resilience.Http.RequestMessage"), out var request);
                    return new ValueTask<bool>(IsIdempotent(request) && IsTransient(args.Outcome.Result, args.Outcome.Exception));
                },
            });
        }

        builder.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
        {
            Name = "circuit-breaker",
            FailureRatio = 0.8,
            MinimumThroughput = Math.Max(2, server.CircuitBreaker.Failures),
            SamplingDuration = breakDuration,
            BreakDuration = breakDuration,
            ManualControl = circuit?.Control,
            ShouldHandle = args => new ValueTask<bool>(OpensCircuit(args.Outcome.Result, args.Outcome.Exception)),
        });

        builder.AddTimeout(new HttpTimeoutStrategyOptions
        {
            Name = "attempt-timeout",
            Timeout = attemptTimeout,
        });
    }

    /// <summary>
    /// Registers the <see cref="HttpClientName"/> and <see cref="DownloadHttpClientName"/> clients: pooled
    /// <see cref="SocketsHttpHandler"/> (gzip/br, connection lifetime 5 min), optional SPKI pinning
    /// (<c>server.tlsPinSha256</c>), <c>ClubShell:Dev</c> relaxation, and the resilience pipeline built from the
    /// current <see cref="AgentSettings"/>.
    /// </summary>
    public static IHttpClientBuilder ConfigureServerHttpClient(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var dev = IsDev(configuration);
        services.TryAddSingleton<ServerCircuit>();

        services.AddHttpClient(DownloadHttpClientName)
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider => CreateHandler(provider, dev))
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        var builder = services.AddHttpClient(HttpClientName)
            .ConfigureHttpClient(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .ConfigurePrimaryHttpMessageHandler(provider => CreateHandler(provider, dev))
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        builder.AddResilienceHandler("clubshell-server", (pipeline, context) =>
        {
            var settings = context.ServiceProvider.GetRequiredService<IOptionsMonitor<AgentSettings>>().CurrentValue;
            ConfigurePipeline(pipeline, settings.Server, context.ServiceProvider.GetRequiredService<ServerCircuit>());
        });

        // Registered after the resilience handler, so it runs inside it: each retry is re-signed.
        builder.AddHttpMessageHandler(() => new RequestSigningHandler());

        return builder;
    }

    /// <summary>
    /// Certificate validation with optional SPKI pinning: the chain must be valid and, when <paramref name="pins"/> is
    /// non-empty, the base64 SHA-256 of the SubjectPublicKeyInfo of the leaf or any chain certificate must match a pin.
    /// <paramref name="allowInsecure"/> (dev mode) accepts any certificate.
    /// </summary>
    public static bool ValidateServerCertificate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, IReadOnlyCollection<string> pins, bool allowInsecure)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (allowInsecure)
        {
            return true;
        }

        if (errors != SslPolicyErrors.None || certificate is null)
        {
            return false;
        }

        if (pins.Count == 0)
        {
            return true;
        }

        using var leaf = new X509Certificate2(certificate);
        if (MatchesPin(leaf, pins))
        {
            return true;
        }

        if (chain is not null)
        {
            foreach (var element in chain.ChainElements)
            {
                if (MatchesPin(element.Certificate, pins))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether <c>ClubShell:Dev</c> is set.</summary>
    public static bool IsDev(IConfiguration? configuration) => bool.TryParse(configuration?[DevConfigurationKey], out var dev) && dev;

    /// <summary><see cref="ValidateServerCertificate"/> with the pins in force at the handshake, for every connection to the club server: HTTP, the realtime link, a relay on its host.</summary>
    public static RemoteCertificateValidationCallback ServerCertificateCheck(IOptionsMonitor<AgentSettings> settings, bool dev)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return (_, certificate, chain, errors) => ValidateServerCertificate(certificate, chain, errors, settings.CurrentValue.Server.TlsPinSha256, dev);
    }

    /// <summary>Base64 SHA-256 of the certificate's SubjectPublicKeyInfo (the value to put in <c>server.tlsPinSha256</c>).</summary>
    public static string ComputeSpkiPin(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
    }

    private static bool MatchesPin(X509Certificate2 certificate, IReadOnlyCollection<string> pins)
    {
        var pin = ComputeSpkiPin(certificate);
        foreach (var candidate in pins)
        {
            if (string.Equals(candidate, pin, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static SocketsHttpHandler CreateHandler(IServiceProvider provider, bool dev)
    {
        var settings = provider.GetRequiredService<IOptionsMonitor<AgentSettings>>();
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // D-118: well under the 60 s keep-alive of Railway's proxy. At the default (also 60 s) a request could go out on
            // a pooled connection the proxy was closing at that very moment: "connection reset", a failed request, one
            // more failure towards the circuit breaker.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        handler.SslOptions.RemoteCertificateValidationCallback = ServerCertificateCheck(settings, dev);
        return handler;
    }
}

/// <summary>
/// D-118: manual control of the server client's circuit breaker. The breaker opens after a run of failed requests (a
/// redeploy of the server, a dropped uplink) and stays open for <see cref="CircuitBreakerSettings.OpenSec"/>; when the
/// WebSocket reconnects the server is plainly back, and requests failing fast for up to half a minute more meant a player's
/// sign-in or the start of their time refused with «нет связи» right after the PC showed it online. The agent closes the
/// breaker on every reconnect (<see cref="CloseAsync"/>).
/// </summary>
public sealed class ServerCircuit
{
    /// <summary>The control attached to the breaker of <see cref="RetryPolicy.HttpClientName"/>.</summary>
    public CircuitBreakerManualControl Control { get; } = new();

    /// <summary>Closes the breaker (no-op when it is closed); never throws.</summary>
    public async Task CloseAsync()
    {
        try
        {
            await Control.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // No pipeline was built yet (no request sent so far): nothing to close.
        }
    }
}
