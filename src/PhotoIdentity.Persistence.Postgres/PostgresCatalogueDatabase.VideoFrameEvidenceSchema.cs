namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// WI-0190 v38: private, lease-published frame evidence. The batch receipt,
/// all frame rows and FrameEvidence job success commit in one transaction.
/// No public search, caption API, worker or automatic video activation.
/// </summary>
public sealed partial class PostgresCatalogueDatabase
{
    private const string VideoFrameEvidenceSchemaMigration = """
        -- Earlier releases create this authority lazily from the exclusion
        -- repository. From v38 onward it must exist before the purge trigger.
        -- Keep the exact column and FK contract; the old EnsureReadyAsync
        -- remains idempotent for upgraded and fresh catalogues.
        CREATE TABLE IF NOT EXISTS source_copy_exclusions (
            source_id uuid NOT NULL,
            source_key text NOT NULL CHECK (btrim(source_key) <> ''),
            excluded_at_utc timestamptz NOT NULL,
            last_seen_at_utc timestamptz NULL,
            purge_state text NOT NULL
                CHECK (purge_state IN ('pending', 'attempting', 'failed', 'completed')),
            purge_error_code text NULL,
            purge_updated_at_utc timestamptz NOT NULL,
            PRIMARY KEY (source_id, source_key),
            CONSTRAINT fk_source_copy_exclusions_source
                FOREIGN KEY (source_id) REFERENCES sources (id) ON DELETE CASCADE,
            CHECK (purge_state = 'failed' OR purge_error_code IS NULL)
        );
        CREATE INDEX IF NOT EXISTS ix_source_copy_exclusions_purge_state
            ON source_copy_exclusions
                (purge_state, purge_updated_at_utc, source_id, source_key);

        CREATE TABLE video_frame_evidence_batches (
            job_id uuid PRIMARY KEY
                REFERENCES video_processing_jobs(id) ON DELETE CASCADE,
            asset_revision_id uuid NOT NULL
                REFERENCES video_revision_metadata(asset_revision_id) ON DELETE CASCADE,
            sampling_policy_version text NOT NULL
                CHECK (sampling_policy_version ~ '^[a-z0-9_./-]{1,100}$'),
            extraction_profile_version text NOT NULL
                CHECK (extraction_profile_version ~ '^[a-z0-9_./-]{1,100}$'),
            clip_model_id text NOT NULL CHECK (char_length(clip_model_id) BETWEEN 1 AND 100),
            clip_model_sha256 text NOT NULL
                CHECK (clip_model_sha256 ~ '^[0-9a-f]{64}$'),
            clip_preprocessing_version text NOT NULL
                CHECK (char_length(clip_preprocessing_version) BETWEEN 1 AND 100),
            caption_model_id text NOT NULL
                CHECK (char_length(caption_model_id) BETWEEN 1 AND 100),
            caption_model_sha256 text NOT NULL
                CHECK (caption_model_sha256 ~ '^[0-9a-f]{64}$'),
            caption_prompt_version text NOT NULL
                CHECK (char_length(caption_prompt_version) BETWEEN 1 AND 100),
            frame_count integer NOT NULL CHECK (frame_count BETWEEN 1 AND 128),
            embedding_dimensions integer NOT NULL
                CHECK (embedding_dimensions BETWEEN 1 AND 2048),
            published_at_utc timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX ix_video_frame_evidence_batches_revision
            ON video_frame_evidence_batches(asset_revision_id, published_at_utc DESC);

        CREATE TABLE video_frame_evidence_frames (
            job_id uuid NOT NULL
                REFERENCES video_frame_evidence_batches(job_id) ON DELETE CASCADE,
            ordinal integer NOT NULL CHECK (ordinal BETWEEN 0 AND 127),
            timestamp_ms bigint NOT NULL
                CHECK (timestamp_ms BETWEEN 0 AND 3600000),
            scene_index integer NULL CHECK (scene_index IS NULL OR scene_index >= 0),
            caption text NOT NULL
                CHECK (char_length(caption) BETWEEN 1 AND 500
                       AND btrim(caption) = caption),
            embedding_le_f32 bytea NOT NULL
                CHECK (octet_length(embedding_le_f32) BETWEEN 4 AND 8192
                       AND octet_length(embedding_le_f32) % 4 = 0),
            PRIMARY KEY(job_id, ordinal),
            UNIQUE(job_id, timestamp_ms)
        );

        -- Exclusions must purge private caption/vector content, not merely
        -- hide it from current-evidence reads. The source row lock in the
        -- publisher serializes with the exclusion's source FK lock.
        CREATE OR REPLACE FUNCTION photo_identity_purge_video_frame_evidence_exclusion()
        RETURNS trigger LANGUAGE plpgsql AS $video_frame_purge$
        BEGIN
            DELETE FROM video_frame_evidence_batches batch
            USING asset_revisions revision, assets asset
            WHERE batch.asset_revision_id=revision.id
              AND revision.asset_id=asset.id
              AND asset.source_id=NEW.source_id
              AND asset.source_key=NEW.source_key;
            RETURN NEW;
        END;
        $video_frame_purge$;

        CREATE TRIGGER trg_source_exclusion_purge_video_frames
            AFTER INSERT ON source_copy_exclusions
            FOR EACH ROW
            EXECUTE FUNCTION photo_identity_purge_video_frame_evidence_exclusion();

        """;

    // #1052: one description per video, combined from its frame captions in a text-only step.
    // Additive and nullable: older batches keep their frame captions and have no description.
    private const string VideoFrameDescriptionSchemaMigration = """
        ALTER TABLE video_frame_evidence_batches
            ADD COLUMN description text NULL
                CHECK (description IS NULL OR
                       (char_length(description) BETWEEN 1 AND 1200 AND btrim(description) = description)),
            ADD COLUMN combine_prompt_version text NULL
                CHECK (combine_prompt_version IS NULL OR combine_prompt_version ~ '^[a-z0-9_./-]{1,100}$'),
            ADD CONSTRAINT ck_video_frame_evidence_description_prompt
                CHECK ((description IS NULL) = (combine_prompt_version IS NULL));
        """;
}
