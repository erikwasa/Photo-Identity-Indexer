using System.Globalization;
using PhotoIdentity.Collections;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Places;
using PhotoIdentity.Core.Tags;
using PhotoIdentity.Worker;

namespace PhotoIdentity.Api;

public sealed record SmartCollectionLocationRequest(
    double? South = null,
    double? West = null,
    double? North = null,
    double? East = null,
    string? Place = null,
    string[]? Places = null);

public sealed record SmartCollectionDateRangeRequest(
    string From,
    string To);

public sealed record SmartCollectionAgeRequest(
    string PersonId,
    int MinimumYears,
    int MaximumYears);

public sealed record SmartCollectionRelationshipRequest(
    string PersonId,
    string[] Kinds);

public sealed record SmartCollectionQueryRequest(
    string[]? People = null,
    string? PeopleMatch = null,
    string[]? Tags = null,
    string? TagMatch = null,
    SmartCollectionLocationRequest? Location = null,
    string? Taken = null,
    int Offset = 0,
    int Limit = 40,
    SmartCollectionDateRangeRequest? TakenRange = null,
    SmartCollectionAgeRequest? Age = null,
    SmartCollectionRelationshipRequest? Relationship = null,
    string? Orientation = null);

public sealed record SmartCollectionDefinitionRequest(
    string Name,
    string[]? People = null,
    string? PeopleMatch = null,
    string[]? Tags = null,
    string? TagMatch = null,
    SmartCollectionLocationRequest? Location = null,
    string? Taken = null,
    SmartCollectionDateRangeRequest? TakenRange = null,
    SmartCollectionAgeRequest? Age = null,
    SmartCollectionRelationshipRequest? Relationship = null,
    string? Orientation = null);

public sealed record SmartCollectionDateRangeResponse(
    string From,
    string To);

public sealed record SmartCollectionFilterResponse(
    string[] People,
    string PeopleMatch,
    string[] Tags,
    string TagMatch,
    SmartCollectionLocationRequest? Location,
    SmartCollectionDateRangeResponse? Taken,
    SmartCollectionAgeRequest? Age = null,
    SmartCollectionRelationshipRequest? Relationship = null,
    string? Orientation = null);

