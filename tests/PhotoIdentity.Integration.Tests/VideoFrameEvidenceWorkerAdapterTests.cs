using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// Disposable PostgreSQL integration. A synthetic producer returns in-memory
/// fixture vectors and captions; NO FFmpeg, Ollama, Azure, private file or
/// unattended media worker is involved.
/// </summary>
public sealed class VideoFrameEvidenceWorkerAdapterTests
{
    private static readonly VideoFrameSamplingPlan Plan = VideoFrameSamplingPlanner.Plan(
        new VideoFrameSamplingRequest(8m, MaximumFrames: 2));

    private static VideoFrameEvidenceProduction Good(
        Guid revision, VideoFrameSamplingPlan? selectedPlan = null)
    {
        VideoFrameSamplingPlan samplePlan = selectedPlan ?? Plan;
        var provenance = new VideoFrameEvidenceProvenance(
            AssetRevisionId.From(revision), samplePlan.PolicyVersion,
            VideoFrameExtractionProfile.Version,
            "openai/clip-vit-base-patch32", new string('a', 64),
            "clip-image-preprocessing-v1")
        {
            CaptionModelId = "qwen2.5vl:3b",
            CaptionModelSha256 = new string('b', 64),
            CaptionPromptVersion = "ollama-caption-v1"
        };
        return new(samplePlan, new(provenance,
            samplePlan.Samples.Select((f, i) => new VideoFrameEvidenceItem(
                f.TimestampMilliseconds, f.SceneIndex,
                "Synthetic frame " + i + ".",
                new float[] { 0.1f, 0.4f, -0.6f })).ToArray()));
    }

    [Fact]
    public async Task Frame_worker_claims_only_frame_jobs_and_publishes_fenced_full_batch()
    {
        string admin = PostgresTestDatabaseLease.AdminConnectionString;

        string dbName = "photoidentity_frame_cycle_" + Guid.NewGuid().ToString("N");
        await using NpgsqlConnection administrator = new(
            new NpgsqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString);
        await administrator.OpenAsync();
        await using (NpgsqlCommand create = administrator.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using PostgresCatalogueDatabase database = new(
                new NpgsqlConnectionStringBuilder(admin)
                { Database = dbName, Pooling = false }.ConnectionString);
            await database.InitializeAsync();
            var queue = new PostgresVideoProcessingJobRepository(database);
            var coordinator = new VideoWorkerAttemptCoordinator(database);
            var reader = new PostgresVideoFrameEvidenceRepository(database);
            var controls = new PostgresVideoProcessingControlRepository(database);

            Guid source = Guid.NewGuid(), asset = Guid.NewGuid(), revision = Guid.NewGuid();
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand insert = connection.CreateCommand())
            {
                insert.CommandText = """
                    INSERT INTO sources(id,kind,root_locator,created_at_utc)
                    VALUES (@source,'local-folder','frame-cycle-test',now());
                    INSERT INTO assets(id,source_id,source_key,created_at_utc,media_kind)
                    VALUES (@asset,@source,'synthetic.mp4',now(),'video');
                    INSERT INTO asset_revisions(
                        id,asset_id,content_sha256,size_bytes,observed_at_utc,
                        media_type,media_kind)
                    VALUES (@revision,@asset,repeat('a',64),4000,now(),'video/mp4','video');
                    INSERT INTO video_revision_metadata(
                        asset_revision_id,inspection_status,duration_seconds,
                        color_transfer,inspected_at_utc,tool_sha256,inspection_profile_id)
                    VALUES (@revision,'supported',8,'bt709',now(),repeat('c',64),'synthetic');
                    UPDATE video_processing_control
                    SET enabled=true,paused=false WHERE singleton_id=1;
                    """;
                insert.Parameters.AddWithValue("source", source);
                insert.Parameters.AddWithValue("asset", asset);
                insert.Parameters.AddWithValue("revision", revision);
                await insert.ExecuteNonQueryAsync();
            }

            var budget = new VideoProcessingBudget(
                Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
                MaximumSourceBytes: 5000, MaximumTemporaryBytes: 30000,
                MaximumExtractedFrames: 4);
            var candidate = new VideoProcessingCandidate(
                true, false, true, true, 4000, 16000, 2);
            Task<Guid> Enqueue(VideoDerivativeKind kind, char hash) =>
                queue.EnqueueAsync(new VideoDerivativeJobIdentity(
                    AssetRevisionId.From(revision), kind,
                    kind == VideoDerivativeKind.FrameEvidence
                        ? VideoFrameSamplingPlanner.PolicyVersion : "proxy-policy",
                    kind == VideoDerivativeKind.FrameEvidence
                        ? VideoFrameExtractionProfile.Version : "proxy-preset",
                    new string(hash, 64)), budget, candidate);

            // The older queued proxy must NEVER be claimed by a frame adapter.
            Guid proxyJob = await Enqueue(VideoDerivativeKind.PlayableProxy, 'd');
            Guid frameJob = await Enqueue(VideoDerivativeKind.FrameEvidence, 'e');
            int invocations = 0;
            var adapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer((lease, _) =>
                {
                    invocations++;
                    Assert.Equal(frameJob, lease.Id);
                    Assert.Equal("FrameEvidence", lease.DerivativeKind);
                    return Task.FromResult(Good(revision));
                }));
            VideoWorkerCycleResult success = await coordinator.RunOneAsync(budget, adapter);
            Assert.True(success.Claimed);
            Assert.True(success.Published);
            Assert.Equal("published", success.ReasonCode);
            Assert.Equal(1, invocations);
            Assert.Equal("queued", (await queue.GetAsync(proxyJob))?.Status);
            Assert.Equal("succeeded", (await queue.GetAsync(frameJob))?.Status);
            VideoFrameEvidenceBatch published = Assert.IsType<VideoFrameEvidenceBatch>(
                await reader.GetCurrentAsync(frameJob));
            Assert.Equal(2, published.Items.Count);
            Assert.Equal("Synthetic frame 0.", published.Items[0].Caption);

