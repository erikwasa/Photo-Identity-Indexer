using PhotoIdentity.Catalog;
using PhotoIdentity.Source.Local;
using PhotoIdentity.Worker;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class LocalArchiveSyncCoordinatorTests
{
    [Fact]
    public async Task Sync_records_video_availability_from_attributes_without_opening_the_file()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string root = Path.Combine(directory, "archive");
            Directory.CreateDirectory(Path.Combine(root, "in"));
            Directory.CreateDirectory(Path.Combine(root, "out"));
            string[] keys = ["in/local.mp4", "in/online.mov", "in/missing.mp4", "in/excluded.mp4", "out/other.mp4"];
            foreach (string key in keys.Where(key => key != "in/missing.mp4"))
                await File.WriteAllBytesAsync(Path.Combine(root, key), [1]);
            if (OperatingSystem.IsWindows())
                File.SetAttributes(Path.Combine(root, "in/online.mov"), FileAttributes.Offline);

            PostgresTestCatalogueDatabase database = new(Path.Combine(directory, "catalogue"));
            await database.InitializeAsync();
            var source = await new PostgresLocalBatchRepository(database)
                .GetOrCreateLocalFolderSourceAsync(root, Utc(10));
            await using (var connection = await database.OpenConnectionAsync())
            await using (var seed = connection.CreateCommand())
            {
                seed.CommandText = """
                    INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                    SELECT gen_random_uuid(), @source, k, 'video', now() FROM unnest(@keys) AS t(k);
                    """;
                seed.Parameters.AddWithValue("source", source.Id.Value);
                seed.Parameters.AddWithValue("keys", keys);
                await seed.ExecuteNonQueryAsync();
            }
            await new PostgresSourceCopyExclusionRepository(database)
                .ExcludeAsync(source.Id, "in/excluded.mp4", Utc(10));
            LocalArchiveSyncCoordinator coordinator = new(
                new ArchiveSourceCatalogueScanner(database, new PostgresArchiveSourceScanBatchRepository(database)),
                availability: new PostgresArchiveAvailabilityRepository(database));

            // Exclusive locks: any attempt to open a video would fail.
            using (new FileStream(Path.Combine(root, "in/local.mp4"), FileMode.Open, FileAccess.Read, FileShare.None))
            using (new FileStream(Path.Combine(root, "in/online.mov"), FileMode.Open, FileAccess.Read, FileShare.None))
                await coordinator.SyncAsync(
                    new LocalFolderAssetSource(source.Id, root),
                    new ArchiveCatalogueSource(source.Id, source.Kind, source.RootLocator, source.CreatedAtUtc),
                    ["in"], Utc(10));

            List<string> recorded = [];
            await using (var connection = await database.OpenConnectionAsync())
            await using (var read = connection.CreateCommand())
            {
                read.CommandText = """
                    SELECT asset.source_key || ' ' || state.availability
                    FROM archive_asset_availability state JOIN assets asset ON asset.id = state.asset_id
                    ORDER BY asset.source_key;
                    """;
                await using var reader = await read.ExecuteReaderAsync();
                while (await reader.ReadAsync()) recorded.Add(reader.GetString(0));
            }
            Assert.Equal(
                ["in/local.mp4 local", "in/missing.mp4 unavailable",
                    OperatingSystem.IsWindows() ? "in/online.mov online-only" : "in/online.mov local"],
                recorded);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public async Task Expanding_month_folders_to_year_reuses_existing_assets_and_discovers_new_children()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string archiveRoot = Path.Combine(directory, "Kamerabilder");
            string january = Path.Combine(archiveRoot, "1970", "01");
            string february = Path.Combine(archiveRoot, "1970", "02");
            string march = Path.Combine(archiveRoot, "1970", "03");
            Directory.CreateDirectory(january);
            Directory.CreateDirectory(february);
            Directory.CreateDirectory(march);
            await File.WriteAllBytesAsync(Path.Combine(january, "a.jpg"), [1]);
            await File.WriteAllBytesAsync(Path.Combine(february, "b.jpg"), [2]);
            await File.WriteAllBytesAsync(Path.Combine(march, "c.jpg"), [3]);

            PostgresTestCatalogueDatabase database = new(Path.Combine(directory, "catalogue"));
            await database.InitializeAsync();
            PostgresLocalBatchRepository repository = new(database);
            var catalogueSource = await repository.GetOrCreateLocalFolderSourceAsync(archiveRoot, Utc(10));
            ArchiveCatalogueSource archiveCatalogueSource = new(
                catalogueSource.Id,
                catalogueSource.Kind,
                catalogueSource.RootLocator,
                catalogueSource.CreatedAtUtc);
            LocalFolderAssetSource source = new(catalogueSource.Id, archiveRoot);
            ArchiveSourceCatalogueScanner archiveScanner = new(
                database,
                new PostgresArchiveSourceScanBatchRepository(database));
            LocalArchiveSyncCoordinator coordinator = new(archiveScanner);
            PostgresSourceCatalogueScanner scanner = new(database);

            LocalArchiveSyncSummary januarySync = await coordinator.SyncAsync(
                source,
                archiveCatalogueSource,
                ["1970/01"],
                Utc(10));

            Assert.Equal(1, januarySync.SupportedFileCount);
            Assert.Equal(1, januarySync.NewRevisionCount);
            LocalArchiveFolderSyncDiagnostics januaryDiagnostics = Assert.Single(januarySync.Diagnostics.Folders);
            Assert.Equal(1, januaryDiagnostics.EnumeratedFileCount);
            Assert.Equal(0, januaryDiagnostics.MetadataReuseCount);
            Assert.Equal(1, januaryDiagnostics.HashedFileCount);
            Assert.Equal(1, januaryDiagnostics.HashedBytes);
            Assert.Equal(1, januaryDiagnostics.ObservationWriteCount);
            Assert.Equal(0, januaryDiagnostics.ExclusionBatchCount);
            Assert.Equal(1, januaryDiagnostics.PersistenceBatchCount);
            Assert.True(januaryDiagnostics.AvailabilityCheckCount >= 2);
            Assert.Single(await scanner.GetAssetsAsync(catalogueSource.Id, includeDeleted: false));

            await File.WriteAllBytesAsync(Path.Combine(january, "new.jpg"), [4]);
            LocalArchiveSyncSummary monthSync = await coordinator.SyncAsync(
                source,
                archiveCatalogueSource,
                ["1970/01", "1970/02"],
                Utc(11));

            Assert.Equal(3, monthSync.SupportedFileCount);
            Assert.Equal(2, monthSync.NewRevisionCount);
            Assert.Equal(1, monthSync.UnchangedFileCount);
            Assert.Equal(2, monthSync.Diagnostics.Folders.Count);
            Assert.Equal(1, monthSync.Diagnostics.Folders.Sum(static folder => folder.MetadataReuseCount));
            Assert.Equal(2, monthSync.Diagnostics.Folders.Sum(static folder => folder.HashedFileCount));
            Assert.Equal(2, monthSync.Diagnostics.Folders.Sum(static folder => folder.HashedBytes));
            Assert.Equal(3, monthSync.Diagnostics.Folders.Sum(static folder => folder.ObservationWriteCount));
            Assert.Equal(2, monthSync.Diagnostics.Folders.Sum(static folder => folder.PersistenceBatchCount));
            Assert.Equal(3, (await scanner.GetAssetsAsync(catalogueSource.Id, includeDeleted: false)).Count);

            LocalArchiveSyncSummary yearSync = await coordinator.SyncAsync(
                source,
                archiveCatalogueSource,
                ["1970/01", "1970/02", "1970"],
                Utc(12));

            Assert.Equal(["1970"], yearSync.IncludedFolders);
            Assert.Equal(4, yearSync.SupportedFileCount);
            Assert.Equal(1, yearSync.NewRevisionCount);
            Assert.Equal(3, yearSync.UnchangedFileCount);
            LocalArchiveFolderSyncDiagnostics yearDiagnostics = Assert.Single(yearSync.Diagnostics.Folders);
            Assert.Equal(4, yearDiagnostics.EnumeratedFileCount);
            Assert.Equal(3, yearDiagnostics.MetadataReuseCount);
            Assert.Equal(1, yearDiagnostics.HashedFileCount);
            Assert.Equal(1, yearDiagnostics.HashedBytes);
            Assert.Equal(4, yearDiagnostics.ObservationWriteCount);
            Assert.Equal(1, yearDiagnostics.PersistenceBatchCount);
            // Enumeration checks all four files; only the newly discovered local file is opened
            // for hashing, so the fast path deliberately avoids the three extra status checks
            // that the old unconditional-hash behavior performed.
            Assert.True(yearDiagnostics.AvailabilityCheckCount >= 5);
            Assert.Equal(4, (await scanner.GetAssetsAsync(catalogueSource.Id, includeDeleted: false)).Count);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public async Task Same_timestamp_repeat_marks_removed_file_missing()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string archiveRoot = Path.Combine(directory, "Kamerabilder");
            string january = Path.Combine(archiveRoot, "1970", "01");
            Directory.CreateDirectory(january);
            string firstPath = Path.Combine(january, "one.jpg");
            await File.WriteAllBytesAsync(firstPath, [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(january, "two.jpg"), [4, 5, 6]);

            PostgresTestCatalogueDatabase database = new(Path.Combine(directory, "catalogue"));
            await database.InitializeAsync();
            PostgresLocalBatchRepository repository = new(database);
            var catalogueSource = await repository.GetOrCreateLocalFolderSourceAsync(archiveRoot, Utc(10));
            ArchiveCatalogueSource archiveCatalogueSource = new(
                catalogueSource.Id,
                catalogueSource.Kind,
                catalogueSource.RootLocator,
                catalogueSource.CreatedAtUtc);
            LocalFolderAssetSource source = new(catalogueSource.Id, archiveRoot);
            ArchiveSourceCatalogueScanner archiveScanner = new(
                database,
                new PostgresArchiveSourceScanBatchRepository(database));
            LocalArchiveSyncCoordinator coordinator = new(archiveScanner);
            PostgresSourceCatalogueScanner scanner = new(database);

            LocalArchiveSyncSummary firstSync = await coordinator.SyncAsync(
                source,
                archiveCatalogueSource,
                ["1970"],
                Utc(10));
            Assert.Equal(2, firstSync.SupportedFileCount);
            Assert.Equal(2, (await scanner.GetAssetsAsync(catalogueSource.Id, includeDeleted: false)).Count);

            File.Delete(firstPath);

            LocalArchiveSyncSummary secondSync = await coordinator.SyncAsync(
                source,
                archiveCatalogueSource,
                ["1970"],
                Utc(10));

            Assert.Equal(1, secondSync.SupportedFileCount);
            Assert.Equal(1, secondSync.MarkedDeletedCount);
            Assert.Single(await scanner.GetAssetsAsync(catalogueSource.Id, includeDeleted: false));
            Assert.Equal(2, (await scanner.GetAssetsAsync(catalogueSource.Id, includeDeleted: true)).Count);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    private static DateTimeOffset Utc(int hour) =>
        new(2026, 8, 8, hour, 0, 0, TimeSpan.Zero);

    private static string CreateTemporaryDirectory()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "PhotoIdentity.Integration.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTemporaryDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
