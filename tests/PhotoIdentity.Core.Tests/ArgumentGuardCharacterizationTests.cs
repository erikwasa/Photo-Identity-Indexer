using PhotoIdentity.Core.Clustering;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Core.Recognition;
using PhotoIdentity.Core.Review;
using Xunit;

namespace PhotoIdentity.Core.Tests;

/// <summary>
/// Pins the exception type, parameter name and boundary of argument guards
/// so rewriting them with the ArgumentOutOfRangeException throw helpers
/// stays behavior-neutral.
/// </summary>
public sealed class ArgumentGuardCharacterizationTests
{
    private static readonly Sha256Digest Hash = new(new string('a', 64));
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 1, 1, "encodedByteLength")]
    [InlineData(-1, 1, 1, "encodedByteLength")]
    [InlineData(1, 0, 1, "width")]
    [InlineData(1, -1, 1, "width")]
    [InlineData(1, 1, 0, "height")]
    [InlineData(1, 1, -1, "height")]
    public void Face_review_derivative_rejects_non_positive_sizes(
        long encodedByteLength, int width, int height, string paramName)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => Derivative(encodedByteLength, width, height));
        Assert.Equal(paramName, error.ParamName);
    }

    [Fact]
    public void Face_review_derivative_accepts_smallest_positive_sizes()
    {
        FaceReviewDerivativeRecord record = Derivative(1, 1, 1);
        Assert.Equal(1, record.EncodedByteLength);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Dbscan_clusterer_rejects_edge_budget_below_one(int budget)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => new ProvisionalFaceDbscanClusterer(maximumUndirectedNeighborEdges: budget));
        Assert.Equal("maximumUndirectedNeighborEdges", error.ParamName);
        _ = new ProvisionalFaceDbscanClusterer(maximumUndirectedNeighborEdges: 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Benchmark_selection_rejects_non_positive_target(int targetCount)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => PhotoQualityBenchmarkSelector.SelectRepresentative([], targetCount));
        Assert.Equal("targetCount", error.ParamName);
        Assert.Empty(PhotoQualityBenchmarkSelector.SelectRepresentative([], 1));
    }

    [Fact]
    public void Expected_evidence_version_rejects_negative_assignment_count()
    {
        ReviewIdentityMatchEvidenceVersion before = new(1, 2, 3, 4);
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => ReviewIdentityMatchEvidenceVersions.ExpectedAfterAutomaticAssignments(before, -1));
        Assert.Equal("automaticallyAssignedCount", error.ParamName);
        Assert.Equal(before, ReviewIdentityMatchEvidenceVersions.ExpectedAfterAutomaticAssignments(before, 0));
    }

    private static FaceReviewDerivativeRecord Derivative(long encodedByteLength, int width, int height) => new(
        FaceOccurrenceId.From(Guid.Parse("00000000-0000-0000-0000-000000000001")),
        "profile",
        encodedByteLength,
        Hash,
        width,
        height,
        Now,
        "crops/face.webp");
}
