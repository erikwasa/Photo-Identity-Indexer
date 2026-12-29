namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// Promotes runtime-owned derived-work control tables into fresh PostgreSQL catalogue
/// initialization so schema discovery sees the complete authoritative catalogue before any
/// repository is invoked.
///
/// Repositories retain CREATE IF NOT EXISTS guards for compatibility with PostgreSQL catalogues
/// initialized by earlier development builds. Extending the current migration definition here
/// also keeps fresh databases complete without requiring a repository call first.
/// </summary>
public sealed partial class PostgresCatalogueDatabase
{
    private const string IdentityMatchRegenerationSchema = """
        CREATE TABLE IF NOT EXISTS identity_match_regeneration_runs (
            id uuid NOT NULL PRIMARY KEY,
            model_id text NOT NULL CHECK (btrim(model_id) <> ''),
            model_hash text NOT NULL CHECK (model_hash ~ '^[0-9a-f]{64}$'),
            policy_version integer NOT NULL CHECK (policy_version >= 1),
            status text NOT NULL
                CHECK (status IN ('pending', 'running', 'completed', 'stale', 'failed')),
            evidence_review_action_id bigint NOT NULL CHECK (evidence_review_action_id >= 0),
            evidence_suggestion_review_action_id bigint NOT NULL CHECK (evidence_suggestion_review_action_id >= 0),
            evidence_person_merge_action_id bigint NOT NULL CHECK (evidence_person_merge_action_id >= 0),
            evidence_embedding_id bigint NOT NULL CHECK (evidence_embedding_id >= 0),
            target_count integer NOT NULL CHECK (target_count >= 0),
            processed_target_count integer NOT NULL CHECK (processed_target_count >= 0),
            suggested_target_count integer NOT NULL CHECK (suggested_target_count >= 0),
            suggestion_count integer NOT NULL CHECK (suggestion_count >= 0),
            automatically_assigned_count integer NOT NULL CHECK (automatically_assigned_count >= 0),
            error_count integer NOT NULL CHECK (error_count >= 0),
            requested_by text NOT NULL CHECK (btrim(requested_by) <> ''),
            requested_at_utc timestamp with time zone NOT NULL,
            started_at_utc timestamp with time zone NULL,
            completed_at_utc timestamp with time zone NULL,
            updated_at_utc timestamp with time zone NOT NULL,
            error text NULL,
            CHECK (processed_target_count <= target_count),
            CHECK (suggested_target_count <= processed_target_count)
        );

        CREATE TABLE IF NOT EXISTS identity_match_regeneration_targets (
            run_id uuid NOT NULL,
            face_occurrence_id uuid NOT NULL,
            ordinal integer NOT NULL CHECK (ordinal >= 0),
            status text NOT NULL
                CHECK (status IN ('pending', 'running', 'completed', 'error')),
            suggestion_count integer NOT NULL CHECK (suggestion_count >= 0),
            error text NULL,
            PRIMARY KEY (run_id, face_occurrence_id),
            UNIQUE (run_id, ordinal),
            CONSTRAINT fk_identity_match_regeneration_targets_run
                FOREIGN KEY (run_id)
                REFERENCES identity_match_regeneration_runs (id) ON DELETE CASCADE,
            CONSTRAINT fk_identity_match_regeneration_targets_face
                FOREIGN KEY (face_occurrence_id)
                REFERENCES face_occurrences (id) ON DELETE CASCADE
        );

        CREATE UNIQUE INDEX IF NOT EXISTS ux_identity_match_regeneration_active_model
            ON identity_match_regeneration_runs (model_id, model_hash)
            WHERE status IN ('pending', 'running');

        CREATE INDEX IF NOT EXISTS ix_identity_match_regeneration_status
            ON identity_match_regeneration_runs (status, requested_at_utc, id);
        """;

