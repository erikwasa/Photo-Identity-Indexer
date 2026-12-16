using Npgsql;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresPersonFamilySchemaBootstrapTests
{
    [Fact]
    public async Task Catalogue_initialization_creates_family_schema_before_repository_use()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        PostgresInitializationResult first = await database.TryInitializeAsync();
        Assert.Null(first.Error);
        Assert.Equal(PostgresCatalogueDatabase.CurrentSchemaVersion, first.Health.SchemaVersion);

        // Repeated initialization must remain safe with the shared idempotent family schema.
        PostgresInitializationResult second = await database.TryInitializeAsync();
        Assert.Null(second.Error);
        Assert.Equal(PostgresCatalogueDatabase.CurrentSchemaVersion, second.Health.SchemaVersion);

        await using NpgsqlConnection verification = new(lease.ConnectionString);
        await verification.OpenAsync();
        await using NpgsqlCommand read = verification.CreateCommand();
        read.CommandText = """
            SELECT
                to_regclass('public.person_birth_metadata') IS NOT NULL,
                to_regclass('public.person_relationships') IS NOT NULL,
                EXISTS (
                    SELECT 1
                    FROM pg_trigger
                    WHERE tgname = 'trg_person_family_metadata_after_merge'
                      AND NOT tgisinternal);
            """;

        await using NpgsqlDataReader reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.GetBoolean(2));
    }
}
