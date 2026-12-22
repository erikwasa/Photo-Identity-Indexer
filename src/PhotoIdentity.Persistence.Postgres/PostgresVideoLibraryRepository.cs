using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;

namespace PhotoIdentity.Persistence.Postgres;

public sealed record VideoLibraryEntry(
    AssetRevisionId RevisionId,
    string? InspectionStatus,
    decimal? DurationSeconds,
    int? Width,
    int? Height,
    int? RotationDegrees,
    DateTimeOffset? CaptureAtUtc,
    bool HasPoster,
    bool HasPlayableProxy,
    int FacesToReview = 0);

public sealed record VideoLibraryPage(
    IReadOnlyList<VideoLibraryEntry> Items, int Offset, int Limit, bool HasMore);

public sealed record VideoLibraryCoverage(
    long TotalVideos, long PlayableVideos, long VideosWithPosters,
    long PlayableWithPosters, long PlayableMissingPosters,
    long VideosWithFacesToReview = 0, long NotInspected = 0, long Unsupported = 0,
    long NotSdr = 0, long Failed = 0);

/// <summary>
/// Explicit video-only read boundary. No photo, search, collection or slideshow
/// query uses it. Poster payloads are checked under the same source-row lock
/// that serializes source-copy exclusion and publication.
/// </summary>
public sealed class PostgresVideoLibraryRepository(PostgresCatalogueDatabase database)
{
    private readonly PostgresSourceCopyExclusionRepository _exclusions = new(database);
    private const string PosterProfile = "wi0151-sdr-still-v1";
    private const long MaxPosterBytes = 8L * 1024 * 1024;

    // A single read-only visibility predicate drives both the browse page and
    // aggregate counts. Never enumerate originals or expose source keys in an API.
    private static readonly string CurrentVideoSql = $$"""
            SELECT latest.id, metadata.inspection_status, metadata.color_transfer,
                   metadata.pixel_format,
                   metadata.duration_seconds, metadata.coded_width,
                   metadata.coded_height, metadata.display_rotation_degrees,
                   CASE WHEN manual_capture.action_kind = 'set' THEN manual_capture.captured_at_utc
                        ELSE metadata.capture_at_utc END AS capture_at_utc,
                   (poster.asset_revision_id IS NOT NULL) AS has_poster,
                   EXISTS (
                       SELECT 1
                       FROM video_published_derivatives proxy
                       JOIN video_processing_jobs job ON job.id = proxy.job_id
                       WHERE proxy.asset_revision_id = latest.id
                         AND job.asset_revision_id = latest.id
                         AND job.status = 'succeeded'
                         AND job.derivative_kind = 'PlayableProxy'
                         AND job.policy_version = 'wi0188-v1'
                         AND job.preset_version IN {{VideoColourSignal.PlayableProxyPresetsSql}}
                         AND metadata.inspection_status = 'supported'
                         AND {{VideoColourSignal.AdmittedSql("metadata")}}
                   ) AS has_playable_proxy,
                   COALESCE(CASE WHEN manual_capture.action_kind = 'set'
                                 THEN manual_capture.captured_at_utc
                                 ELSE metadata.capture_at_utc END,
                            latest.observed_at_utc) AS sort_at,
                   faces.faces_to_review
            FROM assets asset
            JOIN LATERAL (
                SELECT revision.id, revision.observed_at_utc
                FROM asset_revisions revision
                WHERE revision.asset_id = asset.id AND revision.media_kind = 'video'
                ORDER BY revision.observed_at_utc DESC, revision.id DESC
                LIMIT 1
            ) latest ON TRUE
            LEFT JOIN video_revision_metadata metadata
                ON metadata.asset_revision_id = latest.id
            LEFT JOIN LATERAL (
                SELECT action_kind, captured_at_utc
                FROM video_capture_date_actions
                WHERE asset_revision_id = latest.id
                ORDER BY id DESC LIMIT 1
            ) manual_capture ON TRUE
            LEFT JOIN LATERAL (
                SELECT poster.asset_revision_id
                FROM video_still_posters poster
                WHERE poster.asset_revision_id = latest.id
                  AND poster.poster_profile_id IN ('wi0151-sdr-still-v1', 'wi0211-proxy-still-v1')
                  AND metadata.inspection_status = 'supported'
                  AND {{VideoColourSignal.AdmittedSql("metadata")}}
                ORDER BY poster.generated_at_utc DESC, poster.tool_sha256
                LIMIT 1
            ) poster ON TRUE
            -- Faces in the current, complete face batch whose latest human
            -- decision is missing or was cleared. Same fence as face review.
            LEFT JOIN LATERAL (
                SELECT count(*)::int AS faces_to_review
                FROM video_face_evidence_batches batch
                JOIN asset_revisions revision ON revision.id = batch.asset_revision_id
                JOIN sources source ON source.id = asset.source_id
                JOIN video_face_observations face ON face.batch_id = batch.id
                WHERE batch.asset_revision_id = latest.id
                  AND batch.source_sha256 = revision.content_sha256
                  AND source.kind = 'local-folder'
                  AND metadata.inspection_status = 'supported'
                  AND batch.observation_count = (
                      SELECT count(*) FROM video_face_observations complete
                      WHERE complete.batch_id = batch.id)
                  AND COALESCE((
                      SELECT action.decision FROM video_face_review_actions action
                      WHERE action.observation_id = face.id
                      ORDER BY action.id DESC LIMIT 1), 'clear') = 'clear'
            ) faces ON TRUE
            WHERE asset.media_kind = 'video' AND asset.deleted_at_utc IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions exclusion
                  WHERE exclusion.source_id = asset.source_id
                    AND exclusion.source_key = asset.source_key)
        """;

