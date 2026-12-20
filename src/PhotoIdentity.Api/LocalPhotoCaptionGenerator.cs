using PhotoIdentity.Captioning;
using PhotoIdentity.Imaging.OpenCv;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

/// <param name="Endpoint">The Azure caption service (ADR-0015); null when not configured,
/// and then nothing is ever sent.</param>
public sealed record PhotoCaptionGenerationConfiguration(
    CaptionServiceEndpoint? Endpoint,
    string Model,
    int ContextTokens,
    int TimeoutSeconds,
    string? ApprovedModelSha256 = null)
{
    public const string GenerationVersion = "wi-0128-photo-caption-v3";
    public const string SentenceAwareGenerationVersion = "wi-0128-photo-caption-v2";
    public const string LegacyGenerationVersion = "wi-0128-photo-caption-v1";
    public const string ImageMode = "thumbnail-480x320";
    public const string DefaultModel = "qwen2.5vl:3b";
    public const int DefaultContextTokens = 1024;
    public const int DefaultTimeoutSeconds = 600;
}

public sealed record LocalPhotoCaptionModel(
    string Name,
    string Digest);

public sealed record LocalPhotoCaption(
    string Content,
    string Model,
    string ModelDigest,
    string PromptVersion,
    double ClientMilliseconds);

/// <summary>Sends one 480×320 thumbnail of the review proxy and the prompt to the caption service.</summary>
public sealed class LocalPhotoCaptionGenerator(
    IHttpClientFactory httpClientFactory,
    OpenCvThumbnailRenderer thumbnailRenderer,
    PhotoCaptionGenerationConfiguration configuration)
{
    public const string HttpClientName = "CaptionService";

    internal OllamaVisionCaptionClient CreateClient() => new(
        httpClientFactory.CreateClient(HttpClientName),
        configuration.Endpoint
            ?? throw new InvalidOperationException("The caption service is not configured."),
        configuration.Model,
        configuration.ContextTokens);

    public async Task<LocalPhotoCaption> GenerateAsync(
        string proxyPath,
        string language,
        LocalPhotoCaptionModel model,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proxyPath);
        ArgumentNullException.ThrowIfNull(model);
        string normalizedLanguage = PhotoCaptionLanguages.Normalize(language);
        // The digest was checked against the live service just before this item.
        if (configuration.ApprovedModelSha256 is { } expected &&
            !string.Equals(model.Digest, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The caption model digest differs from the operator-approved model. No caption request was sent.");
        }

        EncodedThumbnail thumbnail =
            await thumbnailRenderer.RenderAsync(proxyPath, cancellationToken)
            ?? throw new InvalidDataException(
                "The review proxy could not be rendered as a caption thumbnail.");

        LocalVisionCaptionResult result = await CreateClient().CaptionAsync(
            thumbnail.Content,
            PhotoCaptionPrompt.TextFor(normalizedLanguage),
            keepAlive: "30m",
            cancellationToken);
        return new LocalPhotoCaption(
            result.Content,
            model.Name,
            model.Digest,
            PhotoCaptionPrompt.VersionFor(normalizedLanguage),
            result.ClientMilliseconds);
    }
}
