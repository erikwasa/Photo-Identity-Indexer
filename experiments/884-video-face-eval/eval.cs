#:project ../../src/PhotoIdentity.Core/PhotoIdentity.Core.csproj
#:project ../../src/PhotoIdentity.Imaging.OpenCv/PhotoIdentity.Imaging.OpenCv.csproj
#:project ../../src/PhotoIdentity.Recognition.Onnx/PhotoIdentity.Recognition.Onnx.csproj
#:project ../../src/PhotoIdentity.Persistence.Postgres/PhotoIdentity.Persistence.Postgres.csproj
#:project ../../src/PhotoIdentity.VideoProcessing/PhotoIdentity.VideoProcessing.csproj
#:package OpenCvSharp4.runtime.win
#:property PublishAot=false

// Spike #884. Prints aggregate numbers only. See README.md for definitions.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Core.Recognition;
using PhotoIdentity.Core.Review;
using PhotoIdentity.Imaging.OpenCv;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Recognition.Onnx.Models;
using PhotoIdentity.Recognition.Onnx.SFace;
using PhotoIdentity.Recognition.Onnx.YuNet;
using PhotoIdentity.VideoProcessing;

string stage = "arguments";
try
{
    switch (args)
    {
        case ["self-test"]:
            SelfTest.Run();
            break;
        case ["smoke", var ffmpeg, var ffprobe, var models, var clip]:
            await SmokeAsync(ffmpeg, ffprobe, models, clip);
            break;
        case ["tune" or "holdout", var ffmpeg, var ffprobe, var models]:
            await EvaluateAsync(args[0], ffmpeg, ffprobe, models);
            break;
        default:
            Console.Error.WriteLine("Usage: self-test | smoke <ffmpeg> <ffprobe> <models> <clip> | tune|holdout <ffmpeg> <ffprobe> <models>");
            return 2;
    }
    return 0;
}
catch (StopException stop)
{
    Console.Error.WriteLine(stop.Message); // Messages are written here and never hold names or paths.
    return 1;
}
catch (Exception error)
{
    // Other messages can contain private paths, so only the type is shown.
    Console.Error.WriteLine($"Failed at stage '{stage}': {error.GetType().Name}");
    return 1;
}

async Task SmokeAsync(string ffmpeg, string ffprobe, string models, string clip)
{
    stage = "models";
    using FaceModels faces = await FaceModels.LoadAsync(models);
    stage = "smoke";
    VideoResult result = await Video.AnalyzeAsync(ffmpeg, ffprobe, faces, clip, maximumFrames: 12);
    Print(new
    {
        seconds = Math.Round(result.Seconds),
        megabytes = result.Megabytes,
        result.FramesRequested,
        result.FramesFailed,
        facesDetected = result.Detected,
        usableFaces = result.Faces.Count,
        extractSecondsPerFrame = Math.Round(result.ExtractSeconds / result.FramesRequested, 2),
        slowestExtractSeconds = Math.Round(result.SlowestExtractSeconds, 2),
        inferSecondsPerFrame = Math.Round(result.InferSeconds / result.FramesRequested, 2),
    });
}