    public Task<VideoLibraryPage> ListAsync(
        int offset, int limit, CancellationToken token = default) =>
        ListAsync(offset, limit, playableOnly: false, token: token);

    public async Task<VideoLibraryPage> ListAsync(
        int offset, int limit, bool playableOnly, bool facesToReviewOnly = false,
        CancellationToken token = default)
    {
        if (offset < 0 || limit is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(limit), "Video library page must be bounded.");
        await _exclusions.EnsureReadyAsync(token);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, inspection_status, duration_seconds, coded_width,
                   coded_height, display_rotation_degrees, capture_at_utc,
                   has_poster, has_playable_proxy, faces_to_review
            FROM ({CurrentVideoSql}) AS catalogue
            WHERE (NOT @playable_only OR has_playable_proxy)
              AND (NOT @faces_to_review_only OR faces_to_review > 0)
            ORDER BY sort_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;
        command.Parameters.AddWithValue("take", limit + 1);
        command.Parameters.AddWithValue("skip", offset);
        command.Parameters.AddWithValue("playable_only", playableOnly);
        command.Parameters.AddWithValue("faces_to_review_only", facesToReviewOnly);
        List<VideoLibraryEntry> rows = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            rows.Add(new VideoLibraryEntry(
                AssetRevisionId.From(reader.GetGuid(0)),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetDecimal(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                reader.GetBoolean(7), reader.GetBoolean(8), reader.GetInt32(9)));
        }
        return new VideoLibraryPage(rows.Take(limit).ToArray(), offset, limit,
            rows.Count > limit);
    }

    /// <summary>
    /// The next video with faces to review after this one in library order, wrapping round
    /// (#1068). Null when no other video has any. Works from a video no longer listed.
    /// </summary>
    public Task<AssetRevisionId?> NextWithFacesToReviewAsync(
        AssetRevisionId after, CancellationToken token = default) =>
        NextAsync(after, playableOnly: false, facesToReviewOnly: true, wrapRound: true, token);

    /// <summary>
    /// The video listed after this one with the same filters as <see cref="ListAsync(int, int, bool, bool, CancellationToken)"/>
    /// (#1069). Null on the last one. This video itself need not match the filters any more.
    /// </summary>
    public Task<AssetRevisionId?> NextAsync(
        AssetRevisionId after, bool playableOnly, bool facesToReviewOnly,
        CancellationToken token = default) =>
        NextAsync(after, playableOnly, facesToReviewOnly, wrapRound: false, token);

    private async Task<AssetRevisionId?> NextAsync(
        AssetRevisionId after, bool playableOnly, bool facesToReviewOnly, bool wrapRound,
        CancellationToken token)
    {
        await _exclusions.EnsureReadyAsync(token);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            WITH catalogue AS ({CurrentVideoSql})
            SELECT video.id
            FROM catalogue video
            LEFT JOIN catalogue here ON here.id = @after
            CROSS JOIN LATERAL (
                SELECT COALESCE((video.sort_at, video.id) < (here.sort_at, here.id), FALSE) AS later
            ) place
            WHERE video.id <> @after
              AND (NOT @playable_only OR video.has_playable_proxy)
              AND (NOT @faces_to_review_only OR video.faces_to_review > 0)
              AND (@wrap_round OR place.later)
            ORDER BY place.later DESC,
                     video.sort_at DESC, video.id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("after", after.Value);
        command.Parameters.AddWithValue("playable_only", playableOnly);
        command.Parameters.AddWithValue("faces_to_review_only", facesToReviewOnly);
        command.Parameters.AddWithValue("wrap_round", wrapRound);
        return await command.ExecuteScalarAsync(token) is Guid next
            ? AssetRevisionId.From(next) : null;
    }

