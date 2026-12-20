using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.Api;

public enum VideoPlaceOutcome
{
    Applied, NotFound, ManualPlace, NoGps, NotConfigured, NoResult, LookupFailed, ProviderUnavailable, Changed,
}

/// <summary>
/// Sets a video's automatic Place from GPS already stored in the catalogue. Shared by the
/// "Look up Place from GPS" button and the background enrichment lane (#1033), so both follow
/// one rule set: stored GPS only, a manual Place always wins, the global coordinate cache is
/// read but never written, and the video is rechecked before the Place is applied.
/// </summary>
public sealed class VideoPlaceResolver(
    PostgresVideoDetailsRepository repository,
    IReverseGeocoder geocoder,
    IPhotoPlaceEnrichmentStateRepository cache,
    GeoNamesReverseGeocodingConfiguration geoNames)
{
    public bool IsConfigured => geoNames.IsConfigured;

    public TimeSpan MinimumRequestInterval =>
        TimeSpan.FromMilliseconds(geoNames.MinimumRequestIntervalMilliseconds);

    public async Task<VideoPlaceOutcome> ResolveAsync(
        AssetRevisionId id, string actor, CancellationToken token)
    {
        VideoDetailsRecord? details = await repository.GetAsync(id, token);
        if (details is null) return VideoPlaceOutcome.NotFound;
        if (details.ManualPlaceOverride) return VideoPlaceOutcome.ManualPlace;
        if (details.Latitude is not double latitude || details.Longitude is not double longitude ||
            (latitude == 0 && longitude == 0))
            return VideoPlaceOutcome.NoGps;
        if (!geoNames.IsConfigured) return VideoPlaceOutcome.NotConfigured;

        ReverseGeocodeCacheEntry? cached = await cache.GetCachedAsync(
            geocoder.ProviderName, geocoder.ContractKey, latitude, longitude, token);
        ReverseGeocodePlace? place = cached is null ? null :
            new ReverseGeocodePlace(PhotoPlacePath.Parse(cached.PlaceValue),
                cached.ProviderResultId, cached.CountryCode);
        if (place is null)
        {
            ReverseGeocodeResponse result = await geocoder.ReverseGeocodeAsync(
                new ReverseGeocodeQuery(latitude, longitude), token);
            if (result.Status is ReverseGeocodeStatus.Deferred || result.StopBatch)
                return VideoPlaceOutcome.ProviderUnavailable;
            if (result.Status != ReverseGeocodeStatus.Success || result.Place is null)
                return result.Status == ReverseGeocodeStatus.NoResult
                    ? VideoPlaceOutcome.NoResult : VideoPlaceOutcome.LookupFailed;
            place = result.Place;
            // Reuse existing photo cache reads, but do not publish new
            // video-derived coordinates to a global cache: source exclusion
            // could occur while the external request is in flight.
        }
        // Recheck after I/O, including any manual Place edits while the
        // external request was in flight. The repository rechecks again
        // under the source lock before applying the automatic action.
        VideoDetailsRecord? latest = await repository.GetAsync(id, token);
        if (latest is null || latest.ManualPlaceOverride ||
            latest.Latitude != latitude || latest.Longitude != longitude)
            return VideoPlaceOutcome.Changed;
        try
        {
            await repository.SetPlaceAsync(id, place.Place.DisplayValue,
                "automatic", actor, geocoder.ProviderName,
                expectedLatitude: latitude, expectedLongitude: longitude, cancellationToken: token);
        }
        catch (InvalidOperationException)
        {
            return VideoPlaceOutcome.Changed;
        }
        return VideoPlaceOutcome.Applied;
    }
}
