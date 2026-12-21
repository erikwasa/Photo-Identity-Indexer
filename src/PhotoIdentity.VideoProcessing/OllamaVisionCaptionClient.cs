using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoIdentity.VideoProcessing;

public sealed record LocalVisionModelDescriptor(
    string Name,
    string Digest,
    long SizeBytes,
    string? Family,
    string? ParameterSize,
    string? QuantizationLevel);

public sealed record LocalVisionCaptionResult(
    string Content,
    double ClientMilliseconds,
    double ServerMilliseconds,
    int PromptTokenCount,
    int GeneratedTokenCount);

/// <summary>
/// The caption service: our operator-controlled Azure Container App (ADR-0015). HTTPS only,
/// a bare origin without credentials. The optional token is sent as a bearer header and is
/// never part of ToString, logs or error messages.
/// </summary>
public sealed record CaptionServiceEndpoint(Uri Origin, string? Token)
{
    public const string UrlSetting = "PhotoIdentity:CaptionEnrichment:ServiceUrl";
    public const string TokenSetting = "PhotoIdentity:CaptionEnrichment:ServiceToken";
    public const string TokenEnvironmentVariable = "PhotoIdentity__CaptionEnrichment__ServiceToken";

    public static CaptionServiceEndpoint Parse(string url, string? token)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length > 0 ||
            origin.AbsolutePath != "/" || origin.Query.Length > 0 || origin.Fragment.Length > 0)
            throw new ArgumentException(
                "The caption service must be a credential-free HTTPS origin such as https://caption.example/.");
        token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        if (token is not null && token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("The caption service token contains invalid characters.");
        return new(origin, token);
    }

    public override string ToString() => Origin.AbsoluteUri;
}

public enum CaptionServiceStatus
{
    Ready,
    NotConfigured,
    Unreachable,
    Unauthorized,
    ModelMismatch,
    Starting,
}

public static class CaptionServiceStatusCodes
{
    public static string Code(this CaptionServiceStatus status) => status switch
    {
        CaptionServiceStatus.Ready => "caption-service-ready",
        CaptionServiceStatus.NotConfigured => "caption-service-not-configured",
        CaptionServiceStatus.Unauthorized => "caption-service-unauthorized",
        CaptionServiceStatus.ModelMismatch => "caption-model-mismatch",
        CaptionServiceStatus.Starting => "caption-service-starting",
        _ => "caption-service-unreachable",
    };
}

public sealed class OllamaVisionCaptionClient
{
    public const string PromptVersion = "wi-0128-neutral-visible-caption-v1";

    // #1052: one still of a video. Factual and visible only: what came before or after the
    // frame is never guessed; the combine step below puts the stills in order.
    public const string VideoFramePromptVersion = "video-frame-visible-v2";
    internal const string VideoFrameCaptionPrompt =
        "Describe what is directly visible in this single frame from a private video. " +
        "Write one short factual sentence of at most 20 words about the visible people, what they are doing, " +
        "the objects and the setting. " +
        "Do not identify any person or guess names, age, emotion, relationship, occasion, date or exact location. " +
        "Do not guess what happened before or after this frame, and do not mention sound or speech. " +
        "If something is uncertain, omit it. Return only the sentence.";

    // #1052: text only, no images. Combines the frame captions, in time order, into one description.
    public const string VideoCombinePromptVersion = "video-story-combine-v1";
    public const string VideoCombinePrompt =
        "Below are captions of stills from one private video, in time order, each with its time in the video. " +
        "Write one short paragraph of at most 120 words that describes what happens in the video, in the order it happens. " +
        "Merge captions that repeat the same scene. " +
        "Mention only people, actions, objects and settings that appear in the captions. " +
        "Do not add events, names, relationships, emotions, sounds or occasions that are not in them. " +
        "Do not mention captions, stills or times. Return only the paragraph.";

    // Video token limits, separate from photo captions (ADR-0013). A frame caption is at most
    // VideoFrameOutputTokens, so the combine request for the cap's worth of captions
    // (24 × (80 + time) ≈ 2.1k tokens) plus prompt and output fits VideoCombineContextTokens.
    public const int VideoFrameContextTokens = 2048;
    public const int VideoFrameOutputTokens = 80;
    public const int VideoCombineContextTokens = 3072;
    public const int VideoCombineOutputTokens = 220;
    public const int MaximumCombinedFrames = 24;

    public const string DefaultModel = "qwen2.5vl:3b";
    /// <summary>One health probe; a cold start is retried by the caller within its own bound.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    internal const string CaptionPrompt =
        "Caption this private family photo for a local evaluation. " +
        "Write exactly one short neutral sentence of at most 20 words describing only directly visible people, objects, setting, and actions. " +
        "Do not identify or guess any person's name, relationship, age, occupation, nationality, or emotion. " +
        "Do not name or infer exact locations, dates, years, holidays, events, ceremonies, celebrations, or occasions. " +
        "Do not infer an event type such as wedding, birthday, concert, party, graduation, or festival. " +
        "If something is uncertain, omit it. Return only the sentence.";