    static PostgresCatalogueDatabase()
    {
        // The existing initializer appends runtime-owned schemas to the latest migration.
        // Add the isolated video schema first so fresh and upgraded catalogues both
        // receive version 33 before the append-only extensions are applied.
        Migrations = [.. Migrations,
            new Migration(33, "opt-in-video-revision-metadata-and-posters", VideoCatalogueSchemaMigration),
            new Migration(34, "isolated-video-processing-jobs", VideoProcessingQueueSchemaMigration),
            new Migration(35, "isolated-video-processing-operator-control", VideoProcessingControlSchemaMigration),
            new Migration(36, "lease-fenced-video-derivative-publication", VideoPublicationSchemaMigration),
            new Migration(37, "scoped-one-shot-video-operator-authorization", VideoScopedAttemptSchemaMigration),
            new Migration(38, "transactional-video-frame-evidence", VideoFrameEvidenceSchemaMigration),
            new Migration(39, "video-details-manual-annotations", VideoDetailsSchemaMigration),
            new Migration(40, "video-technical-stream-metadata", VideoMetadataExtensionSchemaMigration),
            new Migration(41, "explicit-video-metadata-refresh-audit", VideoMetadataRefreshSchemaMigration),
            new Migration(42, "revision-bound-video-face-review-evidence", VideoFaceReviewSchemaMigration),
            new Migration(43, "lease-bound-video-face-publication-receipt", VideoFaceLeaseSchemaMigration),
            new Migration(44, "reversible-archive-case-alias-retirement-map", ArchiveCaseAliasRetirementSchemaMigration),
            new Migration(45, "lease-attested-empty-video-face-result", VideoFaceEmptyResultSchemaMigration),
            new Migration(46, "human-approved-video-face-presence", VideoFacePresenceSchemaMigration),
            new Migration(47, "background-video-enrichment-failures", VideoEnrichmentSchemaMigration),
            new Migration(48, "video-frame-evidence-description", VideoFrameDescriptionSchemaMigration),
            new Migration(49, "video-gps-check", VideoGpsCheckSchemaMigration),
            new Migration(50, "video-face-closeup-digest", VideoFaceCloseupSchemaMigration)];

        // Keep historical runtime-owned extension DDL attached to the exact
        // v33 migration which originally introduced it; v34 is queue-only.
        int currentMigrationIndex = Array.FindIndex(
            Migrations,
            migration => migration.Version == 33);
        if (currentMigrationIndex < 0)
        {
            throw new InvalidOperationException(
                $"PostgreSQL migration {CurrentSchemaVersion} is missing from the migration registry.");
        }

        Migration current = Migrations[currentMigrationIndex];
        string sql = current.Sql;
        if (!sql.Contains(
                "identity_match_regeneration_runs",
                StringComparison.OrdinalIgnoreCase))
        {
            sql += Environment.NewLine + IdentityMatchRegenerationSchema;
        }

        if (!sql.Contains(
                "provisional_face_cluster_runs",
                StringComparison.OrdinalIgnoreCase))
        {
            sql += Environment.NewLine +
                PostgresProvisionalFaceClusterRepository.ProvisionalFaceClusterSchema.Sql;
        }

        if (!sql.Contains(
                "provisional_face_not_same_constraints",
                StringComparison.OrdinalIgnoreCase))
        {
            sql += Environment.NewLine +
                PostgresProvisionalFaceClusterReviewRepository.ProvisionalFaceClusterReviewSchema.Sql;
        }

        if (!sql.Contains(
                "identity_multi_evidence_auto_assignment_policies",
                StringComparison.OrdinalIgnoreCase))
        {
            sql += Environment.NewLine +
                PostgresIdentityMultiEvidenceAutoAssignmentPolicyRepository.MultiEvidencePolicySchema.Sql;
        }

        if (!sql.Contains(
                "person_birth_metadata",
                StringComparison.OrdinalIgnoreCase))
        {
            sql += Environment.NewLine + PostgresPersonFamilyMetadataSchema.Sql;
        }

        if (!string.Equals(sql, current.Sql, StringComparison.Ordinal))
        {
            Migrations[currentMigrationIndex] = current with { Sql = sql };
        }
    }
}