async Task EvaluateAsync(string split, string ffmpeg, string ffprobe, string models)
{
    stage = "labels";
    string root = Environment.GetEnvironmentVariable("PHOTOID_EVAL_ROOT")
        ?? Environment.GetEnvironmentVariable("PHOTOID_EVAL_ROOT", EnvironmentVariableTarget.User)
        ?? throw new StopException("PHOTOID_EVAL_ROOT is not set.");
    List<Label> labels = Labels.Parse(File.ReadAllBytes(Path.Combine(root, "labels.csv")));
    Dictionary<string, string> files = Directory.EnumerateFiles(root)
        .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".mov" or ".mp4")
        .ToDictionary(file => Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase);
    string[] videoIds = labels.Select(label => label.VideoId)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    if (videoIds.Any(id => !files.ContainsKey(id)))
        throw new StopException("A labelled video has no matching file.");

    stage = "split";
    string splitFile = Path.Combine(root, "split.json");
    Dictionary<string, string> assignment;
    if (File.Exists(splitFile))
    {
        assignment = new(JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(splitFile))!, StringComparer.OrdinalIgnoreCase);
        if (!assignment.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(videoIds))
            throw new StopException("The labelled videos changed after the split was fixed.");
    }
    else
    {
        assignment = Split.Assign(videoIds);
        File.WriteAllText(splitFile, JsonSerializer.Serialize(assignment));
    }

    stage = "catalogue lookup";
    await using Catalogue catalogue = await Catalogue.OpenAsync();
    (Dictionary<string, Guid> people, List<string> problems) =
        Labels.Lookup(labels.Select(label => label.Person), await catalogue.ReadPeopleAsync());
    string errorFile = Path.Combine(root, "lookup-errors.txt");
    if (problems.Count > 0)
    {
        File.WriteAllLines(errorFile, problems);
        throw new StopException(
            $"{problems.Count} listed name(s) failed the catalogue lookup. See lookup-errors.txt in PHOTOID_EVAL_ROOT.");
    }
    File.Delete(errorFile);

    stage = "models";
    using FaceModels faces = await FaceModels.LoadAsync(models);
    List<(string Id, VideoResult Result)> videos = [];
    foreach (string id in videoIds.Where(id => assignment[id] == split))
    {
        stage = "video";
        videos.Add((id, await Video.AnalyzeAsync(ffmpeg, ffprobe, faces, files[id])));
        Console.Error.WriteLine($"video {videos.Count} done"); // progress only
    }

    stage = "scoring";
    var all = videos.SelectMany(video => video.Result.Faces).ToList();
    await catalogue.RankAsync(faces.Embedder.Descriptor, all);
    Dictionary<Guid, List<EmbeddingVector>> references = await catalogue.ReadReferencesAsync(
        faces.Embedder.Descriptor, people.Values.ToArray());
    foreach (Face face in all)
    {
        foreach ((Guid person, List<EmbeddingVector> vectors) in references)
            face.ListedSimilarity[person] = vectors.Max(vector => face.Vector.CosineSimilarity(vector));
        // The extra reference query must agree with the production scorer wherever they overlap.
        foreach (VideoFaceIdentityScore lead in face.Top)
            if (people.ContainsValue(lead.PersonId) &&
                (!face.ListedSimilarity.TryGetValue(lead.PersonId, out double mine) ||
                 Math.Abs(mine - lead.Similarity) > 1e-9))
                throw new StopException("Listed-person scores disagree with the production scorer.");
    }

    stage = "metrics";
    List<Case> cases = videos.Select(video => new Case(
        labels.Where(label => string.Equals(label.VideoId, video.Id, StringComparison.OrdinalIgnoreCase))
            .Select(label => people[Labels.Key(label.Person)]).ToHashSet(),
        video.Result.FramesRequested, video.Result.Faces)).ToList();
    Score uncapped = Metrics.Compute(cases, null);
    (int Cap, Score Score)[] curve = Metrics.FrameMaximums
        .Select(cap => (cap, Metrics.Compute(cases, cap))).ToArray();
    int? suggested = curve.Where(point =>
            point.Score.WithUsableFace >= uncapped.WithUsableFace - 1 &&
            point.Score.InTop3 >= uncapped.InTop3 - 1)
        .Select(point => (int?)point.Cap).FirstOrDefault();
    VideoResult[] results = videos.Select(video => video.Result).ToArray();
    double videoMinutes = results.Sum(result => result.Seconds) / 60;
    Print(new
    {
        split,
        videos = cases.Count,
        videoMinutes = Math.Round(videoMinutes, 1),
        baseline = uncapped.ToOutput(),
        processingMinutesPerVideoMinute = Math.Round(
            results.Sum(result => result.ExtractSeconds + result.InferSeconds) / 60 / videoMinutes, 2),
        listedPeopleWithoutReferencePhotos = people.Values.Distinct().Count(id => !references.ContainsKey(id)),
        limits = new
        {
            byMaximumFrames = curve.Select(point => new { maximumFrames = point.Cap, score = point.Score.ToOutput() }),
            suggestedMaximumFrames = suggested,
            framesPerVideoMedian = Metrics.Median(results.Select(result => (double)result.FramesRequested)),
            framesPerVideoMaximum = results.Max(result => result.FramesRequested),
            detectedFacesPerVideoMedian = Metrics.Median(results.Select(result => (double)result.Detected)),
            detectedFacesPerVideoMaximum = results.Max(result => result.Detected),
            usableFacesPerVideoMaximum = results.Max(result => result.Faces.Count),
            detectedFacesPerFrameMaximum = results.Max(result => result.MostInOneFrame),
            detectedFacesTotal = results.Sum(result => result.Detected),
            videosWithoutUsableFaces = results.Count(result => result.Faces.Count == 0),
            longestEdgeMaximum = results.Max(result => result.LongestEdge),
            hdrVideos = results.Count(result => result.Hdr),
            facesFailed = results.Sum(result => result.FacesFailed),
            bySize = Groups.Build(results, result => result.Megabytes, 200, 500, "MB"),
            byLength = Groups.Build(results, result => result.Seconds / 60, 1, 3, "min"),
        },
    });
}