    private readonly HttpClient _httpClient;
    private readonly CaptionServiceEndpoint _endpoint;
    private readonly string _model;
    private readonly int _contextTokens;

    public OllamaVisionCaptionClient(
        HttpClient httpClient,
        CaptionServiceEndpoint endpoint,
        string model,
        int contextTokens = 4096)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (contextTokens is < 256 or > 32768)
        {
            throw new ArgumentOutOfRangeException(
                nameof(contextTokens),
                "Ollama context tokens must be between 256 and 32768.");
        }
        // Parse again so a hand-built endpoint cannot bypass the HTTPS-origin rule.
        _endpoint = CaptionServiceEndpoint.Parse(endpoint.Origin.AbsoluteUri, endpoint.Token);
        _httpClient = httpClient;
        _model = model.Trim();
        _contextTokens = contextTokens;
    }

    /// <summary>
    /// One probe of <c>/api/tags</c> and the model digest. Nothing is sent but the request
    /// itself; the token never appears in the result.
    /// </summary>
    public async Task<(CaptionServiceStatus Status, LocalVisionModelDescriptor? Model)> CheckAsync(
        string? approvedDigest, CancellationToken cancellationToken)
    {
        using CancellationTokenSource probe =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(ProbeTimeout);
        HttpResponseMessage response;
        string payload;
        try
        {
            response = await SendAsync(HttpMethod.Get, "api/tags", null, probe.Token);
            payload = await response.Content.ReadAsStringAsync(probe.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A replica scaled to zero holds the request while it starts.
            return (CaptionServiceStatus.Starting, null);
        }
        catch (HttpRequestException)
        {
            return (CaptionServiceStatus.Unreachable, null);
        }

        using (response)
        {
            switch ((int)response.StatusCode)
            {
                case 401 or 403:
                    return (CaptionServiceStatus.Unauthorized, null);
                case 502 or 503 or 504:
                    return (CaptionServiceStatus.Starting, null);
                case < 200 or > 299:
                    return (CaptionServiceStatus.Unreachable, null);
            }
        }

        LocalVisionModelDescriptor model;
        try
        {
            model = ReadModel(payload);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return (CaptionServiceStatus.Unreachable, null);
        }
        catch (InvalidOperationException)
        {
            return (CaptionServiceStatus.ModelMismatch, null);
        }

        return approvedDigest is not null &&
               !string.Equals(model.Digest, approvedDigest, StringComparison.OrdinalIgnoreCase)
            ? (CaptionServiceStatus.ModelMismatch, model)
            : (CaptionServiceStatus.Ready, model);
    }

    public async Task<LocalVisionModelDescriptor> GetInstalledModelAsync(
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response =
            await SendAsync(HttpMethod.Get, "api/tags", null, cancellationToken);
        string payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Caption service model inventory failed with HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
        }

        return ReadModel(payload);
    }

    private LocalVisionModelDescriptor ReadModel(string payload)
    {
        OllamaTagsResponse tags = JsonSerializer.Deserialize<OllamaTagsResponse>(
            payload,
            SerializerOptions)
            ?? throw new InvalidDataException(
                "Caption service model inventory response was empty.");

        OllamaModelInfo? model = (tags.Models ?? []).FirstOrDefault(candidate =>
            string.Equals(candidate.Name, _model, StringComparison.Ordinal) ||
            string.Equals(candidate.Model, _model, StringComparison.Ordinal));
        if (model is null)
        {
            throw new InvalidOperationException(
                $"Caption model '{_model}' is not installed on the caption service.");
        }

        string digest = NormalizeDigest(model.Digest);
        return new(
            model.Name ?? model.Model ?? _model,
            digest,
            model.Size,
            model.Details?.Family,
            model.Details?.ParameterSize,
            model.Details?.QuantizationLevel);
    }

    public Task<LocalVisionCaptionResult> CaptionAsync(
        ReadOnlyMemory<byte> imageBytes,
        CancellationToken cancellationToken, bool sampledVideoFrame = false) =>
        sampledVideoFrame
            ? ChatAsync(VideoFrameCaptionPrompt, imageBytes, null,
                VideoFrameContextTokens, VideoFrameOutputTokens, 500, cancellationToken)
            : CaptionAsync(imageBytes, CaptionPrompt, keepAlive: null, cancellationToken);

    /// <summary>Sends one image and the prompt. Nothing else leaves the machine.</summary>
    public Task<LocalVisionCaptionResult> CaptionAsync(
        ReadOnlyMemory<byte> imageBytes,
        string prompt,
        string? keepAlive,
        CancellationToken cancellationToken)
    {
        if (imageBytes.IsEmpty)
        {
            throw new ArgumentException(
                "Caption input image bytes cannot be empty.",
                nameof(imageBytes));
        }
        return ChatAsync(prompt, imageBytes, keepAlive, _contextTokens, 80, 500, cancellationToken);
    }

    /// <summary>
    /// #1052 text-only request: the frame captions of one video, in time order with their times,
    /// combined into one short description. No image is sent.
    /// </summary>
    public async Task<LocalVisionCaptionResult> CombineVideoCaptionsAsync(
        IReadOnlyList<(long TimestampMilliseconds, string Caption)> frames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count is < 1 or > MaximumCombinedFrames)
            throw new ArgumentException("Combine needs 1 to 24 frame captions.", nameof(frames));
        var text = new System.Text.StringBuilder(VideoCombinePrompt).Append("\n\nCaptions:");
        long previous = -1;
        foreach ((long time, string caption) in frames)
        {
            if (time <= previous || string.IsNullOrWhiteSpace(caption))
                throw new ArgumentException("Frame captions must be in time order.", nameof(frames));
            previous = time;
            text.Append('\n').Append(FormatTime(time)).Append(' ').Append(caption.Trim());
        }
        LocalVisionCaptionResult result = await ChatAsync(text.ToString(), ReadOnlyMemory<byte>.Empty,
            null, VideoCombineContextTokens, VideoCombineOutputTokens, 1200, cancellationToken);
        // One paragraph: line breaks and repeated spaces become single spaces.
        return result with
        {
            Content = string.Join(' ', result.Content.Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        };
    }

    internal static string FormatTime(long milliseconds)
    {
        long seconds = milliseconds / 1000;
        return $"[{seconds / 60}:{seconds % 60:00}]";
    }

    private async Task<LocalVisionCaptionResult> ChatAsync(
        string prompt, ReadOnlyMemory<byte> image, string? keepAlive,
        int contextTokens, int outputTokens, int maximumCharacters,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        object message = image.IsEmpty
            ? new { role = "user", content = prompt }
            : new { role = "user", content = prompt, images = new[] { Convert.ToBase64String(image.Span) } };
        object request = new
        {
            model = _model,
            messages = new[] { message },
            stream = false,
            keep_alive = keepAlive,
            options = new
            {
                temperature = 0,
                seed = 0,
                num_predict = outputTokens,
                num_ctx = contextTokens,
            },
        };

        long started = Stopwatch.GetTimestamp();
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post, "api/chat",
            JsonContent.Create(request, options: SerializerOptions),
            cancellationToken);
        string payload = await response.Content.ReadAsStringAsync(cancellationToken);
        double clientMilliseconds =
            Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Caption service request failed with HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
        }

        OllamaChatResponse chat = JsonSerializer.Deserialize<OllamaChatResponse>(
            payload,
            SerializerOptions)
            ?? throw new InvalidDataException(
                "Caption service response was empty.");
        string content = chat.Message?.Content?.Trim()
            ?? throw new InvalidDataException(
                "Caption service response did not contain message content.");
        if (content.Length == 0)
        {
            throw new InvalidDataException(
                "Caption service response contained an empty caption.");
        }
        if (content.Length > maximumCharacters)
        {
            throw new InvalidDataException(
                "Caption service answer exceeded its character limit.");
        }

        return new(
            content,
            clientMilliseconds,
            chat.TotalDuration / 1_000_000d,
            chat.PromptEvalCount,
            chat.EvalCount);
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken token)
    {
        HttpRequestMessage request = new(method, new Uri(_endpoint.Origin, path)) { Content = content };
        if (_endpoint.Token is { } bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return _httpClient.SendAsync(request, token);
    }

    private static string NormalizeDigest(string? digest)
    {
        string normalized = (digest ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.StartsWith("sha256:", StringComparison.Ordinal))
        {
            normalized = normalized["sha256:".Length..];
        }

        if (normalized.Length != 64 ||
            normalized.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidDataException(
                "Caption model digest must contain exactly 64 hexadecimal characters.");
        }

        return normalized;
    }

    private static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record OllamaTagsResponse(
        [property: JsonPropertyName("models")]
        IReadOnlyList<OllamaModelInfo>? Models);

    private sealed record OllamaModelInfo(
        [property: JsonPropertyName("name")]
        string? Name,
        [property: JsonPropertyName("model")]
        string? Model,
        [property: JsonPropertyName("size")]
        long Size,
        [property: JsonPropertyName("digest")]
        string? Digest,
        [property: JsonPropertyName("details")]
        OllamaModelDetails? Details);

    private sealed record OllamaModelDetails(
        [property: JsonPropertyName("family")]
        string? Family,
        [property: JsonPropertyName("parameter_size")]
        string? ParameterSize,
        [property: JsonPropertyName("quantization_level")]
        string? QuantizationLevel);

    private sealed record OllamaChatResponse(
        [property: JsonPropertyName("message")]
        OllamaMessage? Message,
        [property: JsonPropertyName("total_duration")]
        long TotalDuration,
        [property: JsonPropertyName("prompt_eval_count")]
        int PromptEvalCount,
        [property: JsonPropertyName("eval_count")]
        int EvalCount);

    private sealed record OllamaMessage(
        [property: JsonPropertyName("content")]
        string? Content);
}
