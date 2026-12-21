using System.Net;
using System.Net.Http.Json;

namespace PhotoIdentity.Web.Contracts;

/// <summary>
/// HTTP flow behind the video Faces review page (#1060). The people list is
/// loaded once per page visit from the light names-and-IDs source; a decision
/// reloads only the face batch and replaces only the decided face. Any refusal,
/// conflict or unexpected reload closes the batch so the page asks for a refresh.
/// </summary>
public sealed class VideoFaceReviewSession(HttpClient http, string revisionId)
{
    /// <summary>Names and IDs of current canonical people; shared with Video details.</summary>
    public const string PeopleAddress = "/api/review/people/names";

    public string RevisionId { get; } = revisionId;
    public string ApiUrl => $"/api/videos/{Uri.EscapeDataString(RevisionId)}/face-review";
    public PersistedVideoFaceBatch? Batch { get; private set; }
    public IReadOnlyList<VideoDetailsPersonPickerEntry> People { get; private set; } = [];
    public bool PeopleLoaded { get; private set; }

    /// <summary>Loads the current batch. False when none is published (404).</summary>
    public async Task<bool> LoadBatchAsync()
    {
        Batch = null;
        Batch = await FetchBatchAsync();
        return Batch is not null;
    }

    /// <summary>Loads the people list; returns false when it is unavailable.</summary>
    public async Task<bool> LoadPeopleAsync()
    {
        try
        {
            People = await http.GetFromJsonAsync<VideoDetailsPersonPickerEntry[]>(PeopleAddress) ?? [];
            PeopleLoaded = true;
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException)
        {
            People = [];
            PeopleLoaded = false;
        }
        return PeopleLoaded;
    }

    public async Task<VideoFaceDecisionResult> DecideAsync(
        string faceId, string decision, string? personId)
    {
        if (Batch is null) return VideoFaceDecisionResult.Refused(null);
        string address = ApiUrl + "/" + Uri.EscapeDataString(faceId) + "/decision";
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            address, new PersistedVideoFaceDecisionRequest(decision, personId));
        if (!response.IsSuccessStatusCode)
        {
            // Any stale revision, exclusion, merge or lost gate closes the
            // review until an explicit reload. Never keep actionable IDs.
            Batch = null;
            return VideoFaceDecisionResult.Refused((int)response.StatusCode);
        }
        PersistedVideoFaceDecisionOutcome? outcome =
            await response.Content.ReadFromJsonAsync<PersistedVideoFaceDecisionOutcome>();

        PersistedVideoFaceBatch current = Batch;
        PersistedVideoFaceBatch? reloaded = await FetchBatchAsync();
        PersistedVideoFaceObservation? updated = reloaded?.Observations
            .FirstOrDefault(face => face.Id == faceId);
        if (reloaded is null || updated is null || reloaded.BatchId != current.BatchId)
        {
            // The evidence changed underneath the page: do not merge it.
            Batch = null;
            return VideoFaceDecisionResult.Refused(null);
        }
        Batch = current with
        {
            Observations = current.Observations
                .Select(face => face.Id == faceId ? updated : face).ToArray()
        };
        return new(true, null, outcome, NextUnreviewed(Batch.Observations, faceId));
    }

    /// <summary>The first unreviewed face after <paramref name="afterId"/>, wrapping round.</summary>
    public static PersistedVideoFaceObservation? NextUnreviewed(
        IReadOnlyList<PersistedVideoFaceObservation> observations, string afterId)
    {
        int start = observations.ToList().FindIndex(face => face.Id == afterId);
        for (int step = 1; step <= observations.Count; step++)
        {
            PersistedVideoFaceObservation face = observations[(start + step + observations.Count) % observations.Count];
            if (face.Id != afterId && !VideoFaceReviewPresentation.IsReviewed(face)) return face;
        }
        return null;
    }

    private async Task<PersistedVideoFaceBatch?> FetchBatchAsync()
    {
        using HttpResponseMessage response = await http.GetAsync(ApiUrl);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        PersistedVideoFaceBatch? current =
            await response.Content.ReadFromJsonAsync<PersistedVideoFaceBatch>();
        if (current is null ||
            !string.Equals(current.RevisionId, RevisionId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Video-face review returned a different revision.");
        return current;
    }
}

/// <summary>Saved with the next face to open, or refused (HTTP status when the save itself failed).</summary>
public sealed record VideoFaceDecisionResult(
    bool Saved, int? RefusedStatus, PersistedVideoFaceDecisionOutcome? Outcome,
    PersistedVideoFaceObservation? NextFace)
{
    public static VideoFaceDecisionResult Refused(int? status) => new(false, status, null, null);
}
