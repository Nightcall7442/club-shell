using ClubShell.Server.Admin;
using ClubShell.Server.Games;
using ClubShell.Server.Infrastructure;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ClubShell.Server.Tests;

/// <summary>Several clubs on one server: each has the whole seed catalog and every start reaches each one's agents (D-136).</summary>
public sealed class MultiClubSeedTests(ExampleCatalogFixture server) : IClassFixture<ExampleCatalogFixture>
{
    [Fact]
    public async Task Every_club_gets_the_seeded_games_and_products_and_keeps_their_ids()
    {
        var db = server.Services.GetRequiredService<NpgsqlDataSource>();
        var gamesBefore = await RowsAsync(db, "games");
        var productsBefore = await RowsAsync(db, "products");
        var first = Assert.Single(gamesBefore.Select(g => g.ClubId).Distinct());
        var second = await AddClubAsync(server, "Second");

        await ApplyAsync(db);

        var games = await RowsAsync(db, "games");
        var products = await RowsAsync(db, "products");
        Assert.Equal(gamesBefore, games.Where(g => g.ClubId == first));
        Assert.Equal(productsBefore, products.Where(p => p.ClubId == first));
        Assert.Equal(gamesBefore.Select(g => g.Title), games.Where(g => g.ClubId == second).Select(g => g.Title));
        // The first club's bar also has the dev seed's products; the file's twelve are what every club gets.
        Assert.Equal(12, products.Count(p => p.ClubId == second));
        await using (var c = await db.OpenConnectionAsync())
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*)::int FROM games WHERE data ->> 'id' <> id::text"));
        }

        // The next start changes nothing, and a third club does not disturb the first two.
        await ApplyAsync(db);
        Assert.Equal(games, await RowsAsync(db, "games"));
        Assert.Equal(products, await RowsAsync(db, "products"));
        var third = await AddClubAsync(server, "Third");
        await ApplyAsync(db);
        Assert.Equal(games, (await RowsAsync(db, "games")).Where(g => g.ClubId != third));
        Assert.Equal(gamesBefore.Count, (await RowsAsync(db, "games")).Count(g => g.ClubId == third));
    }

    [Fact]
    public async Task A_start_bumps_the_config_version_of_every_club()
    {
        var db = server.Services.GetRequiredService<NpgsqlDataSource>();
        await AddClubAsync(server, "Other");
        await using var c = await db.OpenConnectionAsync();
        var before = (await c.QueryAsync<(Guid, int)>("SELECT id, config_version FROM clubs ORDER BY id")).ToList();

        await server.Services.GetRequiredService<ClubRepository>().EnsureAsync(server.Services.GetRequiredService<ClubOptions>());

        var after = (await c.QueryAsync<(Guid, int)>("SELECT id, config_version FROM clubs ORDER BY id")).ToList();
        Assert.Equal(before.Select(b => (b.Item1, b.Item2 + 1)), after);
    }

    /// <summary>A club next to the fixture's own, as the platform creates one (without its seeds).</summary>
    internal static async Task<Guid> AddClubAsync(ServerFixture server, string name)
    {
        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        // Later than every club there is, whatever the fixture's clock says: the fixture's own stays the first one.
        var now = await c.ExecuteScalarAsync<DateTime>("SELECT max(created_at) + interval '1 second' FROM clubs", transaction: tx);
        var (id, _) = await ClubRepository.CreateAsync(
            c, tx, name, ClubRepository.NewCode(), "Asia/Tashkent", ClubRepository.NewEnrollmentKey(), new DateTimeOffset(now, TimeSpan.Zero));
        await tx.CommitAsync();
        return id;
    }

    private async Task ApplyAsync(NpgsqlDataSource db)
    {
        await CatalogSeed.ApplyAsync(db, server.Settings["Catalog:GamesSeedPath"], server.Clock);
        await ProductSeed.ApplyAsync(db, server.Settings["Catalog:ProductsSeedPath"], server.Clock);
    }

    private static async Task<List<(Guid Id, Guid ClubId, string Title)>> RowsAsync(NpgsqlDataSource db, string table)
    {
        await using var c = await db.OpenConnectionAsync();
        return [.. await c.QueryAsync<(Guid, Guid, string)>($"SELECT id, club_id, title FROM {table} WHERE deleted_at IS NULL ORDER BY title, id")];
    }
}
