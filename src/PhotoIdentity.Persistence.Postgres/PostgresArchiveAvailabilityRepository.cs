using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;

namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// Persists the last observed archive-asset availability in PostgreSQL.
/// </summary>
public sealed class PostgresArchiveAvailabilityRepository : IArchiveAvailabilityRepository
{
    private readonly PostgresCatalogueDatabase _database;

    public PostgresArchiveAvailabilityRepository(PostgresCatalogueDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task RecordAsync(
        AssetId assetId,
        AssetAvailability availability,
        DateTimeOffset checkedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using NpgsqlConnection connection =
            await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO archive_asset_availability (
                asset_id,
                availability,
                checked_at_utc)
            VALUES (
                @asset_id,
                @availability,
                @checked_at_utc)
            ON CONFLICT(asset_id) DO UPDATE SET
                availability = excluded.availability,
                checked_at_utc = excluded.checked_at_utc;
            """;
        command.Parameters.AddWithValue(
            "asset_id",
            Guid.Parse(assetId.ToString()));
        command.Parameters.AddWithValue(
            "availability",
            ToStorageValue(availability));
        command.Parameters.AddWithValue(
            "checked_at_utc",
            checkedAtUtc.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ArchiveVideoAsset>> ListVideosAsync(
        SourceId sourceId,
        CancellationToken cancellationToken = default)
    {
        await using NpgsqlConnection connection =
            await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT asset.id, asset.source_key
            FROM assets AS asset
            WHERE asset.source_id = @source_id
              AND asset.media_kind = 'video'
              AND asset.deleted_at_utc IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions AS exclusion
                  WHERE exclusion.source_id = asset.source_id
                    AND exclusion.source_key = asset.source_key)
            ORDER BY asset.source_key;
            """;
        command.Parameters.AddWithValue("source_id", sourceId.Value);
        List<ArchiveVideoAsset> videos = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            videos.Add(new ArchiveVideoAsset(AssetId.From(reader.GetGuid(0)), reader.GetString(1)));
        return videos;
    }

    private static string ToStorageValue(AssetAvailability availability) => availability switch
    {
        AssetAvailability.Local => "local",
        AssetAvailability.OnlineOnly => "online-only",
        AssetAvailability.Downloading => "downloading",
        AssetAvailability.Unavailable => "unavailable",
        AssetAvailability.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(availability)),
    };
}
