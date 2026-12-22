using ClubShell.Agent.Remote;
using ClubShell.Core.Configuration;

namespace ClubShell.Agent.Tests;

public sealed class RemoteInputTests
{
    /// <summary>The certificate pins are the club server's: a relay on its host is held to them, one elsewhere is not.</summary>
    [Theory]
    [InlineData("wss://club.example.uz/ws/relay/1", true)]
    [InlineData("wss://CLUB.example.uz:8443/ws/relay/1", true)]
    [InlineData("wss://ws.example.uz/ws/relay/1", true)]
    [InlineData("wss://relay.example.uz/1", false)]
    [InlineData("wss://club.example.uz.evil.example/1", false)]
    public void The_pins_apply_to_a_relay_on_the_servers_host(string relay, bool expected) =>
        RemoteInputService.IsServerHost(new Uri(relay), new ServerSettings { BaseUrl = "https://club.example.uz/api/v1", WsUrl = "wss://ws.example.uz/ws/agent" })
            .Should().Be(expected);
}
