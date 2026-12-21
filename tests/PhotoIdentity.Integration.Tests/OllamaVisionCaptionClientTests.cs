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
    public async Task Video_frame_uses_its_own_versioned_prompt_and_token_limits()
    {
        RecordingHandler handler = new();
        using HttpClient http = new(handler);
        OllamaVisionCaptionClient client = new(http, Service, "qwen2.5vl:3b");
        LocalVisionCaptionResult result = await client.CaptionAsync(
            new byte[] { 0xff, 0xd8, 0xff, 0x00 },
            CancellationToken.None, sampledVideoFrame: true);
        Assert.NotNull(result.Content);
        Assert.Equal("video-frame-visible-v2", OllamaVisionCaptionClient.VideoFramePromptVersion);
        Assert.Contains("single frame from a private video", handler.ChatRequestBody, StringComparison.Ordinal);
        Assert.Contains("what they are doing", handler.ChatRequestBody, StringComparison.Ordinal);
        Assert.Contains("Do not guess what happened before or after this frame",
            handler.ChatRequestBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Caption this private family photo",
            handler.ChatRequestBody, StringComparison.Ordinal);
        // Video limits, not the photo client's 4096-token context.
        Assert.Contains("\"num_ctx\":2048", handler.ChatRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"num_predict\":80", handler.ChatRequestBody, StringComparison.Ordinal);
        Assert.All(handler.Requests, uri => Assert.Equal("https://caption.test/", uri.GetLeftPart(UriPartial.Authority) + "/"));
    }

    [Fact]
    public async Task Combine_sends_the_captions_in_time_order_as_text_only()
    {
        RecordingHandler handler = new() { Answer = "A child stands on a beach.\n\nThen a dog  runs into the water." };
        using HttpClient http = new(handler);
        OllamaVisionCaptionClient client = new(http, Service, "qwen2.5vl:3b");

        LocalVisionCaptionResult result = await client.CombineVideoCaptionsAsync(
            [(1_500, "A child stands on a beach."), (65_000, "A dog runs into the water.")],
            CancellationToken.None);

        Assert.Equal("A child stands on a beach. Then a dog runs into the water.", result.Content);
        Assert.Equal("video-story-combine-v1", OllamaVisionCaptionClient.VideoCombinePromptVersion);
        string body = handler.ChatRequestBody;
        Assert.DoesNotContain("\"images\"", body, StringComparison.Ordinal);
        Assert.Contains("[0:01] A child stands on a beach.\\n[1:05] A dog runs into the water.", body,
            StringComparison.Ordinal);
        foreach (string rule in new[] { "in the order it happens", "Merge captions that repeat",
                     "Mention only people, actions, objects and settings that appear in the captions",
                     "Do not add events, names, relationships, emotions", "at most 120 words" })
            Assert.Contains(rule, body, StringComparison.Ordinal);
        Assert.Contains("\"num_ctx\":3072", body, StringComparison.Ordinal);
        Assert.Contains("\"num_predict\":220", body, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() => client.CombineVideoCaptionsAsync(
            [(5_000, "Later."), (1_000, "Earlier.")], CancellationToken.None));
        handler.Answer = new string('x', 1201);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CombineVideoCaptionsAsync(
            [(1_000, "A beach.")], CancellationToken.None));
    }

    [Fact]
    public void Combine_context_fits_the_cap_of_frame_captions()
    {
        // Each frame caption is at most VideoFrameOutputTokens; a time stamp is a few tokens;
        // the prompt is estimated conservatively at one token per 3 characters.
        int captions = OllamaVisionCaptionClient.MaximumCombinedFrames *
                       (OllamaVisionCaptionClient.VideoFrameOutputTokens + 8);
        int prompt = OllamaVisionCaptionClient.VideoCombinePrompt.Length / 3;
        Assert.Equal(24, OllamaVisionCaptionClient.MaximumCombinedFrames);
        Assert.True(captions + prompt + OllamaVisionCaptionClient.VideoCombineOutputTokens <=
                    OllamaVisionCaptionClient.VideoCombineContextTokens);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public string ChatRequestBody { get; private set; } = string.Empty;
        public string Answer { get; set; } = "Several people sit around a table.";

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
                return Json(System.Text.Json.JsonSerializer.Serialize(new
                {
                    message = new { role = "assistant", content = Answer },
                    done = true,
                    total_duration = 1500000000,
                    prompt_eval_count = 42,
                    eval_count = 9,
                }));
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
