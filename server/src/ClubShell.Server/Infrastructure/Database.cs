using FluentMigrator.Runner;
using Npgsql;

namespace ClubShell.Server.Infrastructure;

public static class Database
{
    public static IServiceCollection AddClubDatabase(this IServiceCollection services, string connectionString)
    {
        DapperSetup.Ensure();
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(WithPoolDefaults(connectionString)).Build());
        services.AddFluentMigratorCore()
            .ConfigureRunner(runner => runner
                .AddPostgres()
                .WithGlobalConnectionString(connectionString)
                .ScanIn(typeof(Database).Assembly).For.Migrations());
        return services;
    }

    /// <summary>Pool size the server keeps to when the connection string does not say (D-118).</summary>
    public const int DefaultMaxPoolSize = 40;

    /// <summary>
    /// D-118: what the connection string leaves out is set for a hosted PostgreSQL. <c>Maximum Pool Size</c> 40 (Npgsql's
    /// default is 100, which is all a small Railway Postgres allows — <c>max_connections</c> 100 with a few reserved: a burst
    /// of requests, after a redeploy every PC at once, ran into «too many clients» instead of waiting a moment for a pooled
    /// connection); <c>Keepalive</c> 30 s, so a connection the platform's network dropped silently is noticed instead of
    /// hanging the request that picked it. A value in the connection string always wins.
    /// </summary>
    public static string WithPoolDefaults(string connectionString)
    {
        var given = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
        bool Has(params string[] keys) => keys.Any(k => given.Keys.Cast<string>().Any(g => string.Equals(g.Replace(" ", "", StringComparison.Ordinal), k, StringComparison.OrdinalIgnoreCase)));
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!Has("MaximumPoolSize", "MaxPoolSize"))
        {
            builder.MaxPoolSize = DefaultMaxPoolSize;
        }

        if (!Has("Keepalive", "KeepAlive"))
        {
            builder.KeepAlive = 30;
        }

        return builder.ConnectionString;
    }

    /// <summary>Migrates to the latest version under <c>pg_advisory_lock(CSMig)</c>, held on a dedicated connection.</summary>
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock($1)", connection))
        {
            take.Parameters.AddWithValue(AdvisoryLocks.Migrations);
            await take.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            using var scope = services.CreateScope();
            scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
            release.Parameters.AddWithValue(AdvisoryLocks.Migrations);
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
