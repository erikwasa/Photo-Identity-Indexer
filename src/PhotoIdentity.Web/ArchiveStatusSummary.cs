namespace PhotoIdentity.Web;

/// <summary>One-line summary shown in the Archive page's Folder status header.</summary>
public static class ArchiveStatusSummary
{
    public static string Format(ArchiveFolderStatusResponse totals, bool analysisReady, IFormatProvider culture)
    {
        ArgumentNullException.ThrowIfNull(totals);

        int needAttention = totals.NeedsSourceVerificationImages
            + totals.UnverifiedSourceImages
            + totals.AvailabilityErrorImages
            + totals.UnavailableImages
            + (analysisReady ? totals.FailedImages : 0);

        List<string> parts = [Part(totals.CurrentImages, "photo", "photos", culture)];
        if (totals.CurrentVideos > 0)
        {
            parts.Add(Part(totals.CurrentVideos, "video", "videos", culture));
        }
        if (analysisReady)
        {
            AddIfPositive(parts, totals.AnalysedImages, "analyzed", culture);
            AddIfPositive(parts, totals.PendingImages, "pending", culture);
        }
        AddIfPositive(parts, totals.OnlineOnlyImages, "online-only", culture);
        if (needAttention > 0)
        {
            parts.Add(Part(needAttention, "needs attention", "need attention", culture));
        }

        return string.Join(" · ", parts);
    }

    private static void AddIfPositive(List<string> parts, int value, string label, IFormatProvider culture)
    {
        if (value > 0)
        {
            parts.Add(Part(value, label, label, culture));
        }
    }

    private static string Part(int value, string singular, string plural, IFormatProvider culture) =>
        string.Create(culture, $"{value:N0} {(value == 1 ? singular : plural)}");
}
