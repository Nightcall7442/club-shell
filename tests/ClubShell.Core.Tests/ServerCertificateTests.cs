using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Http;
using ClubShell.Core.Realtime;
using ClubShell.Core.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ClubShell.Core.Tests;

/// <summary>The certificate check of the club server (<c>server.tlsPinSha256</c>, <c>ClubShell:Dev</c>) and that the realtime link runs it too.</summary>
public sealed class ServerCertificateTests : IDisposable
{
    private readonly X509Certificate2 _certificate = SelfSigned();
    private readonly AgentSettings _settings = new();
    private readonly IOptionsMonitor<AgentSettings> _options = Substitute.For<IOptionsMonitor<AgentSettings>>();

    public ServerCertificateTests() => _options.CurrentValue.Returns(_settings);

    public void Dispose() => _certificate.Dispose();

    [Fact]
    public void A_trusted_certificate_must_match_a_pin_when_there_is_one()
    {
        var check = RetryPolicy.ServerCertificateCheck(_options, dev: false);

        check(this, _certificate, null, SslPolicyErrors.None).Should().BeTrue("nothing is pinned");
        _settings.Server.TlsPinSha256 = [Convert.ToBase64String(new byte[32])];
        check(this, _certificate, null, SslPolicyErrors.None).Should().BeFalse("another key is pinned");
        _settings.Server.TlsPinSha256 = [RetryPolicy.ComputeSpkiPin(_certificate)];
        check(this, _certificate, null, SslPolicyErrors.None).Should().BeTrue();
        check(this, _certificate, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse("a pin does not replace the trust");
    }

    /// <summary>Only the agent's own check accepts a self-signed certificate (in dev), so a handshake that completes went through it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_realtime_link_uses_the_same_check(bool dev)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _settings.Server.WsUrl = $"wss://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/ws/agent";
        var tokens = Substitute.For<ITokenStore>();
        tokens.Agent.Returns(new AgentTokens(Guid.NewGuid(), "access", "refresh", Convert.ToBase64String(new byte[32]), DateTimeOffset.MaxValue));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(RetryPolicy.DevConfigurationKey, dev.ToString())]).Build();
        var client = new RealtimeClient(tokens, _options, new SystemClock(), NullLogger<RealtimeClient>.Instance, configuration);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = AcceptAsync(listener, stop.Token);
        var run = client.RunAsync(null, stop.Token);

        (await server).Should().Be(dev, "the request is sent only over a connection the check accepted");
        await run.Awaiting(r => r).Should().ThrowAsync<Exception>();
    }

    /// <summary>Whether a request arrived over TLS; the connection is then closed.</summary>
    private async Task<bool> AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var socket = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var tls = new SslStream(socket.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, cancellationToken);
            return await tls.ReadAsync(new byte[1024], cancellationToken) > 0;
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
        {
            return false;
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null); // SChannel needs a stored key
    }
}