static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Output.Options));

static class Output
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}

sealed class StopException(string message) : Exception(message);
sealed record Label(string VideoId, string Person);
sealed record Case(HashSet<Guid> Listed, int Frames, IReadOnlyList<Face> Faces);

sealed record Face(int Frame, double Confidence, double ShortSide, EmbeddingVector Vector)
{
    // Definitions fixed before the baseline run.
    public const double MinimumConfidence = 0.80;
    public const double MinimumShortSide = 32;
    public const double SameListedPerson = 0.363; // OpenCV's published SFace cosine threshold
    public const double SameReviewFace = 0.50;

    public double Quality => Confidence * ShortSide;
    public IReadOnlyList<VideoFaceIdentityScore> Top { get; set; } = [];
    public Dictionary<Guid, double> ListedSimilarity { get; } = [];
    public static bool IsUsable(double confidence, double shortSide) =>
        confidence >= MinimumConfidence && shortSide >= MinimumShortSide;
}

static class Labels
{
    public static List<Label> Parse(byte[] bytes)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); }
        // Excel may have quoted each whole line, so drop quotes before splitting.
        List<Label> labels = text.TrimStart('\uFEFF').Split('\n')
            .Select(line => line.Replace("\"", "").Trim()).Where(line => line.Length > 0).Skip(1)
            .Select(line => line.Split([',', ';'], 2))
            .Select(part => part.Length == 2 && part[0].Trim().Length > 0 && part[1].Trim().Length > 0
                ? new Label(part[0].Trim(), part[1].Trim())
                : throw new StopException("labels.csv has a row without both video_id and person."))
            .ToList();
        return labels.Count > 0 ? labels : throw new StopException("labels.csv has no rows.");
    }

    public static string Key(string name) => name.Trim().Normalize().ToUpperInvariant();

    public static (Dictionary<string, Guid> People, List<string> Problems) Lookup(
        IEnumerable<string> names, IEnumerable<(Guid Id, string Name)> catalogue)
    {
        ILookup<string, Guid> known = catalogue.ToLookup(person => Key(person.Name), person => person.Id);
        Dictionary<string, Guid> people = [];
        List<string> problems = [];
        foreach (string name in names.DistinctBy(Key))
        {
            Guid[] matches = known[Key(name)].ToArray();
            if (matches.Length == 1)
                people[Key(name)] = matches[0];
            else
                problems.Add($"{name}: {(matches.Length == 0 ? "not in the catalogue" : "matches more than one person")}");
        }
        return (people, problems);
    }
}

static class Split
{
    public const int Holdout = 6;

    public static Dictionary<string, string> Assign(IEnumerable<string> videoIds)
    {
        string[] ordered = videoIds.OrderBy(id => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes("884:" + id.ToUpperInvariant()))), StringComparer.Ordinal).ToArray();
        if (ordered.Length < Holdout + 4)
            throw new StopException("At least 10 labelled videos are needed.");
        return ordered.Select((id, index) => (id, part: index < Holdout ? "holdout" : "tune"))
            .ToDictionary(pair => pair.id, pair => pair.part);
    }
}

sealed record Score(
    int Listed, int WithUsableFace, int UsableUpperBound, int InTop3, int WrongVideoHits, int WrongVideoPairs,
    double MedianReview, int MaximumReview, int Automatic, int SemiAutomatic, int Manual, int UnlistedAutomatic)
{
    public object ToOutput() => new
    {
        listedPeople = Listed,
        withUsableFace = WithUsableFace,
        withUsableFacePercent = Percent(WithUsableFace, Listed),
        usableFaceUpperBoundPercent = Percent(UsableUpperBound, Listed),
        inTop3 = InTop3,
        top3RecallPercent = Percent(InTop3, Listed),
        top3InVideosWhereNotListedPercent = Percent(WrongVideoHits, WrongVideoPairs),
        medianFacesToReview = MedianReview,
        maximumFacesToReview = MaximumReview,
        simulated = new { automatic = Automatic, semiAutomatic = SemiAutomatic, manual = Manual },
        unlistedAutomaticNames = UnlistedAutomatic,
    };

    private static double? Percent(int part, int whole) =>
        whole == 0 ? null : Math.Round(100.0 * part / whole, 1);
}

