namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// #1078 v49: marks videos whose file was read for GPS by the corrected parser, so each
/// existing video is read again only once, and lets the refresh audit name the GPS fields.
/// </summary>
public sealed partial class PostgresCatalogueDatabase
{
    private const string VideoGpsCheckSchemaMigration = """
        ALTER TABLE video_revision_metadata ADD COLUMN gps_checked_at_utc timestamptz NULL;
        ALTER TABLE video_metadata_refresh_actions
            DROP CONSTRAINT ck_video_metadata_refresh_approved_fields,
            ADD CONSTRAINT ck_video_metadata_refresh_approved_fields
                CHECK (changed_fields ~ '^(camera_make|camera_model|video_bitrate_bps|audio_sample_rate_hz|audio_channels|audio_channel_layout|gps_latitude|gps_longitude)(,(camera_make|camera_model|video_bitrate_bps|audio_sample_rate_hz|audio_channels|audio_channel_layout|gps_latitude|gps_longitude))*$');
        """;
}
