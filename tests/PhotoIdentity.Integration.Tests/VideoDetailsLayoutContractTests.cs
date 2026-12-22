using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Source-level guard for the opt-in UI/API boundary. No source media,
/// recognition model, OneDrive, provider or catalogue is opened here.
/// </summary>
public sealed class VideoDetailsLayoutContractTests
{
    [Fact]
    public void Video_details_remain_explicit_and_distinct_from_photo_or_recognition()
    {
        string root = Root();
        string listing = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Web", "Pages", "Videos.razor"));
        string details = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Web", "Pages", "VideoDetails.razor"));
        string api = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Api", "VideoDetailsEndpoints.cs"));
        // The GPS lookup rules are shared with the background enrichment lane (#1033).
        string places = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Api", "VideoPlaceResolver.cs"));
        string repository = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Persistence.Postgres", "PostgresVideoDetailsRepository.cs"));
        string schema = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Persistence.Postgres", "PostgresCatalogueDatabase.VideoDetailsSchema.cs"));

        Assert.Contains("Video details &amp; people", listing);
        Assert.Contains("@page \"/videos/{RevisionId}\"", details);
        Assert.Contains("Manual presence means", details);
        Assert.Contains("Look up Place from GPS", details);
        Assert.Contains("Restore previous GPS Place", details);
        Assert.Contains("type=\"text\" inputmode=\"numeric\" maxlength=\"16\"", details);
        Assert.Contains("placeholder=\"YYYY-MM-DD HH:MM\"", details);
        Assert.Contains("VideoDetailsPresentation.TryParseLocalRecordingTime", details);
        Assert.Contains("VideoDetailsPresentation.Facts(Details)", details);
        Assert.Contains("VideoDetailsPresentation.MissingMedia(", details);
        Assert.Contains("VideoListFilter.ApiQuery(PlayableOnly, FacesToReviewOnly)", details);
        Assert.Contains("NavigateTo($\"/videos/{NextId}{FilterQuery}\")", details);
        Assert.DoesNotContain("Video library · catalogue only", details);
        // Save results belong to the edited panel, not the header a phone has scrolled away.
        Assert.DoesNotContain("video-details-notice", details[..details.IndexOf("</header>", StringComparison.Ordinal)]);
        foreach (string panel in new[] { "RecordingTime", "Place", "People" })
            Assert.Contains($"@EditResult(EditPanel.{panel})", details);
        // The only media the page loads: the poster and the playable version.
        Assert.Equal(2, details.Split("src=\"").Length - 1);
        Assert.Contains("src=\"@(Url + \"/play\")\"", details);
        Assert.Contains("src=\"@(Url + \"/poster\")\"", details);
        Assert.Contains("m.video_bitrate_bps", repository);
        Assert.Contains("m.audio_sample_rate_hz", repository);
        Assert.Contains("m.audio_channels", repository);
        Assert.DoesNotContain("type=\"datetime-local\"", details);
        Assert.Contains("TimeZoneInfo.Local", details);
        Assert.Contains("It does not detect a face", details);
        Assert.Contains("/api/videos/{revisionId}/resolve-place", api);
        Assert.Contains("/api/videos/{revisionId}/restore-gps-place", api);
        Assert.Contains("RestoreGpsPlaceAsync", repository);
        Assert.Contains("resolver.ResolveAsync", api);
        Assert.Contains("GetCachedAsync", places);
        Assert.Contains("ReverseGeocodeAsync", places);
        Assert.Contains("ManualPlaceOverride", places);
        Assert.Contains("CurrentVideoPredicate", repository);
        Assert.Contains("FOR UPDATE OF source", repository);
        Assert.Contains("source_copy_exclusions", repository);
        Assert.Contains("video_person_actions", repository);
        Assert.Contains("video_capture_date_actions", schema);
        Assert.Contains("video_place_actions", schema);
        Assert.Contains("trg_source_exclusion_purge_video_details", schema);
        Assert.DoesNotContain("face_occurrences", repository, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("identity_suggestions", repository, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ffmpeg", details, StringComparison.OrdinalIgnoreCase);
        // Comments may describe OneDrive as an explicitly excluded dependency.
        // Keep the boundary guard on implementation lines, not documentation.
        string implementation = string.Join('\n', repository.Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("OneDrive", implementation, StringComparison.OrdinalIgnoreCase);
    }

    private static string Root()
    {
        foreach (string initial in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? current = new(Path.GetFullPath(initial));
            for (int depth = 0; current is not null && depth < 12; depth++, current = current.Parent)
                if (File.Exists(Path.Combine(current.FullName, "PhotoIdentity.slnx")))
                    return current.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
