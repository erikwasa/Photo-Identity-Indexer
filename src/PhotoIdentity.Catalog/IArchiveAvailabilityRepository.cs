using PhotoIdentity.Core.Identifiers;

namespace PhotoIdentity.Catalog;

/// <summary>
/// Persists the most recently observed availability for an archive asset independently of immutable revisions.
/// </summary>
public interface IArchiveAvailabilityRepository
{
    Task RecordAsync(
        AssetId assetId,
        AssetAvailability availability,
        DateTimeOffset checkedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>The source's catalogued, non-deleted, non-excluded videos (#1067).</summary>
    Task<IReadOnlyList<ArchiveVideoAsset>> ListVideosAsync(
        SourceId sourceId,
        CancellationToken cancellationToken = default);
}

public sealed record ArchiveVideoAsset(AssetId AssetId, string SourceKey);
