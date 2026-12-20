using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PhotoIdentity.Api;
using PhotoIdentity.Cli;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Faces;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Disposable PostgreSQL and synthetic 128D embeddings. Never reads original
/// media, executes FFmpeg, invokes ONNX models or changes production identities.
/// </summary>
public sealed class VideoFaceLeasedPublicationTests
{
    private static readonly string SourceSha = new('a', 64);
    private static readonly string ToolSha = new('f', 64);

    private static VideoFaceEmbeddingPublication Evidence(AssetRevisionId revision)
    {
        float[] vector = new float[128];
        vector[0] = 1;
        return new(revision, SourceSha, "wi0155-native-face-evidence-v1",
            VideoFaceEvidenceLeaseIdentity.DetectorModelId,
            VideoFaceEvidenceLeaseIdentity.DetectorSha256,
            VideoFaceEvidenceLeaseIdentity.EmbedderModelId,
            VideoFaceEvidenceLeaseIdentity.EmbedderSha256,
            VideoFaceEvidenceLeaseIdentity.AlignmentProtocol,
            [new(0, 500, 0, 1600, 900, .2, .1, .05, .1,
                new EmbeddingVector(vector))]);
    }

    [Fact]
    public async Task Selected_FaceEvidence_job_atomically_publishes_and_consumes_live_lease_without_assignments()
    {
        string admin = PostgresTestDatabaseLease.AdminConnectionString;
        string name = "photoidentity_face_lease_" + Guid.NewGuid().ToString("N");

        await using NpgsqlConnection administrator = new(
            new NpgsqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString);
        await administrator.OpenAsync();
        await using (NpgsqlCommand create = administrator.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE \"{name}\";";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using PostgresCatalogueDatabase database = new(
                new NpgsqlConnectionStringBuilder(admin)
                { Database = name, Pooling = false }.ConnectionString);
            await database.InitializeAsync();
            // The v43 video-face lease migration remains required even when
            // later, unrelated catalogue migrations advance the schema.
            Assert.True(PostgresCatalogueDatabase.CurrentSchemaVersion >= 43);
            await using (NpgsqlConnection schemaProbe = await database.OpenConnectionAsync())
            await using (NpgsqlCommand schemaProbeCommand = schemaProbe.CreateCommand())
            {
                schemaProbeCommand.CommandText = """
                    SELECT EXISTS (
                        SELECT 1
                        FROM information_schema.columns
                        WHERE table_schema = 'public'
                          AND table_name = 'video_face_evidence_batches'
                          AND column_name = 'publishing_job_id');
                    """;
                Assert.True((bool)(await schemaProbeCommand.ExecuteScalarAsync())!);
            }
            (Guid source, Guid videoId, Guid photoId, Guid person) =
                await SeedAsync(database, "synthetic.mp4");

            // #971: the Archive face lane sees the current video before
            // publication, with its duration, and not the photo.
            VideoArchiveCandidate pending = Assert.Single(
                await VideoArchiveProcessingService.ReadFaceCandidatesAsync(
                    database, ToolSha, CancellationToken.None));
            Assert.Equal((videoId, 8000L), (pending.RevisionId, pending.DurationMilliseconds));

            AssetRevisionId revision = AssetRevisionId.From(videoId);
            VideoFaceEmbeddingPublication proposal = Evidence(revision);
            var budget = new VideoProcessingBudget(
                Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
                MaximumSourceBytes: 5000, MaximumTemporaryBytes: 30000,
                MaximumExtractedFrames: 8);
            // #971: an 8 s clip is sampled at 8 frames, the first at 500 ms.
            var candidate = new VideoProcessingCandidate(
                true, false, true, true, 4000, 16000, 8);
            var queue = new PostgresVideoProcessingJobRepository(database);
            var scopes = new PostgresVideoScopedAttemptControl(database);
            var review = new PostgresVideoFaceReviewRepository(database, TimeProvider.System);
            var publisher = new PostgresVideoFaceMatchPublisher(
                new PostgresIdentityMatchRegenerationScorer(database), review);

            Guid frameJob = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(revision, VideoDerivativeKind.FrameEvidence,
                    VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion, new string('c', 64)),
                budget, candidate);
            Guid faceJob = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(revision, VideoDerivativeKind.FaceEvidence,
                    VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion, ToolSha),
                budget, candidate);
            // A scoped grant cannot silently turn the unrelated FrameEvidence
            // job into an authorized YuNet/SFace run.
            Assert.Null(await scopes.ArmAsync(frameJob,
                new string('c', 64), VideoFaceEvidenceLeaseIdentity.PresetVersion,
                TimeSpan.FromMinutes(5), derivativeKind: "FaceEvidence"));

            VideoScopedAttemptGrant grant = Assert.IsType<VideoScopedAttemptGrant>(
                await scopes.ArmAsync(faceJob, ToolSha,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion,
                    TimeSpan.FromMinutes(5), derivativeKind: "FaceEvidence"));
            Assert.False(await review.HasCurrentJobReceiptAsync(faceJob, revision));
            // A fabricated lease may carry the correct UUID but has no
            // matching live token; scoring must not commit anything.
            var forged = new VideoProcessingJobLease(
                faceJob, revision, Guid.NewGuid(), "FaceEvidence",
                VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                VideoFaceEvidenceLeaseIdentity.PresetVersion, ToolSha,
                4000, 16000, 8, grant.Generation);
            Assert.Null(await publisher.TryPublishLeasedAsync(forged, proposal));
            Assert.Null(await review.GetCurrentAsync(revision));
            Assert.Equal("queued", (await queue.GetAsync(faceJob))?.Status);

            VideoProcessingJobLease? captured = null;
            var producer = new SyntheticProducer((lease, _) =>
            {
                captured = lease;
                return Task.FromResult<VideoFaceEmbeddingPublication?>(proposal);
            });
            var adapter = new VideoFaceEvidenceWorkerAdapter(database, producer);
            Assert.Equal("FaceEvidence", adapter.RequiredDerivativeKind);
            VideoWorkerCycleResult result = await new VideoWorkerAttemptCoordinator(database)
                .RunOneAsync(budget, adapter, selectedJobId: faceJob);
            Assert.True(result.Claimed);
            Assert.True(result.Published);
            Assert.Equal("published", result.ReasonCode);
            Assert.Equal(faceJob, captured?.Id);
            Assert.Equal("queued", (await queue.GetAsync(frameJob))?.Status);
            Assert.Equal("succeeded", (await queue.GetAsync(faceJob))?.Status);

