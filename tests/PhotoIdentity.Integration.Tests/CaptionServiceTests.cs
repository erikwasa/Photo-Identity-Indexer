using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PhotoIdentity.Api;
using PhotoIdentity.Captioning;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Imaging.OpenCv;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// #1051: the Azure caption service, faked over https://caption.test/ in memory. No network,
/// no media. Covers the health check that runs before any photo or video caption work.
/// </summary>
public sealed class CaptionServiceTests
{
    private const string Token = "synthetic-caption-token-5f3a";
    private static readonly string Approved = new('b', 64);

    [Fact]
    public async Task Ready_service_gets_the_bearer_token_and_reports_the_approved_model()
    {
        FakeCaptionService service = FakeCaptionService.Ready(Approved);
        CaptionServiceMonitor monitor = Monitor(service, Token);

        CaptionServiceHealth health = await monitor.CheckAsync(CancellationToken.None);

        Assert.True(health.IsReady);
        Assert.Equal(Approved, health.Model!.Digest);
        Assert.Equal("caption-service-ready", monitor.CurrentCode);
        Assert.All(service.Requests, request =>
        {
            Assert.Equal("Bearer " + Token, request.Authorization);
            Assert.Equal("/api/tags", request.Path);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refused_service_pauses_as_unauthorized_and_never_shows_the_token(HttpStatusCode code)
    {
        FakeCaptionService service = FakeCaptionService.Answer(code);
        CaptionServiceMonitor monitor = Monitor(service, Token);

        CaptionServiceHealth health = await monitor.CheckAsync(CancellationToken.None);
        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(service, Token).GetInstalledModelAsync(CancellationToken.None));

        Assert.Equal(CaptionServiceStatus.Unauthorized, health.Status);
        Assert.Equal("caption-service-unauthorized", health.Code);
        Assert.DoesNotContain(Token, failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, health.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token,
            CaptionServiceEndpoint.Parse("https://caption.test/", Token).ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Digest_mismatch_pauses_and_no_image_is_ever_sent()
    {
        FakeCaptionService service = FakeCaptionService.Ready(new string('c', 64));
        CaptionServiceMonitor monitor = Monitor(service, null);

        CaptionServiceHealth health = await monitor.CheckAsync(CancellationToken.None);

        Assert.Equal("caption-model-mismatch", health.Code);
        Assert.Null(health.Model);
        Assert.DoesNotContain(service.Requests, request => request.Path == "/api/chat");
    }

    [Fact]
    public async Task Cold_start_is_waited_for_within_its_bound()
    {
        FakeCaptionService service = FakeCaptionService.Sequence(
            HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout, HttpStatusCode.OK);
        CaptionServiceMonitor monitor = Monitor(service, null);

        CaptionServiceHealth health = await monitor.CheckAsync(CancellationToken.None);

        Assert.True(health.IsReady);
        Assert.Equal(3, service.Requests.Count);
    }

    [Fact]
    public async Task A_cold_start_that_outlasts_the_bound_is_reported_as_starting()
    {
        FakeCaptionService service = FakeCaptionService.Answer(HttpStatusCode.ServiceUnavailable);
        CaptionServiceMonitor monitor = Monitor(service, null, coldStartLimit: TimeSpan.FromMilliseconds(50));

        CaptionServiceHealth health = await monitor.CheckAsync(CancellationToken.None);

        Assert.Equal("caption-service-starting", health.Code);
        Assert.InRange(service.Requests.Count, 1, 10);
    }

    [Fact]
    public async Task Endpoint_down_is_unreachable_without_waiting()
    {
        FakeCaptionService service = FakeCaptionService.Down();
        CaptionServiceMonitor monitor = Monitor(service, null);

        Assert.Equal("caption-service-unreachable",
            (await monitor.CheckAsync(CancellationToken.None)).Code);
        Assert.Single(service.Requests);
    }

    [Fact]
    public async Task Without_a_configured_service_nothing_is_sent()
    {
        FakeCaptionService service = FakeCaptionService.Ready(Approved);
        CaptionServiceMonitor monitor = new(
            new LocalPhotoCaptionGenerator(service, new OpenCvThumbnailRenderer(), Configuration(null, null)),
            Configuration(null, null), TimeProvider.System);

        Assert.Equal("caption-service-not-configured",
            (await monitor.CheckAsync(CancellationToken.None)).Code);
        Assert.Empty(service.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Photo_captions_pause_with_the_reason_and_record_nothing_while_the_service_is_down(bool workPending)
    {
        FakeCaptionService service = FakeCaptionService.Down();
        PhotoCaptionGenerationConfiguration configuration = Configuration(FakeCaptionService.Endpoint(null), Approved);
        CaptionServiceMonitor monitor = Monitor(service, null);
        RecordingCaptions captions = DispatchProxy.Create<IPhotoCaptionRepository, RecordingCaptions>() as RecordingCaptions
            ?? throw new InvalidOperationException();
        if (!workPending)
            captions.Pending = [];
        PhotoCaptionEnrichmentWorkerState state = new();
        string proxies = Directory.CreateTempSubdirectory("photoidentity-1051-").FullName;
        try
        {
            ReviewProxyServingConfiguration proxyConfiguration = new(proxies, "jpeg-1600-q78");
            PhotoCaptionEnrichmentHostedService worker = new(
                (IPhotoCaptionRepository)(object)captions,
                new CollectionReviewProxyFileResolver(
                    DispatchProxy.Create<IArchiveReviewProxyRepository, RecordingCaptions>(),
                    proxyConfiguration),
                proxyConfiguration,
                new LocalPhotoCaptionGenerator(service, new OpenCvThumbnailRenderer(), configuration),
                monitor,
                configuration,
                state,
                TimeProvider.System,
                new LoggerFactory().CreateLogger<PhotoCaptionEnrichmentHostedService>());

            TimeSpan delay = await worker.RunOnceAsync();

            if (!workPending)
            {
                // An empty backlog never contacts the service, so the Azure app can scale to zero.
                Assert.Equal("idle", state.GetSnapshot().State);
                Assert.Empty(service.Requests);
                return;
            }

            Assert.Equal(TimeSpan.FromMinutes(1), delay);
            Assert.Equal("paused", state.GetSnapshot().State);
            Assert.Contains("caption-service-unreachable", state.GetSnapshot().Message, StringComparison.Ordinal);
            Assert.Equal(
                [nameof(IPhotoCaptionRepository.GetSettingsAsync), nameof(IPhotoCaptionRepository.GetCandidatesAsync)],
                captions.Calls);
        }
        finally
        {
            Directory.Delete(proxies, recursive: true);
        }
    }

    [Theory]
    [InlineData("caption-service-unreachable", "unreachable")]
    [InlineData("caption-service-unauthorized", "refused this PC")]
    [InlineData("caption-model-mismatch", "different model")]
    [InlineData("caption-service-starting", "starting")]
    public void Archive_shows_why_video_captions_pause(string code, string words)
    {
        string line = PhotoIdentity.Web.VideoProcessingStatusMessages.DescribeEnrichment("waiting", code, null);

        Assert.StartsWith("Captions paused: ", line, StringComparison.Ordinal);
        Assert.Contains(words, line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PhotoIdentity:CaptionEnrichment:ServiceUrl", "http://caption.test/")]
    [InlineData("PhotoIdentity:CaptionEnrichment:ServiceUrl", "https://user:pass@caption.test/")]
    [InlineData("PhotoIdentity:CaptionEnrichment:OllamaBaseUrl", "http://127.0.0.1:11434/")]
    [InlineData("PhotoIdentity:GeneratedCaptions:OllamaBaseUrl", "http://127.0.0.1:11434/")]
    public void Startup_refuses_a_non_https_or_old_caption_setting(string key, string value)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        Assert.Throws<InvalidOperationException>(() => Program.ReadCaptionEndpoint(configuration));
    }

    [Fact]
    public void Startup_reads_the_https_origin_and_the_token_and_allows_no_service()
    {
        IConfiguration configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [CaptionServiceEndpoint.UrlSetting] = "https://caption.test",
                [CaptionServiceEndpoint.TokenSetting] = Token,
            }).Build();

        CaptionServiceEndpoint endpoint = Program.ReadCaptionEndpoint(configured)!;

        Assert.Equal("https://caption.test/", endpoint.Origin.AbsoluteUri);
        Assert.Equal(Token, endpoint.Token);
        Assert.Null(Program.ReadCaptionEndpoint(new ConfigurationBuilder().Build()));
    }

    internal static PhotoCaptionGenerationConfiguration Configuration(
        CaptionServiceEndpoint? endpoint, string? approved) =>
        new(endpoint, "qwen2.5vl:3b", 1024, 600, approved);

    private static CaptionServiceMonitor Monitor(
        FakeCaptionService service, string? token, TimeSpan? coldStartLimit = null)
    {
        PhotoCaptionGenerationConfiguration configuration = Configuration(FakeCaptionService.Endpoint(token), Approved);
        return new CaptionServiceMonitor(
            new LocalPhotoCaptionGenerator(service, new OpenCvThumbnailRenderer(), configuration),
            configuration, TimeProvider.System)
        {
            RetryInterval = TimeSpan.FromMilliseconds(10),
            ColdStartLimit = coldStartLimit ?? TimeSpan.FromSeconds(5),
        };
    }

    private static OllamaVisionCaptionClient Client(FakeCaptionService service, string? token) =>
        new(service.CreateClient(""), FakeCaptionService.Endpoint(token), "qwen2.5vl:3b");

    /// <summary>Records interface calls; only caption settings answer (enabled, Swedish).</summary>
    public class RecordingCaptions : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        public IReadOnlyList<AssetRevisionId> Pending { get; set; } = [AssetRevisionId.New()];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            if (targetMethod.Name == nameof(IPhotoCaptionRepository.GetSettingsAsync))
                return Task.FromResult(new PhotoCaptionEnrichmentSettings(true, "sv", DateTimeOffset.UnixEpoch));
            if (targetMethod.Name == nameof(IPhotoCaptionRepository.GetCandidatesAsync) && Calls.Count == 2)
                return Task.FromResult(Pending);
            throw new InvalidOperationException("Nothing may be read or recorded while captioning is paused.");
        }
    }
}

/// <summary>An in-memory caption service at https://caption.test/; it never touches the network.</summary>
internal sealed class FakeCaptionService : HttpMessageHandler, IHttpClientFactory
{
    private readonly Func<int, HttpResponseMessage?> _answer;
    private readonly string _digest;

    private FakeCaptionService(Func<int, HttpResponseMessage?> answer, string digest)
    {
        _answer = answer;
        _digest = digest;
    }

    public List<(string Path, string? Authorization)> Requests { get; } = [];

    public static FakeCaptionService Ready(string digest) => new(_ => null, digest);

    public static FakeCaptionService Answer(HttpStatusCode code) =>
        new(_ => new HttpResponseMessage(code), new string('b', 64));

    public static FakeCaptionService Sequence(params HttpStatusCode[] codes) =>
        new(call => codes[Math.Min(call, codes.Length - 1)] == HttpStatusCode.OK
            ? null
            : new HttpResponseMessage(codes[Math.Min(call, codes.Length - 1)]), new string('b', 64));

    public static FakeCaptionService Down() =>
        new(_ => throw new HttpRequestException("No connection could be made."), new string('b', 64));

    public static CaptionServiceEndpoint Endpoint(string? token) =>
        CaptionServiceEndpoint.Parse("https://caption.test/", token);

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int call = Requests.Count;
        Requests.Add((request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString()));
        Assert.Equal("https://caption.test", request.RequestUri.GetLeftPart(UriPartial.Authority));
        HttpResponseMessage response = _answer(call) ?? new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"models":[{"name":"qwen2.5vl:3b","model":"qwen2.5vl:3b","size":1,"digest":"{{_digest}}"}]}""",
                Encoding.UTF8, "application/json"),
        };
        return Task.FromResult(response);
    }
}
