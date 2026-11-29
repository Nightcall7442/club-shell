using System.Globalization;
using FluentMigrator.Runner;
using Npgsql;

namespace ClubShell.Server.Infrastructure;

public static class Database
{
    public static IServiceCollection AddClubDatabase(this IServiceCollection services, string connectionString, DatabaseOptions? options = null)
    {
        options ??= new DatabaseOptions();
        DapperSetup.Ensure();
        services.AddSingleton(options);
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(WithPoolDefaults(connectionString, options)).Build());
        services.AddSingleton<DbDiagnostics>();
        services.AddFluentMigratorCore()
            .ConfigureRunner(runner => runner
                .AddPostgres()
                .WithGlobalConnectionString(ForMigrations(connectionString, options))
                .ScanIn(typeof(Database).Assembly).For.Migrations());
        return services;
    }

    /// <summary>Pool size the server keeps to when the connection string does not say (D-118).</summary>
    public const int DefaultMaxPoolSize = 40;

    /// <summary>
    /// D-121: who this process is in <c>pg_stat_activity.application_name</c> — <c>clubshell/&lt;Railway environment:service
    /// or host&gt;/&lt;deployment or pid&gt;</c>, at most 63 characters (PostgreSQL's limit). Two server instances on one
    /// database are then told apart in the database (<see cref="Realtime.HubLock"/> warns about the other one) and in an
    /// incident's <c>pg_stat_activity</c>.
    /// </summary>
    public static string InstanceName { get; } = MakeInstanceName();

    private static string MakeInstanceName()
    {
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var where = Env("RAILWAY_ENVIRONMENT_NAME") is { } env
            ? Env("RAILWAY_SERVICE_NAME") is { } service ? $"{env}:{service}" : env
            : Environment.MachineName;
        var which = Env("RAILWAY_DEPLOYMENT_ID") is { } deployment
            ? deployment[..Math.Min(8, deployment.Length)]
            : Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var name = new string([.. $"clubshell/{where}/{which}".Select(ch => ch is >= ' ' and <= '~' && ch != ';' ? ch : '_')]);
        return name.Length <= 63 ? name : name[..63];
    }

    /// <summary>
    /// D-118: what the connection string leaves out is set for a hosted PostgreSQL. <c>Maximum Pool Size</c> 40 (Npgsql's
    /// default is 100, which is all a small Railway Postgres allows — <c>max_connections</c> 100 with a few reserved: a burst
    /// of requests, after a redeploy every PC at once, ran into «too many clients» instead of waiting a moment for a pooled
    /// connection); <c>Keepalive</c> 30 s, so a connection the platform's network dropped silently is noticed instead of
    /// hanging the request that picked it. A value in the connection string always wins.
    /// </summary>
    /// <remarks>
    /// D-121: also <c>lock_timeout</c> (<see cref="DatabaseOptions.LockTimeoutMs"/>, 5 s) and <c>statement_timeout</c>
    /// (<see cref="DatabaseOptions.StatementTimeoutMs"/>, 25 s) as session defaults in the startup <c>Options</c>: a statement
    /// that waits for a lock fails after 5 s with <c>55P03</c>, and one that runs too long is cancelled by the database before
    /// the client's 30 s command timeout (which also breaks the connection: «Exception while reading from stream»); both are
    /// <c>503 serverUnavailable</c>, which the agents retry (<see cref="ApiErrorMiddleware"/>). A <c>SET LOCAL</c> of a
    /// transaction still wins (the session tick, sign-in and idempotent operations set their own), and a setting already in
    /// the connection string's <c>Options</c> is kept. <c>Application Name</c> — <see cref="InstanceName"/>.
    /// </remarks>
    public static string WithPoolDefaults(string connectionString, DatabaseOptions? options = null)
    {
        options ??= new DatabaseOptions();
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

        if (!Has("ApplicationName"))
        {
            builder.ApplicationName = InstanceName;
        }

        builder.Options = WithSetting(
            WithSetting(WithSetting(builder.Options, "lock_timeout", options.LockTimeoutMs), "statement_timeout", options.StatementTimeoutMs),
            "idle_in_transaction_session_timeout", options.IdleInTransactionTimeoutMs);
        return builder.ConnectionString;
    }

    /// <summary>
    /// The migrator's connection string (D-121): no statement timeout (a migration may rewrite a table), but a lock wait of at
    /// most <see cref="DatabaseOptions.MigrationLockTimeoutMs"/> — an <c>ALTER TABLE</c> queued behind a long transaction
    /// would otherwise hold up every later query on that table behind itself. A migration that gave up is retried
    /// (<see cref="MigrateAsync"/>).
    /// </summary>
    public static string ForMigrations(string connectionString, DatabaseOptions? options = null)
    {
        options ??= new DatabaseOptions();
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrEmpty(builder.ApplicationName))
        {
            builder.ApplicationName = InstanceName.Length <= 55 ? InstanceName + ":migrate" : InstanceName;
        }

        builder.Options = WithSetting(WithSetting(builder.Options, "lock_timeout", options.MigrationLockTimeoutMs), "statement_timeout", 0);
        return builder.ConnectionString;
    }

    /// <summary><c>-c name=value</c> added to a startup <c>Options</c> that does not set <paramref name="name"/> already; negative — nothing.</summary>
    private static string? WithSetting(string? startup, string name, int milliseconds)
    {
        if (milliseconds < 0 || (startup?.Contains(name, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return startup;
        }

        var setting = $"-c {name}={milliseconds.ToString(CultureInfo.InvariantCulture)}";
        return string.IsNullOrWhiteSpace(startup) ? setting : $"{startup} {setting}";
    }

    /// <summary>Migrates to the latest version under <c>pg_advisory_lock(CSMig)</c>, held on a dedicated connection.</summary>
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Database).FullName!);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        // Waited for as long as the other migrator takes: no statement timeout on this connection (D-121).
        await using (var unlimited = new NpgsqlCommand("SET statement_timeout = 0", connection))
        {
            await unlimited.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock($1)", connection) { CommandTimeout = 0 })
        {
            take.Parameters.AddWithValue(AdvisoryLocks.Migrations);
            await take.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var scope = services.CreateScope();
                    scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
                    break;
                }
                catch (Exception ex) when (attempt < 5 && DbStall.IsLockTimeout(ex))
                {
                    // D-121: the migration's table lock waited behind a running transaction and gave up (rolled back) instead
                    // of queueing every query of that table behind it. Again in a moment.
                    logger.LogWarning("A migration could not take its table lock in time (attempt {Attempt}); retrying", attempt);
                    await Task.Delay(TimeSpan.FromSeconds(3 * attempt), cancellationToken);
                }
            }
        }
        finally
        {
            await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection))
            {
                release.Parameters.AddWithValue(AdvisoryLocks.Migrations);
                await release.ExecuteNonQueryAsync(CancellationToken.None);
            }

            await using var reset = new NpgsqlCommand("RESET statement_timeout", connection);
            await reset.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

