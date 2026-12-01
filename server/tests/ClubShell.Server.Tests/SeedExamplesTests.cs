using System.Text.Json;

namespace ClubShell.Server.Tests;

/// <summary>A fixture started on the example catalogs shipped in <c>config/</c> (DESIGN D-14; server/README.md, "Каталог игр и товаров").</summary>
public sealed class ExampleCatalogFixture : ServerFixture
{
    public ExampleCatalogFixture()
    {
        Settings["Catalog:GamesSeedPath"] = ConfigFile("games.example.json");
        Settings["Catalog:ProductsSeedPath"] = ConfigFile("products.example.json");
    }

    internal static string ConfigFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "config", name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException($"config/{name} not found above {AppContext.BaseDirectory}");
    }
}

/// <summary>The example seeds load at startup and their data passes the contract in both directions the console and the agent read it.</summary>
public sealed class SeedExamplesTests(ExampleCatalogFixture server) : IClassFixture<ExampleCatalogFixture>
{
    [Fact]
    public async Task The_example_games_load_and_the_agent_reads_them()
    {
        var agent = await TestAgent.CreateAsync(server);
        var body = await Players.ReadAsync(await agent.SendAsync(HttpMethod.Get, "/api/v1/games"), 200);

        Assert.Equal(17, body.GetProperty("total").GetInt32());
        var games = body.GetProperty("items").EnumerateArray().ToList();

        // ICCup: a launcher that asks for administrator rights and hands over to war3.exe (D-126): started with them —
        // without, it fails (error 740) or, as «без прав», cannot set war3 up and 1.26a reaches for Blizzard's servers.
        var iccup = games.Single(g => g.GetProperty("title").GetString() == "DotA (iCCup)");
        Assert.True(iccup.GetProperty("runAsAdmin").GetBoolean());
        Assert.False(iccup.TryGetProperty("runAsInvoker", out var invoker) && invoker.ValueKind == JsonValueKind.True);
        Assert.EndsWith(@"\iCCup Launcher.exe", iccup.GetProperty("exePath").GetString());
        Assert.Equal(["war3.exe"], iccup.GetProperty("gameProcessNames").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains(games, g => g.GetProperty("title").GetString() == "Counter-Strike 2" && g.GetProperty("coverUrl").GetString()!.StartsWith("https://", StringComparison.Ordinal));
        Assert.Contains(games, g => g.GetProperty("title").GetString() == "Minecraft" && g.GetProperty("launcher").GetString() == "exe");
        Assert.Contains(games, g => g.GetProperty("title").GetString() == "Counter-Strike 1.6" && g.GetProperty("exePath").GetString() == @"G:\Counter Strike 1.6 PRO\cstrike.exe");

        // Trailers are https files (the shell's CSP plays https media only); a game without one keeps its art.
        Assert.All(games, g => Assert.True(
            !g.TryGetProperty("videoUrl", out var video) || video.ValueKind == JsonValueKind.Null || video.GetString()!.StartsWith("https://", StringComparison.Ordinal),
            g.GetProperty("title").GetString()));
        var cs2 = games.Single(g => g.GetProperty("title").GetString() == "Counter-Strike 2").GetProperty("videoUrl").GetString();
        Assert.EndsWith(".mp4", cs2);

        // The owner sees (and may change) the same trailer in the console.
        var owner = await Staff.LoginAsync(server, "0000");
        var console = await Staff.ExpectAsync(server, 200, HttpMethod.Get, "/games", owner);
        Assert.Equal(cs2, console.GetProperty("items").EnumerateArray()
            .Single(g => g.GetProperty("title").GetString() == "Counter-Strike 2").GetProperty("videoUrl").GetString());

        // D-126: the seeded iCCup card is the recommended one — the console has no advice for it.
        Assert.Empty(console.GetProperty("items").EnumerateArray()
            .Single(g => g.GetProperty("title").GetString() == "DotA (iCCup)").GetProperty("advice").EnumerateArray());
    }

    [Fact]
    public async Task The_example_products_load_and_the_console_lists_them()
    {
        var owner = await Staff.LoginAsync(server, "0000");
        var body = await Staff.ExpectAsync(server, 200, HttpMethod.Get, "/products", owner);

        var products = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(12, products.Count);
        Assert.Contains(products, p => p.GetProperty("title").GetString() == "Coca-Cola 0.5L" && p.GetProperty("stockQty").GetInt32() == 48);
    }
}
