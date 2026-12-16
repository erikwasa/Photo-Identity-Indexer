using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Recognition;
using PhotoIdentity.Core.Review;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresIdentityMultiEvidenceAutoAssignmentPolicyRepositoryTests
{
    [Fact]
    public async Task GetAndUpdateAsync_PreserveExactModelDefaultOffPolicy_WhenLivePostgresIsConfigured()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        PostgresInitializationResult initialization = await database.TryInitializeAsync();
        Assert.Null(initialization.Error);
        Assert.Equal(
            PostgresCatalogueDatabase.CurrentSchemaVersion,
            initialization.Health.SchemaVersion);

        IIdentityMultiEvidenceAutoAssignmentPolicyRepository repository =
            new PostgresIdentityMultiEvidenceAutoAssignmentPolicyRepository(database);
        ModelId modelId = new("multi-policy-model");
        Sha256Digest modelHash = new(new string('a', 64));
        Sha256Digest otherHash = new(new string('b', 64));

        ReviewIdentityMultiEvidenceAutoAssignmentConfiguration initial =
            await repository.GetAsync(modelId, modelHash);
        Assert.Equal(1, initial.Version);
        Assert.False(initial.Enabled);
        Assert.Equal(
            ReviewIdentityMultiEvidenceAutoAssignmentPolicy.Initial.Version,
            initial.AlgorithmPolicyVersion);
        Assert.Equal(
            PostgresIdentityMultiEvidenceAutoAssignmentPolicyRepository.DefaultActor,
            initial.UpdatedBy);

        ReviewIdentityMultiEvidenceAutoAssignmentConfiguration otherRevision =
            await repository.GetAsync(modelId, otherHash);
        Assert.Equal(1, otherRevision.Version);
        Assert.False(otherRevision.Enabled);

        ReviewIdentityMultiEvidenceAutoAssignmentConfiguration updated =
            await repository.UpdateAsync(
                modelId,
                modelHash,
                enabled: true,
                actor: "maintainer");
        Assert.Equal(2, updated.Version);
        Assert.True(updated.Enabled);
        Assert.Equal("maintainer", updated.UpdatedBy);

        ReviewIdentityMultiEvidenceAutoAssignmentConfiguration noOp =
            await repository.UpdateAsync(
                modelId,
                modelHash,
                enabled: true,
                actor: "different-actor");
        Assert.Equal(updated, noOp);

        IIdentityMultiEvidenceAutoAssignmentPolicyRepository recreated =
            new PostgresIdentityMultiEvidenceAutoAssignmentPolicyRepository(database);
        ReviewIdentityMultiEvidenceAutoAssignmentConfiguration durable =
            await recreated.GetAsync(modelId, modelHash);
        Assert.Equal(updated, durable);

        ReviewIdentityMultiEvidenceAutoAssignmentConfiguration stillIndependent =
            await recreated.GetAsync(modelId, otherHash);
        Assert.Equal(1, stillIndependent.Version);
        Assert.False(stillIndependent.Enabled);

        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpdateAsync(
            modelId,
            modelHash,
            enabled: true,
            actor: "   "));
    }
}
