using PhotoIdentity.Core;
using PhotoIdentity.Faces;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Core.Geometry;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>Fully synthetic native pixels, detector and embeddings. No video/model files or DB.</summary>
public sealed class VideoFaceNativeFrameTests
{
    private static ModelDescriptor DetectorDescriptor => new(
        new ModelId("yunet-2023mar-fp32"), ModelRole.FaceDetection,
        ModelFormat.Onnx,
        new Sha256Digest("8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4"),
        new ImageSize(640, 640), "onnxruntime", "MIT", "synthetic");

    private static ModelDescriptor EmbedderDescriptor => new(
        new ModelId("sface-2021dec-fp32"), ModelRole.FaceEmbedding,
        ModelFormat.Onnx,
        new Sha256Digest("0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79"),
        new ImageSize(112, 112), "onnxruntime", "Apache-2.0", "synthetic",
        outputDimensions: 128, distanceMetric: DistanceMetric.Cosine,
        alignmentProtocol: new AlignmentProtocolId("sface-five-point-v1"));

    private static ImageFrame Frame(int width = 1600, int height = 900) =>
        new(new ImageSize(width, height), PixelFormat.Bgr24,
            width * 3, new byte[width * height * 3]);

    private static DetectedFaceCandidate Face() =>
        new(new NormalizedBoundingBox(.15, .2, .04, .08),
            new NormalizedFaceLandmarks(
                new NormalizedPoint(.16, .22), new NormalizedPoint(.18, .22),
                new NormalizedPoint(.17, .24),
                new NormalizedPoint(.16, .26), new NormalizedPoint(.18, .26)), .99);

