using System.ComponentModel;
using System.Text.Json;
using PhotoIdentity.Cli;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class VideoSyntheticProxyPilotTests
{
    private static readonly string[] FullRangeEvaluationArguments = ["--full-range-evaluation"];

    private static readonly string Hash = new('a', 64);

    private static string[] Arguments(string root) =>
    [
        "--scratch-root", root,
        "--ffmpeg", Path.Combine(root, "ffmpeg.exe"),
        "--ffmpeg-sha256", Hash,
        "--ffprobe", Path.Combine(root, "ffprobe.exe"),
        "--ffprobe-sha256", Hash
    ];

    [Fact]
    public void Safe_options_require_explicit_local_paths_and_pinned_binaries()
    {
        string root = Path.Combine(Path.GetTempPath(), "video-synthetic-test");
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse([]));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--apply", "--apply"]));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--scratch-root", root]));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--bad-option", "value"]));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root).Skip(2), "--scratch-root", "relative-folder"]));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root).Take(5), "not-a-sha256",
                    .. Arguments(root).Skip(6)]));
        VideoSyntheticProxyPilotOptions safe =
            VideoSyntheticProxyPilotOptions.Parse(Arguments(root));
        Assert.False(safe.Apply);
        Assert.Equal(root, safe.ScratchRoot);
        Assert.Equal(VideoProxyEncodingProfiles.StandardKey, safe.EncodingProfile);
        Assert.Equal(VideoProxyEncodingProfiles.CompactKey,
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--profile", "compact-540p"]).EncodingProfile);
        Assert.True(VideoSyntheticProxyPilotOptions.Parse(
            [.. Arguments(root), "--apply"]).Apply);
    }

    [Theory]
    [InlineData("")]
    [InlineData("720p")]
    [InlineData("COMPACT-540P")]
    [InlineData("compact-540p;http://example.invalid")]
    [InlineData("-vf=scale=w=9999")]
    public void Unknown_or_injected_synthetic_profile_is_denied_before_tools(string profile)
    {
        string root = Path.Combine(Path.GetTempPath(), "video-synthetic-test");
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--profile", profile]));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--profile", "standard-720p",
                    "--profile", "compact-540p"]));
    }

    [Fact]
    public async Task Full_range_synthetic_evaluation_is_explicit_dry_run_default_and_never_registered()
    {
        string root = NewScratch();
        try
        {
            var options = VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--full-range-evaluation"]);
            Assert.True(options.FullRangeEvaluation);
            Assert.False(options.Apply);
            Assert.Equal(VideoRec709FullRangeEvaluationProfile.Version,
                options.EncodingProfile);
            Assert.Throws<ArgumentException>(() =>
                VideoProxyEncodingProfiles.Resolve(options.EncodingProfile));

            using StringWriter output = new();
            Assert.Equal(0, await VideoSyntheticProxyPilotCommandRunner.RunAsync(
                options, output));
            using JsonDocument doc = JsonDocument.Parse(output.ToString());
            JsonElement report = doc.RootElement;
            Assert.Equal("not-run", report.GetProperty("status").GetString());
            Assert.True(report.GetProperty("dryRun").GetBoolean());
            Assert.Equal(VideoRec709FullRangeEvaluationProfile.Version,
                report.GetProperty("profile").GetString());
            Assert.False(report.GetProperty("schemaUsed").GetBoolean());
            Assert.False(report.GetProperty("originalsOpened").GetBoolean());
            Assert.False(report.GetProperty("videoWorkersActivated").GetBoolean());
            Assert.False(report.GetProperty("derivativesRetained").GetBoolean());
            Assert.Single(Directory.EnumerateFileSystemEntries(root));

            foreach (string[] rejected in new[]
            {
                new[] { "--full-range-evaluation", "--full-range-evaluation" },
                new[] { "--full-range-evaluation", "--profile", "standard-720p" },
                new[] { "--full-range-evaluation", "--profile", "compact-540p" }
            })
                Assert.Throws<ArgumentException>(() =>
                    VideoSyntheticProxyPilotOptions.Parse(
                        [.. Arguments(root), .. rejected]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Full_range_synthetic_generator_is_fixed_source_free_and_explicitly_signaled()
    {
        string workspace = Path.GetFullPath("synthetic-working");
        foreach ((int width, int height, bool audio) in new[]
                 { (1280, 720, true), (720, 1280, false) })
        {
            string[] baseline = [.. VideoSyntheticProxyPilotCommandRunner
                .GenerateArguments(workspace, width, height, audio)];
            string[] trial = [.. VideoSyntheticProxyPilotCommandRunner
                .GenerateArguments(workspace, width, height, audio,
                    fullRangeEvaluation: true)];
            Assert.Equal(baseline.Length + 6, trial.Length);
            Assert.Contains("scale=in_range=limited:out_range=full",
                trial[Array.IndexOf(trial, "-vf") + 1]);
            Assert.Equal("pc", trial[Array.IndexOf(trial, "-color_range") + 1]);
            Assert.Equal("range=pc:colorprim=bt709:transfer=bt709:colormatrix=bt709",
                trial[Array.IndexOf(trial, "-x264-params") + 1]);
            Assert.Equal(Path.Combine(workspace, "output.mp4"), trial[^1]);

            List<string> stripped = [.. trial];
            stripped.RemoveRange(stripped.IndexOf("-vf"), 2);
            stripped.RemoveRange(stripped.IndexOf("-x264-params"), 2);
            stripped.RemoveRange(stripped.IndexOf("-color_range"), 2);
            Assert.Equal(baseline, stripped);
        }
    }

    [Fact]
    public async Task Compact_profile_dry_run_has_no_media_side_effects()
    {
        string root = NewScratch();
        try
        {
            var options = VideoSyntheticProxyPilotOptions.Parse(
                [.. Arguments(root), "--profile", "compact-540p"]);
            using StringWriter output = new();
            Assert.Equal(0, await VideoSyntheticProxyPilotCommandRunner
                .RunAsync(options, output));
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            JsonElement fields = document.RootElement;
            Assert.Equal("compact-540p", fields.GetProperty("profile").GetString());
            Assert.Equal("not-run", fields.GetProperty("status").GetString());
            Assert.True(fields.GetProperty("dryRun").GetBoolean());
            Assert.False(fields.GetProperty("originalsOpened").GetBoolean());
            Assert.False(fields.GetProperty("schemaUsed").GetBoolean());
            Assert.Empty(fields.GetProperty("results").EnumerateArray());
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Empty_marked_temp_root_allows_read_only_dry_run_without_tools()
    {
        string root = NewScratch();
        try
        {
            var options = VideoSyntheticProxyPilotOptions.Parse(Arguments(root));
            using StringWriter output = new();
            Assert.Equal(0, await VideoSyntheticProxyPilotCommandRunner
                .RunAsync(options, output));
            using JsonDocument report = JsonDocument.Parse(output.ToString());
            JsonElement fields = report.RootElement;
            Assert.Equal("not-run", fields.GetProperty("status").GetString());
            Assert.True(fields.GetProperty("dryRun").GetBoolean());
            Assert.False(fields.GetProperty("schemaUsed").GetBoolean());
            Assert.False(fields.GetProperty("originalsOpened").GetBoolean());
            Assert.False(fields.GetProperty("videoWorkersActivated").GetBoolean());
            Assert.Equal(0, fields.GetProperty("results").GetArrayLength());
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Fixture_root_refuses_unmarked_or_nonempty_directories()
    {
        string root = NewScratch();
        try
        {
            Assert.Equal(root, VideoSyntheticProxyPilotCommandRunner.ValidateRoot(root));
            string marker = Path.Combine(root,
                VideoSyntheticProxyPilotCommandRunner.RootMarker);
            File.WriteAllText(marker, "different-marker");
            Assert.Throws<InvalidOperationException>(() =>
                VideoSyntheticProxyPilotCommandRunner.ValidateRoot(root));
            File.WriteAllText(marker, VideoSyntheticProxyPilotCommandRunner.MarkerText);
            File.WriteAllText(Path.Combine(root, "existing-original.mov"), "private");
            Assert.Throws<InvalidOperationException>(() =>
                VideoSyntheticProxyPilotCommandRunner.ValidateRoot(root));
            Assert.True(File.Exists(Path.Combine(root, "existing-original.mov")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Arbitrary_media_directories_are_never_accepted_as_a_fixture_root()
    {
        string external = Path.GetFullPath(
            Path.Combine(Path.GetTempPath(), "..", "video-archive-not-temp"));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotCommandRunner.ValidateRoot(external));
    }

    [Fact]
    public void Two_synthetic_generators_are_fixed_and_source_free()
    {
        string working = Path.Combine(Path.GetTempPath(), "synthetic-workspace");
        foreach ((int width, int height, bool audio) in new[]
                 { (1280, 720, true), (720, 1280, false) })
        {
            string[] argv = VideoSyntheticProxyPilotCommandRunner.GenerateArguments(
                working, width, height, audio).ToArray();
            Assert.Equal(Path.Combine(working, "output.mp4"), argv[^1]);
            Assert.Contains("testsrc2=size=" + width + "x" + height +
                ":rate=24:duration=3", argv);
            Assert.Contains("-nostdin", argv);
            Assert.Contains("-protocol_whitelist", argv);
            Assert.Contains("-threads", argv);
            Assert.Contains("1", argv);
            Assert.Contains("libx264", argv);
            Assert.Contains("+faststart", argv);
            Assert.Contains("bt709", argv);
            Assert.DoesNotContain(argv, x => x.Contains("http:", StringComparison.Ordinal) ||
                x.Contains("cuda", StringComparison.OrdinalIgnoreCase) ||
                x.Contains("nvenc", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(audio, argv.Contains("1:a:0"));
        }
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotCommandRunner.GenerateArguments(
                working, 4000, 3000, true));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotCommandRunner.GenerateArguments(
                working, 1280, 720, false));
        Assert.Throws<ArgumentException>(() =>
            VideoSyntheticProxyPilotCommandRunner.GenerateArguments(
                "relative-scratch", 1280, 720, true));
    }

    [Fact]
    public async Task Approved_installed_tools_can_roundtrip_two_synthetic_clips_without_a_catalogue()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Optional developer machine/CI tool-installed evidence. This never
        // downloads software or opens user media; the normal build is fully
        // deterministic and skips when tool paths/hashes are not configured.
        string? ffmpeg = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_WI0188_TEST_FFMPEG");
        string? ffmpegHash = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_WI0188_TEST_FFMPEG_SHA256");
        string? ffprobe = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_WI0188_TEST_FFPROBE");
        string? ffprobeHash = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_WI0188_TEST_FFPROBE_SHA256");
        if (new[] { ffmpeg, ffmpegHash, ffprobe, ffprobeHash }
                .Any(string.IsNullOrWhiteSpace))
            return;

        string root = NewScratch();
        try
        {
            // The optional approved real-tool test exercises both immutable
            // presets and verifies that the scratch root is clean after each.
            foreach (string profile in new[]
                     { VideoProxyEncodingProfiles.StandardKey,
                       VideoProxyEncodingProfiles.CompactKey,
                       VideoRec709FullRangeEvaluationProfile.Version })
            {
                VideoSyntheticProxyPilotOptions options =
                    VideoSyntheticProxyPilotOptions.Parse(
                    [
                        "--scratch-root", root,
                        "--ffmpeg", ffmpeg!,
                        "--ffmpeg-sha256", ffmpegHash!,
                        "--ffprobe", ffprobe!,
                        "--ffprobe-sha256", ffprobeHash!,
                        .. (profile == VideoRec709FullRangeEvaluationProfile.Version
                            ? FullRangeEvaluationArguments
                            : new[] { "--profile", profile }),
                        "--apply"
                    ]);
                using StringWriter output = new();
                Assert.Equal(0, await VideoSyntheticProxyPilotCommandRunner
                    .RunAsync(options, output));
                using JsonDocument report = JsonDocument.Parse(output.ToString());
                JsonElement fields = report.RootElement;
                Assert.Equal(profile, fields.GetProperty("profile").GetString());
                Assert.Equal("validated", fields.GetProperty("status").GetString());
                Assert.False(fields.GetProperty("dryRun").GetBoolean());
                JsonElement rows = fields.GetProperty("results");
                Assert.Equal(2, rows.GetArrayLength());
                Assert.Equal("landscape",
                    rows[0].GetProperty("orientation").GetString());
                Assert.True(rows[0].GetProperty("hasAudio").GetBoolean());
                Assert.Equal("portrait",
                    rows[1].GetProperty("orientation").GetString());
                Assert.False(rows[1].GetProperty("hasAudio").GetBoolean());
                int maxDimension = profile == VideoProxyEncodingProfiles.CompactKey
                    ? 540 : 720;
                Assert.All(rows.EnumerateArray(), item =>
                {
                    Assert.Equal(profile,
                        item.GetProperty("encodingProfile").GetString());
                    Assert.True(item.GetProperty("encodedBytes").GetInt64() > 128);
                    Assert.True(item.GetProperty("encodeMilliseconds").GetInt64() > 0);
                    Assert.InRange(item.GetProperty("width").GetInt32(), 16,
                        maxDimension);
                    Assert.InRange(item.GetProperty("height").GetInt32(), 16,
                        maxDimension);
                });
                Assert.Single(Directory.EnumerateFileSystemEntries(root));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Sanitized_failures_distinguish_subprocess_from_probe_without_messages()
    {
        Assert.Equal("native-process-setup",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new Win32Exception(5, @"C:\\secret\\original.mov")));
        Assert.Equal("timeout",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new TimeoutException("private local file location")));
        Assert.Equal("invalid-media-evidence",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new InvalidDataException("private video filename")));
        Assert.Equal("configuration-rejected",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new ArgumentException("private installed binary location")));
        Assert.Equal("filesystem-io",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new IOException("private scratch path")));
        Assert.Equal("execution-safety-rejected",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new InvalidOperationException("private user metadata")));
        Assert.Equal("unexpected-failure",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(
                new Exception("private text")));

        var unsupported = new VideoProxyValidationException(
            "probe-tool-nonzero", 1);
        Assert.Equal("probe-tool-nonzero", unsupported.ReasonCode);
        Assert.Equal(1, unsupported.ToolExitCode);
        Assert.Equal("probe-tool-nonzero",
            VideoSyntheticProxyPilotCommandRunner.ClassifyFailure(unsupported));
        Assert.Throws<ArgumentException>(() =>
            new VideoProxyValidationException("C:\\not-a-safe-reason"));
    }

    [Fact]
    public async Task Missing_external_tool_produces_private_safe_first_stage_failure()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = NewScratch();
        try
        {
            // No subprocess can run: the options name deliberately absent
            // binaries and the existing unrelated archive is never accessed.
            VideoSyntheticProxyPilotOptions options =
                VideoSyntheticProxyPilotOptions.Parse(
                    [.. Arguments(root), "--apply"]);
            using StringWriter output = new();
            Assert.Equal(1, await VideoSyntheticProxyPilotCommandRunner
                .RunAsync(options, output));
            string reportJson = output.ToString();
            using JsonDocument report = JsonDocument.Parse(reportJson);
            JsonElement fields = report.RootElement;
            Assert.Equal("pilot-failed", fields.GetProperty("status").GetString());
            Assert.Equal("fixture-generation",
                fields.GetProperty("failureStage").GetString());
            Assert.Equal("landscape",
                fields.GetProperty("failureOrientation").GetString());
            Assert.Equal("configuration-rejected",
                fields.GetProperty("failureClass").GetString());
            Assert.Equal(JsonValueKind.Null,
                fields.GetProperty("toolExitCode").ValueKind);
            Assert.Equal(0, fields.GetProperty("results").GetArrayLength());
            Assert.False(fields.GetProperty("schemaUsed").GetBoolean());
            Assert.False(fields.GetProperty("originalsOpened").GetBoolean());
            Assert.False(fields.GetProperty("videoWorkersActivated").GetBoolean());
            Assert.DoesNotContain(root, reportJson, StringComparison.OrdinalIgnoreCase);
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Wrong_approved_binary_hash_reports_only_digest_checkpoint_without_executing_tools()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = NewScratch();
        try
        {
            string systemCmd = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");
            VideoSyntheticProxyPilotOptions options =
                VideoSyntheticProxyPilotOptions.Parse(
                [
                    "--scratch-root", root,
                    "--ffmpeg", systemCmd,
                    "--ffmpeg-sha256", Hash,
                    "--ffprobe", systemCmd,
                    "--ffprobe-sha256", Hash,
                    "--apply"
                ]);
            using StringWriter output = new();
            Assert.Equal(1, await VideoSyntheticProxyPilotCommandRunner
                .RunAsync(options, output));
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            JsonElement result = document.RootElement;
            Assert.Equal("pilot-failed", result.GetProperty("status").GetString());
            Assert.Equal("fixture-generation",
                result.GetProperty("failureStage").GetString());
            Assert.Equal("execution-safety-rejected",
                result.GetProperty("failureClass").GetString());
            Assert.Equal("tool-digest-mismatch",
                result.GetProperty("failureCheckpoint").GetString());
            Assert.False(result.GetProperty("originalsOpened").GetBoolean());
            Assert.False(result.GetProperty("schemaUsed").GetBoolean());
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
            Assert.DoesNotContain(systemCmd, output.ToString(),
                StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string NewScratch()
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "photoidentity-synthetic-video-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, VideoSyntheticProxyPilotCommandRunner.RootMarker),
            VideoSyntheticProxyPilotCommandRunner.MarkerText);
        return dir;
    }
}