            // No frame lease exists, so the worker will NOT take the proxy.
            VideoWorkerCycleResult none = await coordinator.RunOneAsync(budget, adapter);
            Assert.False(none.Claimed);
            Assert.Equal("no-admissible-job", none.ReasonCode);

            // Different human-annotated cuts have independent idempotency
            // keys, even at the same source revision, tool and frame count.
            // Both must be publishable with exact scene indices and
            // regenerable timestamp positions (not the old interval plan).
            string scenePolicyA = VideoFrameSceneSamplingIdentity.Create(
                2, [2000L, 4000L], 8000);
            string scenePolicyB = VideoFrameSceneSamplingIdentity.Create(
                2, [3000L, 6000L], 8000);
            Task<Guid> EnqueueScene(string policy) => queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(
                    AssetRevisionId.From(revision), VideoDerivativeKind.FrameEvidence,
                    policy, VideoFrameExtractionProfile.Version, new string('9', 64)),
                budget, candidate);
            Guid sceneA = await EnqueueScene(scenePolicyA);
            Guid sceneB = await EnqueueScene(scenePolicyB);
            Assert.NotEqual(sceneA, sceneB);
            Assert.NotEqual(sceneA, frameJob);
            Assert.Equal(sceneA, await EnqueueScene(scenePolicyA));

            foreach (Guid selected in new[] { sceneA, sceneB })
            {
                var sceneAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                    new SyntheticProducer((lease, _) =>
                    {
                        Assert.Equal(selected, lease.Id);
                        VideoFrameSamplingPlan scenePlan =
                            VideoFrameSceneSamplingIdentity.BuildPlan(
                                8m, lease.RequestedFrames, lease.PolicyVersion);
                        Assert.Equal(VideoFrameSamplingMode.SceneBoundaries,
                            scenePlan.Mode);
                        return Task.FromResult(Good(revision, scenePlan));
                    }));
                VideoWorkerCycleResult publishedScene =
                    await coordinator.RunOneAsync(
                        budget, sceneAdapter, selectedJobId: selected);
                Assert.True(publishedScene.Published);
                var evidence = Assert.IsType<VideoFrameEvidenceBatch>(
                    await reader.GetCurrentAsync(selected));
                Assert.Equal(2, evidence.Items.Count);
                Assert.All(evidence.Items,
                    frame => Assert.NotNull(frame.SceneIndex));
                Assert.Equal(selected == sceneA ? scenePolicyA : scenePolicyB,
                    evidence.Provenance.SamplingPolicyVersion);
            }

            // The exact-count interval identity must create a DIFFERENT
            // durable job from the existing successful two-frame interval
            // on the same source revision/tool/preset.
            string intervalFourPolicy =
                VideoFrameSceneSamplingIdentity.CreateInterval(4);
            Guid intervalFourJob = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(
                    AssetRevisionId.From(revision), VideoDerivativeKind.FrameEvidence,
                    intervalFourPolicy, VideoFrameExtractionProfile.Version,
                    new string('e', 64)),
                budget, candidate with { RequestedFrames = 4 });
            Assert.NotEqual(frameJob, intervalFourJob);
            var intervalFourAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer((lease, _) =>
                {
                    Assert.Equal(4, lease.RequestedFrames);
                    VideoFrameSamplingPlan intervalPlan =
                        VideoFrameSceneSamplingIdentity.BuildPlan(
                            8m, lease.RequestedFrames, lease.PolicyVersion);
                    Assert.Equal(intervalFourPolicy, intervalPlan.PolicyVersion);
                    Assert.All(intervalPlan.Samples,
                        frame => Assert.Null(frame.SceneIndex));
                    return Task.FromResult(Good(revision, intervalPlan));
                }));
            Assert.True((await coordinator.RunOneAsync(
                budget, intervalFourAdapter,
                selectedJobId: intervalFourJob)).Published);
            Assert.Equal(4,
                (await reader.GetCurrentAsync(intervalFourJob))?.Items.Count);
            Assert.Equal(2,
                (await reader.GetCurrentAsync(frameJob))?.Items.Count);

            // The expanded operator-only four-frame budget must publish an
            // all-or-nothing annotated scene batch, with four distinct
            // persisted scene indices and fully regenerable private policy.
            string fourPolicy = VideoFrameSceneSamplingIdentity.Create(
                4, [2000L, 4000L, 6000L], 8000);
            Guid fourJob = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(
                    AssetRevisionId.From(revision), VideoDerivativeKind.FrameEvidence,
                    fourPolicy, VideoFrameExtractionProfile.Version, new string('7', 64)),
                budget, candidate with { RequestedFrames = 4 });
            var fourAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer((lease, _) =>
                {
                    Assert.Equal(fourJob, lease.Id);
                    Assert.Equal(4, lease.RequestedFrames);
                    VideoFrameSamplingPlan fourPlan =
                        VideoFrameSceneSamplingIdentity.BuildPlan(
                            8m, lease.RequestedFrames, lease.PolicyVersion);
                    Assert.Equal(4, fourPlan.Samples.Count);
                    Assert.Equal(new int?[] { 0, 1, 2, 3 },
                        fourPlan.Samples.Select(f => f.SceneIndex).ToArray());
                    return Task.FromResult(Good(revision, fourPlan));
                }));
            VideoWorkerCycleResult fourCycle = await coordinator.RunOneAsync(
                budget, fourAdapter, selectedJobId: fourJob);
            Assert.True(fourCycle.Published);
            VideoFrameEvidenceBatch fourEvidence =
                Assert.IsType<VideoFrameEvidenceBatch>(
                    await reader.GetCurrentAsync(fourJob));
            Assert.Equal(4, fourEvidence.Items.Count);
            Assert.Equal(fourPolicy,
                fourEvidence.Provenance.SamplingPolicyVersion);
            Assert.Equal(new int?[] { 0, 1, 2, 3 },
                fourEvidence.Items.Select(f => f.SceneIndex).ToArray());
            // Independent durable SQL count after the adapter commits.
            await using (NpgsqlConnection countConnection =
                await database.OpenConnectionAsync())
            await using (NpgsqlCommand countRows = countConnection.CreateCommand())
            {
                countRows.CommandText =
                    "SELECT COUNT(*) FROM video_frame_evidence_frames WHERE job_id=@job;";
                countRows.Parameters.AddWithValue("job", fourJob);
                Assert.Equal(4L, (long)(await countRows.ExecuteScalarAsync())!);
            }

            // The same four-frame lease must reject three completed frames
            // atomically. No current partial batch can become searchable.
            Guid fourPartialJob = await queue.EnqueueAsync(
                new VideoDerivativeJobIdentity(
                    AssetRevisionId.From(revision), VideoDerivativeKind.FrameEvidence,
                    fourPolicy, VideoFrameExtractionProfile.Version, new string('8', 64)),
                budget, candidate with { RequestedFrames = 4 });
            var fourPartialAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer((lease, _) =>
                {
                    VideoFrameSamplingPlan fourPlan =
                        VideoFrameSceneSamplingIdentity.BuildPlan(
                            8m, lease.RequestedFrames, lease.PolicyVersion);
                    VideoFrameEvidenceProduction production = Good(revision, fourPlan);
                    return Task.FromResult(production with
                    {
                        Batch = production.Batch with
                        {
                            Items = production.Batch.Items.Take(3).ToArray()
                        }
                    });
                }));
            VideoWorkerCycleResult partialFour = await coordinator.RunOneAsync(
                budget, fourPartialAdapter, selectedJobId: fourPartialJob);
            Assert.False(partialFour.Published);
            Assert.Null(await reader.GetCurrentAsync(fourPartialJob));

            // A partial returned batch must not reach the PG publication path.
            Guid invalidJob = await Enqueue(VideoDerivativeKind.FrameEvidence, 'f');
            var partialAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer((_, _) =>
                {
                    VideoFrameEvidenceProduction valid = Good(revision);
                    return Task.FromResult(valid with
                    {
                        Batch = valid.Batch with { Items = valid.Batch.Items.Take(1).ToArray() }
                    });
                }));
            VideoWorkerCycleResult invalid = await coordinator.RunOneAsync(
                budget, partialAdapter);
            Assert.True(invalid.Claimed);
            Assert.False(invalid.Published);
            Assert.Equal("failed", (await queue.GetAsync(invalidJob))?.Status);
            Assert.Null(await reader.GetCurrentAsync(invalidJob));

            // A synthetically claimed success with NO atomic receipt is
            // rejected by the coordinator, not trusted as published.
            Guid fakeJob = await Enqueue(VideoDerivativeKind.FrameEvidence, '1');
            var lyingAdapter = new SyntheticClaimAdapter();
            VideoWorkerCycleResult forged = await coordinator.RunOneAsync(
                budget, lyingAdapter);
            Assert.True(forged.Claimed);
            Assert.False(forged.Published);
            Assert.Equal("publication-required", forged.ReasonCode);
            Assert.Equal("failed", (await queue.GetAsync(fakeJob))?.Status);
            Assert.Null(await reader.GetCurrentAsync(fakeJob));

            // Test-only clock advancement. A paused, cancelled or photo-
            // preempted producer must NOT silently clear its in-flight lease:
            // the stale lease is fenced and ordinary recovery handles it
            // after its 60-second deadline. Expire it only in this isolated
            // synthetic database to avoid waiting for wall-clock time.
            async Task ExpireAndRecoverFixtureLeaseAsync(Guid interruptedJob)
            {
                await using NpgsqlConnection conn =
                    await database.OpenConnectionAsync();
                await using NpgsqlCommand expire = conn.CreateCommand();
                expire.CommandText = """
                    UPDATE video_processing_jobs
                    SET leased_until_utc=now()-interval '1 second'
                    WHERE id=@job AND status='running';
                    """;
                expire.Parameters.AddWithValue("job", interruptedJob);
                Assert.Equal(1, await expire.ExecuteNonQueryAsync());
                Assert.Equal(1, await queue.RecoverExpiredAsync());
            }

            // Revocation during production prohibits publication and must
            // not manufacture completed evidence or job success.
            Guid revokedJob = await Enqueue(VideoDerivativeKind.FrameEvidence, '2');
            var revokedAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer(async (_, _) =>
                {
                    await controls.PauseAsync(CancellationToken.None);
                    return Good(revision);
                }));
            VideoWorkerCycleResult revoked = await coordinator.RunOneAsync(
                budget, revokedAdapter);
            Assert.True(revoked.Claimed);
            Assert.False(revoked.Published);
            Assert.NotEqual("succeeded", (await queue.GetAsync(revokedJob))?.Status);
            Assert.Null(await reader.GetCurrentAsync(revokedJob));
            // A pause changes control generation. Failure acknowledgement is
            // rightly fenced, leaving a running lease until expiration.
            // Recover before trying another job under single-job concurrency.
            await ExpireAndRecoverFixtureLeaseAsync(revokedJob);
            Assert.Equal("queued", (await queue.GetAsync(revokedJob))?.Status);

            // A cancellation requested while the producer is running must
            // suppress the complete synthetic output and never publish a
            // completed FrameEvidence receipt.
            await controls.ResumeAsync();
            Guid cancelledJob = await Enqueue(VideoDerivativeKind.FrameEvidence, '3');
            var cancelledAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer(async (lease, _) =>
                {
                    Assert.Equal(cancelledJob, lease.Id);
                    Assert.True(await queue.RequestCancellationAsync(lease.Id, CancellationToken.None));
                    return Good(revision);
                }));
            VideoWorkerCycleResult cancelled = await coordinator.RunOneAsync(
                budget, cancelledAdapter, selectedJobId: cancelledJob);
            Assert.True(cancelled.Claimed);
            Assert.False(cancelled.Published);
            Assert.NotEqual("succeeded", (await queue.GetAsync(cancelledJob))?.Status);
            Assert.Null(await reader.GetCurrentAsync(cancelledJob));
            // Cancellation-intent leases are intentionally not completed as
            // success or ordinary failure; recovery converts to cancelled.
            await ExpireAndRecoverFixtureLeaseAsync(cancelledJob);
            Assert.Equal("cancelled", (await queue.GetAsync(cancelledJob))?.Status);

            // A new photo sync request arising while synthetic frame
            // production is in flight must preempt publication immediately,
            // independent of the 10-second heartbeat interval.
            Guid photoPreemptedJob = await Enqueue(VideoDerivativeKind.FrameEvidence, '4');
            var preemptedAdapter = new VideoFrameEvidenceWorkerAdapter(database,
                new SyntheticProducer(async (lease, _) =>
                {
                    Assert.Equal(photoPreemptedJob, lease.Id);
                    await using NpgsqlConnection connection =
                        await database.OpenConnectionAsync(CancellationToken.None);
                    await using NpgsqlCommand activate = connection.CreateCommand();
                    activate.CommandText = """
                        INSERT INTO archive_advancement_control(
                            source_id,desired_state,runtime_state,
                            sync_required,updated_at_utc)
                        VALUES (@source,'running','video-processing',true,now());
                        """;
                    activate.Parameters.AddWithValue("source", source);
                    Assert.Equal(1, await activate.ExecuteNonQueryAsync(CancellationToken.None));
                    return Good(revision);
                }));
            VideoWorkerCycleResult preempted = await coordinator.RunOneAsync(
                budget, preemptedAdapter, selectedJobId: photoPreemptedJob);
            Assert.True(preempted.Claimed);
            Assert.False(preempted.Published);
            Assert.NotEqual("succeeded", (await queue.GetAsync(photoPreemptedJob))?.Status);
            Assert.Null(await reader.GetCurrentAsync(photoPreemptedJob));
            Assert.True((await new PostgresVideoPhotoPriorityProbe(database)
                .GetAsync()).PhotoWorkActive);
            // Unlike pause/generation changes or explicit cancellation,
            // photo priority vetoes publication but allows the adapter's
            // ordinary failed-attempt acknowledgement to release the lease.
            Assert.Equal("failed",
                (await queue.GetAsync(photoPreemptedJob))?.Status);

            // A committed caption/vector is physically purged by an
            // exclusion, rather than merely excluded from current reads.
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand exclude = connection.CreateCommand())
            {
                exclude.CommandText = """
                    INSERT INTO source_copy_exclusions (
                        source_id,source_key,excluded_at_utc,purge_state,purge_updated_at_utc)
                    VALUES (@source,'synthetic.mp4',now(),'pending',now());
                    """;
                exclude.Parameters.AddWithValue("source", source);
                await exclude.ExecuteNonQueryAsync();
            }
            Assert.Null(await reader.GetCurrentAsync(frameJob));
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand count = connection.CreateCommand())
            {
                count.CommandText = """
                    SELECT COUNT(*) FROM video_frame_evidence_batches;
                    """;
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            await using NpgsqlCommand drop = administrator.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);";
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>#1066: the coordinator checks the stored receipt itself, whatever the adapter reports.
    /// Each case publishes a valid batch and then changes the stored rows.</summary>
    [Theory]
    [InlineData(true, "", true)] // one still kept of three requested
    [InlineData(true, "DELETE FROM video_frame_evidence_batches WHERE job_id=@job;", false)]
    [InlineData(true, "UPDATE video_frame_evidence_batches SET asset_revision_id=@other WHERE job_id=@job;", false)]
    [InlineData(true, AddThreeStills, false)] // four stills of three requested
    [InlineData(false, "", true)]
    [InlineData(false, DropOneStill, false)]
    [InlineData(false, AddThreeStills, false)]
    public async Task Coordinator_accepts_fewer_stills_only_for_a_story_receipt(
        bool story, string change, bool accepted)
    {
        await using PostgresTestDatabaseLease testDatabase = PostgresTestDatabaseLease.Create();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await database.InitializeAsync();
        Guid revision = Guid.NewGuid(), other = Guid.NewGuid();
        async Task ExecuteAsync(string sql, Guid job)
        {
            await using NpgsqlConnection connection = await database.OpenConnectionAsync();
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("revision", revision);
            command.Parameters.AddWithValue("other", other);
            command.Parameters.AddWithValue("job", job);
            await command.ExecuteNonQueryAsync();
        }
        await ExecuteAsync("""
            INSERT INTO sources(id,kind,root_locator,created_at_utc)
            VALUES (@job,'local-folder','receipt-test',now());
            INSERT INTO assets(id,source_id,source_key,created_at_utc,media_kind)
            VALUES (@revision,@job,'a.mp4',now(),'video'), (@other,@job,'b.mp4',now(),'video');
            INSERT INTO asset_revisions(id,asset_id,content_sha256,size_bytes,
                observed_at_utc,media_type,media_kind)
            VALUES (@revision,@revision,repeat('a',64),4000,now(),'video/mp4','video'),
                   (@other,@other,repeat('b',64),4000,now(),'video/mp4','video');
            INSERT INTO video_revision_metadata(asset_revision_id,inspection_status,duration_seconds,
                color_transfer,inspected_at_utc,tool_sha256,inspection_profile_id)
            VALUES (@revision,'supported',12,'bt709',now(),repeat('c',64),'synthetic'),
                   (@other,'supported',12,'bt709',now(),repeat('c',64),'synthetic');
            UPDATE video_processing_control SET enabled=true,paused=false WHERE singleton_id=1;
            """, Guid.NewGuid());

        VideoFrameSamplingPlan plan = story
            ? VideoFrameStorySelector.Select(2_000, [], [], 3)
            : VideoFrameSceneSamplingIdentity.BuildPlan(
                12m, 3, VideoFrameSceneSamplingIdentity.CreateInterval(3));
        Assert.Equal(story ? 1 : 3, plan.Samples.Count);
        VideoFrameEvidenceProduction production = Good(revision, plan);
        if (story)
            production = production with
            {
                Batch = production.Batch with
                {
                    Provenance = production.Batch.Provenance with { CombinePromptVersion = "synthetic-combine-v1" },
                    Description = "A synthetic description.",
                },
            };
        var budget = new VideoProcessingBudget(
            Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
            MaximumSourceBytes: 5000, MaximumTemporaryBytes: 30000, MaximumExtractedFrames: 4);
        Guid job = await new PostgresVideoProcessingJobRepository(database).EnqueueAsync(
            new VideoDerivativeJobIdentity(AssetRevisionId.From(revision), VideoDerivativeKind.FrameEvidence,
                plan.PolicyVersion, VideoFrameExtractionProfile.Version, new string('e', 64)),
            budget, new VideoProcessingCandidate(true, false, true, true, 4000, 16000, 3));
        var publisher = new VideoFrameEvidenceWorkerAdapter(database,
            new SyntheticProducer((_, _) => Task.FromResult(production)));

        VideoWorkerCycleResult result = await new VideoWorkerAttemptCoordinator(database).RunOneAsync(
            budget, new ChangedReceiptAdapter(publisher,
                () => change.Length == 0 ? Task.CompletedTask : ExecuteAsync(change, job)));

        Assert.Equal((accepted, accepted ? "published" : "publication-required"),
            (result.Published, result.ReasonCode));
    }

    private const string AddThreeStills = """
        INSERT INTO video_frame_evidence_frames(job_id,ordinal,timestamp_ms,caption,embedding_le_f32)
        SELECT job_id, frame_count + extra, 11990 + extra, 'Extra still.', decode(repeat('00',12),'hex')
        FROM video_frame_evidence_batches CROSS JOIN generate_series(0,2) extra WHERE job_id=@job;
        UPDATE video_frame_evidence_batches SET frame_count=frame_count+3 WHERE job_id=@job;
        """;

    private const string DropOneStill = """
        DELETE FROM video_frame_evidence_frames WHERE job_id=@job AND ordinal=2;
        UPDATE video_frame_evidence_batches SET frame_count=2 WHERE job_id=@job;
        """;

    private sealed class ChangedReceiptAdapter(
        IVideoPublishedDerivativeAdapter inner, Func<Task> change) : IVideoPublishedDerivativeAdapter
    {
        public string? RequiredDerivativeKind => inner.RequiredDerivativeKind;
        public async Task<VideoDerivativeAttemptReport> ProcessAsync(
            VideoProcessingJobLease lease, CancellationToken token)
        {
            VideoDerivativeAttemptReport report = await inner.ProcessAsync(lease, token);
            Assert.True(report.Published);
            await change();
            return report;
        }
    }

    private sealed class SyntheticProducer(
        Func<VideoProcessingJobLease, CancellationToken,
            Task<VideoFrameEvidenceProduction>> execute) : IVideoFrameEvidenceProducer
    {
        public Task<VideoFrameEvidenceProduction> ProduceAsync(
            VideoProcessingJobLease lease, CancellationToken token) => execute(lease, token);
    }

    private sealed class SyntheticClaimAdapter : IVideoPublishedDerivativeAdapter
    {
        public string? RequiredDerivativeKind => "FrameEvidence";
        public Task<VideoDerivativeAttemptReport> ProcessAsync(
            VideoProcessingJobLease lease, CancellationToken token) =>
            Task.FromResult(new VideoDerivativeAttemptReport(true, false));
    }
}