static class Metrics
{
    public static readonly int[] FrameMaximums = [8, 16, 32, 64, 128];
    private static readonly ReviewIdentitySuggestionPolicy Policy = new(
        1, false, ReviewIdentitySuggestionPolicy.DefaultHighScoreThreshold,
        ReviewIdentitySuggestionPolicy.DefaultHighMarginThreshold,
        ReviewIdentitySuggestionPolicy.DefaultMediumScoreThreshold, "spike-884", default);

    public static Score Compute(IReadOnlyList<Case> cases, int? maximumFrames)
    {
        HashSet<Guid> everyone = cases.SelectMany(video => video.Listed).ToHashSet();
        int listed = 0, usable = 0, upper = 0, top3 = 0, automatic = 0, unlisted = 0, wrongHits = 0, wrongPairs = 0;
        List<double> reviews = [];
        foreach (Case video in cases)
        {
            HashSet<int> frames = Subset(video.Frames, maximumFrames).ToHashSet();
            Face[] faces = video.Faces.Where(face => frames.Contains(face.Frame)).ToArray();
            List<Face> review = FacesToReview(faces);
            HashSet<Guid> suggested = review.SelectMany(face => face.Top.Take(3)).Select(lead => lead.PersonId).ToHashSet();
            HashSet<Guid> high = review.Where(IsHigh).Select(face => face.Top[0].PersonId).ToHashSet();

            reviews.Add(review.Count);
            listed += video.Listed.Count;
            usable += video.Listed.Count(person => faces.Any(face =>
                face.ListedSimilarity.GetValueOrDefault(person, -1) >= Face.SameListedPerson));
            upper += Math.Min(video.Listed.Count, review.Count);
            top3 += video.Listed.Count(suggested.Contains);
            automatic += video.Listed.Count(high.Contains);
            unlisted += high.Count(person => !video.Listed.Contains(person));
            Guid[] others = everyone.Where(person => !video.Listed.Contains(person)).ToArray();
            wrongPairs += others.Length;
            wrongHits += others.Count(suggested.Contains);
        }
        return new(listed, usable, upper, top3, wrongHits, wrongPairs, Median(reviews),
            (int)reviews.DefaultIfEmpty().Max(), automatic, top3 - automatic, listed - top3, unlisted);
    }

    public static List<Face> FacesToReview(IEnumerable<Face> faces)
    {
        List<Face> kept = [];
        foreach (Face face in faces.OrderByDescending(face => face.Quality).ThenBy(face => face.Frame))
            if (kept.All(other => face.Vector.CosineSimilarity(other.Vector) < Face.SameReviewFace))
                kept.Add(face);
        return kept;
    }

    private static bool IsHigh(Face face) => face.Top.Count > 1 && Policy.Classify(
        face.Top[0].Similarity, Math.Max(0, face.Top[0].Similarity - face.Top[1].Similarity))
        == ReviewIdentitySuggestionConfidenceGroups.High;

    public static int[] Subset(int frames, int? maximum) =>
        maximum is not int cap || frames <= cap
            ? Enumerable.Range(0, frames).ToArray()
            : Enumerable.Range(0, cap).Select(i => (int)((2L * i + 1) * frames / (2L * cap))).ToArray();

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
}

static class Groups
{
    // Groups with fewer than 3 videos are merged with a neighbour.
    public static List<object> Build(
        IEnumerable<VideoResult> results, Func<VideoResult, double> value, double low, double high, string unit)
    {
        List<(string Name, List<VideoResult> Items)> groups =
        [
            ($"<{low} {unit}", results.Where(result => value(result) < low).ToList()),
            ($"{low}-{high} {unit}", results.Where(result => value(result) >= low && value(result) <= high).ToList()),
            ($">{high} {unit}", results.Where(result => value(result) > high).ToList()),
        ];
        for (int i = 0; i < groups.Count && groups.Count > 1;)
        {
            if (groups[i].Items.Count >= 3) { i++; continue; }
            int other = i == 0 ? 1 : i - 1;
            int first = Math.Min(i, other), second = Math.Max(i, other);
            groups[first] = ($"{groups[first].Name} and {groups[second].Name}",
                [.. groups[first].Items, .. groups[second].Items]);
            groups.RemoveAt(second);
            i = 0;
        }
        return groups.Select(group => (object)new
        {
            group = group.Name,
            videos = group.Items.Count,
            frames = group.Items.Sum(item => item.FramesRequested),
            framesFailed = group.Items.Sum(item => item.FramesFailed),
            extractSecondsPerFrame = Math.Round(
                group.Items.Sum(item => item.ExtractSeconds) / Math.Max(1, group.Items.Sum(item => item.FramesRequested)), 2),
            slowestExtractSeconds = Math.Round(
                group.Items.Select(item => item.SlowestExtractSeconds).DefaultIfEmpty().Max(), 2),
            inferSecondsPerFrame = Math.Round(
                group.Items.Sum(item => item.InferSeconds) / Math.Max(1, group.Items.Sum(item => item.FramesRequested)), 2),
        }).ToList();
    }
}