            Assert.True(await review.HasCurrentJobReceiptAsync(faceJob, revision));
            Assert.False(await review.HasCurrentJobReceiptAsync(frameJob, revision));
            // A published batch is never processed again by the Archive face lane.
            Assert.Empty(await VideoArchiveProcessingService.ReadFaceCandidatesAsync(
                database, ToolSha, CancellationToken.None));
            var stored = Assert.IsType<VideoFaceReviewBatch>(await review.GetCurrentAsync(revision));
            var observation = Assert.Single(stored.Observations);
            var lead = Assert.Single(observation.Suggestions);
            Assert.Equal(person.ToString("D"), lead.PersonId);
            Assert.InRange(lead.Similarity, .999, 1.001);
            Assert.Null(observation.Decision);

            // Synthetic PostgreSQL proves exact leased-job native crop
            // authorization without opening a real source or invoking FFmpeg.
            var cropAccess = new PostgresVideoFaceNativeCropRepository(database);
            await using (VideoFaceNativeCropSourceLease? nativeCrop =
                await cropAccess.OpenAsync(revision, Guid.Parse(observation.Id), ToolSha))
            {
                Assert.NotNull(nativeCrop);
                Assert.Equal(SourceSha, nativeCrop!.Source.SourceSha256);
                Assert.Equal(500L, nativeCrop.Source.TimestampMs);
                Assert.Equal(8000L, nativeCrop.Source.DurationMilliseconds);
                Assert.Equal(1600, nativeCrop.Source.FrameWidth);
                Assert.Equal(900, nativeCrop.Source.FrameHeight);
            }
            Assert.Null(await cropAccess.OpenAsync(revision,
                Guid.Parse(observation.Id), new string('d', 64)));
            Assert.Null(await cropAccess.OpenAsync(revision, Guid.NewGuid(), ToolSha));
            Assert.Null(await cropAccess.OpenAsync(
                AssetRevisionId.From(photoId), Guid.Parse(observation.Id), ToolSha));