    [Fact]
    public void Native_frame_profile_never_downscales_or_upsamples_and_preserves_rotation()
    {
        string root = Path.GetFullPath(Path.GetTempPath());
        string staged = Path.Combine(root, "verified-input.mp4");
        IReadOnlyList<string> args = VideoFaceNativeFrameProfile.BuildArguments(
            staged, root, new VideoFrameSample(1250, null), 2500);
        Assert.Contains("-autorotate", args);
        Assert.Contains("1.250", args);
        Assert.Equal("format=yuv420p", args[args.ToList().IndexOf("-vf") + 1]);
        Assert.DoesNotContain(args, s => s.Contains("scale=", StringComparison.Ordinal));
        Assert.DoesNotContain(args, s => s.Contains("pad=", StringComparison.Ordinal));
        Assert.DoesNotContain(args, s => s.Contains("crop=", StringComparison.Ordinal));
        Assert.DoesNotContain("-s", args);
        Assert.Equal(Path.Combine(root, VideoFaceNativeFrameProfile.OutputName), args[^1]);
        // Seek before decoding: -ss is an input option.
        Assert.True(args.ToList().IndexOf("-ss") < args.ToList().IndexOf("-i"));
        Assert.Contains("-protocol_whitelist", args);
        Assert.Equal(1, args.Count(a => a == "-i"));

        foreach (long invalid in new long[] { -1, 2500, 3000 })
            Assert.Throws<ArgumentException>(() =>
                VideoFaceNativeFrameProfile.BuildArguments(
                    staged, root, new VideoFrameSample(invalid, null), 2500));
        Assert.Throws<ArgumentException>(() =>
            VideoFaceNativeFrameProfile.BuildArguments(
                "relative.mov", root, new VideoFrameSample(1000, null), 2500));

        VideoFaceNativeFrameProfile.ValidateDecodedImage(Frame(1600, 900));
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceNativeFrameProfile.ValidateDecodedImage(Frame(3841, 1)));
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceNativeFrameProfile.ValidateDecodedImage(
                new ImageFrame(new ImageSize(1, 1), PixelFormat.Rgb24, 3,
                    new byte[3])));
    }

    [Fact]
    public void JPEG_dimensions_are_checked_before_decoding_and_oversized_faces_are_never_resized()
    {
        byte[] header = new byte[24];
        header[0] = 0xff;
        header[1] = 0xd8;
        header[2] = 0xff;
        header[3] = 0xc0; // Baseline JPEG SOF.
        header[4] = 0;
        header[5] = 17; // Marker segment length.
        header[6] = 8; // 8-bit precision.
        header[7] = 3;
        header[8] = 132; // Native height = 900.
        header[9] = 6;
        header[10] = 64; // Native width = 1600.
        Assert.Equal(new ImageSize(1600, 900),
            VideoFaceNativeFrameProfile.ReadBoundedJpegSize(header));
        header[9] = 15;
        header[10] = 1; // Width 3841, never rescale.
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceNativeFrameProfile.ReadBoundedJpegSize(header));
        header[9] = 6;
        header[10] = 64;
        header[4] = 0;
        header[5] = 1; // Invalid segment length.
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceNativeFrameProfile.ReadBoundedJpegSize(header));
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceNativeFrameProfile.ReadBoundedJpegSize(new byte[25]));
    }

    [Fact]
    public async Task Native_YuNet_SFace_observation_uses_original_dimensions_and_independent_faces()
    {
        var detector = new FakeDetector([Face(), Face()]);
        var embedder = new FakeEmbedder();
        var aligner = new FakeAligner();
        var analyzer = new VideoFaceNativeFrameAnalyzer(detector, aligner, embedder);

        IReadOnlyList<PhotoIdentity.Persistence.Postgres.VideoFaceEmbeddingObservation> found =
            await analyzer.AnalyzeAsync(Frame(1600, 900), 1, 1250);

        Assert.Equal(2, found.Count);
        Assert.Equal([0, 1], found.Select(f => f.FaceOrdinal).ToArray());
        Assert.All(found, f =>
        {
            Assert.Equal(1600, f.FrameWidth);
            Assert.Equal(900, f.FrameHeight);
            Assert.Equal(1250, f.TimestampMs);
            Assert.Equal(1, f.FrameOrdinal);
            Assert.Equal(.04, f.Width);
            Assert.Equal(128, f.Embedding.Dimensions);
        });
        Assert.Equal(2, aligner.Calls);
        Assert.Equal(2, embedder.Calls);
    }

    [Fact]
    public async Task Oversized_detection_batch_and_wrong_model_fail_before_inference()
    {
        var huge = new VideoFaceNativeFrameAnalyzer(
            new FakeDetector(Enumerable.Repeat(Face(), 33).ToArray()),
            new FakeAligner(), new FakeEmbedder());
        InvalidDataException overLimit = await Assert.ThrowsAsync<InvalidDataException>(() =>
            huge.AnalyzeAsync(Frame(), 0, 1000));
        Assert.Equal("face-detection-overflow", VideoFaceFailureEvidence.Read(overLimit));
        VideoAttemptFailureDiagnostic capacity = VideoAttemptFailureDiagnostics
            .Sanitize(VideoAttemptFailureDiagnostics.FromException(overLimit));
        Assert.Equal("invalid-media-evidence", capacity.FailureClass);
        Assert.Equal("face-detection-overflow", capacity.SupervisorCheckpoint);

        var wrong = new VideoFaceNativeFrameAnalyzer(
            new FakeDetector([Face()]),
            new FakeAligner(), new FakeEmbedder(
                new ModelDescriptor(new ModelId("sface-2021dec-fp32"),
                    ModelRole.FaceEmbedding, ModelFormat.Onnx,
                    new Sha256Digest(new string('a', 64)),
                    new ImageSize(112, 112), "onnxruntime", "Apache-2.0", "synthetic",
                    outputDimensions: 128, distanceMetric: DistanceMetric.Cosine,
                    alignmentProtocol: new AlignmentProtocolId("sface-five-point-v1"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            wrong.AnalyzeAsync(Frame(64, 64), 0, 1000));

        var normal = new VideoFaceNativeFrameAnalyzer(
            new FakeDetector([]), new FakeAligner(), new FakeEmbedder());
        Assert.Empty(await normal.AnalyzeAsync(Frame(64, 64), 0, 1000));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            normal.AnalyzeAsync(Frame(64, 64),
                VideoFaceEvidenceLeaseIdentity.MaximumFrames, 1000));
    }

    [Fact]
    public async Task Only_usable_faces_are_embedded()
    {
        // On a 1000 px square frame, a 0.0319 box is 31.9 px and 0.032 is 32 px.
        var detector = new FakeDetector([
            Face(.032, .99), Face(.0319, .99), Face(.05, .80), Face(.05, .79)]);
        var embedder = new FakeEmbedder();
        var analyzer = new VideoFaceNativeFrameAnalyzer(detector, new FakeAligner(), embedder);

        IReadOnlyList<VideoFaceEmbeddingObservation> found =
            await analyzer.AnalyzeAsync(Frame(1000, 1000), 0, 0);

        Assert.Equal([.032, .05], found.Select(f => f.Width).ToArray());
        Assert.Equal([.99, .80], found.Select(f => f.Confidence).ToArray());
        Assert.Equal(2, embedder.Calls);
    }

    [Fact]
    public void Faces_to_review_are_best_first_without_near_duplicates()
    {
        // Same person (similarity 1) in two frames: the larger face is kept.
        VideoFaceEmbeddingObservation small = Observation(0, .05, .99, Unit(0));
        VideoFaceEmbeddingObservation large = Observation(1, .10, .99, Unit(0));
        // Similarity exactly 0.50 counts as the same face; just below is kept.
        VideoFaceEmbeddingObservation half = Observation(2, .04, .99, HalfwayToAxisZero());
        VideoFaceEmbeddingObservation other = Observation(3, .04, .99, Mix(0.49));

        IReadOnlyList<VideoFaceEmbeddingObservation> kept =
            VideoFacesToReview.Select([small, half, other, large]);

        Assert.Equal([large, other], kept);
        Assert.Empty(VideoFacesToReview.Select([]));
    }

    [Theory]
    [InlineData("native-frame-extraction")]
    [InlineData("native-frame-validation")]
    [InlineData("face-detector")]
    [InlineData("face-detection-overflow")]
    [InlineData("face-alignment")]
    [InlineData("face-embedding")]
    [InlineData("face-observation-validation")]
    public void Native_face_checkpoint_survives_worker_sanitization_without_private_data(
        string checkpoint)
    {
        InvalidDataException error = new(
            @"Private face observation at C:\private\family.mov for Alice");
        VideoFaceFailureEvidence.Mark(error, checkpoint);
        VideoAttemptFailureDiagnostic reported =
            VideoAttemptFailureDiagnostics.Sanitize(
                VideoAttemptFailureDiagnostics.FromException(error));

        Assert.Equal("invalid-media-evidence", reported.FailureClass);
        Assert.Equal(checkpoint, reported.SupervisorCheckpoint);
        Assert.DoesNotContain("private", reported.ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alice", reported.ToString());
    }

    [Fact]
    public void Native_FFmpeg_exit_code_is_numeric_and_checkpoint_is_strictly_allowlisted()
    {
        var error = VideoFaceFailureEvidence.Mark(
            new InvalidDataException("External FFmpeg diagnostics are never output."),
            "native-frame-extraction", toolExitCode: 1);

        VideoAttemptFailureDiagnostic reported =
            VideoAttemptFailureDiagnostics.Sanitize(
                VideoAttemptFailureDiagnostics.FromException(error));
        Assert.Equal("native-frame-extraction", reported.SupervisorCheckpoint);
        Assert.Equal(1, reported.ToolExitCode);
        Assert.Throws<ArgumentException>(() => VideoFaceFailureEvidence.Mark(
            new InvalidDataException("sensitive"),
            @"C:\private\source\video.mp4"));
        Assert.Null(VideoFaceFailureEvidence.Read(
            new InvalidDataException("without application checkpoint")));

        InvalidDataException validation = new("decoder details stay private");
        VideoFaceFailureEvidence.Mark(validation, "native-frame-validation");
        Assert.Null(VideoFaceFailureEvidence.ReadExitCode(validation));
    }

    [Fact]
    public async Task CLIP_frame_evidence_lease_cannot_authorize_native_face_processing()
    {
        // Refusal occurs before opening a real DB, original or model file.
        await using PostgresCatalogueDatabase database = new(
            "Host=localhost;Database=unreachable_synthetic;Username=synthetic;Password=synthetic");
        string root = Path.GetFullPath(Path.GetTempPath());
        var producer = new VideoFaceNativeEvidenceProducer(database,
            new VideoFaceNativeProducerOptions(
                root, Path.Combine(root, "not-ffmpeg.exe"),
                new string('a', 64), root, root));
        var leased = new VideoProcessingJobLease(
            Guid.NewGuid(), AssetRevisionId.New(), Guid.NewGuid(),
            "FrameEvidence", VideoFrameSamplingPlanner.PolicyVersion,
            VideoFaceNativeFrameProfile.Version, new string('a', 64),
            1000, 100000000, 2, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            producer.ProduceAsync(leased));
    }

    private static DetectedFaceCandidate Face(double size, double confidence) =>
        new(new NormalizedBoundingBox(.1, .1, size, size),
            new NormalizedFaceLandmarks(
                new NormalizedPoint(.11, .11), new NormalizedPoint(.12, .11),
                new NormalizedPoint(.115, .115),
                new NormalizedPoint(.11, .12), new NormalizedPoint(.12, .12)), confidence);

    private static VideoFaceEmbeddingObservation Observation(
        int frame, double size, double confidence, EmbeddingVector vector) =>
        new(frame, frame * 1000L, 0, 1000, 1000, .1, .1, size, size, vector, confidence);

    private static EmbeddingVector Unit(int axis)
    {
        float[] data = new float[128];
        data[axis] = 1f;
        return new EmbeddingVector(data);
    }

    /// <summary>Cosine similarity to axis 0 is exactly 1/2.</summary>
    private static EmbeddingVector HalfwayToAxisZero()
    {
        float[] data = new float[128];
        data[0] = data[1] = data[2] = data[3] = 1f;
        return new EmbeddingVector(data);
    }

    /// <summary>A unit vector whose cosine similarity to axis 0 is <paramref name="similarity"/>.</summary>
    private static EmbeddingVector Mix(double similarity)
    {
        float[] data = new float[128];
        data[0] = (float)similarity;
        data[1] = (float)Math.Sqrt(1 - similarity * similarity);
        return new EmbeddingVector(data);
    }

    private sealed class FakeDetector(IReadOnlyList<DetectedFaceCandidate> faces)
        : IFaceDetector
    {
        public ModelDescriptor Descriptor => DetectorDescriptor;
        public Task<IReadOnlyList<DetectedFaceCandidate>> DetectAsync(
            ImageFrame image, CancellationToken token) =>
            Task.FromResult(faces);
    }

    private sealed class FakeAligner : IFaceAligner
    {
        public int Calls { get; private set; }
        public Task<AlignedFace> AlignAsync(ImageFrame frame, DetectedFaceCandidate face,
            AlignmentProtocolId protocol, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new AlignedFace(frame, protocol));
        }
    }

    private sealed class FakeEmbedder(ModelDescriptor? descriptor = null)
        : IFaceEmbedder
    {
        public int Calls { get; private set; }
        public ModelDescriptor Descriptor => descriptor ?? EmbedderDescriptor;
        public Task<EmbeddingVector> EmbedAsync(AlignedFace face, CancellationToken token)
        {
            Calls++;
            float[] data = new float[128];
            data[0] = 1f;
            return Task.FromResult(new EmbeddingVector(data));
        }
    }
}
