using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Faces;
using PhotoIdentity.Imaging.OpenCv;
using PhotoIdentity.Web.Contracts;

namespace PhotoIdentity.Api;

public static class ReviewEndpoints
{
    private const int GalleryImageSize = 360;
    private const int DetailsImageSize = 960;
    private const int MinimumImageSize = 96;
    private const int MaximumImageSize = 1600;

    public static IEndpointRouteBuilder MapReviewEndpoints(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/api/review");

        group.MapGet("/faces", GetFacesAsync);
        group.MapGet("/filters", GetFiltersAsync);
        group.MapGet("/faces/{id}", GetFaceAsync);
        group.MapGet("/faces/{id}/image", GetFaceImageAsync);
        group.MapGet("/people", GetPeopleAsync);
        group.MapGet("/people/names", GetPeopleNamesAsync);
        group.MapPost("/people", CreatePersonAsync);
        group.MapPost("/faces/{id}/assign", AssignAsync);
        group.MapPost("/faces/{id}/unknown", MarkUnknownAsync);
        group.MapPost("/faces/{id}/reject", RejectAsync);
        group.MapPost("/faces/{id}/undo", UndoAsync);

        return endpoints;
    }

    private static async Task<IResult> GetFacesAsync(
        IReviewFilterRepository repository,
        ReviewFaceTargetResolver targetResolver,
        int offset = 0,
        int limit = 40,
        string state = CatalogueReviewStates.Unreviewed,
        string? processingRunId = null,
        string? modelId = null,
        string? modelHash = null,
        string sort = CatalogueReviewSorts.CreatedDescending,
        CancellationToken cancellationToken = default)
    {
        if (!TryProcessingRunId(processingRunId, out ProcessingRunId? parsedRunId) ||
            !TryModelRevision(modelId, modelHash, out ModelId? parsedModelId, out Sha256Digest? parsedModelHash))
        {
            return BadRequest("The processing run or model revision filter is invalid.");
        }

        try
        {
            CatalogueReviewFacePage page = await repository.GetFacesAsync(
                offset,
                limit,
                state,
                parsedRunId,
                parsedModelId,
                parsedModelHash,
                sort,
                cancellationToken);
            IReadOnlyDictionary<FaceOccurrenceId, ReviewFaceTargetResponse> targets =
                await targetResolver.ResolveAsync(page.Items, cancellationToken);
            return Results.Ok(new ReviewFacePageResponse(
                page.Items.Select(face =>
                {
                    targets.TryGetValue(face.Id, out ReviewFaceTargetResponse? target);
                    return ToResponse(face, target);
                }).ToArray(),
                page.Offset,
                page.Limit,
                page.Total));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    private static async Task<IResult> GetFiltersAsync(
        IReviewFilterRepository repository,
        CancellationToken cancellationToken)
    {
        CatalogueReviewFilterOptions options = await repository.GetOptionsAsync(cancellationToken);
        return Results.Ok(new ReviewFilterOptionsResponse(
            options.ProcessingRuns.Select(run => new ReviewProcessingRunFilterResponse(
                run.Id.ToString(),
                run.Status,
                run.StartedAtUtc,
                run.CompletedAtUtc,
                run.FaceCount)).ToArray(),
            options.ModelRevisions.Select(model => new ReviewModelRevisionFilterResponse(
                model.ModelId.ToString(),
                model.ModelHash.ToString(),
                model.GeneratedAtUtc,
                model.FaceCount)).ToArray()));
    }

    private static async Task<IResult> GetFaceAsync(
        string id,
        IReviewFaceRepository repository,
        IReviewActionRepository actionRepository,
        IReviewFilterRepository filterRepository,
        ReviewFaceTargetResolver targetResolver,
        string state = "all",
        string? processingRunId = null,
        string? modelId = null,
        string? modelHash = null,
        string sort = CatalogueReviewSorts.CreatedDescending,
        CancellationToken cancellationToken = default)
    {
        if (!TryFaceOccurrenceId(id, out FaceOccurrenceId faceOccurrenceId))
        {
            return BadRequest("The face occurrence identifier is invalid.");
        }

        if (!TryProcessingRunId(processingRunId, out ProcessingRunId? parsedRunId) ||
            !TryModelRevision(modelId, modelHash, out ModelId? parsedModelId, out Sha256Digest? parsedModelHash))
        {
            return BadRequest("The processing run or model revision filter is invalid.");
        }

        CatalogueReviewFace? face = await repository.GetFaceAsync(faceOccurrenceId, cancellationToken);
        if (face is null)
        {
            return Results.NotFound();
        }

        try
        {
            IReadOnlyList<ReviewAction> actions = await actionRepository.GetActionsAsync(
                faceOccurrenceId,
                cancellationToken);
            CatalogueReviewFaceNavigation? navigation = await filterRepository.GetNavigationAsync(
                faceOccurrenceId,
                state,
                parsedRunId,
                parsedModelId,
                parsedModelHash,
                sort,
                cancellationToken);
            IReadOnlyDictionary<FaceOccurrenceId, ReviewFaceTargetResponse> targets =
                await targetResolver.ResolveAsync([face], cancellationToken);
            targets.TryGetValue(face.Id, out ReviewFaceTargetResponse? target);
            return Results.Ok(new ReviewFaceDetailsResponse(
                ToResponseWithImageSize(face, DetailsImageSize, target),
                face.RevisionId.ToString(),
                face.MediaType,
                face.PhotoWidth,
                face.PhotoHeight,
                face.RevisionHash.ToString()[..12],
                actions.Select(ToResponse).ToArray(),
                navigation is null
                    ? null
                    : new ReviewFaceNavigationResponse(
                        navigation.PreviousFaceId?.ToString(),
                        navigation.NextFaceId?.ToString(),
                        navigation.Position,
                        navigation.Total,
                        navigation.Sort)));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    private static async Task<IResult> GetFaceImageAsync(
        string id,
        IReviewFaceRepository repository,
        ReviewCropFileResolver cropFileResolver,
        CollectionReviewProxyFileResolver proxyFileResolver,
        CollectionOriginalAccessService originalAccessService,
        int size = GalleryImageSize,
        CancellationToken cancellationToken = default)
    {
        if (!TryFaceOccurrenceId(id, out FaceOccurrenceId faceOccurrenceId))
        {
            return BadRequest("The face occurrence identifier is invalid.");
        }

        if (size is < MinimumImageSize or > MaximumImageSize)
        {
            return BadRequest($"Review image size must be between {MinimumImageSize} and {MaximumImageSize} pixels.");
        }

        CatalogueReviewFace? face = await repository.GetFaceAsync(faceOccurrenceId, cancellationToken);
        if (face is null)
        {
            return Results.NotFound();
        }

        ReviewFacePreviewResolver previewResolver = new(
            repository,
            proxyFileResolver,
            originalAccessService,
            new OpenCvReviewFaceRenderer());
        EncodedReviewFace? preview = await previewResolver.RenderAsync(
            faceOccurrenceId,
            size,
            preferVerifiedOriginal: size > GalleryImageSize,
            cancellationToken: cancellationToken);
        if (preview is not null)
        {
            return Results.File(preview.Content, preview.ContentType);
        }

        if (face.CropStoragePath is not string storagePath)
        {
            return Results.NotFound();
        }

        string? path = await cropFileResolver.ResolveAsync(storagePath, cancellationToken);
        if (path is null)
        {
            return Results.NotFound();
        }

        string contentType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png",
        };
        return Results.File(path, contentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// IDs and names of current canonical people only, for person pickers that
    /// search by name (video Faces review, Video details). No counts or portraits.
    /// </summary>
    private static async Task<IResult> GetPeopleNamesAsync(
        IReviewFaceRepository repository,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CatalogueReviewPerson> people = await repository.GetPeopleAsync(cancellationToken);
        return Results.Ok(people
            .Where(person => !string.IsNullOrWhiteSpace(person.DisplayName))
            .Select(person => new PersonNameResponse(person.Id.ToString(), person.DisplayName))
            .ToArray());
    }

    public sealed record PersonNameResponse(string Id, string DisplayName);

    private static async Task<IResult> GetPeopleAsync(
        IReviewFaceRepository repository,
        IFavoritePeopleRepository favoritePeopleRepository,
        IPersonSmartCollectionVisibilityRepository visibilityRepository,
        IPersonFeaturedFaceRepository featuredFaceRepository,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CatalogueReviewPerson> people = await repository.GetPeopleAsync(cancellationToken);
        IReadOnlySet<PersonId> favorites =
            await favoritePeopleRepository.GetFavoritePersonIdsAsync(cancellationToken);
        IReadOnlySet<PersonId> hiddenFromSmartCollections =
            await visibilityRepository.GetHiddenPersonIdsAsync(cancellationToken);
        IReadOnlyDictionary<PersonId, CataloguePersonRepresentativeFace> representatives =
            await featuredFaceRepository.ResolveAllAsync(cancellationToken);

        return Results.Ok(people
            .OrderByDescending(person => favorites.Contains(person.Id))
            .ThenBy(person => person.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(person => person.Id.ToString(), StringComparer.Ordinal)
            .Select(person =>
            {
                representatives.TryGetValue(person.Id, out CataloguePersonRepresentativeFace? representative);
                return ToResponse(
                    person,
                    favorites.Contains(person.Id),
                    hiddenFromSmartCollections.Contains(person.Id),
                    representative);
            })
            .ToArray());
    }

    private static async Task<IResult> CreatePersonAsync(
        CreatePersonRequest request,
        IReviewActionRepository repository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        try
        {
            ReviewPerson person = await repository.CreatePersonAsync(
                request.DisplayName,
                timeProvider.GetUtcNow(),
                cancellationToken);
            return Results.Created($"/api/review/people/{person.Id}", ToResponse(person));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    private static async Task<IResult> AssignAsync(
        string id,
        AssignFaceRequest request,
        IReviewActionRepository repository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryFaceOccurrenceId(id, out FaceOccurrenceId faceOccurrenceId) ||
            !TryPersonId(request.PersonId, out PersonId personId))
        {
            return BadRequest("The face occurrence or person identifier is invalid.");
        }

        try
        {
            ReviewAction action = await repository.AssignAsync(
                faceOccurrenceId,
                personId,
                request.Actor,
                timeProvider.GetUtcNow(),
                request.Note,
                cancellationToken);
            return Results.Ok(ToResponse(action));
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    private static Task<IResult> MarkUnknownAsync(
        string id,
        ReviewFaceActionRequest request,
        IReviewActionRepository repository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        RecordPersonlessDecisionAsync(
            id,
            request,
            repository.MarkUnknownAsync,
            timeProvider,
            cancellationToken);

    private static Task<IResult> RejectAsync(
        string id,
        ReviewFaceActionRequest request,
        IReviewActionRepository repository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        RecordPersonlessDecisionAsync(
            id,
            request,
            repository.RejectAsync,
            timeProvider,
            cancellationToken);

    private static async Task<IResult> RecordPersonlessDecisionAsync(
        string id,
        ReviewFaceActionRequest request,
        Func<FaceOccurrenceId, string, DateTimeOffset, string?, CancellationToken, Task<ReviewAction>> action,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryFaceOccurrenceId(id, out FaceOccurrenceId faceOccurrenceId))
        {
            return BadRequest("The face occurrence identifier is invalid.");
        }

        try
        {
            ReviewAction result = await action(
                faceOccurrenceId,
                request.Actor,
                timeProvider.GetUtcNow(),
                request.Note,
                cancellationToken);
            return Results.Ok(ToResponse(result));
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    private static async Task<IResult> UndoAsync(
        string id,
        ReviewFaceActionRequest request,
        IReviewActionRepository repository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryFaceOccurrenceId(id, out FaceOccurrenceId faceOccurrenceId))
        {
            return BadRequest("The face occurrence identifier is invalid.");
        }

        try
        {
            ReviewAction? action = await repository.UndoLatestAsync(
                faceOccurrenceId,
                request.Actor,
                timeProvider.GetUtcNow(),
                request.Note,
                cancellationToken);
            return action is null ? Results.NotFound() : Results.Ok(ToResponse(action));
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    private static ReviewFaceResponse ToResponse(
        CatalogueReviewFace face,
        ReviewFaceTargetResponse? target) =>
        ToResponseWithImageSize(face, imageSize: null, target);

    private static ReviewFaceResponse ToResponseWithImageSize(
        CatalogueReviewFace face,
        int? imageSize,
        ReviewFaceTargetResponse? target) => new(
        face.Id.ToString(),
        imageSize is int requestedSize
            ? $"/api/review/faces/{face.Id}/image?size={requestedSize}"
            : $"/api/review/faces/{face.Id}/image",
        face.PhotoName,
        face.Ordinal,
        face.Confidence,
        face.State,
        face.Person is null ? null : ToResponse(face.Person),
        face.CreatedAtUtc,
        TopSuggestion: null,
        TargetBox: target);

    private static ReviewPersonResponse ToResponse(
        CatalogueReviewPerson person,
        bool isFavorite = false,
        bool hiddenFromSmartCollections = false,
        CataloguePersonRepresentativeFace? representative = null) =>
        new(
            person.Id.ToString(),
            person.DisplayName,
            isFavorite,
            hiddenFromSmartCollections,
            representative?.FaceId.ToString(),
            representative is null
                ? null
                : $"/api/review/faces/{representative.FaceId}/image?size={GalleryImageSize}",
            representative?.IsExplicit ?? false);

    private static ReviewPersonResponse ToResponse(ReviewPerson person) =>
        new(person.Id.ToString(), person.DisplayName);

    private static ReviewActionResponse ToResponse(ReviewAction action) => new(
        action.Id,
        action.Kind,
        action.PersonId is PersonId personId && action.PersonDisplayName is string displayName
            ? new ReviewPersonResponse(personId.ToString(), displayName)
            : null,
        action.Actor,
        action.Note,
        action.CreatedAtUtc,
        action.ReversedAtUtc is not null,
        action.ReversesActionId);

    private static IResult BadRequest(string message) => Results.BadRequest(new { error = message });

    private static bool TryFaceOccurrenceId(string value, out FaceOccurrenceId id)
    {
        id = default;
        if (!Guid.TryParse(value, out Guid parsed) || parsed == Guid.Empty)
        {
            return false;
        }

        id = FaceOccurrenceId.From(parsed);
        return true;
    }

    private static bool TryPersonId(string value, out PersonId id)
    {
        id = default;
        if (!Guid.TryParse(value, out Guid parsed) || parsed == Guid.Empty)
        {
            return false;
        }

        id = PersonId.From(parsed);
        return true;
    }

    private static bool TryProcessingRunId(string? value, out ProcessingRunId? id)
    {
        id = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!Guid.TryParse(value, out Guid parsed) || parsed == Guid.Empty)
        {
            return false;
        }

        id = ProcessingRunId.From(parsed);
        return true;
    }

    private static bool TryModelRevision(
        string? modelId,
        string? modelHash,
        out ModelId? parsedModelId,
        out Sha256Digest? parsedModelHash)
    {
        parsedModelId = null;
        parsedModelHash = null;
        if (string.IsNullOrWhiteSpace(modelId) && string.IsNullOrWhiteSpace(modelHash))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(modelId) || string.IsNullOrWhiteSpace(modelHash))
        {
            return false;
        }

        try
        {
            parsedModelId = new ModelId(modelId);
            parsedModelHash = new Sha256Digest(modelHash);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
