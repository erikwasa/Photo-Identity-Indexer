using System.Diagnostics;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Source.Local;
using PhotoIdentity.Source.OneDriveSync;

namespace PhotoIdentity.Worker;

public sealed record LocalArchiveFolderSyncDiagnostics(
    int FolderIndex,
    int EnumeratedDirectoryCount,
    int EnumeratedFileCount,
    int AvailabilityCheckCount,
    TimeSpan SourceScanElapsed,
    int MetadataReuseCount,
    TimeSpan BaselineReadElapsed,
    int ExcludedFileCount,
    int ExclusionBatchCount,
    TimeSpan ExclusionElapsed,
    int HashedFileCount,
    long HashedBytes,
    TimeSpan HashingElapsed,
    int ObservationWriteCount,
    int PersistenceBatchCount,
    TimeSpan ObservationPersistenceElapsed,
    TimeSpan MissingReconciliationElapsed,
    TimeSpan TotalElapsed);

public sealed record LocalArchiveSyncDiagnostics(
    TimeSpan TotalElapsed,
    IReadOnlyList<LocalArchiveFolderSyncDiagnostics> Folders);

public sealed record LocalArchiveSyncSummary(
    SourceId SourceId,
    DateTimeOffset ScannedAtUtc,
    IReadOnlyList<string> IncludedFolders,
    int SupportedFileCount,
    int LocalFileCount,
    int OnlineOnlyFileCount,
    int DownloadingFileCount,
    int UnavailableFileCount,
    int AvailabilityErrorCount,
    int NewRevisionCount,
    int UnchangedFileCount,
    int VerifiedSourceCount,
    int NeedsSourceVerificationCount,
    int UnverifiedSourceCount,
    int MarkedDeletedCount,
    LocalArchiveSyncDiagnostics Diagnostics)
{
    public int ReconciledMoveCount { get; init; }
}

/// <summary>
/// Synchronizes selected recursive folders under one permanent catalogue source root.
/// Local-folder archive sources are inspected through the OneDrive-aware filesystem adapter so
/// Files On-Demand placeholders are recorded without opening or hydrating them.
/// </summary>
public sealed class LocalArchiveSyncCoordinator
{
    private readonly ArchiveSourceCatalogueScanner _scanner;
    private readonly ArchiveThroughputMetrics? _metrics;
    private readonly IArchiveSourceMoveReconciler? _moveReconciler;
    private readonly IArchiveAvailabilityRepository? _availability;

