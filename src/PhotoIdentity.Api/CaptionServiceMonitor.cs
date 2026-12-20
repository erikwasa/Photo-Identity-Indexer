using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

public sealed record CaptionServiceHealth(
    CaptionServiceStatus Status,
    LocalPhotoCaptionModel? Model,
    DateTimeOffset CheckedAtUtc)
{
    public string Code => Status.Code();
    public bool IsReady => Status == CaptionServiceStatus.Ready && Model is not null;
}

/// <summary>
/// Checks the caption service (<c>/api/tags</c> + approved digest) before any photo or video
/// caption work is claimed. A cold start (the app scaled to zero) is waited for within a bound;
/// whatever the answer, nothing is recorded against a photo or video here. Photo and video
/// captions share the last answer, which Settings and Archive show.
/// </summary>
public sealed class CaptionServiceMonitor(
    LocalPhotoCaptionGenerator generator,
    PhotoCaptionGenerationConfiguration configuration,
    TimeProvider time)
{
    internal TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan ColdStartLimit { get; init; } = TimeSpan.FromMinutes(5);

    private CaptionServiceHealth? _last;

    /// <summary>The last answer, or null before the first check.</summary>
    public CaptionServiceHealth? Current => Volatile.Read(ref _last);

    public string CurrentCode => configuration.Endpoint is null
        ? CaptionServiceStatus.NotConfigured.Code()
        : Current?.Code ?? "caption-service-not-checked";

    public async Task<CaptionServiceHealth> CheckAsync(CancellationToken cancellationToken)
    {
        if (configuration.Endpoint is null)
            return Set(CaptionServiceStatus.NotConfigured, null);

        OllamaVisionCaptionClient client = generator.CreateClient();
        long started = time.GetTimestamp();
        while (true)
        {
            (CaptionServiceStatus status, LocalVisionModelDescriptor? model) =
                await client.CheckAsync(configuration.ApprovedModelSha256, cancellationToken);
            if (status != CaptionServiceStatus.Starting ||
                time.GetElapsedTime(started) + RetryInterval > ColdStartLimit)
            {
                return Set(status, status == CaptionServiceStatus.Ready && model is not null
                    ? new LocalPhotoCaptionModel(model.Name, model.Digest)
                    : null);
            }

            Set(CaptionServiceStatus.Starting, null);
            await Task.Delay(RetryInterval, time, cancellationToken);
        }
    }

    private CaptionServiceHealth Set(CaptionServiceStatus status, LocalPhotoCaptionModel? model)
    {
        CaptionServiceHealth health = new(status, model, time.GetUtcNow());
        Volatile.Write(ref _last, health);
        return health;
    }
}
