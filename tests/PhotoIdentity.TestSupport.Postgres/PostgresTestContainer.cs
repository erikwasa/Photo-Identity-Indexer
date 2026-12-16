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

    // Keep in step with deploy/postgres/compose.yaml.
    private const string Image = "docker.io/library/postgres:18";

    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(StartAsync);

    public static async Task<PostgresTestDatabaseLease> CreateDatabaseAsync()
    {
        PostgreSqlContainer container = await Container.Value;
        return PostgresTestDatabaseLease.Create(container.GetConnectionString());
    }

    private static async Task<PostgreSqlContainer> StartAsync()
    {
        PostgreSqlContainer container = new PostgreSqlBuilder(Image).Build();
        await container.StartAsync();
        return container;
    }
}
