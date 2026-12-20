namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// #1033 v47: why a background video enrichment step (poster, location) last failed.
/// Codes and counts only. A row is removed on success, on Retry, with its revision,
/// and when the video's source copy is excluded.
/// </summary>
public sealed partial class PostgresCatalogueDatabase
{
    private const string VideoEnrichmentSchemaMigration = """
        CREATE TABLE video_enrichment_failures (
            asset_revision_id uuid NOT NULL
                REFERENCES video_revision_metadata (asset_revision_id) ON DELETE CASCADE,
            step text NOT NULL CHECK (step IN ('poster', 'location')),
            failure_code text NOT NULL CHECK (failure_code ~ '^[a-z0-9-]{1,40}$'),
            attempt_count integer NOT NULL CHECK (attempt_count BETWEEN 1 AND 3),
            failed_at_utc timestamptz NOT NULL,
            PRIMARY KEY (asset_revision_id, step)
        );

        CREATE OR REPLACE FUNCTION photo_identity_purge_video_enrichment_exclusion()
        RETURNS trigger LANGUAGE plpgsql AS $video_enrichment_purge$
        BEGIN
            DELETE FROM video_enrichment_failures failure
              USING asset_revisions revision, assets asset
              WHERE failure.asset_revision_id = revision.id AND revision.asset_id = asset.id
                AND asset.source_id = NEW.source_id AND asset.source_key = NEW.source_key;
            RETURN NEW;
        END;
        $video_enrichment_purge$;
        CREATE TRIGGER trg_source_exclusion_purge_video_enrichment
          AFTER INSERT ON source_copy_exclusions FOR EACH ROW
          EXECUTE FUNCTION photo_identity_purge_video_enrichment_exclusion();
        """;
}
