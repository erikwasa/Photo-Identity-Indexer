using System.Security.Cryptography;
using Npgsql;
using PhotoIdentity.Core.Identifiers;

namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// Closeup JPEGs of video faces (#1076) in the private local video cache, one folder per
/// revision. They are biometric data: never logged, sent anywhere or put in a source folder.
/// </summary>
public sealed class VideoFaceCloseupStore(PostgresCatalogueDatabase database, string cacheRoot)
{
    public const string FolderName = "video-face-closeups";
    public const int MaximumBytes = 12 * 1024 * 1024;

    public static string RevisionFolder(string root, Guid revision) =>
        Path.Combine(root, FolderName, revision.ToString("D"));

    public static string FilePath(string root, Guid revision, Guid face) =>
        Path.Combine(RevisionFolder(root, revision), face.ToString("N") + ".jpg");

    /// <summary>
    /// Writes the files and their digests in the caller's transaction, which must hold the
    /// source lock. Without a commit the files stay unreferenced until
    /// <see cref="ReconcileAsync"/>.
    /// </summary>
    internal async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AssetRevisionId revision, IReadOnlyDictionary<Guid, byte[]> closeups, CancellationToken token)
    {
        if (closeups.Count == 0) return;
        string root = await VideoDerivativeCacheGuard.ValidateAsync(database, cacheRoot, token);
        string folder = RevisionFolder(root, revision.Value);
        Directory.CreateDirectory(folder);
        VideoDerivativeCacheGuard.AssertNoLinks(folder);
        foreach ((Guid face, byte[] jpeg) in closeups)
        {
            if (jpeg.Length is < 100 or > MaximumBytes)
                throw new InvalidDataException("The face closeup size is out of bounds.");
            await File.WriteAllBytesAsync(FilePath(root, revision.Value, face), jpeg, token);
            await using NpgsqlCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE video_face_observations face SET closeup_sha256=@sha
                FROM video_face_evidence_batches batch
                WHERE face.id=@face AND batch.id=face.batch_id AND batch.asset_revision_id=@revision;
                """;
            update.Parameters.AddWithValue("sha", Hash(jpeg));
            update.Parameters.AddWithValue("face", face);
            update.Parameters.AddWithValue("revision", revision.Value);
            if (await update.ExecuteNonQueryAsync(token) != 1)
                throw new InvalidOperationException("The face of a closeup is gone.");
        }
    }

    /// <summary>The saved closeup of a face in a current, included video. Null when there is
    /// none, or its file is missing or damaged.</summary>
    public async Task<byte[]?> ReadAsync(
        AssetRevisionId revision, Guid face, CancellationToken token = default)
    {
        string? sha;
        await using (NpgsqlConnection connection = await database.OpenConnectionAsync(token))
        await using (NpgsqlCommand query = connection.CreateCommand())
        {
            query.CommandText = SavedFaces("face.closeup_sha256") +
                " AND r.id=@revision AND face.id=@face;";
            query.Parameters.AddWithValue("revision", revision.Value);
            query.Parameters.AddWithValue("face", face);
            sha = await query.ExecuteScalarAsync(token) as string;
        }
        if (sha is null) return null;

        string root = await VideoDerivativeCacheGuard.ValidateAsync(database, cacheRoot, token);
        FileInfo file = new(FilePath(root, revision.Value, face));
        if (!file.Exists || file.Length > MaximumBytes) return null;
        VideoDerivativeCacheGuard.AssertNoLinks(file.FullName);
        byte[] jpeg = await File.ReadAllBytesAsync(file.FullName, token);
        return Hash(jpeg) == sha ? jpeg : null;
    }

    /// <summary>
    /// Deletes closeups that no face of a current, included video refers to: left by a failed or
    /// interrupted attempt, an exclusion or a replaced revision. Also forgets the digest of a
    /// saved closeup whose file is gone, so that it is made again: an earlier version of a video
    /// can become current after its files were deleted here. Must not run during a save.
    /// </summary>
    public async Task<int> ReconcileAsync(CancellationToken token = default)
    {
        string root = await VideoDerivativeCacheGuard.ValidateAsync(database, cacheRoot, token);
        string folder = Path.Combine(root, FolderName);
        Dictionary<string, Guid> referenced = new(StringComparer.OrdinalIgnoreCase);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using (NpgsqlCommand query = connection.CreateCommand())
        {
            query.CommandText = SavedFaces("r.id, face.id") + ";";
            await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                referenced.Add(FilePath(root, reader.GetGuid(0), reader.GetGuid(1)), reader.GetGuid(1));
        }

        Guid[] missing = [.. referenced.Where(face => !File.Exists(face.Key)).Select(face => face.Value)];
        if (missing.Length > 0)
        {
            await using NpgsqlCommand forget = connection.CreateCommand();
            forget.CommandText =
                "UPDATE video_face_observations SET closeup_sha256=NULL WHERE id=ANY(@missing);";
            forget.Parameters.AddWithValue("missing", missing);
            await forget.ExecuteNonQueryAsync(token);
        }

        if (!Directory.Exists(folder)) return 0;
        VideoDerivativeCacheGuard.AssertNoLinks(folder);
        int deleted = 0;
        foreach (string revision in Directory.EnumerateDirectories(folder))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(revision), "D", out _) ||
                (File.GetAttributes(revision) & FileAttributes.ReparsePoint) != 0)
                continue;
            foreach (string file in Directory.EnumerateFiles(revision, "*.jpg"))
            {
                if (referenced.ContainsKey(file) ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _))
                    continue;
                File.Delete(file);
                deleted++;
            }
            if (!Directory.EnumerateFileSystemEntries(revision).Any()) Directory.Delete(revision);
        }
        return deleted;
    }

    private static string SavedFaces(string columns) => $"""
        SELECT {columns}
        FROM video_face_observations face
        JOIN video_face_evidence_batches b ON b.id=face.batch_id
        JOIN asset_revisions r ON r.id=b.asset_revision_id
        JOIN assets a ON a.id=r.asset_id
        JOIN sources s ON s.id=a.source_id
        JOIN video_revision_metadata metadata ON metadata.asset_revision_id=r.id
        WHERE face.closeup_sha256 IS NOT NULL AND b.source_sha256=r.content_sha256
          AND {PostgresVideoFaceReviewRepository.CurrentVideo}
        """;

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
