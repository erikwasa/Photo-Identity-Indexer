using System.Globalization;
using PhotoIdentity.Web;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Source-level contract for the simplified Archive page (#1030). Coverage is
/// edited only in Settings; the Archive page shows progress.
/// </summary>
public sealed class ArchivePageLayoutContractTests
{
    [Fact]
    public void Archive_page_has_no_coverage_form_tiles_or_batch_details()
    {
        string page = Page();

        foreach (string removed in new[]
        {
            "Folder to include", "Permanent archive root", "Add folder",
            "coverage-chip", "api/archive/include", "IncludeAsync",
            "archive-summary", "Current images", "Latest analysis batch", "run.RunId",
            "CenterFace", "governed",
        })
        {
            Assert.DoesNotContain(removed, page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Unconfigured_archive_links_to_settings_instead_of_a_form()
    {
        string page = Page();
        Assert.Contains("else if (!Status.Configured)", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"settings\">Settings → Archive coverage</a>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<input", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Folder_status_is_collapsed_by_default_with_summary_and_profile_inside()
    {
        string page = Page();
        int details = page.IndexOf("<details class=\"archive-folders\">", StringComparison.Ordinal);
        int summary = page.IndexOf("ArchiveStatusSummary.Format(", StringComparison.Ordinal);
        int summaryEnd = page.IndexOf("</summary>", StringComparison.Ordinal);
        int detector = page.IndexOf("<dt>Detector</dt>", StringComparison.Ordinal);
        int table = page.IndexOf("<th>Folder</th>", StringComparison.Ordinal);
        int close = page.IndexOf("</details>", StringComparison.Ordinal);

        Assert.True(details > 0, "Folder status must be a <details> section.");
        Assert.DoesNotContain("<details class=\"archive-folders\" open", page, StringComparison.Ordinal);
        Assert.True(summary > details && summary < summaryEnd, "Summary line belongs in the header.");
        Assert.True(detector > summaryEnd && detector < close, "Profile details belong inside Folder status.");
        Assert.True(table > summaryEnd && table < close, "Per-folder table shows only when expanded.");
        Assert.Contains("<dt>Profile</dt>", page[details..close], StringComparison.Ordinal);
        Assert.Contains("<dt>Embedder</dt>", page[details..close], StringComparison.Ordinal);
    }

    [Fact]
    public void Sync_advance_and_pause_stay_together()
    {
        string page = Page();
        int actions = page.IndexOf("class=\"archive-actions\"", StringComparison.Ordinal);
        int actionsEnd = page.IndexOf("<dl class=\"profile-details\">", actions, StringComparison.Ordinal);
        string strip = page[actions..actionsEnd];

        Assert.Contains("Sync included folders", strip, StringComparison.Ordinal);
        Assert.Contains("Advance archive", strip, StringComparison.Ordinal);
        Assert.Contains("Pause archive", strip, StringComparison.Ordinal);
        Assert.Contains("ArchiveProgressPoller.RunAsync(", page, StringComparison.Ordinal);
        Assert.Contains("Analysis coverage", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Videos_section_shows_queue_results_and_one_row_per_video_and_refreshes_with_polling()
    {
        string page = Page();
        int videos = page.IndexOf("<h2 id=\"archive-videos-heading\">Videos</h2>", StringComparison.Ordinal);
        int folders = page.IndexOf("<details class=\"archive-folders\">", StringComparison.Ordinal);
        Assert.True(videos > 0 && folders > videos, "Videos comes after advancement and before Folder status.");
        string section = page[videos..folders];

        foreach (string expected in new[]
        {
            "Pending", "Processing", "Completed", "Failed", "Cancelled", "Recovery needed",
            "DescribeResult(Videos.LastResult, Videos.OnlineOnlyLeft)", "DescribeEnrichment(Videos.Enrichment.State, Videos.Enrichment.Reason, Videos.Enrichment.RelativePath)",
            "Failed enrichment steps", "RetryEnrichmentAsync(failure.RevisionId, failure.Step)",
            "Video processing is off — turn it on in <a href=\"settings\">Settings</a>",
            "<h3>Recent videos</h3>", "<th>Relative path</th>", "@video.RelativePath",
            "$\"/videos/{video.RevisionId}\"", "DescribeStep(step.Step, step.State, step.Reason)",
            "DescribeJob(video.JobStatus, video.ProgressPercent, video.FailureCode)",
            "video.JobStatus is \"failed\" or \"cancelled\"", "RetryVideoAsync(video.JobId)",
        })
        {
            Assert.Contains(expected, section, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("JobId.ToString", section, StringComparison.Ordinal);

        Assert.Contains("api/video-processing/status", page, StringComparison.Ordinal);
        Assert.Contains("api/video-processing/jobs/{jobId:D}/retry", page, StringComparison.Ordinal);
    }

    [Fact]
    public void One_poll_loop_runs_until_the_page_is_left_and_reads_only_videos_without_archive_work()
    {
        string page = Page();
        int poll = page.IndexOf("private async Task PollOnceAsync", StringComparison.Ordinal);
        int archivePoll = page.IndexOf("private async Task PollArchiveStatusAsync", StringComparison.Ordinal);
        string pollOnce = page[poll..archivePoll];

        Assert.Equal(2, page.Split("ArchiveProgressPoller.RunAsync(").Length);
        Assert.Equal(2, page.Split("_ = PollProgressAsync();").Length);
        Assert.Contains("Polling.Cancel();", page[page.IndexOf("DisposeAsync()", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.Contains("if (pollArchive)", pollOnce, StringComparison.Ordinal);
        Assert.Contains("await FetchVideosAsync(cancellationToken);", pollOnce, StringComparison.Ordinal);
        foreach (string reset in new[] { "LoadItemsAsync", "api/archive", "Message =", "Loading =" })
        {
            Assert.DoesNotContain(reset, pollOnce, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Only_the_newest_items_request_may_change_the_table()
    {
        string page = Page();
        int load = page.IndexOf("private async Task LoadItemsAsync", StringComparison.Ordinal);
        string loadItems = page[load..page.IndexOf("private async Task SyncAsync", StringComparison.Ordinal)]
            .ReplaceLineEndings("\n");

        Assert.Contains("int request = ++LatestItemsRequest;", loadItems, StringComparison.Ordinal);
        Assert.Contains("if (request == LatestItemsRequest)\n            {\n                ItemPage = page;", loadItems, StringComparison.Ordinal);
        Assert.Contains("catch (Exception) when (request != LatestItemsRequest)", loadItems, StringComparison.Ordinal);
        Assert.Contains("if (request == LatestItemsRequest)\n            {\n                ItemLoading = false;", loadItems, StringComparison.Ordinal);
    }

    [Fact]
    public void Video_results_and_steps_are_described_in_plain_words()
    {
        Assert.Equal("No eligible video left", VideoProcessingStatusMessages.DescribeResult("no-eligible-video"));
        Assert.Equal("12 videos are left because they are online-only. Turn on \"Include online-only videos\" in Settings to process them",
            VideoProcessingStatusMessages.DescribeResult("online-only-left", 12));
        Assert.StartsWith("1 video is left because it is online-only.",
            VideoProcessingStatusMessages.DescribeResult("online-only-left", 1), StringComparison.Ordinal);
        Assert.Equal("Playable version: skipped (over the 256 MB size limit)",
            VideoProcessingStatusMessages.DescribeStep("playable", "skipped", "too-large"));
        Assert.Equal("Not run since the app started", VideoProcessingStatusMessages.DescribeResult("not-run"));
        Assert.Equal("Waiting for photo work to finish", VideoProcessingStatusMessages.DescribeResult("photos-first"));
        Assert.Equal("Waiting for faces: the face models are not installed",
            VideoProcessingStatusMessages.DescribeResult("video-faces-models-missing"));
        Assert.Equal("Faces step stopped (no local original)",
            VideoProcessingStatusMessages.DescribeResult("video-faces-no-local-original"));
        Assert.Equal("Found GPS in a video inspected earlier",
            VideoProcessingStatusMessages.DescribeResult("video-gps-found"));
        Assert.Equal("Checked a video for GPS: it has none",
            VideoProcessingStatusMessages.DescribeResult("video-gps-none"));
        Assert.Equal("Could not check a video for GPS",
            VideoProcessingStatusMessages.DescribeResult("video-gps-failed"));
        Assert.Equal("Saved sharper face closeups for a video",
            VideoProcessingStatusMessages.DescribeResult("video-closeups-saved"));
        Assert.Equal("Could not save sharper face closeups for a video",
            VideoProcessingStatusMessages.DescribeResult("video-closeups-failed"));
        Assert.Equal("Video io failure", VideoProcessingStatusMessages.DescribeResult("video-io-failure"));
        Assert.Equal("Working on 2024/clip.mp4",
            VideoProcessingStatusMessages.DescribeEnrichment("working", null, "2024/clip.mp4"));
        Assert.Equal("Waiting: photo analysis comes first",
            VideoProcessingStatusMessages.DescribeEnrichment("waiting", "photos-first", null));

        Assert.Equal("Playable version: skipped (online-only)",
            VideoProcessingStatusMessages.DescribeStep("playable", "skipped", "online-only"));
        Assert.Equal("Faces: failed (attempt-limit)",
            VideoProcessingStatusMessages.DescribeStep("faces", "failed", "attempt-limit"));
        Assert.Equal("Poster: failed (the playable version is damaged)",
            VideoProcessingStatusMessages.DescribeStep("poster", "failed", "playable-damaged"));
        Assert.Contains("FormatFailureReason(failure.Step, failure.FailureCode)", Page());
        Assert.Equal("Location: skipped (no GPS)",
            VideoProcessingStatusMessages.DescribeStep("location", "skipped", "no-gps"));
        Assert.Equal("Poster: not done", VideoProcessingStatusMessages.DescribeStep("poster", "not-done", null));
        Assert.Equal("Inspected: done", VideoProcessingStatusMessages.DescribeStep("inspected", "done", null));

        Assert.Equal("Processing · 40%", VideoProcessingStatusMessages.DescribeJob("running", 40, null));
        Assert.Equal("Failed (attempt-limit)", VideoProcessingStatusMessages.DescribeJob("failed", 0, "attempt-limit"));
    }

    [Fact]
    public void Summary_lists_non_zero_parts_and_combines_attention_states()
    {
        ArchiveFolderStatusResponse totals = Totals(
            current: 1234, onlineOnly: 12, unavailable: 1, availabilityError: 0,
            analysed: 1100, pending: 80, failed: 1, needsVerification: 1, unverified: 0);

        Assert.Equal(
            "1,234 photos · 1,100 analyzed · 80 pending · 12 online-only · 3 need attention",
            ArchiveStatusSummary.Format(totals, analysisReady: true, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Summary_counts_videos_next_to_photos()
    {
        ArchiveFolderStatusResponse totals = Totals(
            current: 1234, onlineOnly: 0, unavailable: 0, availabilityError: 0,
            analysed: 1150, pending: 140, failed: 0, needsVerification: 0, unverified: 0) with
        { CurrentVideos = 56 };

        Assert.Equal(
            "1,234 photos · 56 videos · 1,150 analyzed · 140 pending",
            ArchiveStatusSummary.Format(totals, analysisReady: true, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Items_drill_down_has_a_type_filter_and_opens_videos_on_their_details_page()
    {
        string page = Page();
        Assert.Contains("<p class=\"eyebrow\">Items</p>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Image drill-down", page, StringComparison.Ordinal);
        Assert.Contains("SupplyParameterFromQuery(Name = \"type\")", page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"video\">Videos</option>", page, StringComparison.Ordinal);
        Assert.Contains("$\"/videos/{item.RevisionId}\"", page, StringComparison.Ordinal);
        Assert.Contains("<th>Videos</th>", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Summary_leaves_out_zero_parts_and_analysis_counts_when_not_ready()
    {
        ArchiveFolderStatusResponse totals = Totals(
            current: 1, onlineOnly: 0, unavailable: 0, availabilityError: 0,
            analysed: 1, pending: 0, failed: 0, needsVerification: 0, unverified: 0);

        Assert.Equal("1 photo · 1 analyzed",
            ArchiveStatusSummary.Format(totals, analysisReady: true, CultureInfo.InvariantCulture));
        Assert.Equal("1 photo",
            ArchiveStatusSummary.Format(totals, analysisReady: false, CultureInfo.InvariantCulture));

        ArchiveFolderStatusResponse attention = totals with { UnverifiedSourceImages = 1 };
        Assert.Equal("1 photo · 1 analyzed · 1 needs attention",
            ArchiveStatusSummary.Format(attention, analysisReady: true, CultureInfo.InvariantCulture));
    }

    private static ArchiveFolderStatusResponse Totals(
        int current, int onlineOnly, int unavailable, int availabilityError,
        int analysed, int pending, int failed, int needsVerification, int unverified) =>
        new(string.Empty, current, current - onlineOnly, onlineOnly, 0, unavailable,
            availabilityError, analysed, pending, failed, needsVerification, unverified, 0);

    private static string Page() =>
        File.ReadAllText(Path.Combine(ResolveRepositoryRoot(),
            "src", "PhotoIdentity.Web", "Pages", "Archive.razor"));

    private static string ResolveRepositoryRoot()
    {
        foreach (string location in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? dir = new(Path.GetFullPath(location));
            for (int depth = 0; dir is not null && depth < 12; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PhotoIdentity.slnx")))
                    return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Photo Identity repository root missing.");
    }
}
