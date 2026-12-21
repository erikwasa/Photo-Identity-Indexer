using System.Net;
using System.Text.Json;
using PhotoIdentity.Web.Contracts;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Synthetic HTTP flow of the video Faces review page (#1060). No PostgreSQL,
/// no original, no model: a fake handler records each request the page makes.
/// </summary>
public sealed class VideoFaceReviewSessionTests
{
    private const string Revision = "11111111-1111-1111-1111-111111111111";
    private const string Person = "22222222-2222-2222-2222-222222222222";

    private static PersistedVideoFaceObservation Face(string id, string? decision = null,
        string? person = null) =>
        new(id, 0, 1000, 0, 1920, 1080, .2, .2, .05, .1, [],
            decision, person, person is null ? null : "Person A");

    private static PersistedVideoFaceBatch Batch(string batchId, params PersistedVideoFaceObservation[] faces) =>
        new(Revision, batchId, "p", "d", "s", "a", faces);

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public PersistedVideoFaceBatch Current { get; set; } = Batch("b1");
        public HttpStatusCode DecisionStatus { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            object? body = path switch
            {
                VideoFaceReviewSession.PeopleAddress =>
                    new[] { new VideoDetailsPersonPickerEntry(Person, "Person A") },
                _ when path.EndsWith("/decision", StringComparison.Ordinal) =>
                    DecisionStatus == HttpStatusCode.OK
                        ? new PersistedVideoFaceDecisionOutcome(true, "tagged") : null,
                _ when path.EndsWith("/face-review", StringComparison.Ordinal) => Current,
                _ => null
            };
            HttpStatusCode status = path.EndsWith("/decision", StringComparison.Ordinal)
                ? DecisionStatus : body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK;
            HttpResponseMessage response = new(status);
            if (body is not null)
                response.Content = new StringContent(
                    JsonSerializer.Serialize(body, JsonSerializerOptions.Web),
                    System.Text.Encoding.UTF8, "application/json");
            return Task.FromResult(response);
        }
    }

    private static async Task<(FakeApi Api, VideoFaceReviewSession Session)> OpenAsync(
        PersistedVideoFaceBatch batch)
    {
        FakeApi api = new() { Current = batch };
        VideoFaceReviewSession session = new(
            new HttpClient(api) { BaseAddress = new Uri("http://localhost/") }, Revision);
        Assert.True(await session.LoadBatchAsync());
        Assert.True(await session.LoadPeopleAsync());
        return (api, session);
    }

    [Fact]
    public async Task Decision_updates_only_that_face_opens_the_next_and_never_refetches_people()
    {
        PersistedVideoFaceObservation a = Face("a"), b = Face("b", "unknown"), c = Face("c");
        (FakeApi api, VideoFaceReviewSession session) = await OpenAsync(Batch("b1", a, b, c));
        Assert.Single(session.People);
        PersistedVideoFaceObservation shownB = session.Batch!.Observations[1];
        PersistedVideoFaceObservation shownC = session.Batch.Observations[2];
        api.Requests.Clear();
        // The server now also shows a change on another face; only "a" is merged.
        api.Current = Batch("b1", Face("a", "known", Person), Face("b"), c);

        VideoFaceDecisionResult result = await session.DecideAsync("a", "known", Person);

        Assert.True(result.Saved);
        Assert.Equal("tagged", result.Outcome?.Tag);
        Assert.DoesNotContain(api.Requests, r => r.Contains("/people", StringComparison.Ordinal));
        Assert.Equal(
            [$"POST /api/videos/{Revision}/face-review/a/decision", $"GET /api/videos/{Revision}/face-review"],
            api.Requests);
        Assert.Equal("known", session.Batch!.Observations[0].Decision);
        Assert.Equal(Person, session.Batch.Observations[0].ReviewedPersonId);
        Assert.Same(shownB, session.Batch.Observations[1]);
        Assert.Same(shownC, session.Batch.Observations[2]);
        Assert.Equal("c", result.NextFace?.Id); // "b" is reviewed on this page.
    }

    [Fact]
    public async Task Last_unreviewed_face_leaves_nothing_to_open()
    {
        (FakeApi api, VideoFaceReviewSession session) =
            await OpenAsync(Batch("b1", Face("a", "unknown"), Face("b")));
        api.Current = Batch("b1", Face("a", "unknown"), Face("b", "not-face"));

        VideoFaceDecisionResult result = await session.DecideAsync("b", "not-face", null);

        Assert.True(result.Saved);
        Assert.Null(result.NextFace);
    }

    [Fact]
    public void Next_unreviewed_wraps_round_and_skips_the_decided_face()
    {
        PersistedVideoFaceObservation[] faces = [Face("a"), Face("b", "unknown"), Face("c", "known", Person)];
        Assert.Equal("a", VideoFaceReviewSession.NextUnreviewed(faces, "c")?.Id);
        Assert.Equal("a", VideoFaceReviewSession.NextUnreviewed(faces, "b")?.Id);
        Assert.Null(VideoFaceReviewSession.NextUnreviewed(faces, "a"));
        Assert.Null(VideoFaceReviewSession.NextUnreviewed([], "a"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]   // merged person or changed video
    [InlineData(HttpStatusCode.NotFound)]   // stale revision or excluded video
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Refused_decision_closes_the_review_without_reloading(HttpStatusCode status)
    {
        (FakeApi api, VideoFaceReviewSession session) = await OpenAsync(Batch("b1", Face("a"), Face("b")));
        api.Requests.Clear();
        api.DecisionStatus = status;

        VideoFaceDecisionResult result = await session.DecideAsync("a", "unknown", null);

        Assert.False(result.Saved);
        Assert.Equal((int)status, result.RefusedStatus);
        Assert.Null(result.NextFace);
        Assert.Null(session.Batch);
        Assert.Single(api.Requests);
    }

    [Fact]
    public async Task Evidence_replaced_after_a_decision_closes_the_review()
    {
        (FakeApi api, VideoFaceReviewSession session) = await OpenAsync(Batch("b1", Face("a"), Face("b")));
        api.Current = Batch("b2", Face("a", "unknown"), Face("b"));

        VideoFaceDecisionResult result = await session.DecideAsync("a", "unknown", null);

        Assert.False(result.Saved);
        Assert.Null(result.RefusedStatus);
        Assert.Null(session.Batch);
    }
}