sealed record VideoResult(double Seconds, double Megabytes, int LongestEdge, bool Hdr)
{
    public int FramesRequested { get; set; }
    public int FramesFailed { get; set; }
    public int FacesFailed { get; set; }
    public int Detected { get; set; }
    public int MostInOneFrame { get; set; }
    public double ExtractSeconds { get; set; }
    public double SlowestExtractSeconds { get; set; }
    public double InferSeconds { get; set; }
    public List<Face> Faces { get; } = [];
}

static class Video
{
    public static int FrameCount(double seconds) => Math.Max(8, (int)Math.Round(seconds));

    public static async Task<VideoResult> AnalyzeAsync(
        string ffmpeg, string ffprobe, FaceModels models, string file, int? maximumFrames = null)
    {
        VideoResult result = await InspectAsync(ffprobe, file);
        int count = Math.Min(FrameCount(result.Seconds), maximumFrames ?? int.MaxValue);
        result.FramesRequested = count;
        OpenCvFaceAligner aligner = new();
        for (int i = 0; i < count; i++)
        {
            Stopwatch extract = Stopwatch.StartNew();
            ImageFrame? image = await ExtractAsync(ffmpeg, file, (i + 0.5) * result.Seconds / count);
            result.ExtractSeconds += extract.Elapsed.TotalSeconds;
            result.SlowestExtractSeconds = Math.Max(result.SlowestExtractSeconds, extract.Elapsed.TotalSeconds);
            if (image is null) { result.FramesFailed++; continue; }

            Stopwatch infer = Stopwatch.StartNew();
            IReadOnlyList<DetectedFaceCandidate> candidates = await models.Detector.DetectAsync(image, default);
            result.Detected += candidates.Count;
            result.MostInOneFrame = Math.Max(result.MostInOneFrame, candidates.Count);
            foreach (DetectedFaceCandidate candidate in candidates)
            {
                double shortSide = Math.Min(
                    candidate.BoundingBox.Width * image.Size.Width, candidate.BoundingBox.Height * image.Size.Height);
                if (!Face.IsUsable(candidate.Confidence, shortSide)) continue;
                try
                {
                    AlignedFace aligned = await aligner.AlignAsync(
                        image, candidate, models.Embedder.Descriptor.AlignmentProtocol!.Value, default);
                    result.Faces.Add(new Face(i, candidate.Confidence, shortSide,
                        await models.Embedder.EmbedAsync(aligned, default)));
                }
                catch (Exception) { result.FacesFailed++; } // reported as a count
            }
            result.InferSeconds += infer.Elapsed.TotalSeconds;
        }
        return result;
    }

    private static async Task<ImageFrame?> ExtractAsync(string ffmpeg, string file, double seconds)
    {
        // -ss before -i seeks first. The frame goes to memory, so no temporary files exist.
        (int exit, byte[] jpeg) = await RunAsync(ffmpeg,
            "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe",
            "-ss", seconds.ToString("0.000", CultureInfo.InvariantCulture), "-i", file,
            "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn", "-vf", "format=yuv420p",
            "-q:v", "3", "-c:v", "mjpeg", "-strict", "unofficial", "-f", "image2pipe", "pipe:1");
        if (exit != 0 || jpeg.Length == 0) return null;
        try
        {
            VideoFaceNativeFrameProfile.ReadBoundedJpegSize(jpeg);
            using MemoryStream input = new(jpeg, writable: false);
            ImageFrame image = await new OpenCvImageDecoder().DecodeAsync(input, new DecodeOptions(), default);
            VideoFaceNativeFrameProfile.ValidateDecodedImage(image);
            return image;
        }
        catch (InvalidDataException) { return null; }
    }