public sealed record SmartCollectionDefinitionResponse(
    string Id,
    string Name,
    SmartCollectionFilterResponse Filter,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record SmartCollectionPhotoResponse(
    string RevisionId,
    string AssetId,
    string ThumbnailUrl,
    string PreviewUrl,
    string OriginalUrl,
    DateTimeOffset ObservedAtUtc,
    string? MediaType,
    int? Width,
    int? Height,
    DateTime? TakenAtLocal,
    double? Latitude,
    double? Longitude,
    string? EffectivePlace = null);

public sealed record SmartCollectionPageResponse(
    SmartCollectionPhotoResponse[] Items,
    int Offset,
    int Limit,
    int Total,
    SmartCollectionFilterResponse Filter,
    string? CollectionId = null,
    string? CollectionName = null);

public sealed record SmartCollectionSlideshowSnapshotItemResponse(
    string RevisionId,
    string? MomentId = null,
    string? VisualGroupId = null);

public sealed record SmartCollectionSlideshowSnapshotResponse(
    string CollectionId,
    string CollectionName,
    DateTimeOffset CreatedAtUtc,
    SmartCollectionSlideshowSnapshotItemResponse[] Items,
    int Total,
    string? MomentPolicyVersion = null,
    string? VisualRedundancyPolicyVersion = null);

public sealed record SlideshowLibraryCollectionResponse(
    string Id,
    string Name);

public static class SmartCollectionEndpoints
{
    public static IEndpointRouteBuilder MapSmartCollectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/smart-collections/query", QueryAsync);
        endpoints.MapPost("/api/smart-collections", CreateAsync);
        endpoints.MapGet("/api/smart-collections", ListAsync);
        endpoints.MapGet("/api/slideshows/collections", ListSlideshowCollectionsAsync);
        endpoints.MapGet("/api/smart-collections/{id:guid}", GetAsync);
        endpoints.MapPut("/api/smart-collections/{id:guid}", UpdateAsync);
        endpoints.MapDelete("/api/smart-collections/{id:guid}", DeleteAsync);
        endpoints.MapGet("/api/smart-collections/{id:guid}/query", QuerySavedAsync);
        endpoints.MapPost("/api/smart-collections/{id:guid}/slideshow-snapshot", CreateSlideshowSnapshotAsync);
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(
        SmartCollectionDefinitionRequest request,
        ISmartCollectionRepository repository,
        CancellationToken cancellationToken)
    {
        try
        {
            SmartCollectionDefinition definition = await repository.CreateAsync(
                request.Name,
                ToFilter(request),
                cancellationToken);
            return Results.Created(
                $"/api/smart-collections/{definition.Id}",
                ToDefinitionResponse(definition));
        }
        catch (SmartCollectionNameConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<IResult> ListAsync(
        ISmartCollectionRepository repository,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SmartCollectionDefinition> definitions =
            await repository.ListAsync(cancellationToken);
        return Results.Ok(definitions.Select(ToDefinitionResponse).ToArray());
    }

    private static async Task<IResult> ListSlideshowCollectionsAsync(
        ISmartCollectionRepository repository,
        ArchiveThroughputMetrics metrics,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SmartCollectionDefinition> definitions;
        using (metrics.Measure(ArchiveThroughputMetricNames.SlideshowLibraryLoad))
        {
            definitions = await repository.ListAsync(cancellationToken);
        }

        return Results.Ok(definitions
            .Select(definition => new SlideshowLibraryCollectionResponse(
                definition.Id.ToString(),
                definition.Name))
            .ToArray());
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ISmartCollectionRepository repository,
        CancellationToken cancellationToken)
    {
        if (!TryGetId(id, out SmartCollectionId collectionId, out IResult? error))
        {
            return error!;
        }

        SmartCollectionDefinition? definition = await repository.GetAsync(collectionId, cancellationToken);
        return definition is null
            ? Results.NotFound()
            : Results.Ok(ToDefinitionResponse(definition));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id,
        SmartCollectionDefinitionRequest request,
        ISmartCollectionRepository repository,
        CancellationToken cancellationToken)
    {
        if (!TryGetId(id, out SmartCollectionId collectionId, out IResult? error))
        {
            return error!;
        }

        try
        {
            SmartCollectionDefinition? existing = await repository.GetAsync(collectionId, cancellationToken);
            if (existing is null)
            {
                return Results.NotFound();
            }

            IReadOnlyList<string>? fallbackLocationPlaces =
                request.Location is null ||
                (request.Location.Place is null && request.Location.Places is null)
                    ? existing.Filter.LocationPlaces
                    : null;
            SmartCollectionDefinition? definition = await repository.UpdateAsync(
                collectionId,
                request.Name,
                ToFilter(
                    request,
                    fallbackLocationPlaces,
                    fallbackOrientation: existing.Filter.Orientation),
                cancellationToken);
            return definition is null
                ? Results.NotFound()
                : Results.Ok(ToDefinitionResponse(definition));
        }
        catch (SmartCollectionNameConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        ISmartCollectionRepository repository,
        CancellationToken cancellationToken)
    {
        if (!TryGetId(id, out SmartCollectionId collectionId, out IResult? error))
        {
            return error!;
        }

        return await repository.DeleteAsync(collectionId, cancellationToken)
            ? Results.NoContent()
            : Results.NotFound();
    }

    private static async Task<IResult> CreateSlideshowSnapshotAsync(
        Guid id,
        ISmartCollectionQueryRepository query,
        ArchiveThroughputMetrics metrics,
        CancellationToken cancellationToken)
    {
        if (!TryGetId(id, out SmartCollectionId collectionId, out IResult? error))
        {
            return error!;
        }

        SmartCollectionSlideshowSnapshot? snapshot;
        using (metrics.Measure(ArchiveThroughputMetricNames.SlideshowSnapshotCreation))
        {
            snapshot = await query.CreateSlideshowSnapshotAsync(collectionId, cancellationToken);
        }

        if (snapshot is null)
        {
            return Results.NotFound();
        }

        SmartCollectionSlideshowSnapshotItemResponse[] items = snapshot.RevisionIds
            .Select(revisionId => new SmartCollectionSlideshowSnapshotItemResponse(revisionId.ToString()))
            .ToArray();

        return Results.Ok(new SmartCollectionSlideshowSnapshotResponse(
            snapshot.CollectionId.ToString(),
            snapshot.CollectionName,
            snapshot.CreatedAtUtc,
            items,
            items.Length));
    }

    private static async Task<IResult> QuerySavedAsync(
        Guid id,
        int? offset,
        int? limit,
        ISmartCollectionRepository definitions,
        ISmartCollectionQueryRepository query,
        CancellationToken cancellationToken)
    {
        if (!TryGetId(id, out SmartCollectionId collectionId, out IResult? error))
        {
            return error!;
        }

        SmartCollectionDefinition? definition = await definitions.GetAsync(collectionId, cancellationToken);
        if (definition is null)
        {
            return Results.NotFound();
        }

        try
        {
            SmartCollectionPhotoPage page = await query.QueryAsync(
                definition.Filter,
                offset ?? 0,
                limit ?? 40,
                cancellationToken);
            return Results.Ok(ToPageResponse(page, definition));
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<IResult> QueryAsync(
        SmartCollectionQueryRequest request,
        ISmartCollectionQueryRepository repository,
        CancellationToken cancellationToken)
    {
        try
        {
            SmartCollectionFilter filter = ToFilter(request);
            SmartCollectionPhotoPage page = await repository.QueryAsync(
                filter,
                request.Offset,
                request.Limit,
                cancellationToken);
            return Results.Ok(ToPageResponse(page));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static SmartCollectionFilter ToFilter(SmartCollectionQueryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ToFilter(
            request.People,
            request.PeopleMatch,
            request.Tags,
            request.TagMatch,
            request.Location,
            request.Taken,
            request.TakenRange,
            request.Age,
            request.Relationship,
            request.Orientation,
            fallbackLocationPlaces: null,
            fallbackOrientation: null);
    }

    private static SmartCollectionFilter ToFilter(
        SmartCollectionDefinitionRequest request,
        IReadOnlyList<string>? fallbackLocationPlaces = null,
        string? fallbackOrientation = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ToFilter(
            request.People,
            request.PeopleMatch,
            request.Tags,
            request.TagMatch,
            request.Location,
            request.Taken,
            request.TakenRange,
            request.Age,
            request.Relationship,
            request.Orientation,
            fallbackLocationPlaces,
            fallbackOrientation);
    }

    private static SmartCollectionFilter ToFilter(
        string[]? people,
        string? peopleMatch,
        string[]? tags,
        string? tagMatch,
        SmartCollectionLocationRequest? location,
        string? taken,
        SmartCollectionDateRangeRequest? takenRange,
        SmartCollectionAgeRequest? age,
        SmartCollectionRelationshipRequest? relationship,
        string? orientation,
        IReadOnlyList<string>? fallbackLocationPlaces,
        string? fallbackOrientation)
    {
        ValidateGenericTags(tags);

        PersonId[] parsedPeople = (people ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(ParsePersonId)
            .Distinct()
            .ToArray();

        SmartCollectionGeoBounds? parsedLocation = ParseBounds(location);
        if (!string.IsNullOrWhiteSpace(taken) && takenRange is not null)
        {
            throw new ArgumentException(
                "Specify either the structured taken range or the legacy taken expression, not both.",
                nameof(takenRange));
        }

        SmartCollectionDateRange? parsedTaken = takenRange is not null
            ? ParseTakenRange(takenRange)
            : string.IsNullOrWhiteSpace(taken)
                ? null
                : SmartCollectionDateRange.Parse(taken);
        if (location?.Places is { Length: > 0 } && !string.IsNullOrWhiteSpace(location.Place))
        {
            throw new ArgumentException(
                "Specify either populated Places or the legacy single Place value, not both.",
                nameof(location));
        }

        IEnumerable<string>? locationPlaces = location?.Places is { Length: > 0 }
            ? location.Places
            : !string.IsNullOrWhiteSpace(location?.Place)
                ? new[] { location.Place! }
                : location?.Places is not null
                    ? location.Places
                    : location?.Place is not null
                        ? new[] { location.Place! }
                        : fallbackLocationPlaces;

        return new SmartCollectionFilter(
            people: parsedPeople,
            peopleMatch: peopleMatch,
            tags: tags,
            tagMatch: tagMatch,
            location: parsedLocation,
            taken: parsedTaken,
            locationPlaces: locationPlaces,
            age: age is null
                ? null
                : new SmartCollectionAgeCriterion(
                    ParsePersonId(age.PersonId),
                    age.MinimumYears,
                    age.MaximumYears),
            relationship: relationship is null
                ? null
                : new SmartCollectionRelationshipCriterion(
                    ParsePersonId(relationship.PersonId),
                    relationship.Kinds ?? []),
            orientation: orientation ?? fallbackOrientation);
    }

    private static SmartCollectionDateRange ParseTakenRange(
        SmartCollectionDateRangeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!DateOnly.TryParseExact(
                request.From?.Trim(),
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out DateOnly from))
        {
            throw new ArgumentException(
                "Taken range From must use YYYY-MM-DD.",
                nameof(request));
        }

        if (!DateOnly.TryParseExact(
                request.To?.Trim(),
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out DateOnly to))
        {
            throw new ArgumentException(
                "Taken range To must use YYYY-MM-DD.",
                nameof(request));
        }

        return new SmartCollectionDateRange(from, to);
    }

    private static void ValidateGenericTags(string[]? tags)
    {
        foreach (string value in tags ?? [])
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            PhotoTagPath path = PhotoTagPath.Parse(value);
            if (PhotoPlacePath.IsReservedTagPath(path))
            {
                throw new ArgumentException(
                    $"The reserved '{PhotoPlacePath.RootDisplayName}' hierarchy belongs to Location, not Tags.",
                    nameof(tags));
            }
        }
    }

    private static SmartCollectionGeoBounds? ParseBounds(SmartCollectionLocationRequest? location)
    {
        if (location is null)
        {
            return null;
        }

        bool any = location.South.HasValue || location.West.HasValue ||
            location.North.HasValue || location.East.HasValue;
        bool all = location.South.HasValue && location.West.HasValue &&
            location.North.HasValue && location.East.HasValue;
        if (any && !all)
        {
            throw new ArgumentException(
                "Location GPS bounds require south, west, north and east together.",
                nameof(location));
        }

        return all
            ? new SmartCollectionGeoBounds(
                location.South!.Value,
                location.West!.Value,
                location.North!.Value,
                location.East!.Value)
            : null;
    }

    private static SmartCollectionDefinitionResponse ToDefinitionResponse(
        SmartCollectionDefinition definition) => new(
        definition.Id.ToString(),
        definition.Name,
        ToFilterResponse(definition.Filter),
        definition.CreatedAtUtc,
        definition.UpdatedAtUtc);

    private static SmartCollectionPageResponse ToPageResponse(
        SmartCollectionPhotoPage page,
        SmartCollectionDefinition? definition = null) => new(
        page.Items.Select(photo => new SmartCollectionPhotoResponse(
            photo.RevisionId.ToString(),
            photo.AssetId.ToString(),
            $"/api/collections/photos/{photo.RevisionId}/thumbnail",
            $"/api/collections/photos/{photo.RevisionId}/preview",
            $"/api/collections/photos/{photo.RevisionId}/original",
            photo.ObservedAtUtc,
            photo.MediaType,
            photo.Width,
            photo.Height,
            photo.TakenAtLocal,
            photo.Latitude,
            photo.Longitude,
            photo.EffectivePlace)).ToArray(),
        page.Offset,
        page.Limit,
        page.Total,
        ToFilterResponse(page.Filter),
        definition?.Id.ToString(),
        definition?.Name);

    private static SmartCollectionFilterResponse ToFilterResponse(SmartCollectionFilter filter) => new(
        filter.People.Select(person => person.ToString()).ToArray(),
        filter.PeopleMatch,
        filter.Tags.ToArray(),
        filter.TagMatch,
        filter.Location is null && filter.LocationPlaces.Count == 0
            ? null
            : new SmartCollectionLocationRequest(
                filter.Location?.South,
                filter.Location?.West,
                filter.Location?.North,
                filter.Location?.East,
                filter.LocationPlaces.Count == 1
                    ? PhotoPlacePath.Parse(filter.LocationPlaces[0]).DisplayValue
                    : null,
                filter.LocationPlaces
                    .Select(value => PhotoPlacePath.Parse(value).DisplayValue)
                    .ToArray()),
        filter.Taken is null
            ? null
            : new SmartCollectionDateRangeResponse(
                filter.Taken.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                filter.Taken.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        filter.Age is null
            ? null
            : new SmartCollectionAgeRequest(
                filter.Age.PersonId.ToString(),
                filter.Age.MinimumYears,
                filter.Age.MaximumYears),
        filter.Relationship is null
            ? null
            : new SmartCollectionRelationshipRequest(
                filter.Relationship.PersonId.ToString(),
                filter.Relationship.Kinds.ToArray()),
        filter.Orientation);

    private static bool TryGetId(
        Guid id,
        out SmartCollectionId collectionId,
        out IResult? error)
    {
        if (id == Guid.Empty)
        {
            collectionId = default;
            error = Results.BadRequest(new { error = "Smart collection identifier cannot be empty." });
            return false;
        }

        collectionId = SmartCollectionId.From(id);
        error = null;
        return true;
    }

    private static PersonId ParsePersonId(string value)
    {
        if (!Guid.TryParse(value, out Guid parsed) || parsed == Guid.Empty)
        {
            throw new ArgumentException($"Person identifier '{value}' is invalid.", nameof(value));
        }

        return PersonId.From(parsed);
    }
}
