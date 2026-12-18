using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using PhotoIdentity.Cli;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class ArchiveCaseAliasPilotCommandTests
{
    [Fact]
    public void Options_require_explicit_and_non_destructive_operator_approval()
    {
        string root = Path.Combine(Path.GetTempPath(), $"photoidentity_pilot_options_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string manifest = Path.Combine(root, "private.csv");
            string metadata = Path.Combine(root, "metadata.json");
            File.WriteAllText(manifest, "header");
            File.WriteAllText(metadata, "{}");

            string[] preview = [
                "--manifest", manifest, "--metadata", metadata,
                "--postgres-connection-env", "PHOTOIDENTITY_PILOT_CLI_TEST",
                "--database", "photoidentity_main"
            ];
            ArchiveCaseAliasPilotOptions parsed = ArchiveCaseAliasPilotOptions.Parse(preview);
            Assert.Equal("preview", parsed.Operation);
            Assert.Equal(5, parsed.MaximumPairs);
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse(preview, bulkAtomic: true));
            string[] bulk = [
                .. preview,
                "--retirement-policy", "fideli-lowercase-canonical-v1",
                "--max-pairs", "1082"
            ];
            ArchiveCaseAliasPilotOptions full = ArchiveCaseAliasPilotOptions.Parse(
                bulk, bulkAtomic: true);
            Assert.True(full.BulkAtomic);
            Assert.Equal(1082, full.MaximumPairs);
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([
                    .. bulk, "--operation", "restore"
                ], bulkAtomic: true));

            Assert.Equal("verify-retired", ArchiveCaseAliasPilotOptions.Parse(
                [.. preview, "--operation", "verify-retired"]).Operation);
            Assert.Equal("verify-restored", ArchiveCaseAliasPilotOptions.Parse(
                [.. preview, "--operation", "verify-restored"]).Operation);
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([
                    .. preview, "--operation", "verify-retired",
                    "--application-stopped"]));
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([
                    .. preview, "--operation", "verify-restored",
                    "--approve-manifest-sha256", new string('a', 64)]));

            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([.. preview, "--max-pairs", "6"]));
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([.. preview, "--operation", "apply"]));
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([.. preview, "--operation", "apply",
                    "--application-stopped", "--acknowledge-reversible-retirement"]));
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([.. preview, "--operation", "restore",
                    "--application-stopped", "--acknowledge-reversible-retirement",
                    "--restore-report", metadata]));
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([.. preview, "--database", "other_database"]));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Disposable_preview_apply_and_restore_are_bounded_and_preserve_history()
    {
        string adminString = PostgresTestDatabaseLease.AdminConnectionString;

        string dbName = "photoidentity_alias_cli_" + Guid.NewGuid().ToString("N");
        string quoted = '"' + dbName.Replace("\"", "\"\"") + '"';
        NpgsqlConnectionStringBuilder adminBuilder = new(adminString) { Pooling = false };
        await using NpgsqlConnection admin = new(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        await using (NpgsqlCommand create = admin.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE {quoted};";
            await create.ExecuteNonQueryAsync();
        }

        string temp = Path.Combine(Path.GetTempPath(),
            "photoidentity_alias_cli_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        const string environment = "PHOTOIDENTITY_ARCHIVE_ALIAS_PILOT_CLI_TEST_CONNECTION";
        string? originalEnv = Environment.GetEnvironmentVariable(environment);
        try
        {
            NpgsqlConnectionStringBuilder builder = new(adminString)
            {
                Database = dbName,
                Pooling = false
            };
            Environment.SetEnvironmentVariable(environment, builder.ConnectionString);
            // Dispose migration connection pool before the operator write
            // rehearsal. A pooled idle connection must count as another
            // client and block Apply on the selected database.
            await using (PostgresCatalogueDatabase database = new(builder.ConnectionString))
            {
                await database.InitializeAsync();
            }

            Guid source = Guid.NewGuid(), older = Guid.NewGuid(), later = Guid.NewGuid();
            Guid oldRevision = Guid.NewGuid(), laterRevision = Guid.NewGuid();
            Guid face = Guid.NewGuid();
            DateTimeOffset first = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
            DateTimeOffset second = first.AddHours(1);
            string hash = new('a', 64);
            await using (NpgsqlConnection connection = new(builder.ConnectionString))
            {
                await connection.OpenAsync();
                using NpgsqlCommand seed = connection.CreateCommand();
                seed.CommandText = """
                    INSERT INTO sources (id, kind, root_locator, created_at_utc)
                    VALUES (@source, 'local-folder', 'test-root', @first);
                    INSERT INTO assets
                        (id, source_id, source_key, media_kind, created_at_utc, last_seen_at_utc)
                    VALUES (@older, @source, 'Fideli/portrait.jpg', 'photo', @first, @second),
                           (@later, @source, 'fideli/portrait.jpg', 'photo', @second, @second);
                    INSERT INTO asset_revisions
                        (id, asset_id, media_kind, content_sha256, size_bytes,
                         observed_at_utc, media_type)
                    VALUES (@old_revision, @older, 'photo', @hash, 1000, @first, 'image/jpeg'),
                           (@new_revision, @later, 'photo', @hash, 1000, @second, 'image/jpeg');
                    INSERT INTO archive_source_observations
                        (asset_id, observed_size_bytes, observed_last_write_utc,
                         observed_media_type, observed_at_utc, verification_state,
                         verified_revision_id, verified_size_bytes, verified_last_write_utc,
                         verified_media_type, verified_at_utc)
                    VALUES
                        (@older, 1000, @first, 'image/jpeg', @second, 'verified',
                         @old_revision, 1000, @first, 'image/jpeg', @second),
                        (@later, 1000, @second, 'image/jpeg', @second, 'verified',
                         @new_revision, 1000, @second, 'image/jpeg', @second);
                    INSERT INTO face_occurrences
                        (id, asset_revision_id, ordinal, created_at_utc)
                    VALUES (@face, @new_revision, 0, @second);
                    INSERT INTO review_actions
                        (face_occurrence_id, action_kind, actor, created_at_utc)
                    VALUES (@face, 'unknown', 'identity-matcher:auto', @second);
                    """;
                seed.Parameters.AddWithValue("source", source);
                seed.Parameters.AddWithValue("older", older);
                seed.Parameters.AddWithValue("later", later);
                seed.Parameters.AddWithValue("old_revision", oldRevision);
                seed.Parameters.AddWithValue("new_revision", laterRevision);
                seed.Parameters.AddWithValue("face", face);
                seed.Parameters.AddWithValue("hash", hash);
                seed.Parameters.AddWithValue("first", first);
                seed.Parameters.AddWithValue("second", second);
                await seed.ExecuteNonQueryAsync();
            }

            string manifestPath = Path.Combine(temp, "pilot-preview-private.csv");
            string metadataPath = Path.Combine(temp, "pilot-preview-metadata.json");
            string reportPath = Path.Combine(temp, "backup.dump.restore-verification.json");
            string backupPath = Path.Combine(temp, "backup.dump");
            string receiptDir = Path.Combine(temp, "receipts");
            Directory.CreateDirectory(receiptDir);

            string[] headings = [
                "SourceId", "NormalizedSourceKey", "SurvivorAssetId",
                "SurvivorSourceKey", "SurvivorCreatedAtUtc",
                "SurvivorVerifiedRevisionId", "SecondaryAssetId", "SecondarySourceKey",
                "SecondaryCreatedAtUtc", "SecondaryVerifiedRevisionId", "ExpectedSha256",
                "ExpectedSizeBytes", "SecondaryAutomaticReviewActions", "Action",
                "ApprovalRequired", "ApplyEnabled", "DeleteSourceOriginal", "DeleteDatabaseRows"
            ];
            string[] values = [
                source.ToString("D"), "fideli/portrait.jpg", older.ToString("D"),
                "Fideli/portrait.jpg", first.ToString("O"), oldRevision.ToString("D"),
                later.ToString("D"), "fideli/portrait.jpg", second.ToString("O"),
                laterRevision.ToString("D"), hash, "1000", "1",
                "proposed-reversible-retirement", "true", "false", "false", "false"
            ];
            static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
            File.WriteAllText(manifestPath,
                string.Join(",", headings.Select(Csv)) + "\r\n" +
                string.Join(",", values.Select(Csv)) + "\r\n",
                new UTF8Encoding(false));
            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(manifestPath)))
                .ToLowerInvariant();
            File.WriteAllText(metadataPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                status = "preview-only",
                expectedDatabaseSchemaVersion = PostgresCatalogueDatabase.CurrentSchemaVersion,
                generatedAtUtc = DateTimeOffset.UtcNow,
                pilotPairs = 1,
                privatePilotManifestSha256 = digest,
                applyEnabled = false,
                approvalRequired = true,
                sourceFilesToDelete = 0,
                databaseRowsToDelete = 0
            }));
            // Only a synthetic test receipt. Production operator must use the
            // independently checked verify-postgres-backup-restore.ps1 report.
            File.WriteAllText(backupPath, "synthetic-disposable-backup-marker");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new
            {
                passed = true,
                sourceDatabase = dbName,
                cleanupStatus = "removed",
                cleanupRequired = false,
                backupPath,
                sourceEvidence = new { schemaVersion = PostgresCatalogueDatabase.CurrentSchemaVersion },
                restoredEvidence = new { schemaVersion = PostgresCatalogueDatabase.CurrentSchemaVersion },
                backupSha256 = new string('b', 64),
                capturedAtUtc = DateTimeOffset.UtcNow
            }));

            string[] common = [
                "--manifest", manifestPath, "--metadata", metadataPath,
                "--postgres-connection-env", environment, "--database", dbName,
                "--max-pairs", "1"
            ];
            StringWriter output = new();
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse(common), output));
            Assert.Contains("PILOT PREVIEW", output.ToString());

            string[] verifyRetired = [.. common, "--operation", "verify-retired"];
            string[] verifyRestored = [.. common, "--operation", "verify-restored"];
            // A never-applied batch is visibly unretired; its "retired"
            // postcheck must fail without any write permissions.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ArchiveCaseAliasPilotCommandRunner.RunAsync(
                    ArchiveCaseAliasPilotOptions.Parse(verifyRetired), new StringWriter()));
            StringWriter preApplyVerification = new();
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse(verifyRestored), preApplyVerification));
            Assert.Contains("1 never retired", preApplyVerification.ToString());

            string[] writeOptions = [
                "--approve-manifest-sha256", digest,
                "--receipt-directory", receiptDir, "--actor", "disposable-test",
                "--application-stopped", "--acknowledge-reversible-retirement"
            ];
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ArchiveCaseAliasPilotCommandRunner.RunAsync(
                    ArchiveCaseAliasPilotOptions.Parse([
                        .. common, "--operation", "apply", "--restore-report", reportPath,
                        "--approve-manifest-sha256", new string('f', 64),
                        "--receipt-directory", receiptDir, "--actor", "disposable-test",
                        "--application-stopped", "--acknowledge-reversible-retirement"
                    ]), new StringWriter()));

            // A second live client connection must prevent the pilot.
            // This tests the operator's stopped-application safety boundary.
            await using (NpgsqlConnection unexpectedClient = new(builder.ConnectionString))
            {
                await unexpectedClient.OpenAsync();
                InvalidOperationException busy = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => ArchiveCaseAliasPilotCommandRunner.RunAsync(
                        ArchiveCaseAliasPilotOptions.Parse([
                            .. common, "--operation", "apply", "--restore-report", reportPath,
                            .. writeOptions]), new StringWriter()));
                Assert.Contains("Other clients", busy.Message, StringComparison.Ordinal);
            }

            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse([
                    .. common, "--operation", "apply", "--restore-report", reportPath,
                    .. writeOptions]), new StringWriter()));

            async Task<long> CountAsync(string sql)
            {
                await using NpgsqlConnection con = new(builder.ConnectionString);
                await con.OpenAsync();
                using NpgsqlCommand query = con.CreateCommand();
                query.CommandText = sql;
                return (long)(await query.ExecuteScalarAsync())!;
            }

            Assert.Equal(1, await CountAsync(
                "SELECT count(*) FROM archive_case_alias_retirements WHERE restored_at_utc IS NULL;"));
            Assert.Equal(1, await CountAsync(
                "SELECT count(*) FROM assets WHERE source_key='fideli/portrait.jpg' AND deleted_at_utc IS NOT NULL;"));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM review_actions;"));

            StringWriter retiredVerification = new();
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse(verifyRetired), retiredVerification));
            Assert.Contains("1 retired", retiredVerification.ToString());
            Assert.Contains("1 global active mappings", retiredVerification.ToString());

            // A lost/misclassified automatic action must be detected by the
            // read-only postcheck. This intentional corruption is confined to
            // a disposable test DB, then repaired before rollback.
            async Task SetReviewActorAsync(string actor)
            {
                await using NpgsqlConnection con = new(builder.ConnectionString);
                await con.OpenAsync();
                using NpgsqlCommand update = con.CreateCommand();
                update.CommandText =
                    "UPDATE review_actions SET actor = @actor WHERE face_occurrence_id = @face;";
                update.Parameters.AddWithValue("actor", actor);
                update.Parameters.AddWithValue("face", face);
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
            }
            await SetReviewActorAsync("synthetic-unknown-actor");
            InvalidOperationException lostReview =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ArchiveCaseAliasPilotCommandRunner.RunAsync(
                        ArchiveCaseAliasPilotOptions.Parse(verifyRetired),
                        new StringWriter()));
            Assert.Contains("preserved review history", lostReview.Message);
            await SetReviewActorAsync("identity-matcher:auto");
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse(verifyRetired), new StringWriter()));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ArchiveCaseAliasPilotCommandRunner.RunAsync(
                    ArchiveCaseAliasPilotOptions.Parse(verifyRestored), new StringWriter()));

            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse([
                    .. common, "--operation", "restore", .. writeOptions]), new StringWriter()));

            Assert.Equal(0, await CountAsync(
                "SELECT count(*) FROM archive_case_alias_retirements WHERE restored_at_utc IS NULL;"));
            Assert.Equal(2, await CountAsync("SELECT count(*) FROM assets WHERE deleted_at_utc IS NULL;"));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM review_actions;"));
            StringWriter restoredVerification = new();
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse(verifyRestored), restoredVerification));
            Assert.Contains("1 restored", restoredVerification.ToString());
            Assert.Contains("0 global active mappings", restoredVerification.ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ArchiveCaseAliasPilotCommandRunner.RunAsync(
                    ArchiveCaseAliasPilotOptions.Parse(verifyRetired), new StringWriter()));
            // Verify operations must not create extra write receipts.
            Assert.Equal(2, Directory.GetFiles(receiptDir, "*.jsonl").Length);
            Assert.Equal("fideli-lowercase-canonical-v1",
                ArchiveCaseAliasPilotOptions.Parse([
                    .. common, "--retirement-policy", "fideli-lowercase-canonical-v1"
                ]).RetirementPolicy);
            Assert.Throws<ArgumentException>(() =>
                ArchiveCaseAliasPilotOptions.Parse([
                    .. common, "--retirement-policy", "unsafe-general-case-insensitive"
                ]));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ArchiveCaseAliasPilotCommandRunner.RunAsync(
                    ArchiveCaseAliasPilotOptions.Parse([
                        .. common, "--retirement-policy", "fideli-lowercase-canonical-v1"
                    ]), new StringWriter()));

            // The previously older Fideli asset is now the uppercase
            // secondary, while the newer fideli identity is ALWAYS the
            // canonical survivor. The earlier restrictive policy would
            // reject this reversed age and differing manual keeper tags.
            await using (NpgsqlConnection con = new(builder.ConnectionString))
            {
                await con.OpenAsync();
                using NpgsqlCommand keeperTag = con.CreateCommand();
                keeperTag.CommandText = """
                    INSERT INTO photo_tags(normalized_name, display_name, created_by, created_at_utc)
                    VALUES ('canonical-keeper', 'Canonical Keeper', 'test', @when);
                    INSERT INTO photo_tag_actions(asset_revision_id, tag_id, action_kind, actor, created_at_utc)
                    SELECT @revision, id, 'add', 'local-maintainer', @when
                    FROM photo_tags WHERE normalized_name='canonical-keeper';
                    """;
                keeperTag.Parameters.AddWithValue("revision", laterRevision);
                keeperTag.Parameters.AddWithValue("when", second);
                await keeperTag.ExecuteNonQueryAsync();
            }

            string canonicalPath = Path.Combine(temp, "canonical-private.csv");
            string canonicalMetadata = Path.Combine(temp, "canonical-metadata.json");
            string[] canonicalValues = [
                source.ToString("D"), "fideli/portrait.jpg", later.ToString("D"),
                "fideli/portrait.jpg", second.ToString("O"), laterRevision.ToString("D"),
                older.ToString("D"), "Fideli/portrait.jpg", first.ToString("O"),
                oldRevision.ToString("D"), hash, "1000", "0",
                "proposed-reversible-retirement", "true", "false", "false", "false"
            ];
            File.WriteAllText(canonicalPath,
                string.Join(",", headings.Select(Csv)) + "\r\n" +
                string.Join(",", canonicalValues.Select(Csv)) + "\r\n",
                new UTF8Encoding(false));
            string canonicalDigest = Convert.ToHexString(
                SHA256.HashData(File.ReadAllBytes(canonicalPath))).ToLowerInvariant();
            File.WriteAllText(canonicalMetadata, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                status = "preview-only",
                retirementPolicy = "fideli-lowercase-canonical-v1",
                expectedDatabaseSchemaVersion = PostgresCatalogueDatabase.CurrentSchemaVersion,
                generatedAtUtc = DateTimeOffset.UtcNow,
                pilotPairs = 1,
                privatePilotManifestSha256 = canonicalDigest,
                applyEnabled = false,
                approvalRequired = true,
                sourceFilesToDelete = 0,
                databaseRowsToDelete = 0
            }));
            string[] canonicalCommon = [
                "--manifest", canonicalPath, "--metadata", canonicalMetadata,
                "--postgres-connection-env", environment, "--database", dbName,
                "--max-pairs", "1",
                "--retirement-policy", "fideli-lowercase-canonical-v1"
            ];
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ArchiveCaseAliasPilotCommandRunner.RunAsync(
                    ArchiveCaseAliasPilotOptions.Parse([
                        "--manifest", canonicalPath, "--metadata", canonicalMetadata,
                        "--postgres-connection-env", environment,
                        "--database", dbName, "--max-pairs", "1"
                    ]), new StringWriter()));

            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse(canonicalCommon), new StringWriter()));
            string[] canonicalApproval = [
                "--approve-manifest-sha256", canonicalDigest,
                "--receipt-directory", receiptDir, "--actor", "canonical-disposable-test",
                "--application-stopped", "--acknowledge-reversible-retirement"
            ];
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse([
                    .. canonicalCommon, "--operation", "apply",
                    "--restore-report", reportPath, .. canonicalApproval
                ]), new StringWriter()));
            Assert.Equal(1, await CountAsync(
                "SELECT count(*) FROM archive_case_alias_retirements " +
                "WHERE restored_at_utc IS NULL;"));
            Assert.Equal(1, await CountAsync(
                "SELECT count(*) FROM assets " +
                "WHERE source_key='Fideli/portrait.jpg' AND deleted_at_utc IS NOT NULL;"));
            Assert.Equal(1, await CountAsync(
                "SELECT count(*) FROM photo_tag_actions " +
                "WHERE actor='local-maintainer';"));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM review_actions;"));
            StringWriter canonicalVerify = new();
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse([
                    .. canonicalCommon, "--operation", "verify-retired"
                ]), canonicalVerify));
            Assert.Contains("1 retired", canonicalVerify.ToString());

            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse([
                    .. canonicalCommon, "--operation", "restore", .. canonicalApproval
                ]), new StringWriter()));
            Assert.Equal(0, await ArchiveCaseAliasPilotCommandRunner.RunAsync(
                ArchiveCaseAliasPilotOptions.Parse([
                    .. canonicalCommon, "--operation", "verify-restored"
                ]), new StringWriter()));
            Assert.Equal(0, await CountAsync(
                "SELECT count(*) FROM archive_case_alias_retirements " +
                "WHERE restored_at_utc IS NULL;"));
            Assert.Equal(4, Directory.GetFiles(receiptDir, "*.jsonl").Length);


        }
        finally
        {
            Environment.SetEnvironmentVariable(environment, originalEnv);
            Directory.Delete(temp, true);
            await using NpgsqlCommand drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS {quoted} WITH (FORCE);";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
