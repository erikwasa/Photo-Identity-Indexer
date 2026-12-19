using System.Text.Json;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Cli;

/// <summary>
/// Operator-only, local scratch cleanup. No DB, original path, model, cloud,
/// source media, video jobs or frame evidence can be opened by this command.
/// </summary>
public sealed record VideoFrameScratchRecoveryOptions(
    string ScratchRoot, bool Apply = false, bool AcknowledgeDeletion = false,
    int MinimumAgeHours = 24)
{
    public static VideoFrameScratchRecoveryOptions Parse(string[] args)
    {
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        bool apply = false, acknowledgement = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--apply" && !apply)
            {
                apply = true;
                continue;
            }
            if (args[i] == "--acknowledge-private-scratch-deletion" && !acknowledgement)
            {
                acknowledgement = true;
                continue;
            }
            if (args[i] is not ("--scratch-root" or "--minimum-age-hours") ||
                i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !fields.TryAdd(args[i], args[++i]))
                throw new ArgumentException("Unknown or repeated scratch recovery option.");
        }
        if (!fields.TryGetValue("--scratch-root", out string? root) ||
            string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
            (OperatingSystem.IsWindows() && root.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new ArgumentException("An existing local absolute frame scratch root is required.");
        int hours = 24;
        if (fields.TryGetValue("--minimum-age-hours", out string? value) &&
            (!int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out hours) ||
             hours is < 6 or > 720))
            throw new ArgumentException("Scratch recovery age must be between 6 and 720 hours.");
        if (acknowledgement && !apply)
            throw new ArgumentException("Deletion acknowledgment is valid only with --apply.");
        if (apply && !acknowledgement)
            throw new ArgumentException("Private scratch deletion requires explicit acknowledgment.");
        return new(Path.GetFullPath(root), apply, acknowledgement, hours);
    }
}

public static class VideoFrameScratchRecoveryCommandRunner
{
    public static int Run(VideoFrameScratchRecoveryOptions options, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        if (options.Apply && !options.AcknowledgeDeletion)
            throw new ArgumentException("Private scratch deletion requires explicit acknowledgment.");
        VideoFrameScratchRecoveryResult report;
        try
        {
            report = VideoFrameScratchRecovery.InspectAndRecover(
                options.ScratchRoot, options.Apply,
                DateTimeOffset.UtcNow, options.MinimumAgeHours);
        }
        catch (Exception error) when (error is IOException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            // Native filesystem exceptions can include private directory or
            // scratch-file names; never echo those from a CLI failure.
            throw new InvalidOperationException(
                "Owned frame scratch recovery was refused or could not be completed safely.");
        }
        output.WriteLine(JsonSerializer.Serialize(new
        {
            protocol = "wi0190-frame-scratch-recovery-v1",
            dryRun = !options.Apply,
            rootMarkerVerified = true,
            minimumAgeHours = options.MinimumAgeHours,
            report,
            originalsOpened = false,
            oneDriveHydrationRequested = false,
            captionsReturned = false,
            embeddingsReturned = false,
            videoJobsEnqueued = false,
            schemaChanged = false,
            databaseOpened = false,
            azureInvoked = false,
            activeWorkspacesDeleted = false
        }, CliJsonOptions.CamelCase));
        return report.Blocked ? 1 : 0;
    }
}
