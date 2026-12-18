using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.VideoProcessing;

/// <summary>
/// Chooses which detected video faces are stored for review (#884, #971).
/// </summary>
public static class VideoFacesToReview
{
    public const double MinimumConfidence = 0.80;
    public const double MinimumShortestSidePixels = 32;
    public const double SameFaceSimilarity = 0.50;

    public static bool IsUsable(double confidence, double shortestSidePixels) =>
        confidence >= MinimumConfidence &&
        shortestSidePixels >= MinimumShortestSidePixels;

    /// <summary>
    /// Best first (confidence × shortest side, then earliest frame), skipping
    /// any face with similarity ≥ 0.50 to a face already kept.
    /// </summary>
    public static IReadOnlyList<VideoFaceEmbeddingObservation> Select(
        IEnumerable<VideoFaceEmbeddingObservation> faces)
    {
        ArgumentNullException.ThrowIfNull(faces);
        List<VideoFaceEmbeddingObservation> kept = [];
        foreach (VideoFaceEmbeddingObservation face in faces
            .OrderByDescending(face => face.Confidence * face.ShortestSidePixels)
            .ThenBy(face => face.FrameOrdinal)
            .ThenBy(face => face.FaceOrdinal))
        {
            if (kept.All(other =>
                    face.Embedding.CosineSimilarity(other.Embedding) < SameFaceSimilarity))
                kept.Add(face);
        }
        return kept;
    }
}
