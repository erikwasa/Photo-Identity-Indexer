using System.Collections.Concurrent;
using Npgsql;
using PhotoIdentity.Core.Catalogue;
using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.Testing.Postgres;

/// <summary>
/// Isolated PostgreSQL test catalogue addressed by a key. Fixtures that use the same key (usually
/// a path inside the test's own temporary directory) share one database during the test process,
/// so a repository graph and an API host created separately see the same catalogue.
/// </summary>
public sealed class PostgresTestCatalogueDatabase :
    ICatalogueStoreInitializer,
    IDisposable,
    IAsyncDisposable
{
    public const int CurrentSchemaVersion = PostgresCatalogueDatabase.CurrentSchemaVersion;

    private static readonly object LeaseGate = new();
    private static readonly Dictionary<string, PostgresTestDatabaseLease> Leases =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly PostgresTestDatabaseLease _lease;
    private bool _disposed;

    public PostgresTestCatalogueDatabase(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _lease = GetOrCreateLease(key);
        Database = new PostgresCatalogueDatabase(_lease.ConnectionString);
    }

    public PostgresCatalogueDatabase Database { get; }

    public string ConnectionString => _lease.ConnectionString;

    public static string GetConnectionString(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return GetOrCreateLease(key).ConnectionString;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        Database.InitializeAsync(cancellationToken);

    public Task<NpgsqlConnection> OpenConnectionAsync(
        CancellationToken cancellationToken = default) =>
        Database.OpenConnectionAsync(cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // Leases deliberately outlive individual wrapper instances. Fixtures frequently dispose
        // one repository graph and then create an API host against the same key.
        // PostgresTestDatabaseLease's process-exit cleanup drops these databases.
        _disposed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await Database.DisposeAsync();
    }

    public static implicit operator PostgresCatalogueDatabase(PostgresTestCatalogueDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Database;
    }

    private static PostgresTestDatabaseLease GetOrCreateLease(string key)
    {
        string normalizedKey = Path.GetFullPath(key);
        lock (LeaseGate)
        {
            if (!Leases.TryGetValue(normalizedKey, out PostgresTestDatabaseLease? lease))
            {
                lease = PostgresTestDatabaseLease.Create();
                Leases.Add(normalizedKey, lease);
            }

            return lease;
        }
    }
}

/// <summary>
/// Owns an isolated PostgreSQL database for a test host or keyed test catalogue.
/// Databases are dropped when their lease is disposed and any leaked leases are cleaned up when
/// the test process exits.
/// </summary>
public sealed class PostgresTestDatabaseLease : IDisposable, IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, string> ActiveDatabases = new(StringComparer.Ordinal);
    private static int _processExitHookRegistered;

    private readonly string _adminConnectionString;
    private bool _disposed;

    private PostgresTestDatabaseLease(
        string adminConnectionString,
        string databaseName,
        string connectionString)
    {
        _adminConnectionString = adminConnectionString;
        DatabaseName = databaseName;
        ConnectionString = connectionString;
    }

    public string DatabaseName { get; }

    public string ConnectionString { get; }

    public static PostgresTestDatabaseLease Create() => Create(AdminConnectionString);

    internal static PostgresTestDatabaseLease Create(string adminConnectionString)
    {
        string databaseName = $"photoidentity_test_{Guid.NewGuid():N}";
        CreateDatabase(adminConnectionString, databaseName);

        NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
        {
            Database = databaseName,
            Pooling = false,
        };

        ActiveDatabases[databaseName] = adminConnectionString;
        EnsureProcessExitHook();
        return new PostgresTestDatabaseLease(
            adminConnectionString,
            databaseName,
            testBuilder.ConnectionString);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ActiveDatabases.TryRemove(DatabaseName, out _);
        DropDatabase(_adminConnectionString, DatabaseName);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Admin connection string of the disposable test server. Locally this is the
    /// <see cref="PostgresTestContainer"/>. On GitHub Actions the Windows integration shards
    /// cannot run Linux containers, so there the runner's own PostgreSQL service is used through
    /// PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING; that variable is ignored elsewhere.
    /// </summary>
    public static string AdminConnectionString
    {
        get
        {
            string? ciServer = Environment.GetEnvironmentVariable(
                "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING");
            bool onGitHubActions = string.Equals(
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
            return onGitHubActions && !string.IsNullOrWhiteSpace(ciServer)
                ? ciServer
                : PostgresTestContainer.AdminConnectionString;
        }
    }

    private static void CreateDatabase(string adminConnectionString, string databaseName)
    {
        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false,
        };
        using NpgsqlConnection connection = new(adminBuilder.ConnectionString);
        connection.Open();
        using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE {QuoteIdentifier(databaseName)};";
        command.ExecuteNonQuery();
    }

    private static void DropDatabase(string adminConnectionString, string databaseName)
    {
        try
        {
            NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
            {
                Pooling = false,
            };
            using NpgsqlConnection connection = new(adminBuilder.ConnectionString);
            connection.Open();
            using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS {QuoteIdentifier(databaseName)} WITH (FORCE);";
            command.ExecuteNonQuery();
        }
        catch
        {
            // Best-effort process/test cleanup. The test runner is disposable and an individual
            // test failure must remain the primary failure signal.
        }
    }

    private static void EnsureProcessExitHook()
    {
        if (Interlocked.Exchange(ref _processExitHookRegistered, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach ((string databaseName, string adminConnectionString) in ActiveDatabases.ToArray())
            {
                DropDatabase(adminConnectionString, databaseName);
            }
        };
    }

    private static string QuoteIdentifier(string value) =>
        '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
}
