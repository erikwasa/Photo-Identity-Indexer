using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Recognition;
using PhotoIdentity.Persistence.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>
/// Pins the exception type, parameter name and boundary of the Postgres
/// repositories' argument guards, so rewriting them with the
/// ArgumentOutOfRangeException throw helpers stays behavior-neutral.
/// No database is needed: a rejected value throws before any connection, and an
/// accepted value gets past the guard and stops on the already-cancelled token.
/// </summary>
public sealed class PostgresArgumentGuardCharacterizationTests
{
    private const string UnreachableCatalogue =
        "Host=127.0.0.1;Port=1;Username=guard;Password=guard;Database=guard";

    private static readonly ModelId Model = new("guard-model");
    private static readonly Sha256Digest Hash = new(new string('a', 64));
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, int, int> Guards => new()
    {
        // guard name, first rejected value, first accepted value
        { "regeneration.StartAsync.policyVersion", 0, 1 },
        { "regeneration.CompleteTargetAsync.suggestionCount", -1, 0 },
        { "regeneration.CompleteRunAsync.automaticallyAssignedCount", -1, 0 },
        { "family.DeleteRelationshipAsync.relationshipId", 0, 1 },
        { "caption.GetCandidatesAsync.contextTokens", 0, 1 },
        { "backfill.GetRefreshCandidatesAsync.offset", -1, 0 },
        { "backfill.GetRefreshCandidatesAsync.currentVersion", 0, 1 },
        { "inspection.IsCurrentAsync.currentVersion", 0, 1 },
        { "inspection.MarkAsync.extractionContractVersion", 0, 1 },
        { "cluster.ReportProgressAsync.processedTargetCount", -1, 0 },
        { "clusterReview.ListCurrentGroupsAsync.offset", -1, 0 },
        { "clusterReview.ListCurrentGroupMembersAsync.offset", -1, 0 },
    };

    [Theory]
    [MemberData(nameof(Guards))]
    public async Task Guard_rejects_first_value_outside_the_boundary(string guard, int rejected, int accepted)
    {
        _ = accepted;
        await using PostgresCatalogueDatabase database = new(UnreachableCatalogue);
        ArgumentOutOfRangeException error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Call(database, guard, rejected, CancellationToken.None));
        Assert.Equal(guard[(guard.LastIndexOf('.') + 1)..], error.ParamName);
    }

    [Theory]
    [MemberData(nameof(Guards))]
    public async Task Guard_accepts_first_value_inside_the_boundary(string guard, int rejected, int accepted)
    {
        _ = rejected;
        await using PostgresCatalogueDatabase database = new(UnreachableCatalogue);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Call(database, guard, accepted, cancelled.Token));
    }

    private static Task Call(PostgresCatalogueDatabase database, string guard, int value, CancellationToken token) =>
        guard switch
        {
            "regeneration.StartAsync.policyVersion" =>
                new PostgresIdentityMatchRegenerationRepository(database)
                    .StartAsync(Model, Hash, value, "guard", Now, token),
            "regeneration.CompleteTargetAsync.suggestionCount" =>
                new PostgresIdentityMatchRegenerationRepository(database)
                    .CompleteTargetAsync(Guid.NewGuid(), FaceOccurrenceId.New(), value, Now, token),
            "regeneration.CompleteRunAsync.automaticallyAssignedCount" =>
                new PostgresIdentityMatchRegenerationRepository(database)
                    .CompleteRunAsync(Guid.NewGuid(), value, Now, token),
            "family.DeleteRelationshipAsync.relationshipId" =>
                new PostgresPersonFamilyMetadataRepository(database)
                    .DeleteRelationshipAsync(PersonId.New(), value, token),
            "caption.GetCandidatesAsync.contextTokens" =>
                new PostgresPhotoCaptionRepository(database)
                    .GetCandidatesAsync("profile", "en", "generation", "model", "digest", "prompt", "mode", value, 1, token),
            "backfill.GetRefreshCandidatesAsync.offset" =>
                new PostgresPhotoMetadataBackfillRepository(database)
                    .GetRefreshCandidatesAsync(1, value, 1, false, token),
            "backfill.GetRefreshCandidatesAsync.currentVersion" =>
                new PostgresPhotoMetadataBackfillRepository(database)
                    .GetRefreshCandidatesAsync(1, 0, value, false, token),
            "inspection.IsCurrentAsync.currentVersion" =>
                new PostgresPhotoMetadataInspectionRepository(database)
                    .IsCurrentAsync(AssetRevisionId.New(), value, token),
            "inspection.MarkAsync.extractionContractVersion" =>
                new PostgresPhotoMetadataInspectionRepository(database)
                    .MarkAsync(AssetRevisionId.New(), value, Now, token),
            "cluster.ReportProgressAsync.processedTargetCount" =>
                new PostgresProvisionalFaceClusterRepository(database)
                    .ReportProgressAsync(Guid.NewGuid(), value, Now, token),
            "clusterReview.ListCurrentGroupsAsync.offset" =>
                new PostgresProvisionalFaceClusterReviewRepository(database)
                    .ListCurrentGroupsAsync(Model, Hash, "policy", false, value, 1, token),
            "clusterReview.ListCurrentGroupMembersAsync.offset" =>
                new PostgresProvisionalFaceClusterReviewRepository(database)
                    .ListCurrentGroupMembersAsync(Model, Hash, "policy", false, "key", value, 1, token),
            _ => throw new ArgumentException($"Unknown guard {guard}.", nameof(guard)),
        };
}