    public LocalArchiveSyncCoordinator(
        ArchiveSourceCatalogueScanner scanner,
        ArchiveThroughputMetrics? metrics = null,
        IArchiveSourceMoveReconciler? moveReconciler = null,
        IArchiveAvailabilityRepository? availability = null)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _metrics = metrics;
        _moveReconciler = moveReconciler;
        _availability = availability;
    }

    public async Task<LocalArchiveSyncSummary> SyncAsync(
        IAssetSource source,
        ArchiveCatalogueSource catalogueSource,
        IEnumerable<string> includedFolders,
        DateTimeOffset scannedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalogueSource);
        ArgumentNullException.ThrowIfNull(includedFolders);

        IAssetSource archiveSource = source is LocalFolderAssetSource
            ? new OneDriveSyncAssetSource(catalogueSource.SourceId, catalogueSource.RootLocator)
            : source;
        IReadOnlyList<string> normalized = ArchiveCoverage.NormalizeIncludedFolders(includedFolders);
        if (normalized.Count == 0)
        {
            throw new ArgumentException("At least one archive folder must be included.", nameof(includedFolders));
        }

        Stopwatch totalStopwatch = Stopwatch.StartNew();
        List<LocalArchiveFolderSyncDiagnostics> folderDiagnostics = [];
        int supported = 0;
        int local = 0;
        int onlineOnly = 0;
        int downloading = 0;
        int unavailable = 0;
        int availabilityErrors = 0;
        int newRevisions = 0;
        int unchanged = 0;
        int verified = 0;
        int needsVerification = 0;
        int unverified = 0;
        int deleted = 0;
        int reconciledMoves = 0;

        try
        {
            for (int folderIndex = 0; folderIndex < normalized.Count; folderIndex++)
            {
                string folder = normalized[folderIndex];
                ArchiveSourceCatalogueScanSummary summary = await _scanner.ScanAsync(
                    archiveSource,
                    catalogueSource,
                    new SourceScanOptions(
                        RelativeRoot: folder.Length == 0 ? null : folder,
                        Recursive: true),
                    scannedAtUtc,
                    cancellationToken);
                supported += summary.SupportedFileCount;
                local += summary.LocalFileCount;
                onlineOnly += summary.OnlineOnlyFileCount;
                downloading += summary.DownloadingFileCount;
                unavailable += summary.UnavailableFileCount;
                availabilityErrors += summary.AvailabilityErrorCount;
                newRevisions += summary.NewRevisionCount;
                unchanged += summary.UnchangedFileCount;
                verified += summary.VerifiedSourceCount;
                needsVerification += summary.NeedsSourceVerificationCount;
                unverified += summary.UnverifiedSourceCount;
                deleted += summary.MarkedDeletedCount;

                OneDriveSyncDiagnostics? sourceDiagnostics =
                    (archiveSource as OneDriveSyncAssetSource)?.LastScanDiagnostics;
                int statusChecks = (archiveSource as OneDriveSyncAssetSource)?.StatusCheckCount ?? 0;
                ArchiveSourceCatalogueScanDiagnostics scanDiagnostics = summary.Diagnostics;
                LocalArchiveFolderSyncDiagnostics diagnostics = new(
                    folderIndex + 1,
                    sourceDiagnostics?.EnumeratedDirectoryCount ?? 0,
                    sourceDiagnostics?.EnumeratedFileCount ?? summary.SupportedFileCount,
                    statusChecks,
                    sourceDiagnostics?.SourceScanElapsed ?? TimeSpan.Zero,
                    scanDiagnostics.MetadataReuseCount,
                    scanDiagnostics.BaselineReadElapsed,
                    scanDiagnostics.ExcludedFileCount,
                    scanDiagnostics.ExclusionBatchCount,
                    scanDiagnostics.ExclusionElapsed,
                    scanDiagnostics.HashedFileCount,
                    scanDiagnostics.HashedBytes,
                    scanDiagnostics.HashingElapsed,
                    scanDiagnostics.ObservationWriteCount,
                    scanDiagnostics.PersistenceBatchCount,
                    scanDiagnostics.ObservationPersistenceElapsed,
                    scanDiagnostics.MissingReconciliationElapsed,
                    scanDiagnostics.TotalElapsed);
                folderDiagnostics.Add(diagnostics);
                WriteFolderDiagnostics(diagnostics);
            }

            if (_moveReconciler is not null)
            {
                reconciledMoves = await _moveReconciler.ReconcileAsync(
                    catalogueSource.SourceId,
                    normalized,
                    scannedAtUtc,
                    cancellationToken);
                if (reconciledMoves > 0)
                {
                    deleted = Math.Max(0, deleted - reconciledMoves);
                    newRevisions = Math.Max(0, newRevisions - reconciledMoves);
                    unchanged += reconciledMoves;
                }
            }

            await RecordVideoAvailabilityAsync(
                catalogueSource, normalized, scannedAtUtc, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            totalStopwatch.Stop();
            Console.WriteLine(
                "[WI-0079 sync diagnostics] cancelled=true completed_folders={0} included_folders={1} total_ms={2:F1}",
                folderDiagnostics.Count,
                normalized.Count,
                totalStopwatch.Elapsed.TotalMilliseconds);
            throw;
        }

        totalStopwatch.Stop();
        LocalArchiveSyncDiagnostics diagnosticsSummary = new(totalStopwatch.Elapsed, folderDiagnostics);
        WriteTotalDiagnostics(diagnosticsSummary);
        Console.WriteLine(
            "[WI-0088 sync diagnostics] reconciled_moves={0}",
            reconciledMoves);
        int hashedFiles = folderDiagnostics.Sum(static value => value.HashedFileCount);
        long hashedBytes = folderDiagnostics.Sum(static value => value.HashedBytes);
        _metrics?.RecordAggregateHashReads(
            ArchiveThroughputMetricNames.SynchronizationHashKind,
            hashedFiles,
            hashedBytes,
            hashedFiles);

        return new LocalArchiveSyncSummary(
            catalogueSource.SourceId,
            scannedAtUtc.ToUniversalTime(),
            normalized,
            supported,
            local,
            onlineOnly,
            downloading,
            unavailable,
            availabilityErrors,
            newRevisions,
            unchanged,
            verified,
            needsVerification,
            unverified,
            deleted,
            diagnosticsSummary)
        {
            ReconciledMoveCount = reconciledMoves,
        };
    }

    /// <summary>
    /// The folder scan covers photos only. Catalogued videos in the included folders get their
    /// availability here, from file attributes: nothing is opened or downloaded (#1067).
    /// </summary>
    private async Task RecordVideoAvailabilityAsync(
        ArchiveCatalogueSource catalogueSource,
        IReadOnlyList<string> includedFolders,
        DateTimeOffset checkedAtUtc,
        CancellationToken cancellationToken)
    {
        if (_availability is null) return;
        OneDriveVideoAssetSource videos = new(catalogueSource.SourceId, catalogueSource.RootLocator);
        foreach (ArchiveVideoAsset video in await _availability.ListVideosAsync(
                     catalogueSource.SourceId, cancellationToken))
        {
            if (!includedFolders.Any(folder => ArchiveCoverage.Covers(folder, video.SourceKey)) ||
                Path.GetExtension(video.SourceKey).ToLowerInvariant() is not (".mov" or ".mp4"))
                continue;
            AssetAvailability availability = await videos.GetAvailabilityAsync(
                new SourceAssetReference(catalogueSource.SourceId, video.SourceKey), cancellationToken);
            await _availability.RecordAsync(
                video.AssetId, availability, checkedAtUtc, cancellationToken);
        }
    }

    private static void WriteFolderDiagnostics(LocalArchiveFolderSyncDiagnostics diagnostics)
    {
        Console.WriteLine(
            "[WI-0166 sync diagnostics] folder_index={0} total_ms={1:F1} source_scan_ms={2:F1} directories={3} files={4} status_checks={5} metadata_reused={6} baseline_ms={7:F1} excluded_files={8} exclusion_batches={9} exclusion_ms={10:F1} hashed_files={11} hashed_bytes={12} hash_ms={13:F1} observation_writes={14} persistence_batches={15} persistence_ms={16:F1} missing_reconcile_ms={17:F1}",
            diagnostics.FolderIndex,
            diagnostics.TotalElapsed.TotalMilliseconds,
            diagnostics.SourceScanElapsed.TotalMilliseconds,
            diagnostics.EnumeratedDirectoryCount,
            diagnostics.EnumeratedFileCount,
            diagnostics.AvailabilityCheckCount,
            diagnostics.MetadataReuseCount,
            diagnostics.BaselineReadElapsed.TotalMilliseconds,
            diagnostics.ExcludedFileCount,
            diagnostics.ExclusionBatchCount,
            diagnostics.ExclusionElapsed.TotalMilliseconds,
            diagnostics.HashedFileCount,
            diagnostics.HashedBytes,
            diagnostics.HashingElapsed.TotalMilliseconds,
            diagnostics.ObservationWriteCount,
            diagnostics.PersistenceBatchCount,
            diagnostics.ObservationPersistenceElapsed.TotalMilliseconds,
            diagnostics.MissingReconciliationElapsed.TotalMilliseconds);
    }

    private static void WriteTotalDiagnostics(LocalArchiveSyncDiagnostics diagnostics)
    {
        Console.WriteLine(
            "[WI-0166 sync diagnostics] cancelled=false included_folders={0} total_ms={1:F1} directories={2} files={3} status_checks={4} metadata_reused={5} baseline_ms={6:F1} excluded_files={7} exclusion_batches={8} exclusion_ms={9:F1} hashed_files={10} hashed_bytes={11} source_scan_ms={12:F1} hash_ms={13:F1} observation_writes={14} persistence_batches={15} persistence_ms={16:F1} missing_reconcile_ms={17:F1}",
            diagnostics.Folders.Count,
            diagnostics.TotalElapsed.TotalMilliseconds,
            diagnostics.Folders.Sum(static folder => folder.EnumeratedDirectoryCount),
            diagnostics.Folders.Sum(static folder => folder.EnumeratedFileCount),
            diagnostics.Folders.Sum(static folder => folder.AvailabilityCheckCount),
            diagnostics.Folders.Sum(static folder => folder.MetadataReuseCount),
            diagnostics.Folders.Sum(static folder => folder.BaselineReadElapsed.TotalMilliseconds),
            diagnostics.Folders.Sum(static folder => folder.ExcludedFileCount),
            diagnostics.Folders.Sum(static folder => folder.ExclusionBatchCount),
            diagnostics.Folders.Sum(static folder => folder.ExclusionElapsed.TotalMilliseconds),
            diagnostics.Folders.Sum(static folder => folder.HashedFileCount),
            diagnostics.Folders.Sum(static folder => folder.HashedBytes),
            diagnostics.Folders.Sum(static folder => folder.SourceScanElapsed.TotalMilliseconds),
            diagnostics.Folders.Sum(static folder => folder.HashingElapsed.TotalMilliseconds),
            diagnostics.Folders.Sum(static folder => folder.ObservationWriteCount),
            diagnostics.Folders.Sum(static folder => folder.PersistenceBatchCount),
            diagnostics.Folders.Sum(static folder => folder.ObservationPersistenceElapsed.TotalMilliseconds),
            diagnostics.Folders.Sum(static folder => folder.MissingReconciliationElapsed.TotalMilliseconds));
    }
}
