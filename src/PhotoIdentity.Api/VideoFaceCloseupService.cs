using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

/// <summary>
/// Gets one face closeup: the saved one, cut from the original when its faces were found
/// (#1076), or else one cut now from the current, SHA-verified playable version (#1068). The
/// original is never opened, so online-only videos work too. Nothing is stored here: FFmpeg's
/// single frame lives in an owned scratch folder until the JPEG bytes are in memory.
/// </summary>
public sealed class VideoFaceCloseupService(
    PostgresCatalogueDatabase database, PostgresVideoPlaybackRepository playback,
    IConfiguration configuration)
{
    internal const string ScratchName = "photoidentity-frame-evidence-closeup";

    // The page asks for many closeups at once. They take turns here, before the source-row
    // lock, so a decision or playback waits for at most one closeup.
    internal SemaphoreSlim Turn { get; } = new(1, 1);

    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan ToolTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>JPEG bytes, or null when the video, face, playable version or tool is unavailable.</summary>
    public async Task<byte[]?> RenderAsync(
        AssetRevisionId revision, Guid observationId, CancellationToken token)
    {
        try
        {
            if (await new VideoFaceCloseupStore(database, VideoProcessingPaths.CacheRoot(configuration))
                    .ReadAsync(revision, observationId, token) is { } saved)
                return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException)
        {
            // An unreadable saved closeup is replaced by one from the playable version.
        }

        string? ffmpeg = VideoProcessingPaths.Tool(configuration, "FfmpegPath");
        string? ffmpegSha = VideoProcessingPaths.Tool(configuration, "FfmpegSha256");
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(ffmpeg) ||
            !VideoDerivativeArtifactPath.IsHash(ffmpegSha))
            return null;

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(RequestTimeout);
        bool hasTurn = false;
        try
        {
            await Turn.WaitAsync(deadline.Token);
            hasTurn = true;
            await using VideoPlaybackLease? lease = await playback.OpenCurrentAsync(
                revision, VideoProcessingPaths.CacheRoot(configuration), deadline.Token);
            if (lease is null ||
                await lease.ReadFaceAsync(observationId, deadline.Token) is not { } face)
                return null;

            ImageFrame? frame = null;
            // FFmpeg reads the verified file itself: the lease keeps it open and unwritable.
            VideoToolExecutionResult result = await new VideoToolProcessSupervisor().RunAsync(
                ffmpeg, ffmpegSha!, VideoArchiveProcessingService.PrepareOwnedScratch(ScratchName),
                workspace => VideoFaceNativeFrameProfile.BuildArguments(
                    lease.Stream.Name, workspace, new VideoFrameSample(face.TimestampMs, null),
                    face.DurationMs),
                new VideoToolExecutionBudget(
                    ToolTimeout, MaximumTemporaryBytes: 16L * 1024 * 1024, MaximumTemporaryEntries: 12,
                    InspectionInterval: TimeSpan.FromMilliseconds(50),
                    WindowsJobLimits: new WindowsVideoJobLimits(
                        MaximumJobMemoryMiB: 768, MaximumProcesses: 1, MaximumCpuPercent: 50)),
                afterSuccessfulExit: async (workspace, ct) =>
                    frame = await VideoFaceNativeFrameProfile.ReadValidatedFrameAsync(
                        Path.Combine(workspace, VideoFaceNativeFrameProfile.OutputName), ct),
                cancellationToken: deadline.Token);
            return result.ExitCode != 0 || frame is null ? null : VideoFaceCloseupRenderer.Render(
                frame, face.FrameWidth, face.FrameHeight,
                face.X, face.Y, face.Width, face.Height, deadline.Token).Bytes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The face closeup took too long.");
        }
        finally
        {
            if (hasTurn) Turn.Release();
        }
    }
}
