using PhotoIdentity.Api;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>#1037: which inputs are admitted and how HLG is converted. Synthetic metadata only.</summary>
public sealed class VideoHlgProxyProfileTests
{
    private static VideoRevisionInspection Inspection(
        string? transfer, string pixels = "yuv420p10le", string codec = "hevc") => new(
        AssetRevisionId.From(Guid.NewGuid()),
        "supported", null, "mov,mp4", codec, "Main 10", "aac",
        pixels, transfer, 1920, 1080, 90, 10.5m, "30/1",
        null, null, null, null, null, null,
        DateTimeOffset.UtcNow, new string('a', 64), "wi0212-ffprobe-metadata-v3");

    [Theory]
    [InlineData("bt709", "yuv420p", true)]
    [InlineData("arib-std-b67", "yuv420p10le", true)]
    [InlineData(null, "yuv420p", true)]
    [InlineData("unknown", "yuvj420p", true)]
    [InlineData(null, "yuv420p10le", false)] // Dolby-Vision-only looks like this
    [InlineData("smpte2084", "yuv420p10le", false)]
    [InlineData("arib-std-b67", "yuvj420p", false)] // skipped, not admitted and then failed
    public void Policy_admits_sdr_hlg_and_unmarked_8_bit_but_not_pq(
        string? transfer, string pixels, bool admitted) =>
        Assert.Equal(admitted, VideoApprovedInputPolicy.IsApproved(
            Inspection(transfer, pixels), 1024));

    [Fact]
    public void Policy_sql_uses_the_shared_colour_rule()
    {
        Assert.Contains(VideoColourSignal.AdmittedSql("metadata"),
            VideoApprovedInputPolicy.MetadataPredicate, StringComparison.Ordinal);
        Assert.DoesNotContain("color_transfer='bt709'\n", VideoApprovedInputPolicy.MetadataPredicate);
    }

    [Theory]
    [InlineData("arib-std-b67", "yuv420p10le", VideoProxyInputClass.Hlg)]
    [InlineData("bt709", "yuvj420p", VideoProxyInputClass.FullRange)]
    [InlineData(null, "yuvj420p", VideoProxyInputClass.FullRange)]
    [InlineData(null, "yuv420p", VideoProxyInputClass.Sdr)]
    [InlineData("bt709", "yuv420p10le", VideoProxyInputClass.Sdr)]
    public void Each_admitted_input_resolves_to_an_eligible_preset(
        string? transfer, string pixels, VideoProxyInputClass expected)
    {
        Assert.Equal(expected, VideoProxyEncodingProfiles.InputClassOf(transfer, pixels));
        foreach (string quality in new[] {
            VideoProxyEncodingProfiles.StandardKey, VideoProxyEncodingProfiles.CompactKey })
        {
            VideoProxyEncodingProfile profile =
                VideoProxyEncodingProfiles.ResolveForInput(quality, expected);
            Assert.True(VideoProxyEncodingProfiles.IsEligible(profile, Inspection(transfer, pixels)));
        }
    }

    [Fact]
    public void Hlg_presets_are_new_versions_and_reject_other_inputs()
    {
        VideoProxyEncodingProfile hlg = VideoProxyEncodingProfiles.ResolveForInput(
            VideoProxyEncodingProfiles.StandardKey, VideoProxyInputClass.Hlg);
        VideoProxyEncodingProfile compact = VideoProxyEncodingProfiles.ResolveForInput(
            VideoProxyEncodingProfiles.CompactKey, VideoProxyInputClass.Hlg);
        Assert.Equal("wi1037-hlg-tonemap-sdr-720p-v1", hlg.Version);
        Assert.Equal("wi1037-hlg-tonemap-sdr-540p-compact-v1", compact.Version);
        Assert.Contains(hlg.Version, VideoColourSignal.PlayableProxyPresetsSql);
        Assert.Contains(compact.Version, VideoColourSignal.PlayableProxyPresetsSql);
        Assert.False(VideoProxyEncodingProfiles.IsEligible(hlg, Inspection("smpte2084")));
        Assert.False(VideoProxyEncodingProfiles.IsEligible(hlg, Inspection("bt709", "yuv420p")));
        Assert.False(VideoProxyEncodingProfiles.IsEligible(
            VideoProxyEncodingProfiles.Standard, Inspection("arib-std-b67")));
    }

