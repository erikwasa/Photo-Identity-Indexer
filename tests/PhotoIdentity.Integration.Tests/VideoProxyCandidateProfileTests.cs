using System.Buffers.Binary;
using System.Text;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class VideoProxyCandidateProfileTests
{
    [Fact]
    public void Sdr_portrait_and_supported_camera_audio_are_pilot_eligible()
    {
        VideoRevisionInspection portrait = Input() with
        {
            CodedWidth = 1080,
            CodedHeight = 1920,
            DisplayRotationDegrees = -90,
            AudioCodec = "pcm_s16le"
        };
        Assert.True(VideoProxyCandidateProfile.Eligible(portrait));
        Assert.True(VideoProxyCandidateProfile.Eligible(
            portrait with { AudioCodec = null, VideoCodec = "hevc", PixelFormat = "yuv420p10le" }));
    }

    [Theory]
    [InlineData("arib-std-b67", "yuv420p10le")] // HLG has its own tone-mapped preset (#1037)
    [InlineData("smpte2084", "yuv420p10le")]
    [InlineData("unknown", "yuv420p10le")] // unmarked 10-bit may be Dolby-Vision-only
    [InlineData(null, "yuv420p10le")]
    public void Hdr_or_unverified_transfer_is_not_silently_treated_as_sdr(string? transfer, string pixels) =>
        Assert.False(VideoProxyCandidateProfile.Eligible(
            Input() with { ColorTransfer = transfer, PixelFormat = pixels }));

    [Theory]
    [InlineData("unknown")]
    [InlineData(null)]
    public void Unmarked_8_bit_transfer_is_treated_as_bt709(string? transfer) =>
        Assert.True(VideoProxyCandidateProfile.Eligible(
            Input() with { ColorTransfer = transfer, PixelFormat = "yuv420p" }));

    [Fact]
    public void Unrecognized_codec_duration_rotation_and_audio_are_not_admitted()
    {
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { VideoCodec = "vp9" }));
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { CodedWidth = 8192 }));
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { DurationSeconds = 650m }));
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { DisplayRotationDegrees = null }));
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { DisplayRotationDegrees = 47 }));
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { AudioCodec = "opus" }));
        Assert.False(VideoProxyCandidateProfile.Eligible(Input() with { InspectionStatus = "unsupported" }));
        Assert.False(VideoProxyCandidateProfile.Eligible(null));
    }

    [Fact]
    public void Argument_array_forces_local_software_sdr_orientation_and_fast_start()
    {
        string input = Path.GetFullPath("already-staged.mov");
        string scratch = Path.GetFullPath("private-tool-root");
        var args = VideoProxyCandidateProfile.BuildArguments(input, scratch).ToArray();

        Assert.Contains("-protocol_whitelist", args);
        Assert.Equal("file", args[Array.IndexOf(args, "-protocol_whitelist") + 1]);
        Assert.Contains("-nostdin", args);
        Assert.Contains("-threads", args);
        Assert.Equal("1", args[Array.IndexOf(args, "-threads") + 1]);
        Assert.Equal("libx264", args[Array.IndexOf(args, "-c:v") + 1]);
        Assert.Equal("colorprim=bt709:transfer=bt709:colormatrix=bt709",
            args[Array.IndexOf(args, "-x264-params") + 1]);
        Assert.Equal("aac", args[Array.IndexOf(args, "-c:a") + 1]);
        Assert.Contains("-sn", args);
        Assert.Contains("-dn", args);
        Assert.Contains("-map_metadata", args);
        Assert.Equal("-1", args[Array.IndexOf(args, "-map_metadata") + 1]);
        Assert.Equal("+faststart", args[Array.IndexOf(args, "-movflags") + 1]);
        Assert.Equal("mp4", args[Array.IndexOf(args, "-f") + 1]);
        Assert.Contains("force_original_aspect_ratio=decrease",
            args[Array.IndexOf(args, "-vf") + 1]);
        Assert.Contains("fps=30", args[Array.IndexOf(args, "-vf") + 1]);
        Assert.Equal(Path.Combine(scratch, "output.mp4"), args[^1]);
        Assert.DoesNotContain(args, arg =>
            arg.Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
            arg.Contains("cuda", StringComparison.OrdinalIgnoreCase) ||
            arg.Contains("http:", StringComparison.OrdinalIgnoreCase));
        Assert.Throws<ArgumentException>(() =>
            VideoProxyCandidateProfile.BuildArguments("relative.mov", scratch));
    }

    [Fact]
    public void Strict_probe_accepts_exact_sdr_video_with_optional_aac()
    {
        var bytes = Probe();
        VideoProxyInspection result =
            VideoProxyCandidateProfile.ValidateOutputJson(bytes, 4096);
        Assert.Equal(720, result.Width);
        Assert.Equal(404, result.Height);
        Assert.True(result.HasAudio);
        Assert.Equal(10.5, result.DurationSeconds);

        byte[] silent = Probe(
            """
            [{"codec_type":"video","codec_name":"h264","pix_fmt":"yuv420p",
              "width":720,"height":404,"r_frame_rate":"30000/1001",
              "color_transfer":"bt709","color_primaries":"bt709","color_space":"bt709"}]
            """);
        Assert.False(VideoProxyCandidateProfile.ValidateOutputJson(silent, 4096).HasAudio);
    }

    [Fact]
    public void Probe_rejects_unsupported_codec_color_tracks_and_dimensions()
    {
        string json = Encoding.UTF8.GetString(Probe());
        foreach (string invalid in new[]
        {
            json.Replace("h264", "hevc"),
            json.Replace("yuv420p", "yuv420p10le"),
            json.Replace("bt709", "arib-std-b67"),
            json.Replace("\"width\":720", "\"width\":1920"),
            json.Replace("\"height\":404", "\"height\":405"),
            json.Replace("30/1", "120/1"),
            json.Replace("\"codec_name\":\"aac\"", "\"codec_name\":\"opus\""),
            json.Replace("\"channels\":2", "\"channels\":6"),
            json.Replace("\"duration\":\"10.5\"", "\"duration\":\"900\""),
            json.Replace("\"size\":\"4096\"", "\"size\":\"5000\""),
            json.Replace("mov,mp4,m4a,3gp,3g2,mj2", "matroska,webm"),
            json.Replace("\"codec_type\":\"audio\"", "\"codec_type\":\"subtitle\""),
        })
        {
            Assert.ThrowsAny<Exception>(() =>
                VideoProxyCandidateProfile.ValidateOutputJson(
                    Encoding.UTF8.GetBytes(invalid), 4096));
        }
    }

    [Fact]
    public void Duplicate_video_streams_and_retained_display_rotation_are_rejected()
    {
        string json = Encoding.UTF8.GetString(Probe());
        string video = """
            {"codec_type":"video","codec_name":"h264","pix_fmt":"yuv420p",
             "width":720,"height":404,"r_frame_rate":"30/1",
             "color_transfer":"bt709","color_primaries":"bt709","color_space":"bt709"}
            """;
        Assert.Throws<InvalidDataException>(() =>
            VideoProxyCandidateProfile.ValidateOutputJson(
                Encoding.UTF8.GetBytes(json.Replace("\"streams\":[", "\"streams\":[" + video + ",")),
                4096));
        string rotated = json.Replace("\"width\":720",
            "\"side_data_list\":[{\"rotation\":-90}],\"width\":720");
        Assert.Throws<InvalidDataException>(() =>
            VideoProxyCandidateProfile.ValidateOutputJson(
                Encoding.UTF8.GetBytes(rotated), 4096));
        Assert.ThrowsAny<Exception>(() =>
            VideoProxyCandidateProfile.ValidateOutputJson(
                Encoding.UTF8.GetBytes("{\"streams\":[]}"), 4096));
    }

    [Fact]
    public void Fast_start_requires_ftyp_moov_before_mdat_and_complete_box_boundaries()
    {
        string path = Path.Combine(Path.GetTempPath(),
            "photoidentity-video-proxy-box-" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            File.WriteAllBytes(path, Boxes("ftyp", "free", "moov", "mdat"));
            VideoProxyCandidateProfile.ValidateFastStart(path);
            File.WriteAllBytes(path, Boxes("ftyp", "mdat", "moov"));
            Assert.Throws<InvalidDataException>(() =>
                VideoProxyCandidateProfile.ValidateFastStart(path));
            File.WriteAllBytes(path, Boxes("free", "ftyp", "moov", "mdat"));
            Assert.Throws<InvalidDataException>(() =>
                VideoProxyCandidateProfile.ValidateFastStart(path));
            byte[] corrupt = Boxes("ftyp", "moov", "mdat");
            corrupt[0] = 0xff;
            File.WriteAllBytes(path, corrupt);
            Assert.Throws<InvalidDataException>(() =>
                VideoProxyCandidateProfile.ValidateFastStart(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task Revoked_photo_priority_prevents_independent_probe_launch()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(),
            "photoidentity-video-probe-denied-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, "candidate.mp4");
            File.WriteAllBytes(file, Boxes("ftyp", "moov", "mdat"));
            int observed = 0;
            var validator = new VideoProxyOutputValidator(
                Path.Combine(root, "unapproved-ffprobe.exe"),
                new string('a', 64), root);
            VideoProxyValidationException failure =
                await Assert.ThrowsAsync<VideoProxyValidationException>(() =>
                    validator.ValidateAsync(file, _ =>
                    {
                        Interlocked.Increment(ref observed);
                        return Task.FromResult(
                            PhotoIdentity.Video.VideoExecutionPermit.Deny("photo-priority"));
                    }));
            Assert.Equal("probe-not-started", failure.ReasonCode);
            Assert.Null(failure.ToolExitCode);
            Assert.Equal(1, observed);
            Assert.True(File.Exists(file)); // never modified or published
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] Boxes(params string[] types)
    {
        using MemoryStream file = new();
        Span<byte> header = stackalloc byte[8];
        foreach (string type in types)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header[..4], 48);
            Encoding.ASCII.GetBytes(type, header[4..]);
            file.Write(header);
            file.Write(new byte[40]);
        }
        return file.ToArray();
    }

    private static byte[] Probe(string? streams = null) => Encoding.UTF8.GetBytes(
        """
        {"format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"10.5","size":"4096"},
         "streams":
        """ +
        (streams ?? """
        [{"codec_type":"video","codec_name":"h264","pix_fmt":"yuv420p",
          "width":720,"height":404,"r_frame_rate":"30/1",
          "color_transfer":"bt709","color_primaries":"bt709","color_space":"bt709"},
         {"codec_type":"audio","codec_name":"aac","channels":2}]
        """) + "}");

    private static VideoRevisionInspection Input() => new(
        AssetRevisionId.From(Guid.NewGuid()),
        "supported", null, "mov,mp4", "h264", "High", "aac", "yuv420p", "bt709",
        1920, 1080, 0, 10.5m, "30/1",
        null, null, null, null, null, null,
        DateTimeOffset.UtcNow, new string('a', 64), "wi0151-inspection-v2");

    private static VideoRevisionInspection Inspection(int rotation, int width,
        int height, string? audio = "aac") => new(
            AssetRevisionId.From(Guid.NewGuid()), "supported", null, null,
            "h264", null, audio, "yuvj420p", "bt709", width, height,
            rotation, 3m, null, null, null, null, null, null, null,
            DateTimeOffset.UtcNow, new string('0', 64),
            VideoRec709FullRangeEvaluationProfile.Version);

    [Fact]
    public void Output_must_preserve_display_orientation_audio_and_duration()
    {
        Assert.True(VideoProxyOutputValidator.MatchesExpectedOutput(
            Inspection(0, 1920, 1080), new(720, 406, true, 3)));
        Assert.True(VideoProxyOutputValidator.MatchesExpectedOutput(
            Inspection(90, 1920, 1080), new(406, 720, true, 3)));
        Assert.True(VideoProxyOutputValidator.MatchesExpectedOutput(
            Inspection(0, 1080, 1920, audio: null), new(406, 720, false, 3)));
        Assert.False(VideoProxyOutputValidator.MatchesExpectedOutput(
            Inspection(90, 1920, 1080), new(720, 406, true, 3)));
        Assert.False(VideoProxyOutputValidator.MatchesExpectedOutput(
            Inspection(0, 1920, 1080), new(720, 406, false, 3)));
        Assert.False(VideoProxyOutputValidator.MatchesExpectedOutput(
            Inspection(0, 1920, 1080), new(720, 406, true, 5)));
    }
}