            // The first lease was consumed; retry cannot publish or
            // re-mark the already succeeded job.
            Assert.NotNull(captured);
            Assert.Null(await publisher.TryPublishLeasedAsync(captured!, proposal));

            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand check = connection.CreateCommand())
            {
                check.CommandText = """
                    SELECT (SELECT count(*) FROM video_face_evidence_batches),
                           (SELECT count(*) FROM video_face_observations),
                           (SELECT count(*) FROM video_face_review_actions),
                           (SELECT count(*) FROM video_person_actions),
                           (SELECT count(*) FROM photo_person_actions);
                    """;
                await using NpgsqlDataReader reader = await check.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1L, reader.GetInt64(0));
                Assert.Equal(1L, reader.GetInt64(1));
                Assert.Equal(0L, reader.GetInt64(2));
                Assert.Equal(0L, reader.GetInt64(3));
                Assert.Equal(0L, reader.GetInt64(4));
            }

            Assert.True(await scopes.DisarmAsync(grant));
            Assert.True(await review.HasCurrentJobReceiptAsync(faceJob, revision));

            // A separately selected revision with ZERO detected faces still
            // needs an immutable, current, job-bound receipt. It is never a
            // claim that no person appears elsewhere in the full video.
            Guid emptyAsset = Guid.NewGuid(), emptyVideo = Guid.NewGuid();
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand seedEmpty = connection.CreateCommand())
            {
                seedEmpty.CommandText = """
                    INSERT INTO assets(id,source_id,source_key,created_at_utc,media_kind)
                    VALUES (@asset,@source,'empty-sampled.mp4',now(),'video');
                    INSERT INTO asset_revisions
                      (id,asset_id,media_kind,content_sha256,size_bytes,observed_at_utc,media_type)
                    VALUES (@video,@asset,'video',repeat('a',64),4000,now(),'video/mp4');
                    INSERT INTO video_revision_metadata
                      (asset_revision_id,inspection_status,duration_seconds,
                       color_transfer,inspected_at_utc,tool_sha256,inspection_profile_id)
                    VALUES (@video,'supported',8,'bt709',now(),repeat('b',64),'synthetic');
                    """;
                seedEmpty.Parameters.AddWithValue("asset", emptyAsset);
                seedEmpty.Parameters.AddWithValue("source", source);
                seedEmpty.Parameters.AddWithValue("video", emptyVideo);
                await seedEmpty.ExecuteNonQueryAsync();
            }

            AssetRevisionId emptyRevision = AssetRevisionId.From(emptyVideo);
            VideoFaceEmbeddingPublication emptyEvidence = Evidence(emptyRevision)
                with
            { Observations = [] };
            // An unleased caller must never mint a zero-face receipt.
            await Assert.ThrowsAsync<ArgumentException>(() =>
                publisher.PublishAsync(emptyEvidence));
            Assert.Null(await review.GetCurrentAsync(emptyRevision));

            Guid emptyJob = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(emptyRevision, VideoDerivativeKind.FaceEvidence,
                    VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion, ToolSha),
                budget, candidate);
            VideoScopedAttemptGrant emptyGrant = Assert.IsType<VideoScopedAttemptGrant>(
                await scopes.ArmAsync(emptyJob, ToolSha,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion,
                    TimeSpan.FromMinutes(5), derivativeKind: "FaceEvidence"));

            var forgedEmpty = new VideoProcessingJobLease(
                emptyJob, emptyRevision, Guid.NewGuid(), "FaceEvidence",
                VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                VideoFaceEvidenceLeaseIdentity.PresetVersion, ToolSha,
                4000, 16000, 8, emptyGrant.Generation);
            Assert.Null(await publisher.TryPublishLeasedAsync(forgedEmpty, emptyEvidence));
            Assert.Null(await review.GetCurrentAsync(emptyRevision));

            var zeroDetector = new SyntheticProducer((_, _) =>
                Task.FromResult<VideoFaceEmbeddingPublication?>(emptyEvidence));
            var zeroAdapter = new VideoFaceEvidenceWorkerAdapter(database, zeroDetector);
            VideoWorkerCycleResult emptyCycle = await new VideoWorkerAttemptCoordinator(database)
                .RunOneAsync(budget, zeroAdapter, selectedJobId: emptyJob);
            Assert.True(emptyCycle.Claimed);
            Assert.True(emptyCycle.Published);
            Assert.Equal("published", emptyCycle.ReasonCode);
            Assert.Equal("succeeded", (await queue.GetAsync(emptyJob))?.Status);
            Assert.True(await review.HasCurrentJobReceiptAsync(emptyJob, emptyRevision));
            VideoFaceReviewBatch emptyBatch = Assert.IsType<VideoFaceReviewBatch>(
                await review.GetCurrentAsync(emptyRevision));
            Assert.Empty(emptyBatch.Observations);
            Assert.NotEqual(stored.BatchId, emptyBatch.BatchId);

            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand counts = connection.CreateCommand())
            {
                counts.CommandText = """
                    SELECT (SELECT COUNT(*) FROM video_face_evidence_batches
                            WHERE asset_revision_id=@revision AND observation_count=0),
                           (SELECT COUNT(*) FROM video_face_observations
                            WHERE batch_id=@batch),
                           (SELECT COUNT(*) FROM video_person_actions),
                           (SELECT COUNT(*) FROM photo_person_actions);
                    """;
                counts.Parameters.AddWithValue("revision", emptyVideo);
                counts.Parameters.AddWithValue("batch", Guid.Parse(emptyBatch.BatchId));
                await using NpgsqlDataReader reader = await counts.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1L, reader.GetInt64(0));
                Assert.Equal(0L, reader.GetInt64(1));
                Assert.Equal(0L, reader.GetInt64(2));
                Assert.Equal(0L, reader.GetInt64(3));
            }
            Assert.True(await scopes.DisarmAsync(emptyGrant));

            // v46: human review alone never creates video-person tags. Only a
            // separately approved, revision/source/lease-fenced operation
            // can write one owned add, and undo cannot touch other edits.
            var presence = new PostgresVideoFacePresenceRepository(
                database, TimeProvider.System);
            var details = new PostgresVideoDetailsRepository(database, TimeProvider.System);
            Guid observationId = Guid.Parse(observation.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                presence.PromoteAsync(revision, observationId, person, "synthetic"));
            Assert.Empty((await details.GetAsync(revision))!.People);
            Assert.True(await review.RecordDecisionAsync(
                revision, observationId, "known", person, "synthetic"));
            Assert.Empty((await details.GetAsync(revision))!.People);

            VideoFacePresenceOutcome added = await presence.PromoteAsync(
                revision, observationId, person, "synthetic");
            Assert.Equal("linked", added.Status);
            Assert.True(added.VideoPersonTagChanged);
            Assert.Single((await details.GetAsync(revision))!.People);
            VideoFacePresenceLink link = Assert.IsType<VideoFacePresenceLink>(
                Assert.Single((await review.GetCurrentAsync(revision))!.Observations).Presence);
            Assert.Equal(person.ToString("D"), link.PersonId);
            Assert.True(link.VideoTagStillCurrent);

            VideoFacePresenceOutcome retry = await presence.PromoteAsync(
                revision, observationId, person, "synthetic");
            Assert.Equal("already-linked", retry.Status);
            Assert.False(retry.VideoPersonTagChanged);
            Assert.False(await review.RecordDecisionAsync(
                revision, observationId, "known", person, "synthetic"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                review.RecordDecisionAsync(
                    revision, observationId, "unknown", null, "synthetic"));

            VideoFacePresenceOutcome undone = await presence.UndoAsync(
                revision, observationId, "synthetic");
            Assert.Equal("unlinked", undone.Status);
            Assert.True(undone.VideoPersonTagChanged);
            Assert.Empty((await details.GetAsync(revision))!.People);
            Assert.Null(Assert.Single((await review.GetCurrentAsync(revision))!.Observations).Presence);
            Assert.Equal("already-unlinked",
                (await presence.UndoAsync(revision, observationId, "synthetic")).Status);
            Assert.True(await review.RecordDecisionAsync(
                revision, observationId, "unknown", null, "synthetic"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                presence.PromoteAsync(revision, observationId, person, "synthetic"));

            // Existing manual presence is never claimed as promotion-owned;
            // a no-op promote must not make that manual tag undoable.
            Assert.True(await review.RecordDecisionAsync(
                revision, observationId, "known", person, "synthetic"));
            await details.SetPersonAsync(revision, person, true, "manual-test");
            VideoFacePresenceOutcome existing = await presence.PromoteAsync(
                revision, observationId, person, "synthetic");
            Assert.Equal("already-present", existing.Status);
            Assert.False(existing.VideoPersonTagChanged);
            Assert.Equal("already-unlinked",
                (await presence.UndoAsync(revision, observationId, "synthetic")).Status);
            Assert.Single((await details.GetAsync(revision))!.People);
            await details.SetPersonAsync(revision, person, false, "manual-test");

            // A subsequent manual removal takes precedence over the original
            // face-owned add. Undo only records unlink, not a second removal.
            Assert.Equal("linked",
                (await presence.PromoteAsync(revision, observationId, person, "synthetic")).Status);
            await details.SetPersonAsync(revision, person, false, "manual-test");
            Assert.False(Assert.IsType<VideoFacePresenceLink>(
                Assert.Single((await review.GetCurrentAsync(revision))!.Observations).Presence)
                .VideoTagStillCurrent);
            VideoFacePresenceOutcome afterManual = await presence.UndoAsync(
                revision, observationId, "synthetic");
            Assert.Equal("unlinked", afterManual.Status);
            Assert.False(afterManual.VideoPersonTagChanged);
            Assert.Empty((await details.GetAsync(revision))!.People);

            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                presence.PromoteAsync(emptyRevision, observationId, person, "synthetic"));
            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                presence.UndoAsync(AssetRevisionId.From(photoId),
                    observationId, "synthetic"));

            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand trace = connection.CreateCommand())
            {
                trace.CommandText = """
                    SELECT (SELECT count(*) FROM video_face_presence_actions
                            WHERE asset_revision_id=@revision),
                           (SELECT count(*) FROM photo_person_actions),
                           (SELECT count(*) FROM video_person_actions
                            WHERE asset_revision_id=@revision);
                    """;
                trace.Parameters.AddWithValue("revision", videoId);
                await using NpgsqlDataReader reader = await trace.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(4L, reader.GetInt64(0)); // link, unlink, link, unlink
                Assert.Equal(0L, reader.GetInt64(1));
                Assert.Equal(6L, reader.GetInt64(2)); // two linked cycles + manual add/remove
            }

            // HTTP vertical slice: exercise the *actual* default-off
            // endpoint handlers with this same synthetic lease-attested
            // PostgreSQL fixture; no original media or inference.
            await VerifyFaceReviewHttpAsync(
                database, review, presence, details, revision,
                emptyRevision, observationId, person);

            // Source exclusion revokes even an empty job receipt, without
            // affecting the distinct source key's positive evidence.
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand exclude = connection.CreateCommand())
            {
                exclude.CommandText = """
                    INSERT INTO source_copy_exclusions(
                      source_id,source_key,excluded_at_utc,purge_state,purge_updated_at_utc)
                    VALUES (@source,'empty-sampled.mp4',now(),'pending',now());
                    """;
                exclude.Parameters.AddWithValue("source", source);
                await exclude.ExecuteNonQueryAsync();
            }
            Assert.Null(await review.GetCurrentAsync(emptyRevision));
            Assert.False(await review.HasCurrentJobReceiptAsync(emptyJob, emptyRevision));
            Assert.True(await review.HasCurrentJobReceiptAsync(faceJob, revision));

            // Excluding the current source must cascade both audited face
            // links and ordinary video-person action history. It must not
            // retain private presence provenance or touch photo assignments.
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand excludePositive = connection.CreateCommand())
            {
                excludePositive.CommandText = """
                    INSERT INTO source_copy_exclusions(
                        source_id,source_key,excluded_at_utc,purge_state,purge_updated_at_utc)
                    VALUES (@source,'synthetic.mp4',now(),'pending',now());
                    """;
                excludePositive.Parameters.AddWithValue("source", source);
                await excludePositive.ExecuteNonQueryAsync();
            }
            Assert.Null(await review.GetCurrentAsync(revision));
            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                presence.PromoteAsync(revision, observationId, person, "synthetic"));
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand purged = connection.CreateCommand())
            {
                purged.CommandText = """
                    SELECT (SELECT count(*) FROM video_face_presence_actions),
                           (SELECT count(*) FROM video_person_actions),
                           (SELECT count(*) FROM photo_person_actions);
                    """;
                await using NpgsqlDataReader reader = await purged.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0L, reader.GetInt64(0));
                Assert.Equal(0L, reader.GetInt64(1));
                Assert.Equal(0L, reader.GetInt64(2));
            }
        }
        finally
        {
            await using NpgsqlCommand drop = administrator.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);";
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// HTTP-level acceptance on an isolated TestServer sharing the disposable
    /// PostgreSQL FaceEvidence receipt above. This intentionally excludes
    /// browser playback and real native crop decoding: those need a
    /// separately approved real source for consolidated interactive review.
    /// </summary>
    private static async Task VerifyFaceReviewHttpAsync(
        PostgresCatalogueDatabase database,
        PostgresVideoFaceReviewRepository review,
        PostgresVideoFacePresenceRepository presence,
        PostgresVideoDetailsRepository details,
        AssetRevisionId revision, AssetRevisionId excludedRevision,
        Guid faceId, Guid personId)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();
        builder.Configuration["PhotoIdentity:VideoLibraryEnabled"] = "false";
        builder.Configuration["PhotoIdentity:VideoFaceNativeCropEnabled"] = "false";
        builder.Configuration["PhotoIdentity:VideoFacePresencePromotionEnabled"] = "false";
        builder.Services.AddSingleton(database);
        builder.Services.AddSingleton(review);
        builder.Services.AddSingleton(presence);
        builder.Services.AddSingleton(new PostgresVideoFaceNativeCropRepository(database));
        builder.Services.AddSingleton<VideoFaceNativeCropService>();

        await using WebApplication app = builder.Build();
        app.MapVideoFaceReviewEndpoints();
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();
        string root = $"/api/videos/{revision.Value:D}/face-review";
        string face = root + $"/{faceId:D}";
        string presenceUrl = face + "/presence";
        string decisionUrl = face + "/decision";
        string cropUrl = face + "/native-crop";
        string missing = $"/api/videos/{excludedRevision.Value:D}/face-review";

        static void AssertNoStore(HttpResponseMessage result)
        {
            Assert.Contains("no-store",
                result.Headers.CacheControl?.ToString() ?? string.Empty);
            Assert.Contains("nosniff", result.Headers.GetValues(
                "X-Content-Type-Options"));
        }

        async Task<HttpResponseMessage> Decision(string kind, Guid? personChoice = null) =>
            await client.PostAsJsonAsync(decisionUrl,
                new { decision = kind, personId = personChoice?.ToString("D") });

        async Task<HttpResponseMessage> Promote(bool approved, string? personChoice = null) =>
            await client.PostAsJsonAsync(presenceUrl,
                new
                {
                    personId = personChoice ?? personId.ToString("D"),
                    explicitlyApproved = approved
                });

        // Before any opt-in, all five review/crop/mutation paths must fail
        // closed, regardless of persisted FaceEvidence in PostgreSQL.
        using (HttpResponseMessage get = await client.GetAsync(root))
        using (HttpResponseMessage choose = await Decision("unknown"))
        using (HttpResponseMessage add = await Promote(true))
        using (HttpResponseMessage undo = await client.DeleteAsync(presenceUrl))
        using (HttpResponseMessage crop = await client.GetAsync(cropUrl))
        {
            foreach (HttpResponseMessage result in new[] { get, choose, add, undo, crop })
            {
                Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
                AssertNoStore(result);
            }
        }

        // Opening review alone may not activate the promotion or
        // original-media native-crop path.
        builder.Configuration["PhotoIdentity:VideoLibraryEnabled"] = "true";
        using (HttpResponseMessage get = await client.GetAsync(root))
        {
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            AssertNoStore(get);
            using JsonDocument json = JsonDocument.Parse(
                await get.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.GetProperty("presencePromotionEnabled").GetBoolean());
            Assert.Single(json.RootElement.GetProperty("observations").EnumerateArray());
        }
        // A legitimate zero-detected-face leased receipt must be a 200
        // with an empty sampled set, not a 404 implying no persisted batch.
        using (HttpResponseMessage get = await client.GetAsync(missing))
        {
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            AssertNoStore(get);
            using JsonDocument json = JsonDocument.Parse(
                await get.Content.ReadAsStringAsync());
            Assert.Empty(json.RootElement.GetProperty("observations").EnumerateArray());
            Assert.False(json.RootElement.GetProperty("presencePromotionEnabled").GetBoolean());
        }
        using (HttpResponseMessage get = await client.GetAsync(
            "/api/videos/not-a-guid/face-review"))
            Assert.Equal(HttpStatusCode.BadRequest, get.StatusCode);
        using (HttpResponseMessage crop = await client.GetAsync(cropUrl))
            Assert.Equal(HttpStatusCode.NotFound, crop.StatusCode);
        using (HttpResponseMessage unknownFace = await client.PostAsJsonAsync(
            root + "/" + Guid.NewGuid().ToString("D") + "/decision",
            new { decision = "unknown", personId = (string?)null }))
            Assert.Equal(HttpStatusCode.NotFound, unknownFace.StatusCode);
        using (HttpResponseMessage noFaces = await client.PostAsJsonAsync(
            missing + "/" + faceId.ToString("D") + "/decision",
            new { decision = "unknown", personId = (string?)null }))
            Assert.Equal(HttpStatusCode.NotFound, noFaces.StatusCode);
        using (HttpResponseMessage add = await Promote(true))
            Assert.Equal(HttpStatusCode.NotFound, add.StatusCode);
        using (HttpResponseMessage undo = await client.DeleteAsync(presenceUrl))
            Assert.Equal(HttpStatusCode.NotFound, undo.StatusCode);

        // A review decision can be saved through HTTP without creating
        // a tag. Explicit promotion remains a *separate* action.
        using (HttpResponseMessage unknown = await Decision("unknown"))
        {
            Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
            AssertNoStore(unknown);
        }
        Assert.Empty((await details.GetAsync(revision))!.People);
        using (HttpResponseMessage invalid = await Decision("known"))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (HttpResponseMessage chosen = await Decision("known", personId))
            Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        Assert.Empty((await details.GetAsync(revision))!.People);

        builder.Configuration["PhotoIdentity:VideoFacePresencePromotionEnabled"] = "true";
        using (HttpResponseMessage current = await client.GetAsync(root))
        {
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            using JsonDocument json = JsonDocument.Parse(
                await current.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("presencePromotionEnabled").GetBoolean());
            Assert.Equal("known",
                json.RootElement.GetProperty("observations")[0]
                    .GetProperty("decision").GetString());
        }
        using (HttpResponseMessage notApproved = await Promote(false))
            Assert.Equal(HttpStatusCode.BadRequest, notApproved.StatusCode);
        using (HttpResponseMessage wrong = await Promote(true, Guid.NewGuid().ToString("D")))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Empty((await details.GetAsync(revision))!.People);

        using (HttpResponseMessage linked = await Promote(true))
        {
            Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
            AssertNoStore(linked);
            using JsonDocument json = JsonDocument.Parse(
                await linked.Content.ReadAsStringAsync());
            Assert.Equal("linked", json.RootElement.GetProperty("status").GetString());
            Assert.True(json.RootElement.GetProperty("videoPersonTagChanged").GetBoolean());
        }
        Assert.Single((await details.GetAsync(revision))!.People);
        using (HttpResponseMessage repeat = await Promote(true))
        {
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            using JsonDocument json = JsonDocument.Parse(
                await repeat.Content.ReadAsStringAsync());
            Assert.Equal("already-linked",
                json.RootElement.GetProperty("status").GetString());
            Assert.False(json.RootElement.GetProperty("videoPersonTagChanged").GetBoolean());
        }
        Assert.Single((await details.GetAsync(revision))!.People);
        using (HttpResponseMessage linkedView = await client.GetAsync(root))
        {
            using JsonDocument json = JsonDocument.Parse(
                await linkedView.Content.ReadAsStringAsync());
            Assert.Equal(personId.ToString("D"),
                json.RootElement.GetProperty("observations")[0]
                    .GetProperty("presence").GetProperty("personId").GetString());
        }
        using (HttpResponseMessage correction = await Decision("not-face"))
            Assert.Equal(HttpStatusCode.Conflict, correction.StatusCode);

        using (HttpResponseMessage undo = await client.DeleteAsync(presenceUrl))
        {
            Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
            AssertNoStore(undo);
            using JsonDocument json = JsonDocument.Parse(
                await undo.Content.ReadAsStringAsync());
            Assert.Equal("unlinked", json.RootElement.GetProperty("status").GetString());
            Assert.True(json.RootElement.GetProperty("videoPersonTagChanged").GetBoolean());
        }
        Assert.Empty((await details.GetAsync(revision))!.People);
        using (HttpResponseMessage repeatUndo = await client.DeleteAsync(presenceUrl))
        {
            Assert.Equal(HttpStatusCode.OK, repeatUndo.StatusCode);
            using JsonDocument json = JsonDocument.Parse(
                await repeatUndo.Content.ReadAsStringAsync());
            Assert.Equal("already-unlinked",
                json.RootElement.GetProperty("status").GetString());
        }
        using (HttpResponseMessage corrected = await Decision("not-face"))
            Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        using (HttpResponseMessage promoteNoKnown = await Promote(true))
            Assert.Equal(HttpStatusCode.Conflict, promoteNoKnown.StatusCode);
        using (HttpResponseMessage cleared = await Decision("clear"))
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using (HttpResponseMessage final = await client.GetAsync(root))
        {
            using JsonDocument json = JsonDocument.Parse(
                await final.Content.ReadAsStringAsync());
            Assert.Equal("clear",
                json.RootElement.GetProperty("observations")[0]
                    .GetProperty("decision").GetString());
            Assert.Equal(JsonValueKind.Null,
                json.RootElement.GetProperty("observations")[0]
                    .GetProperty("presence").ValueKind);
        }
        Assert.Empty((await details.GetAsync(revision))!.People);

        // Leave a *real active*, evidence-owned person tag immediately
        // before source exclusion. Previous regressions checked for zero
        // tags only after undo had already removed them; that did not
        // prove exclusion actually purged an approved current presence.
        using (HttpResponseMessage confirmed = await Decision("known", personId))
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        using (HttpResponseMessage active = await Promote(true))
        {
            Assert.Equal(HttpStatusCode.OK, active.StatusCode);
            using JsonDocument json = JsonDocument.Parse(
                await active.Content.ReadAsStringAsync());
            Assert.Equal("linked", json.RootElement.GetProperty("status").GetString());
        }
        Assert.Single((await details.GetAsync(revision))!.People);
        Assert.NotNull(Assert.Single((await review.GetCurrentAsync(revision))!.Observations).Presence);
        // The enclosing test immediately inserts the source exclusion.
        // Its final assertions require both linked evidence and tags = 0.
    }

    /// <summary>
    /// #1054: a 20 s clip is sampled at 20 frames (#971). A face on a later
    /// frame gets a native crop and can be linked to presence; a wrong
    /// timestamp, an ordinal outside the plan or a stale revision is refused.
    /// </summary>
    [Fact]
    public async Task Face_on_a_later_971_frame_gets_a_crop_and_presence_but_forged_positions_do_not()
    {
        string admin = PostgresTestDatabaseLease.AdminConnectionString;
        string name = "photoidentity_face_plan_" + Guid.NewGuid().ToString("N");

        await using NpgsqlConnection administrator = new(
            new NpgsqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString);
        await administrator.OpenAsync();
        await using (NpgsqlCommand create = administrator.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE \"{name}\";";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using PostgresCatalogueDatabase database = new(
                new NpgsqlConnectionStringBuilder(admin)
                { Database = name, Pooling = false }.ConnectionString);
            await database.InitializeAsync();
            (_, Guid videoId, _, Guid person) =
                await SeedAsync(database, "twenty-seconds.mp4", durationSeconds: 20);
            AssetRevisionId revision = AssetRevisionId.From(videoId);

            IReadOnlyList<long> plan = VideoFaceEvidenceLeaseIdentity.FrameTimestamps(20_000);
            Assert.Equal(20, plan.Count);
            float[] vector = new float[128];
            vector[0] = 1;
            VideoFaceEmbeddingObservation Face(int frame, long timestamp) =>
                new(frame, timestamp, 0, 1600, 900, .2, .1, .05, .1,
                    new EmbeddingVector(vector));
            VideoFaceEmbeddingPublication proposal = Evidence(revision) with
            {
                // Ordinal 7 sits on the plan; ordinal 9 carries a forged timestamp.
                Observations = [Face(7, plan[7]), Face(9, plan[9] - 500)]
            };

            var budget = new VideoProcessingBudget(
                Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
                MaximumSourceBytes: 5000, MaximumTemporaryBytes: 30000,
                MaximumExtractedFrames: VideoFaceEvidenceLeaseIdentity.MaximumFrames);
            var candidate = new VideoProcessingCandidate(
                true, false, true, true, 4000, 16000, plan.Count);
            var queue = new PostgresVideoProcessingJobRepository(database);
            Guid job = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(revision, VideoDerivativeKind.FaceEvidence,
                    VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion, ToolSha),
                budget, candidate);
            Assert.IsType<VideoScopedAttemptGrant>(
                await new PostgresVideoScopedAttemptControl(database).ArmAsync(job, ToolSha,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion,
                    TimeSpan.FromMinutes(5), derivativeKind: "FaceEvidence"));
            var adapter = new VideoFaceEvidenceWorkerAdapter(database,
                new SyntheticProducer((_, _) =>
                    Task.FromResult<VideoFaceEmbeddingPublication?>(proposal)));
            VideoWorkerCycleResult result = await new VideoWorkerAttemptCoordinator(database)
                .RunOneAsync(budget, adapter, selectedJobId: job);
            Assert.True(result.Published, result.ReasonCode);

            var review = new PostgresVideoFaceReviewRepository(database, TimeProvider.System);
            VideoFaceReviewBatch stored = Assert.IsType<VideoFaceReviewBatch>(
                await review.GetCurrentAsync(revision));
            Guid later = Guid.Parse(stored.Observations.Single(f => f.FrameOrdinal == 7).Id);
            Guid wrongTime = Guid.Parse(stored.Observations.Single(f => f.FrameOrdinal == 9).Id);
            foreach (Guid face in new[] { later, wrongTime })
                Assert.True(await review.RecordDecisionAsync(
                    revision, face, "known", person, "synthetic"));

            var crops = new PostgresVideoFaceNativeCropRepository(database);
            var presence = new PostgresVideoFacePresenceRepository(database, TimeProvider.System);
            async Task AssertRefusedAsync(Guid face)
            {
                Assert.Null(await crops.OpenAsync(revision, face, ToolSha));
                await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                    presence.PromoteAsync(revision, face, person, "synthetic"));
            }

            await using (VideoFaceNativeCropSourceLease? crop =
                await crops.OpenAsync(revision, later, ToolSha))
            {
                Assert.NotNull(crop);
                Assert.Equal((7, plan[7], 20_000L), (crop!.Source.FrameOrdinal,
                    crop.Source.TimestampMs, crop.Source.DurationMilliseconds));
            }

            // Wrong timestamp for its ordinal.
            await AssertRefusedAsync(wrongTime);

            // Ordinal outside the plan (the job and timestamp still match).
            await ExecuteAsync(database,
                "UPDATE video_face_observations SET frame_ordinal=20 WHERE id=@face;",
                ("face", later));
            await AssertRefusedAsync(later);
            // A plan of another length: the job claims 8 frames for a 20 s clip.
            await ExecuteAsync(database, """
                UPDATE video_face_observations SET frame_ordinal=7 WHERE id=@face;
                UPDATE video_processing_jobs SET requested_frames=8 WHERE id=@job;
                """, ("face", later), ("job", job));
            await AssertRefusedAsync(later);
            await ExecuteAsync(database,
                "UPDATE video_processing_jobs SET requested_frames=20 WHERE id=@job;",
                ("job", job));

            // Stale revision: a newer revision of the same video was observed.
            Guid newer = Guid.NewGuid();
            await ExecuteAsync(database, """
                INSERT INTO asset_revisions
                  (id,asset_id,media_kind,content_sha256,size_bytes,observed_at_utc,media_type)
                SELECT @newer,asset_id,'video',repeat('9',64),4000,
                       observed_at_utc+interval '1 hour','video/mp4'
                FROM asset_revisions WHERE id=@video;
                """, ("newer", newer), ("video", videoId));
            await AssertRefusedAsync(later);
            await ExecuteAsync(database, "DELETE FROM asset_revisions WHERE id=@newer;",
                ("newer", newer));

            // With every change undone, the later face links to presence.
            VideoFacePresenceOutcome linked = await presence.PromoteAsync(
                revision, later, person, "synthetic");
            Assert.Equal("linked", linked.Status);
            Assert.True(linked.VideoPersonTagChanged);
            Assert.Single((await new PostgresVideoDetailsRepository(
                database, TimeProvider.System).GetAsync(revision))!.People);
        }
        finally
        {
            await using NpgsqlCommand drop = administrator.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);";
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// #1035: the Archive run turns video processing on without a job-scoped
    /// grant. Its face job must save faces through the same authorization the
    /// claim and lease safety probe accept, and still refuse invalid leases.
    /// </summary>
    [Fact]
    public async Task Archive_face_job_saves_faces_with_video_processing_on_and_no_job_scoped_authorization()
    {
        string admin = PostgresTestDatabaseLease.AdminConnectionString;
        string name = "photoidentity_face_archive_" + Guid.NewGuid().ToString("N");

        await using NpgsqlConnection administrator = new(
            new NpgsqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString);
        await administrator.OpenAsync();
        await using (NpgsqlCommand create = administrator.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE \"{name}\";";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using PostgresCatalogueDatabase database = new(
                new NpgsqlConnectionStringBuilder(admin)
                { Database = name, Pooling = false }.ConnectionString);
            await database.InitializeAsync();
            (Guid source, Guid videoId, _, Guid person) =
                await SeedAsync(database, "2024/first.mp4");
            Guid secondVideo = Guid.NewGuid();
            await ExecuteAsync(database, """
                INSERT INTO archive_configuration(id,source_id,configured_at_utc)
                VALUES (1,@source,now());
                INSERT INTO archive_included_folders(source_id,relative_path,included_at_utc)
                VALUES (@source,'2024',now());
                INSERT INTO assets(id,source_id,source_key,created_at_utc,media_kind)
                VALUES (@asset,@source,'2024/second.mp4',now(),'video');
                INSERT INTO asset_revisions
                  (id,asset_id,media_kind,content_sha256,size_bytes,observed_at_utc,media_type)
                VALUES (@video,@asset,'video',repeat('a',64),4000,now(),'video/mp4');
                INSERT INTO video_revision_metadata
                  (asset_revision_id,inspection_status,duration_seconds,
                   color_transfer,coded_width,coded_height,
                   inspected_at_utc,tool_sha256,inspection_profile_id)
                VALUES (@video,'supported',8,'bt709',1600,900,
                        now(),repeat('b',64),'synthetic');
                """, ("source", source), ("asset", Guid.NewGuid()), ("video", secondVideo));

            var budget = new VideoProcessingBudget(
                Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
                MaximumSourceBytes: 5000, MaximumTemporaryBytes: 30000,
                MaximumExtractedFrames: 4);
            var candidate = new VideoProcessingCandidate(
                true, false, true, true, 4000, 16000, 1);
            var queue = new PostgresVideoProcessingJobRepository(database);
            var review = new PostgresVideoFaceReviewRepository(database, TimeProvider.System);
            var publisher = new PostgresVideoFaceMatchPublisher(
                new PostgresIdentityMatchRegenerationScorer(database), review);
            Task<Guid> EnqueueAsync(Guid video) => queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(AssetRevisionId.From(video),
                    VideoDerivativeKind.FaceEvidence,
                    VideoFaceEvidenceLeaseIdentity.PolicyVersion,
                    VideoFaceEvidenceLeaseIdentity.PresetVersion, ToolSha),
                budget, candidate);
            Guid firstJob = await EnqueueAsync(videoId);
            Guid secondJob = await EnqueueAsync(secondVideo);

            // What the Archive run does: video processing on, no selected job.
            VideoProcessingControlState on =
                await new PostgresVideoProcessingControlRepository(database).EnableAsync();
            Assert.True(on.Enabled);
            Assert.Null(on.SelectedJobId);

            // The same call VideoArchiveProcessingService makes for faces.
            AssetRevisionId first = AssetRevisionId.From(videoId);
            var adapter = new VideoFaceEvidenceWorkerAdapter(database,
                new SyntheticProducer((_, _) =>
                    Task.FromResult<VideoFaceEmbeddingPublication?>(Evidence(first))));
            VideoWorkerCycleResult result = await new VideoWorkerAttemptCoordinator(database)
                .RunOneAsync(budget, adapter, selectedJobId: firstJob,
                    requireArchiveCoverage: true);
            Assert.Null(result.Failure);
            Assert.True(result.Claimed);
            Assert.True(result.Published);
            Assert.Equal("published", result.ReasonCode);
            Assert.Equal("succeeded", (await queue.GetAsync(firstJob))?.Status);
            Assert.True(await review.HasCurrentJobReceiptAsync(firstJob, first));
            VideoFaceReviewBatch stored = Assert.IsType<VideoFaceReviewBatch>(
                await review.GetCurrentAsync(first));
            VideoFaceReviewSuggestion lead = Assert.Single(
                Assert.Single(stored.Observations).Suggestions);
            Assert.Equal(person.ToString("D"), lead.PersonId);
            Assert.InRange(lead.Similarity, .999, 1.001);

            // Negative cases at the face save, on one live Archive lease.
            AssetRevisionId second = AssetRevisionId.From(secondVideo);
            VideoFaceEmbeddingPublication proposal = Evidence(second);
            VideoProcessingJobLease lease = Assert.IsType<VideoProcessingJobLease>(
                await queue.TryClaimNextAsync(budget, photoWorkActive: false,
                    selectedJobId: secondJob, requireArchiveCoverage: true,
                    requiredDerivativeKind: "FaceEvidence"));

            async Task AssertRefusedAsync(
                VideoProcessingJobLease attempt, string? change = null, string? undo = null)
            {
                (string, object)[] ids = [("job", secondJob), ("other", firstJob)];
                if (change is not null) await ExecuteAsync(database, change, ids);
                Assert.Null(await publisher.TryPublishLeasedAsync(attempt, proposal));
                if (undo is not null) await ExecuteAsync(database, undo, ids);
                Assert.Null(await review.GetCurrentAsync(second));
                Assert.Equal("running", (await queue.GetAsync(secondJob))?.Status);
            }

            const string NoSelection = """
                UPDATE video_processing_control
                SET selected_job_id=NULL, authorization_expires_at_utc=NULL
                WHERE singleton_id=1;
                """;
            // Stale lease token.
            await AssertRefusedAsync(lease with { LeaseToken = Guid.NewGuid() });
            // Expired lease.
            await AssertRefusedAsync(lease,
                "UPDATE video_processing_jobs SET leased_until_utc=now()-interval '1 second' WHERE id=@job;",
                "UPDATE video_processing_jobs SET leased_until_utc=now()+interval '5 minutes' WHERE id=@job;");
            // Cancelled job.
            await AssertRefusedAsync(lease,
                "UPDATE video_processing_jobs SET cancellation_requested_at_utc=now() WHERE id=@job;",
                "UPDATE video_processing_jobs SET cancellation_requested_at_utc=NULL WHERE id=@job;");
            // Lease from another control generation.
            await AssertRefusedAsync(lease with { ControlGeneration = lease.ControlGeneration + 1 });
            // Another job is selected.
            await AssertRefusedAsync(lease, """
                UPDATE video_processing_control
                SET selected_job_id=@other, authorization_expires_at_utc=now()+interval '5 minutes'
                WHERE singleton_id=1;
                """, NoSelection);
            // This job is selected, but its authorization has expired.
            await AssertRefusedAsync(lease, """
                UPDATE video_processing_control
                SET selected_job_id=@job, authorization_expires_at_utc=now()-interval '1 second'
                WHERE singleton_id=1;
                """, NoSelection);
            // Photo work takes priority.
            await AssertRefusedAsync(lease, """
                INSERT INTO processing_runs(id,status,configuration_json,started_at_utc)
                VALUES (@job,'running','{}',now());
                """, "DELETE FROM processing_runs WHERE id=@job;");

            // With every change undone, the same lease saves its faces.
            Assert.NotNull(await publisher.TryPublishLeasedAsync(lease, proposal));
            Assert.Equal("succeeded", (await queue.GetAsync(secondJob))?.Status);
            Assert.Single(Assert.IsType<VideoFaceReviewBatch>(
                await review.GetCurrentAsync(second)).Observations);
        }
        finally
        {
            await using NpgsqlCommand drop = administrator.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task ExecuteAsync(
        PostgresCatalogueDatabase database, string sql, params (string Name, object Value)[] values)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string key, object value) in values)
            command.Parameters.AddWithValue(key, value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// One current SDR video, plus a confirmed person whose synthetic photo
    /// exemplar embedding equals the face in <see cref="Evidence"/>.
    /// </summary>
    private static async Task<(Guid Source, Guid Video, Guid Photo, Guid Person)> SeedAsync(
        PostgresCatalogueDatabase database, string videoKey, decimal durationSeconds = 8)
    {
        Guid source = Guid.NewGuid(), videoAsset = Guid.NewGuid(),
            photoAsset = Guid.NewGuid(), videoId = Guid.NewGuid(),
            photoId = Guid.NewGuid(), person = Guid.NewGuid(),
            face = Guid.NewGuid(), crop = Guid.NewGuid();
        byte[] vectorBlob = new byte[128 * sizeof(float)];
        float[] vector = new float[128];
        vector[0] = 1;
        Buffer.BlockCopy(vector, 0, vectorBlob, 0, vectorBlob.Length);
        await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
        await using (NpgsqlCommand seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO sources(id,kind,root_locator,created_at_utc)
                VALUES (@source,'local-folder','synthetic-face-lease',now());
                INSERT INTO assets(id,source_id,source_key,created_at_utc,media_kind)
                VALUES (@video_asset,@source,@video_key,now(),'video'),
                       (@photo_asset,@source,'exemplar.jpg',now(),'photo');
                INSERT INTO asset_revisions
                  (id,asset_id,media_kind,content_sha256,size_bytes,observed_at_utc,media_type)
                VALUES (@video,@video_asset,'video',repeat('a',64),4000,now(),'video/mp4'),
                       (@photo,@photo_asset,'photo',repeat('e',64),3000,now(),'image/jpeg');
                INSERT INTO video_revision_metadata
                  (asset_revision_id,inspection_status,duration_seconds,
                   color_transfer,coded_width,coded_height,
                   inspected_at_utc,tool_sha256,inspection_profile_id)
                VALUES (@video,'supported',@duration,'bt709',1600,900,
                        now(),repeat('b',64),'synthetic');
                INSERT INTO people(id,display_name,created_at_utc)
                VALUES (@person,'Test person',now());
                INSERT INTO face_occurrences(id,asset_revision_id,ordinal,created_at_utc)
                VALUES (@face,@photo,0,now());
                INSERT INTO face_crops(
                  id,face_occurrence_id,crop_protocol,content_sha256,
                  storage_path,width,height,created_at_utc)
                VALUES (@crop,@face,'sface-five-point-v1',repeat('d',64),
                        'synthetic/face.jpg',112,112,now());
                INSERT INTO embeddings(
                  face_crop_id,model_id,model_hash,dimensions,
                  l2_norm,vector_blob,created_at_utc)
                VALUES (@crop,@model,@model_hash,128,1.0,@vector,now());
                INSERT INTO person_labels(
                  person_id,face_occurrence_id,label_kind,assigned_by,assigned_at_utc)
                VALUES (@person,@face,'confirmed','synthetic',now());
                """;
            seed.Parameters.AddWithValue("source", source);
            seed.Parameters.AddWithValue("video_key", videoKey);
            seed.Parameters.AddWithValue("duration", durationSeconds);
            seed.Parameters.AddWithValue("video_asset", videoAsset);
            seed.Parameters.AddWithValue("photo_asset", photoAsset);
            seed.Parameters.AddWithValue("video", videoId);
            seed.Parameters.AddWithValue("photo", photoId);
            seed.Parameters.AddWithValue("face", face);
            seed.Parameters.AddWithValue("crop", crop);
            seed.Parameters.AddWithValue("person", person);
            seed.Parameters.AddWithValue("model", VideoFaceEvidenceLeaseIdentity.EmbedderModelId);
            seed.Parameters.AddWithValue("model_hash", VideoFaceEvidenceLeaseIdentity.EmbedderSha256);
            seed.Parameters.AddWithValue("vector", vectorBlob);
            await seed.ExecuteNonQueryAsync();
        }
        return (source, videoId, photoId, person);
    }

    private sealed class SyntheticProducer(
        Func<VideoProcessingJobLease, CancellationToken,
            Task<VideoFaceEmbeddingPublication?>> callback)
        : IVideoFaceEmbeddingProducer
    {
        public Task<VideoFaceEmbeddingPublication?> ProduceAsync(
            VideoProcessingJobLease lease, CancellationToken token) =>
            callback(lease, token);
    }
}