/// <summary>
/// <c>Database:*</c> (D-121): the session defaults of every pooled connection, in milliseconds; <c>0</c> — no limit,
/// negative — not set (the database's own default applies, e.g. behind a pooler that refuses startup options).
/// </summary>
public sealed class DatabaseOptions
{
    /// <summary>How long a statement waits for a lock before it fails (<c>55P03</c> → <c>503 serverUnavailable</c>).</summary>
    public int LockTimeoutMs { get; set; } = 5000;

    /// <summary>Below the client's 30 s command timeout: the database cancels the statement and the connection stays usable.</summary>
    public int StatementTimeoutMs { get; set; } = 25000;

    /// <summary>A migration's lock wait; the migration is retried a few times after it.</summary>
    public int MigrationLockTimeoutMs { get; set; } = 15000;

    /// <summary>
    /// A transaction left open with nothing running (a connection whose client went away mid-transaction) is ended by the
    /// database after this long, releasing its row locks. Production 2026-11-28 23:27–23:31 UTC: one such transaction held
    /// a <c>staff_tokens</c> row, <c>pcs</c> rows and a <c>sessions</c> row for ~4 minutes and every heartbeat, console request
    /// and metrics insert queued behind it. Advisory locks of the hub and the workers are session locks, not touched by it.
    /// </summary>
    public int IdleInTransactionTimeoutMs { get; set; } = 60000;
}