    private static async Task<VideoResult> InspectAsync(string ffprobe, string file)
    {
        (int exit, byte[] output) = await RunAsync(ffprobe, "-v", "error", "-select_streams", "v:0",
            "-show_entries", "format=duration:stream=width,height,color_transfer", "-of", "json", file);
        if (exit != 0) throw new StopException("ffprobe could not read a video.");
        using JsonDocument json = JsonDocument.Parse(output);
        JsonElement stream = json.RootElement.GetProperty("streams")[0];
        string? transfer = stream.TryGetProperty("color_transfer", out JsonElement value) ? value.GetString() : null;
        return new VideoResult(
            double.Parse(json.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture),
            Math.Round(new FileInfo(file).Length / 1024d / 1024d),
            Math.Max(stream.GetProperty("width").GetInt32(), stream.GetProperty("height").GetInt32()),
            transfer is "arib-std-b67" or "smpte2084");
    }

    private static async Task<(int Exit, byte[] Output)> RunAsync(string tool, params string[] arguments)
    {
        ProcessStartInfo start = new(tool, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(start)!;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        try
        {
            using MemoryStream output = new();
            Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token); // discarded: may hold paths
            await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            await errors;
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, output.ToArray());
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return (-1, []);
        }
    }
}

sealed class FaceModels(YuNetFaceDetector detector, SFaceFaceEmbedder embedder) : IDisposable
{
    public YuNetFaceDetector Detector => detector;
    public SFaceFaceEmbedder Embedder => embedder;

    public static async Task<FaceModels> LoadAsync(string directory)
    {
        (ModelManifest yunet, string yunetFile) = await Load("yunet-2023mar-fp32.json");
        (ModelManifest sface, string sfaceFile) = await Load("sface-2021dec-fp32.json");
        return new(new YuNetFaceDetector(yunet, yunetFile,
            new YuNetDetectorOptions
            {
                ConfidenceThreshold = Face.MinimumConfidence,
                // Session 2: whole frame plus overlapping tiles, with the settings from WI-0036.
                PipelineMode = YuNetDetectorPipelineMode.MultiScale,
                TileSize = 1024,
                TileOverlap = 0.20,
                MergeNmsThreshold = 0.30,
            }), new SFaceFaceEmbedder(sface, sfaceFile));

        async Task<(ModelManifest, string)> Load(string name)
        {
            ModelManifest manifest = await new ModelManifestLoader().LoadAsync(
                Path.GetFullPath(Path.Combine("models", "manifests", name)), default);
            string file = Path.Combine(directory, manifest.FileName);
            await new ModelFileVerifier().VerifyOrThrowAsync(file, manifest);
            return (manifest, file);
        }
    }

    public void Dispose() { detector.Dispose(); embedder.Dispose(); }
}

