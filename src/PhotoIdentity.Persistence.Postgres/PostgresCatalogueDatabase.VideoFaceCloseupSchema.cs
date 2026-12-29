namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// #1076 v50: digest of the saved closeup of a video face. The file's path follows from the
/// revision and face ids. NULL means no closeup is saved yet.
/// </summary>
public sealed partial class PostgresCatalogueDatabase
{
    private const string VideoFaceCloseupSchemaMigration = """
        ALTER TABLE video_face_observations ADD COLUMN closeup_sha256 text NULL
            CONSTRAINT ck_video_face_closeup_sha256 CHECK (closeup_sha256 ~ '^[0-9a-f]{64}$');
        """;
}