    /// <summary>
    /// Aggregate visibility across the full catalogue, not only the current page.
    /// Reads metadata/receipts only; never accesses media files or original paths.
    /// "Has poster" means registered evidence, not a new filesystem read.
    /// Skip reasons match <see cref="VideoProcessingSteps"/> and are exclusive:
    /// failed (latest proxy job failed) wins over not SDR. Online-only is not counted.
    /// </summary>
    public async Task<VideoLibraryCoverage> GetCoverageAsync(
        CancellationToken token = default)
    {
        await _exclusions.EnsureReadyAsync(token);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COUNT(*),
                   COUNT(*) FILTER (WHERE has_playable_proxy),
                   COUNT(*) FILTER (WHERE has_poster),
                   COUNT(*) FILTER (WHERE has_playable_proxy AND has_poster),
                   COUNT(*) FILTER (WHERE has_playable_proxy AND NOT has_poster),
                   COUNT(*) FILTER (WHERE faces_to_review > 0),
                   COUNT(*) FILTER (WHERE inspection_status IS NULL),
                   COUNT(*) FILTER (WHERE inspection_status = 'unsupported'),
                   COUNT(*) FILTER (WHERE inspection_status = 'supported'
                       AND NOT {VideoColourSignal.AdmittedSql("catalogue")}
                       AND playable.failure_code IS NULL),
                   COUNT(*) FILTER (WHERE inspection_status = 'supported'
                       AND NOT has_playable_proxy AND playable.failure_code IS NOT NULL)
            FROM ({CurrentVideoSql}) AS catalogue
            LEFT JOIN LATERAL (
                SELECT job.failure_code FROM video_processing_jobs job
                WHERE job.asset_revision_id = catalogue.id
                  AND job.derivative_kind = 'PlayableProxy'
                ORDER BY job.requested_at_utc DESC, job.id DESC LIMIT 1
            ) playable ON TRUE;
            """;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidDataException("Video coverage query returned no aggregate.");
        return new VideoLibraryCoverage(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9));
    }

    /// <summary>Bounded, database-only candidates; authorization and file
    /// verification happen again inside the proxy lease before publication.</summary>
    public async Task<IReadOnlyList<AssetRevisionId>> ListMissingProxyPostersAsync(
        int maximum, CancellationToken token = default)
    {
        if (maximum is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        await _exclusions.EnsureReadyAsync(token);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = $"""
            SELECT id FROM ({CurrentVideoSql}) AS catalogue
            WHERE has_playable_proxy AND NOT has_poster
            ORDER BY sort_at DESC, id DESC
            LIMIT @limit;
            """;
        query.Parameters.AddWithValue("limit", maximum);
        List<AssetRevisionId> ids = [];
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            ids.Add(AssetRevisionId.From(reader.GetGuid(0)));
        return ids;
    }

    /// <summary>
    /// Returns validated JPEG bytes, never a filesystem path/handle. Source
    /// lock spans the authorization check and file read, so an exclusion
    /// cannot commit between them.
    /// </summary>
    public async Task<byte[]?> GetPosterBytesAsync(
        AssetRevisionId revisionId, string derivativeRoot,
        CancellationToken token = default)
    {
        if (revisionId.IsEmpty) return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(derivativeRoot);
        await _exclusions.EnsureReadyAsync(token);

        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            SELECT poster.poster_relative_path, poster.poster_sha256,
                   poster.encoded_bytes, source.root_locator, poster.poster_profile_id
            FROM asset_revisions revision
            JOIN assets asset ON asset.id = revision.asset_id
            JOIN sources source ON source.id = asset.source_id
            JOIN video_revision_metadata metadata ON metadata.asset_revision_id = revision.id
            JOIN LATERAL (
                SELECT stored.poster_relative_path, stored.poster_sha256,
                       stored.encoded_bytes, stored.tool_sha256, stored.poster_profile_id
                FROM video_still_posters stored
                WHERE stored.asset_revision_id = revision.id
                  AND stored.poster_profile_id IN ('wi0151-sdr-still-v1', 'wi0211-proxy-still-v1')
                ORDER BY CASE WHEN stored.poster_profile_id = 'wi0151-sdr-still-v1'
                              THEN 0 ELSE 1 END,
                         stored.generated_at_utc DESC, stored.tool_sha256
                LIMIT 1
            ) poster ON TRUE
            WHERE revision.id = @revision
              AND revision.media_kind = 'video' AND asset.media_kind = 'video'
              AND asset.deleted_at_utc IS NULL
              AND source.kind = 'local-folder'
              AND metadata.inspection_status = 'supported'
              AND {{VideoColourSignal.AdmittedSql("metadata")}}
              AND revision.id = (
                  SELECT newest.id FROM asset_revisions newest
                  WHERE newest.asset_id = asset.id AND newest.media_kind = 'video'
                  ORDER BY newest.observed_at_utc DESC, newest.id DESC LIMIT 1)
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions excluded
                  WHERE excluded.source_id = asset.source_id
                    AND excluded.source_key = asset.source_key)
            FOR UPDATE OF source;
            """;
        command.Parameters.Add(new NpgsqlParameter("revision", NpgsqlDbType.Uuid)
        { Value = revisionId.Value });
        string? relative = null, sha = null, archiveRoot = null, posterProfile = null;
        long bytes = 0;
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                relative = reader.GetString(0);
                sha = reader.GetString(1);
                bytes = reader.GetInt64(2);
                archiveRoot = reader.GetString(3);
                posterProfile = reader.GetString(4);
            }
        }
        if (relative is null || sha is null || archiveRoot is null || posterProfile is null)
            return null;

        byte[] result = await ReadVerifiedJpegAsync(
            derivativeRoot, archiveRoot, revisionId, posterProfile, relative, sha, bytes, token);
        await transaction.CommitAsync(token);
        return result;
    }

    private static async Task<byte[]> ReadVerifiedJpegAsync(
        string derivativeRoot, string originalRoot, AssetRevisionId revision,
        string posterProfile, string relative, string sha256, long expectedBytes, CancellationToken token)
    {
        string root = Path.GetFullPath(derivativeRoot);
        string originals = Path.GetFullPath(originalRoot);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Prefix(string path) =>
            path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        if (root.Equals(originals, comparison) ||
            root.StartsWith(Prefix(originals), comparison) ||
            originals.StartsWith(Prefix(root), comparison))
            throw new InvalidOperationException("Video poster root overlaps originals.");

        if (sha256.Length != 64 || sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            expectedBytes is < 100 or > MaxPosterBytes)
            throw new InvalidDataException("Untrusted video poster evidence.");

        string[] parts = relative.Split('/');
        if (parts.Length != 4 ||
            parts[0] != "video-posters" ||
            !((parts[1] == PosterProfile && posterProfile == PosterProfile) ||
              (parts[1] == "wi0211-proxy-still-v1" && posterProfile == "wi0211-proxy-still-v1")) ||
            parts[2] != revision.Value.ToString("D") ||
            parts[3].Length != 68 ||
            !parts[3].EndsWith(".jpg", StringComparison.Ordinal) ||
            parts[3][..64].Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("Video poster path is not canonical.");

        string absolute = Path.GetFullPath(Path.Combine(root,
            relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!absolute.StartsWith(Prefix(root), comparison))
            throw new InvalidDataException("Poster path escapes derivative directory.");
        for (string? check = Path.GetDirectoryName(absolute); check is not null;
             check = Path.GetDirectoryName(check))
        {
            if (Directory.Exists(check) &&
                (File.GetAttributes(check) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unsafe video derivative directory.");
            if (check == Path.GetPathRoot(check)) break;
        }
        if (!File.Exists(absolute) ||
            (File.GetAttributes(absolute) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("The indexed video poster is missing.");

        await using FileStream input = new(absolute, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != expectedBytes)
            throw new InvalidDataException("Poster bytes do not match recorded evidence.");
        byte[] data = new byte[checked((int)input.Length)];
        await input.ReadExactlyAsync(data, token);
        if (data[0] != 0xff || data[1] != 0xd8 ||
            data[^2] != 0xff || data[^1] != 0xd9 ||
            !Convert.ToHexString(SHA256.HashData(data)).Equals(sha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Poster JPEG signature or checksum mismatch.");
        return data;
    }
}
