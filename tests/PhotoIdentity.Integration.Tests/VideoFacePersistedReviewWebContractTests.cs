using PhotoIdentity.Web.Contracts;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Synthetic, no-PostgreSQL contract checks. Does not fetch any original or
/// invoke an inference model. The repository's existing disposable PG tests
/// separately exercise revision locks and human-review persistence.
/// </summary>
public sealed class VideoFacePersistedReviewWebContractTests
{
    private static PersistedVideoFaceObservation Face(string id, string? decision = null,
        string? person = null) =>
        new(id, 0, 1000, 0, 1920, 1080, .2, .2, .05, .1, [],
            decision, person, person is null ? null : "Current Person");

    [Fact]
    public void Presence_first_summary_deduplicates_people_and_hides_only_reviewed_faces()
    {
        PersistedVideoFaceObservation[] observations =
        [
            Face("a", "known", "PERSON-ONE"),
            Face("b", "known", "person-one"),
            Face("c", "unknown"),
            Face("d", "not-face"),
            Face("e", "cannot-tell"),
            Face("f", "clear"),
            Face("g")
        ];
        Assert.Equal(1, VideoFaceReviewPresentation.DistinctConfirmedPeople(observations));
        Assert.Equal(2, VideoFaceReviewPresentation.Visible(observations, false).Count);
        Assert.Equal(7, VideoFaceReviewPresentation.Visible(observations, true).Count);
        Assert.False(VideoFaceReviewPresentation.IsReviewed(Face("x", "clear")));
        Assert.True(VideoFaceReviewPresentation.IsReviewed(Face("x", "cannot-tell")));
        Assert.Empty(VideoFaceReviewPresentation.Visible([], false));
        Assert.Equal(0, VideoFaceReviewPresentation.DistinctConfirmedPeople([]));
        Assert.Equal("0:01.000", VideoFaceReviewPresentation.Moment(1000));
    }

    [Fact]
    public void Moment_format_is_stable_across_cultures_and_clamped()
    {
        System.Globalization.CultureInfo original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fi-FI");
            Assert.Equal("0:01.000", VideoFaceReviewPresentation.Moment(1000));
            Assert.Equal("1:02:03.004", VideoFaceReviewPresentation.Moment(3_723_004));
            Assert.Equal("0:00.000", VideoFaceReviewPresentation.Moment(-5));
            Assert.Equal("0:00:00.000", VideoFaceReviewPresentation.Moment(long.MaxValue));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void App_review_is_revision_bound_and_never_automatically_assigns_people()
    {
        string root = Root();
        string page = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Web",
            "Pages", "VideoFacePersistedReview.razor"));
        string details = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Web",
            "Pages", "VideoDetails.razor"));
        string api = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Api",
            "VideoFaceReviewEndpoints.cs"));
        string seek = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Web",
            "wwwroot", "js", "video-face-persisted-review.js"));

        Assert.Contains("@page \"/videos/{RevisionId}/faces\"", page);
        Assert.Contains("/face-review", page);
        Assert.Contains("VideoFaceReviewSession", page);
        Assert.DoesNotContain("/api/review/people/maintenance", page);
        Assert.Contains("VideoFaceReviewSession.PeopleAddress", details);
        Assert.DoesNotContain("/api/review/people/maintenance", details);
        Assert.Contains("VisualConfirmed", page);
        Assert.Contains("FrameReady", page);
        Assert.Contains("ShowReviewed = false", page);
        Assert.Contains("DistinctConfirmedPeople", page);
        Assert.Contains("/play", page);
        Assert.Contains("preload=\"none\"", page);
        Assert.Contains("FaceReviewAvailable", details);
        Assert.Contains("PhotoIdentity:VideoLibraryEnabled", api);
        Assert.DoesNotContain("PhotoIdentity:VideoFaceReviewEnabled", api);
        Assert.Contains("NoStore(context)", api);
        Assert.DoesNotContain("PublishAsync", page);
        Assert.DoesNotContain("video_person_actions", page);
        Assert.DoesNotContain("localStorage", seek);
        Assert.DoesNotContain("canvas", seek, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fetch(", seek, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Page_uses_plain_wording_and_shows_only_the_moment_on_each_card()
    {
        string page = File.ReadAllText(Path.Combine(Root(), "src", "PhotoIdentity.Web",
            "Pages", "VideoFacePersistedReview.razor"));

        // #1056: plain words, no WI-0155 jargon, no detector geometry.
        Assert.Contains("<h1>Faces in this video</h1>", page);
        Assert.Contains("Faces found in sampled moments of the video. Confirm who each one is.", page);
        Assert.Contains("\"Show face\"", page);
        Assert.Contains("I can see this face clearly", page);
        Assert.Contains("Face close-up isn't available; use the video below.", page);
        Assert.Contains("Face at @VideoFaceReviewPresentation.Moment(face.TimestampMs)", page);
        foreach (string old in new[] { "revision-bound", "opt-in", "whole-video coverage",
                     "bounded sampled frames", "Native crop unavailable", "I inspected",
                     "Detector box", "native frame", "FrameOrdinal", "FaceOrdinal" })
            Assert.DoesNotContain(old, page);
    }

    private static string Root()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? directory = new(Path.GetFullPath(start));
            for (int depth = 0; directory is not null && depth < 12;
                 depth++, directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "PhotoIdentity.slnx")))
                    return directory.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
