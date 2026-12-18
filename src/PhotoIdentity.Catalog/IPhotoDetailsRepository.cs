using PhotoIdentity.Core.Identifiers;

namespace PhotoIdentity.Catalog;

public sealed record PhotoDetailsPerson(
    PersonId PersonId,
    string DisplayName,
    int ConfirmedFaceCount,
    bool ManualPresence);

public sealed record PhotoDetails(
    AssetRevisionId RevisionId,
    string SourceKey,
    IReadOnlyList<PhotoDetailsPerson> People,
    PhotoCaptureMetadata? CaptureMetadata,
    CatalogueExtendedPhotoMetadata? ExtendedMetadata);

public interface IPhotoDetailsRepository
{
    Task<PhotoDetails?> GetAsync(
        AssetRevisionId revisionId,
        CancellationToken cancellationToken = default);
}
