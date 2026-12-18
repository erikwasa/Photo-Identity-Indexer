using Testcontainers.PostgreSql;

namespace PhotoIdentity.Testing.Postgres;

/// <summary>
/// Starts one disposable PostgreSQL container per test process and hands out isolated databases.
/// It deliberately ignores every connection-string environment variable, so these tests can only
/// reach the container started here and never an existing server such as the production catalogue.
/// A missing container engine fails the test. Testcontainers removes the container after the
/// test process exits.
/// </summary>
public static class PostgresTestContainer
{
    /// <summary>Trait value (name "Category") that CI uses to route tests to a Linux runner.</summary>
    public const string Category = "PostgresContainer";

    // Keep in step with infra/postgres/compose.yaml.
    private const string Image = "docker.io/library/postgres:18";

    // Task.Run keeps the start off the caller's synchronization context, so the synchronous
    // AdminConnectionString below cannot deadlock a single-threaded test runner.
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(() => Task.Run(StartAsync));

    /// <summary>Admin connection string of the container, starting it on first use.</summary>
    public static string AdminConnectionString =>
        Container.Value.GetAwaiter().GetResult().GetConnectionString();

    public static async Task<PostgresTestDatabaseLease> CreateDatabaseAsync()
    {
        PostgreSqlContainer container = await Container.Value;
        return PostgresTestDatabaseLease.Create(container.GetConnectionString());
    }

    private static async Task<PostgreSqlContainer> StartAsync()
    {
        // The integration suite keeps hundreds of keyed test databases and API hosts alive per
        // process; the image defaults (100 connections, 64 MiB /dev/shm) are too small for it.
        PostgreSqlContainer container = new PostgreSqlBuilder(Image)
            .WithCommand("-c", "max_connections=1000")
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new();
                parameters.HostConfig.ShmSize = 1L << 30;
            })
            .Build();
        await container.StartAsync();
        return container;
    }
}
