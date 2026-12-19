using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresArchiveCaseAliasGuardTests
{
    [Fact]
    public async Task Scan_rejects_new_case_alias_and_preserves_existing_annotations()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        await database.InitializeAsync();

        SourceId sourceId = SourceId.New();
        Guid originalAssetId = Guid.NewGuid();
        Guid originalRevisionId = Guid.NewGuid();
        Guid personId = Guid.NewGuid();
        DateTimeOffset t0 = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);
        DateTimeOffset t1 = t0.AddHours(1);

        await using (NpgsqlConnection connection = new(lease.ConnectionString))
        {
            await connection.OpenAsync();
            using NpgsqlCommand seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'archive-root', @t0);
                INSERT INTO assets(id, source_id, source_key, created_at_utc, last_seen_at_utc)
                VALUES (@asset, @source, 'Fideli/portrait.jpg', @t0, @t0);
                INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type)
                VALUES (@revision, @asset, @hash, 10, @t0, 'image/jpeg');
                INSERT INTO archive_source_observations(
                    asset_id, observed_size_bytes, observed_last_write_utc, observed_media_type,
                    observed_at_utc, verification_state, verified_revision_id, verified_size_bytes,
                    verified_last_write_utc, verified_media_type, verified_at_utc)
                VALUES (@asset, 10, @t0, 'image/jpeg', @t0, 'verified',
                        @revision, 10, @t0, 'image/jpeg', @t0);
                INSERT INTO people(id, display_name, created_at_utc)
                VALUES (@person, 'Test Person', @t0);
                INSERT INTO photo_person_actions(
                    asset_revision_id, person_id, action_kind, actor, created_at_utc)
                VALUES (@revision, @person, 'add', 'test', @t0);
                INSERT INTO photo_tags(normalized_name, display_name, created_by, created_at_utc)
                VALUES ('test-tag', 'Test tag', 'test', @t0);
                INSERT INTO photo_tag_actions(
                    asset_revision_id, tag_id, action_kind, actor, created_at_utc)
                SELECT @revision, id, 'add', 'test', @t0
                FROM photo_tags WHERE normalized_name = 'test-tag';
                """;
            seed.Parameters.AddWithValue("source", sourceId.Value);
            seed.Parameters.AddWithValue("asset", originalAssetId);
            seed.Parameters.AddWithValue("revision", originalRevisionId);
            seed.Parameters.AddWithValue("person", personId);
            seed.Parameters.AddWithValue("hash", new string('a', 64));
            seed.Parameters.AddWithValue("t0", t0);
            await seed.ExecuteNonQueryAsync();
        }

        ArchiveCatalogueSource archive = new(sourceId, "local-folder", "archive-root", t0);
        PostgresArchiveSourceScanBatchRepository repository = new(database);
        ArchiveSourceScanWrite Write(string key) => new(
            new SourceAsset(
                new SourceAssetReference(sourceId, key),
                key,
                "image/jpeg",
                10,
                t0,
                AssetAvailability.OnlineOnly),
            VerifiedContentHash: null);
        Dictionary<string, ArchiveSourceScanBaseline> baselines = new(StringComparer.Ordinal);

        // An exact spelling still reuses the existing asset.
        IReadOnlyList<ArchiveSourceObservationPersistenceResult> exact =
            await repository.RecordBatchAsync(archive, [Write("Fideli/portrait.jpg")], baselines, t1);
        Assert.Equal(AssetId.From(originalAssetId), Assert.Single(exact).AssetId);

        // A newly observed casing variant must not silently create a second asset.
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.RecordBatchAsync(archive, [Write("fideli/portrait.jpg")], baselines, t1));
        Assert.Contains("case-only", exception.Message, StringComparison.Ordinal);

        // Two previously unseen paths differing only in case are not
        // compared by the old database lookup. Reject within one staged
        // scan batch before either asset/revision can be inserted.
        InvalidOperationException staged = await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.RecordBatchAsync(
                archive,
                [Write("Family/together.jpg"), Write("family/together.jpg")],
                baselines, t1));
        Assert.Contains("two incoming source keys", staged.Message,
            StringComparison.Ordinal);

        // The same cross-platform invariant applies to slash spelling.
        InvalidOperationException slash = await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.RecordBatchAsync(
                archive, [Write(@"fideli\portrait.jpg")], baselines, t1));
        Assert.Contains("case-only", slash.Message, StringComparison.Ordinal);

        await using (NpgsqlConnection verify = new(lease.ConnectionString))
        {
            await verify.OpenAsync();
            using NpgsqlCommand counts = verify.CreateCommand();
            counts.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM assets WHERE source_id = @source),
                    (SELECT COUNT(*) FROM assets WHERE source_id = @source
                        AND source_key = 'fideli/portrait.jpg'),
                    (SELECT COUNT(*) FROM asset_revisions WHERE id = @revision
                        AND asset_id = @asset),
                    (SELECT COUNT(*) FROM photo_person_actions WHERE asset_revision_id = @revision),
                    (SELECT COUNT(*) FROM photo_tag_actions WHERE asset_revision_id = @revision);
                """;
            counts.Parameters.AddWithValue("source", sourceId.Value);
            counts.Parameters.AddWithValue("asset", originalAssetId);
            counts.Parameters.AddWithValue("revision", originalRevisionId);
            await using NpgsqlDataReader reader = await counts.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(0L, reader.GetInt64(1));
            Assert.Equal(1L, reader.GetInt64(2));
            Assert.Equal(1L, reader.GetInt64(3));
            Assert.Equal(1L, reader.GetInt64(4));
        }

        // A tombstone at the original casing must not be evaded by another casing.
        PostgresSourceCopyExclusionRepository exclusions = new(database);
        await exclusions.ExcludeAsync(sourceId, "Private/hidden.jpg", t1);
        IReadOnlySet<string> blockedIncoming = await exclusions.RecordObservedAndGetExcludedAsync(
            sourceId, ["private/hidden.jpg"], t1);
        Assert.Contains("private/hidden.jpg", blockedIncoming);
        InvalidOperationException privateAlias = await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.RecordBatchAsync(archive, [Write("private/hidden.jpg")], baselines, t1));
        Assert.Contains("excluded source path", privateAlias.Message, StringComparison.Ordinal);

        await using NpgsqlConnection verifyExclusion = new(lease.ConnectionString);
        await verifyExclusion.OpenAsync();
        using NpgsqlCommand missing = verifyExclusion.CreateCommand();
        missing.CommandText =
            "SELECT COUNT(*) FROM assets WHERE source_id = @source AND source_key = 'private/hidden.jpg';";
        missing.Parameters.AddWithValue("source", sourceId.Value);
        Assert.Equal(0L, (long)(await missing.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Scan_guards_stay_linear_for_a_large_folder_with_many_exclusions()
    {
        // A 28k-file folder made the old EXISTS self-join run past the 30 s command
        // timeout on every retry, so archive synchronization never finished.
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        await database.InitializeAsync();

        SourceId sourceId = SourceId.New();
        DateTimeOffset t0 = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
        await using (NpgsqlConnection connection = new(lease.ConnectionString))
        {
            await connection.OpenAsync();
            using NpgsqlCommand source = connection.CreateCommand();
            source.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'archive-root', @t0);
                """;
            source.Parameters.AddWithValue("source", sourceId.Value);
            source.Parameters.AddWithValue("t0", t0);
            await source.ExecuteNonQueryAsync();

            // Creates the lazily initialized exclusion table.
            await new PostgresSourceCopyExclusionRepository(database).ExcludeAsync(sourceId, "Excluded/item-0.jpg", t0);

            using NpgsqlCommand seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT INTO source_copy_exclusions(
                    source_id, source_key, excluded_at_utc, purge_state, purge_updated_at_utc)
                SELECT @source, 'Excluded/item-' || g || '.jpg', @t0, 'completed', @t0
                FROM generate_series(1, 3000) AS g;
                """;
            seed.Parameters.AddWithValue("source", sourceId.Value);
            seed.Parameters.AddWithValue("t0", t0);
            await seed.ExecuteNonQueryAsync();
        }

        ArchiveCatalogueSource archive = new(sourceId, "local-folder", "archive-root", t0);
        ArchiveSourceScanWrite[] writes = Enumerable.Range(1, 30_000)
            .Select(index => $"Large/Sub{index % 500}/IMG_{index}.jpg")
            .Select(key => new ArchiveSourceScanWrite(
                new SourceAsset(
                    new SourceAssetReference(sourceId, key),
                    key,
                    "image/jpeg",
                    10,
                    t0,
                    AssetAvailability.OnlineOnly),
                VerifiedContentHash: null))
            .ToArray();

        IReadOnlyList<ArchiveSourceObservationPersistenceResult> results =
            await new PostgresArchiveSourceScanBatchRepository(database).RecordBatchAsync(
                archive, writes, new Dictionary<string, ArchiveSourceScanBaseline>(StringComparer.Ordinal), t0);

        Assert.Equal(writes.Length, results.Count);
    }
}
