using PhotoIdentity.Web.Contracts;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Fast, source-only safety contracts. No live server, database, video,
/// model execution, FFmpeg, original pixels or private identity changes.
/// </summary>
public sealed class VideoFacePresenceReviewContractTests
{
    [Fact]
    public void Presence_is_absent_until_a_face_is_confirmed_in_browser_contract()
    {
        var face = new PersistedVideoFaceObservation(
            Guid.NewGuid().ToString("D"), 0, 4000, 0, 1600, 900,
            .2, .1, .05, .1, [], "known", Guid.NewGuid().ToString("D"), "Test person");
        var batch = new PersistedVideoFaceBatch(
            Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
            "test", "test", "test", "test", [face]);
        Assert.Null(face.Presence);
        Assert.Equal(1, VideoFaceReviewPresentation.DistinctConfirmedPeople(batch.Observations));
    }

    [Fact]
    public void Confirming_tags_the_video_with_no_separate_presence_path()
    {
        string root = Root();
        string api = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Api",
            "VideoFaceReviewEndpoints.cs"));
        string reviewRepo = File.ReadAllText(Path.Combine(root,
            "src", "PhotoIdentity.Persistence.Postgres",
            "PostgresVideoFaceReviewRepository.cs"));
        string migration = File.ReadAllText(Path.Combine(root,
            "src", "PhotoIdentity.Persistence.Postgres",
            "PostgresCatalogueDatabase.VideoFacePresenceSchema.cs"));
        string ui = File.ReadAllText(Path.Combine(root, "src",
            "PhotoIdentity.Web", "Pages", "VideoFacePersistedReview.razor"));

        // #1055: no setting, approval, second button or presence route.
        Assert.False(File.Exists(Path.Combine(root, "src", "PhotoIdentity.Persistence.Postgres",
            "PostgresVideoFacePresenceRepository.cs")));
        Assert.DoesNotContain("VideoFacePresencePromotionEnabled", api);
        Assert.DoesNotContain("/presence", api);
        Assert.DoesNotContain("ExplicitlyApproved", api);
        Assert.DoesNotContain("I explicitly approve", ui);
        Assert.DoesNotContain("Add confirmed person to video", ui);
        Assert.DoesNotContain("Undo this face-based presence", ui);
        Assert.Contains("is now tagged on this video", ui);
        Assert.Contains("was already tagged on this video", ui);
        Assert.Contains("Show already reviewed faces", ui);
        Assert.Contains("NoStore(context)", api);

        // Tagging stays human-confirmed, attested and source-locked.
        Assert.Contains("job.status='succeeded'", reviewRepo);
        Assert.Contains("job.derivative_kind=@kind", reviewRepo);
        Assert.Contains("source_copy_exclusions", reviewRepo);
        Assert.Contains("FOR UPDATE OF s", reviewRepo);
        Assert.Contains("FOR UPDATE OF asset", reviewRepo);
        Assert.Contains("FOR UPDATE OF f", reviewRepo);
        Assert.Contains("video_face_presence_actions", migration);
        Assert.Contains("ON DELETE CASCADE", migration);
        Assert.DoesNotContain("photo_person_actions", reviewRepo);
        Assert.DoesNotContain("FaceEmbedder", reviewRepo);
        Assert.DoesNotContain("YuNetFaceDetector", reviewRepo);
        Assert.DoesNotContain("OneDriveVideoLocalStager", reviewRepo);
    }
    private static string Root()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? cursor = new(Path.GetFullPath(start));
            for (int depth = 0; cursor is not null && depth < 12; depth++, cursor = cursor.Parent)
                if (File.Exists(Path.Combine(cursor.FullName, "PhotoIdentity.slnx")))
                    return cursor.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
