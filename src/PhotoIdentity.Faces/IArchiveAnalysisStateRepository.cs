using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;

namespace PhotoIdentity.Faces;

/// <summary>
/// Durable provider-neutral state for exact archive-analysis profiles and successful revision completion.
/// </summary>
public interface IArchiveAnalysisStateRepository
{
    Task<IReadOnlyList<AssetRevisionId>> GetPendingCurrentRevisionIdsAsync(
        SourceId sourceId, Sha256Digest profileHash, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AssetRevisionId>> GetPendingCurrentRevisionIdsAsync(
        SourceId sourceId, Sha256Digest profileHash, bool includeHydratable, CancellationToken cancellationToken = default);

    Task<int> CountCompletedCurrentRevisionsAsync(
        SourceId sourceId, Sha256Digest profileHash, CancellationToken cancellationToken = default);

    Task RegisterRunAsync(
        ProcessingRunId runId,
        AnalysisProfileDefinition profile,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken = default);

    Task<Sha256Digest> GetRunProfileHashAsync(
        ProcessingRunId runId,
        CancellationToken cancellationToken = default);

    Task<bool> IsCompletedAsync(
        AssetRevisionId revisionId,
        Sha256Digest profileHash,
        CancellationToken cancellationToken = default);

    Task RecordCompletionAsync(
        ProcessingRunId runId,
        AssetRevisionId revisionId,
        Sha256Digest profileHash,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken = default);
}