    [Fact]
    public void Hlg_arguments_scale_first_then_tone_map_to_bt709()
    {
        string source = Path.GetFullPath("staged-hlg.mov");
        string workspace = Path.GetFullPath("hlg-workspace");
        string[] standard = [.. VideoProxyEncodingProfiles.Standard.BuildArguments(source, workspace)];
        string[] hlg = [.. VideoProxyEncodingProfiles.Hlg.BuildArguments(source, workspace)];
        string[] compact = [.. VideoProxyEncodingProfiles.HlgCompact.BuildArguments(source, workspace)];
        static string Arg(string[] args, string key) => args[Array.IndexOf(args, key) + 1];

        Assert.Equal(
            "scale=w=720:h=720:force_original_aspect_ratio=decrease:force_divisible_by=2," +
            VideoHlgProxyProfile.ToneMap + ",fps=30", Arg(hlg, "-vf"));
        Assert.StartsWith("scale=w=540:h=540:", Arg(compact, "-vf"));
        Assert.Contains("tonemap=tonemap=hable", Arg(compact, "-vf"));
        Assert.Equal(("26", "1400k", "80k"),
            (Arg(compact, "-crf"), Arg(compact, "-maxrate"), Arg(compact, "-b:a")));
        // Everything but the filter is the standard recipe, BT.709 tags included.
        Assert.Equal(standard.Where((_, i) => i != Array.IndexOf(standard, "-vf") + 1),
            hlg.Where((_, i) => i != Array.IndexOf(hlg, "-vf") + 1));
        Assert.Equal("bt709", Arg(hlg, "-color_trc"));
    }

    [Fact]
    public void Face_frames_use_the_same_tone_map_only_for_hlg()
    {
        string source = Path.GetFullPath("staged-hlg.mov");
        string workspace = Path.GetFullPath("face-workspace");
        var sample = new VideoFrameSample(1_000, null);
        string[] sdr = [.. VideoFaceNativeFrameProfile.BuildArguments(source, workspace, sample, 5_000)];
        string[] hlg = [.. VideoFaceNativeFrameProfile.BuildArguments(
            source, workspace, sample, 5_000, toneMapHlg: true)];
        Assert.Equal("format=yuv420p", sdr[Array.IndexOf(sdr, "-vf") + 1]);
        Assert.Equal(VideoHlgProxyProfile.ToneMap, hlg[Array.IndexOf(hlg, "-vf") + 1]);
        Assert.DoesNotContain(hlg, a => a.Contains("scale=w=", StringComparison.Ordinal));
    }

    private static byte[] Probe(string transfer, string primaries = "bt2020",
        string space = "bt2020nc", int width = 1920) => System.Text.Encoding.UTF8.GetBytes($$"""
        {"format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"10.5","size":"1024"},
         "streams":[
          {"codec_type":"video","codec_name":"hevc","pix_fmt":"yuv420p10le",
           "color_transfer":"{{transfer}}","color_primaries":"{{primaries}}",
           "color_space":"{{space}}","width":{{width}},"height":1080},
          {"codec_type":"audio","codec_name":"aac"},
          {"codec_type":"data"}]}
        """);

    [Fact]
    public void Staged_hlg_probe_accepts_bt2020_hlg_and_rejects_pq_and_other_primaries()
    {
        VideoRevisionInspection current = Inspection("arib-std-b67");
        VideoHlgProxyProfile.ValidateInputProbeJson(Probe("arib-std-b67"), current);

        string Reject(byte[] probe, VideoRevisionInspection inspection) =>
            Assert.Throws<VideoFullRangeInputRejectionException>(() =>
                VideoHlgProxyProfile.ValidateInputProbeJson(probe, inspection)).ReasonCode;
        Assert.Equal("source-hlg-signalling-unproven", Reject(Probe("smpte2084"), current));
        Assert.Equal("source-hlg-signalling-unproven", Reject(Probe("arib-std-b67", "bt709"), current));
        Assert.Equal("source-geometry-mismatch", Reject(Probe("arib-std-b67", width: 1280), current));
        Assert.Equal("source-registered-class-ineligible",
            Reject(Probe("smpte2084"), Inspection("smpte2084")));
    }

    [Fact]
    public void Full_range_probe_accepts_missing_tags_only_for_an_unmarked_source()
    {
        byte[] untagged = System.Text.Encoding.UTF8.GetBytes("""
            {"format":{"format_name":"mov,mp4","duration":"10.5","size":"4096"},
             "streams":[{"codec_type":"video","codec_name":"h264","pix_fmt":"yuvj420p",
               "color_range":"pc","width":1920,"height":1080,"side_data_list":[{"rotation":90}]},
              {"codec_type":"audio","codec_name":"aac"}]}
            """);
        VideoRec709FullRangeEvaluationProfile.ValidateInputProbeJson(
            untagged, Inspection(null, "yuvj420p", "h264"), 4096);
        Assert.Equal("source-bt709-signalling-unproven",
            Assert.Throws<VideoFullRangeInputRejectionException>(() =>
                VideoRec709FullRangeEvaluationProfile.ValidateInputProbeJson(
                    untagged, Inspection("bt709", "yuvj420p", "h264"), 4096)).ReasonCode);
    }
}
