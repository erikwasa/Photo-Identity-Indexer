using System.Net;
using System.Text;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class OllamaVisionCaptionClientTests
{
    private static readonly CaptionServiceEndpoint Service =
        CaptionServiceEndpoint.Parse("https://caption.test/", token: null);

    [Theory]
    [InlineData("http://caption.test/")]
    [InlineData("http://127.0.0.1:11434/")]
    [InlineData("https://user:secret@caption.test/")]
    [InlineData("https://caption.test/api/")]
    [InlineData("https://caption.test/?key=secret")]
    [InlineData("not a url")]
    public void Only_a_credential_free_https_origin_is_accepted(string url)
    {
        Assert.Throws<ArgumentException>(() => CaptionServiceEndpoint.Parse(url, null));
        if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
            return;
        using HttpClient http = new();
        Assert.Throws<ArgumentException>(() => new OllamaVisionCaptionClient(
            http, new CaptionServiceEndpoint(new Uri(url), null),
            "qwen2.5vl:3b"));
    }

    [Fact]
    public async Task Client_reads_model_provenance_and_sends_image_only_to_the_caption_service()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        OllamaVisionCaptionClient client = new(
            http,
            Service,
            "qwen2.5vl:3b",
            contextTokens: 1024);

        LocalVisionModelDescriptor model =
            await client.GetInstalledModelAsync(CancellationToken.None);
        LocalVisionCaptionResult caption =
            await client.CaptionAsync(
                new byte[] { 1, 2, 3, 4 },
                CancellationToken.None);

        Assert.Equal(new string('a', 64), model.Digest);
        Assert.Equal(3_200_000_000L, model.SizeBytes);
        Assert.Equal("Several people sit around a table.", caption.Content);
        Assert.Contains(
            "Caption this private family photo",
            handler.ChatRequestBody,
            StringComparison.Ordinal);
        Assert.Contains(
            Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
            handler.ChatRequestBody,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"num_ctx\":1024",
            handler.ChatRequestBody,
            StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, uri => Assert.Equal("https://caption.test/", uri.GetLeftPart(UriPartial.Authority) + "/"));
    }

    [Fact]
    public async Task Sampled_video_frame_uses_a_distinct_versioned_prompt_with_no_motion_claims()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        OllamaVisionCaptionClient client = new(http, Service, "qwen2.5vl:3b");
        LocalVisionCaptionResult result = await client.CaptionAsync(
            new byte[] { 0xff, 0xd8, 0xff, 0x00 },
            CancellationToken.None, sampledVideoFrame: true);
        Assert.NotNull(result.Content);
        Assert.Equal("wi0190-visible-video-frame-v1",
            OllamaVisionCaptionClient.VideoFramePromptVersion);
        Assert.Contains("single sampled frame", handler.ChatRequestBody,
            StringComparison.Ordinal);
        Assert.Contains("Do not claim motion over time", handler.ChatRequestBody,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Caption this private family photo",
            handler.ChatRequestBody, StringComparison.Ordinal);
        Assert.All(handler.Requests, uri => Assert.Equal("https://caption.test/", uri.GetLeftPart(UriPartial.Authority) + "/"));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public string ChatRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath == "/api/tags")
            {
                return Json("""
                    {
                      "models": [
                        {
                          "name": "qwen2.5vl:3b",
                          "model": "qwen2.5vl:3b",
                          "size": 3200000000,
                          "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                          "details": {
                            "family": "qwen25vl",
                            "parameter_size": "3.8B",
                            "quantization_level": "Q4_K_M"
                          }
                        }
                      ]
                    }
                    """);
            }

            if (request.RequestUri.AbsolutePath == "/api/chat")
            {
                ChatRequestBody =
                    await request.Content!.ReadAsStringAsync(cancellationToken);
                return Json("""
                    {
                      "message": {
                        "role": "assistant",
                        "content": "Several people sit around a table."
                      },
                      "done": true,
                      "total_duration": 1500000000,
                      "prompt_eval_count": 42,
                      "eval_count": 9
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                value,
                Encoding.UTF8,
                "application/json"),
        };
    }
}