sealed class Catalogue(PostgresCatalogueDatabase database) : IAsyncDisposable
{
    public static async Task<Catalogue> OpenAsync()
    {
        NpgsqlConnectionStringBuilder builder = new(
            Environment.GetEnvironmentVariable("PHOTOIDENTITY_POSTGRES_CONNECTION_STRING")
            ?? throw new StopException("PHOTOIDENTITY_POSTGRES_CONNECTION_STRING is not set."));
        if (builder.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new StopException("Only the local catalogue may be read.");
        builder.Options = "-c default_transaction_read_only=on";
        // InitializeAsync is never called: it would run migrations.
        Catalogue catalogue = new(new PostgresCatalogueDatabase(builder.ConnectionString));
        await using NpgsqlConnection connection = await catalogue.Connect();
        await using NpgsqlCommand check = new("SHOW transaction_read_only", connection);
        if (await check.ExecuteScalarAsync() as string != "on")
            throw new StopException("The catalogue connection is not read-only.");
        return catalogue;
    }

    private Task<NpgsqlConnection> Connect() => database.OpenConnectionAsync();

    public async Task<List<(Guid Id, string Name)>> ReadPeopleAsync()
    {
        await using NpgsqlConnection connection = await Connect();
        await using NpgsqlCommand command = new(
            "SELECT id, display_name FROM people WHERE merged_into_person_id IS NULL AND display_name IS NOT NULL", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        List<(Guid, string)> people = [];
        while (await reader.ReadAsync()) people.Add((reader.GetGuid(0), reader.GetString(1)));
        return people;
    }

    public async Task RankAsync(ModelDescriptor model, IReadOnlyList<Face> faces)
    {
        PostgresIdentityMatchRegenerationScorer scorer = new(database);
        foreach (Face[] batch in faces.Chunk(256))
        {
            var ranked = await scorer.RankVideoFaceVectorsAsync(
                model.Id, model.ModelHash, batch.Select(face => face.Vector).ToArray());
            for (int i = 0; i < batch.Length; i++) batch[i].Top = ranked[i];
        }
    }

    // Same confirmed-photo filter as PostgresIdentityMatchRegenerationScorer, for listed people only.
    public async Task<Dictionary<Guid, List<EmbeddingVector>>> ReadReferencesAsync(ModelDescriptor model, Guid[] people)
    {
        await using NpgsqlConnection connection = await Connect();
        await using NpgsqlCommand command = new("""
            WITH latest_review AS (
                SELECT face_occurrence_id, action_kind, person_id,
                       ROW_NUMBER() OVER (PARTITION BY face_occurrence_id ORDER BY id DESC) AS row_number
                FROM review_actions
                WHERE action_kind IN ('assign', 'unknown', 'reject') AND reversed_at_utc IS NULL
            ),
            confirmed AS (
                SELECT face_occurrence_id, person_id FROM latest_review
                WHERE row_number = 1 AND action_kind = 'assign' AND person_id IS NOT NULL
                UNION
                SELECT label.face_occurrence_id, label.person_id FROM person_labels AS label
                WHERE label.label_kind = 'confirmed' AND NOT EXISTS (
                    SELECT 1 FROM review_actions AS action
                    WHERE action.face_occurrence_id = label.face_occurrence_id)
            ),
            matching AS (
                SELECT crop.face_occurrence_id, embedding.vector_blob,
                       ROW_NUMBER() OVER (PARTITION BY crop.face_occurrence_id
                           ORDER BY embedding.created_at_utc DESC, embedding.id DESC) AS row_number
                FROM face_crops AS crop
                JOIN embeddings AS embedding ON embedding.face_crop_id = crop.id
                WHERE embedding.model_id = @model_id AND embedding.model_hash = @model_hash
            )
            SELECT confirmed.person_id, matching.vector_blob
            FROM confirmed
            JOIN matching ON matching.face_occurrence_id = confirmed.face_occurrence_id AND matching.row_number = 1
            JOIN people AS person ON person.id = confirmed.person_id
            WHERE person.merged_into_person_id IS NULL AND confirmed.person_id = ANY(@people)
            """, connection);
        command.Parameters.AddWithValue("model_id", model.Id.ToString());
        command.Parameters.AddWithValue("model_hash", model.ModelHash.ToString());
        command.Parameters.AddWithValue("people", people);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        Dictionary<Guid, List<EmbeddingVector>> references = [];
        while (await reader.ReadAsync())
        {
            byte[] bytes = reader.GetFieldValue<byte[]>(1);
            float[] values = new float[bytes.Length / sizeof(float)];
            for (int i = 0; i < values.Length; i++)
                values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
            if (!references.TryGetValue(reader.GetGuid(0), out List<EmbeddingVector>? list))
                references[reader.GetGuid(0)] = list = [];
            list.Add(new EmbeddingVector(values));
        }
        return references;
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();
}

static class SelfTest
{
    private static int _checks;

    public static void Run()
    {
        // Labels: whole-line quotes, Latin-1 bytes, normal UTF-8 with BOM, bad rows.
        List<Label> quoted = Labels.Parse(Encoding.Latin1.GetBytes("\"video_id,person\"\r\n\"v1,Åsa Öst\"\r\n"));
        Check(quoted is [{ VideoId: "v1", Person: "Åsa Öst" }], "quoted Latin-1 labels");
        Check(Labels.Parse(Encoding.UTF8.GetBytes("\uFEFFvideo_id,person\nv1,Åsa\nv1,Bo\n")).Count == 2, "UTF-8 labels");
        Check(Stops(() => Labels.Parse("video_id,person\nv1,\n"u8.ToArray())), "a blank person stops");
        Check(Stops(() => Labels.Parse("video_id,person\n"u8.ToArray())), "an empty file stops");

        // Lookup: case and spaces ignored; missing and ambiguous names are problems.
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        (Guid, string)[] known = [(a, "Åsa "), (b, "Bo"), (c, "bo")];
        var lookup = Labels.Lookup(["åsa", "Åsa", "Bo", "Cia"], known);
        Check(lookup.People.Count == 1 && lookup.People[Labels.Key("ÅSA")] == a, "name matching");
        Check(lookup.Problems.Count == 2, "missing and ambiguous names");

        // Split: stable whatever the order, at least 5 in holdout.
        string[] ids = Enumerable.Range(1, 16).Select(i => $"v{i}").ToArray();
        Dictionary<string, string> split = Split.Assign(ids), reversed = Split.Assign(ids.Reverse());
        Check(split.Values.Count(part => part == "holdout") == 6 && ids.All(id => split[id] == reversed[id]), "stable split");

        // Frames.
        Check(Video.FrameCount(2) == 8 && Video.FrameCount(320) == 320, "frame count");
        Check(Metrics.Subset(10, null).Length == 10 && Metrics.Subset(5, 8).SequenceEqual([0, 1, 2, 3, 4]), "short video subset");
        Check(Metrics.Subset(16, 4).SequenceEqual([2, 6, 10, 14]), "even subset");
        Check(Metrics.Median([]) == 0 && Metrics.Median([3, 1, 2]) == 2 && Metrics.Median([1, 4, 2, 3]) == 2.5, "median");
        Check(Face.IsUsable(0.8, 32) && !Face.IsUsable(0.79, 32) && !Face.IsUsable(0.8, 31.9), "usable face limits");

        // Video 1 lists a, b, d. One automatic, one semi-automatic, one missed.
        // It also shows c (unlisted) as High, and a duplicate of a's face.
        Face faceA = Make(0, 100, 0, [(a, .9), (b, .2)], (a, .9));
        Face duplicate = Make(1, 50, 0, [(a, .8), (b, .2)], (a, .8));
        Face faceB = Make(2, 90, 1, [(c, .4), (b, .35)], (b, .35));
        Face faceC = Make(3, 80, 2, [(c, .95), (a, .1)]);
        Check(Metrics.FacesToReview([duplicate, faceA]) is [var kept] && kept == faceA, "best duplicate is kept");
        Case one = new([a, b, d], 4, [faceA, duplicate, faceB, faceC]);
        Case empty = new([d], 8, []);
        Score score = Metrics.Compute([one, empty], null);
        Check(score is { Listed: 4, InTop3: 2, Automatic: 1, SemiAutomatic: 1, Manual: 2 }, "recall and split");
        Check(score.WithUsableFace == 1, "0.35 is below the same-person threshold");
        Check(score.UsableUpperBound == 3, "upper bound");
        Check(score.UnlistedAutomatic == 1, "unlisted automatic name");
        Check(score is { MedianReview: 1.5, MaximumReview: 3 }, "unlisted faces count toward review, not as misses");
        Check(score is { WrongVideoPairs: 2, WrongVideoHits: 0 }, "wrong-video rate");
        Check(Metrics.Compute([new([a], 1, [Make(0, 90, 0, [(a, .9), (b, .85)])])], null).Automatic == 0, "a small margin is not automatic");
        Check(Metrics.Compute([one], 1).InTop3 == 1, "frame maximum limits faces"); // keeps only frame 2

        // Groups with fewer than 3 videos merge.
        VideoResult[] sizes = new double[] { 10, 20, 30, 300, 600, 700, 800 }.Select(mb => new VideoResult(60, mb, 1920, false)).ToArray();
        Check(Groups.Build(sizes, result => result.Megabytes, 200, 500, "MB").Count == 2, "small groups merge");
        Console.WriteLine($"self-test passed: {_checks} checks");
    }

    private static Face Make(int frame, double size, int axis, (Guid, double)[] top, params (Guid Id, double Score)[] listed)
    {
        float[] values = new float[4];
        values[axis] = 1;
        Face face = new(frame, 0.9, size, new EmbeddingVector(values))
        {
            Top = top.Select(lead => new VideoFaceIdentityScore(lead.Item1, lead.Item2)).ToArray(),
        };
        foreach (var pair in listed) face.ListedSimilarity[pair.Id] = pair.Score;
        return face;
    }

    private static bool Stops(Action action)
    {
        try { action(); return false; }
        catch (StopException) { return true; }
    }

    private static void Check(bool passed, string name)
    {
        _checks++;
        if (!passed) throw new StopException($"self-test failed: {name}");
    }
}
