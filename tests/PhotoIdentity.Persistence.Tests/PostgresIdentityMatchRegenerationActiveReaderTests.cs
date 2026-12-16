using Npgsql;
using PhotoIdentity.Core.Review;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresIdentityMatchRegenerationActiveReaderTests
{
    [Fact]
    public async Task GetNextActiveAsync_ClosesReaderBeforeTransactionCommit_WhenLivePostgresIsConfigured()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        PostgresInitializationResult initialization = await database.TryInitializeAsync();
        Assert.Null(initialization.Error);

        Guid runId = Guid.NewGuid();
        DateTimeOffset now = new(2026, 9, 10, 20, 0, 0, TimeSpan.Zero);
        await using (NpgsqlConnection seedConnection = new(lease.ConnectionString))
        {
            await seedConnection.OpenAsync();
            await using NpgsqlCommand seed = seedConnection.CreateCommand();
            seed.CommandText =
                """
                INSERT INTO identity_match_regeneration_runs (
                    id,
                    model_id,
                    model_hash,
                    policy_version,
                    status,
                    evidence_review_action_id,
                    evidence_suggestion_review_action_id,
                    evidence_person_merge_action_id,
                    evidence_embedding_id,
                    target_count,
                    processed_target_count,
                    suggested_target_count,
                    suggestion_count,
                    automatically_assigned_count,
                    error_count,
                    requested_by,
                    requested_at_utc,
                    started_at_utc,
                    completed_at_utc,
                    updated_at_utc,
                    error)
                VALUES (
                    @id,
                    'migration-review-model',
                    @model_hash,
                    1,
                    'pending',
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    'migration-review',
                    @now,
                    NULL,
                    NULL,
                    @now,
                    NULL);
                """;
            seed.Parameters.AddWithValue("id", runId);
            seed.Parameters.AddWithValue("model_hash", new string('a', 64));
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }

        IIdentityMatchRegenerationRepository repository =
            new PostgresIdentityMatchRegenerationRepository(database);

        ReviewIdentityMatchRegenerationRun active =
            Assert.IsType<ReviewIdentityMatchRegenerationRun>(
                await repository.GetNextActiveAsync());

        Assert.Equal(runId, active.Id);
        Assert.Equal(ReviewIdentityMatchRegenerationStatuses.Pending, active.Status);
    }
}
