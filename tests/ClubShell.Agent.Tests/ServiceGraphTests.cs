using ClubShell.Agent.Ipc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClubShell.Agent.Tests;

/// <summary>
/// The real container of the service. Many registrations are factories (<c>sp =&gt; sp.GetRequiredService&lt;…&gt;()</c>), which
/// the container's own check for circular dependencies does not see through: a circle hangs the start of the Agent.
/// </summary>
public sealed class ServiceGraphTests
{
    [Fact]
    public void Everything_the_service_starts_can_be_constructed()
    {
        string data = Directory.CreateTempSubdirectory("clubshell-graph-").FullName;
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ClubShell:ConfigPath"] = Path.Combine(data, "agent.json"), ["ClubShell:Watch"] = "false" })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddLogging();
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton(Substitute.For<IHostEnvironment>());
        services.AddClubShellAgent(config);

        // Not disposed: nothing was started, and a hung construction would hang the disposal too.
        ServiceProvider provider = services.BuildServiceProvider();
        Exception? failure = null;
        var building = new Thread(() =>
        {
            try
            {
                provider.GetServices<IHostedService>().Should().NotBeEmpty();
                provider.GetRequiredService<PipeServer>();
                provider.GetRequiredService<Power.PowerScheduler>();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        { IsBackground = true };
        building.Start();

        building.Join(TimeSpan.FromSeconds(60)).Should().BeTrue("a circular dependency behind a factory hangs the container");
        failure.Should().BeNull();
    }
}
