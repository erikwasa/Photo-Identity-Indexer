using PhotoIdentity.Api;
using PhotoIdentity.Recognition.Onnx.Models;
using PhotoIdentity.Video;
using PhotoIdentity.Web;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// #1039: a missing face model or analysis configuration is reported with a
/// fixed code and a plain Settings message, never as "no work". Uses only
/// the repository's model manifests and empty placeholder files in temp.
/// </summary>
public sealed class VideoFaceReadinessTests
{
    [Fact]
    public async Task Models_missing_gives_the_code_and_the_install_message()
    {
        string models = EmptyTempDirectory();
        try
        {
            bool installed = await VideoFaceReadiness.ModelsInstalledAsync(
                Manifests(), models, CancellationToken.None);
            Assert.False(installed);

            string? code = VideoFaceReadiness.BlockedCode(
                faceWorkWaiting: true, configured: true, installed);
            Assert.Equal("video-faces-models-missing", code);
            Assert.True(VideoFaceReadiness.IsBlocked(code));
            Assert.Contains("not installed", VideoProcessingStatusMessages.ForResult(code));
            Assert.Equal(
                "./models/install-models.ps1 -Id yunet-2023mar-fp32,sface-2021dec-fp32",
                VideoProcessingStatusMessages.FaceModelsInstallCommand);
        }
        finally { Directory.Delete(models, recursive: true); }
    }

    [Fact]
    public void Missing_analysis_configuration_gives_its_own_code_and_message()
    {
        string? code = VideoFaceReadiness.BlockedCode(
            faceWorkWaiting: true, configured: false, modelsInstalled: false);
        Assert.Equal("video-faces-not-configured", code);
        Assert.True(VideoFaceReadiness.IsBlocked(code));
        Assert.Contains("configuration", VideoProcessingStatusMessages.ForResult(code));
    }

    [Fact]
    public async Task Models_present_gives_no_code_and_no_message()
    {
        string models = EmptyTempDirectory();
        try
        {
            ModelManifestLoader loader = new();
            foreach (string id in new[] {
                VideoFaceEvidenceLeaseIdentity.DetectorModelId,
                VideoFaceEvidenceLeaseIdentity.EmbedderModelId })
            {
                ModelManifest manifest = await loader.LoadAsync(
                    Path.Combine(Manifests(), id + ".json"), CancellationToken.None);
                await File.WriteAllBytesAsync(Path.Combine(models, manifest.FileName), []);
            }

            bool installed = await VideoFaceReadiness.ModelsInstalledAsync(
                Manifests(), models, CancellationToken.None);
            Assert.True(installed);
            string? code = VideoFaceReadiness.BlockedCode(
                faceWorkWaiting: true, configured: true, installed);
            Assert.Null(code);
            Assert.False(VideoFaceReadiness.IsBlocked("video-faces-published"));
            Assert.Null(VideoProcessingStatusMessages.ForResult("video-faces-published"));
        }
        finally { Directory.Delete(models, recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void No_face_work_waiting_gives_no_code_and_no_message(
        bool configured, bool installed)
    {
        Assert.Null(VideoFaceReadiness.BlockedCode(
            faceWorkWaiting: false, configured, installed));
        Assert.Null(VideoProcessingStatusMessages.ForResult("no-eligible-video"));
        Assert.Null(VideoProcessingStatusMessages.ForResult(null));
    }

    [Fact]
    public void Warning_is_logged_when_first_seen_and_not_every_cycle()
    {
        const string missing = VideoFaceReadiness.ModelsMissing;
        Assert.True(VideoFaceReadiness.ShouldWarn(null, missing));
        Assert.False(VideoFaceReadiness.ShouldWarn(missing, missing));
        Assert.False(VideoFaceReadiness.ShouldWarn(missing, null));
        Assert.True(VideoFaceReadiness.ShouldWarn(
            VideoFaceReadiness.NotConfigured, missing));
    }

    [Fact]
    public void Settings_page_and_archive_step_use_the_codes()
    {
        string root = RepositoryRoot();
        string page = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Web",
            "Components", "VideoProcessingSettings.razor"));
        string archive = File.ReadAllText(Path.Combine(root, "src", "PhotoIdentity.Api",
            "VideoArchiveProcessingService.cs"));
        Assert.Contains("VideoProcessingStatusMessages.ForResult(Status.LastResult)", page);
        Assert.Contains("@VideoProcessingStatusMessages.FaceModelsInstallCommand", page);
        Assert.Contains("facesBlocked ?? \"no-eligible-video\"", archive);
    }

    private static string Manifests() =>
        Path.Combine(RepositoryRoot(), "models", "manifests");

    private static string EmptyTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "pii-face-readiness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PhotoIdentity.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root missing.");
    }
}
