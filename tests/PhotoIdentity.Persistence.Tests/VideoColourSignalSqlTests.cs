using Npgsql;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Video;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>#1037: the C# colour rule and its SQL fragments agree on every case.</summary>
[Trait("Category", PostgresTestContainer.Category)]
public sealed class VideoColourSignalSqlTests
{
    private static readonly (string? Transfer, string? Pixels, bool Admitted, bool Hlg)[] Cases =
    [
        ("bt709", "yuv420p", true, false),
        ("bt709", "yuv420p10le", true, false),
        ("bt709", "yuvj420p", true, false),
        ("arib-std-b67", "yuv420p10le", true, true),
        ("arib-std-b67", "yuv420p", true, true),
        ("arib-std-b67", "yuvj420p", false, true), // full-range HLG: no recipe
        ("arib-std-b67", null, false, true),
        (null, "yuv420p", true, false),
        ("", "yuvj420p", true, false),
        ("unknown", "yuv420p", true, false),
        ("unspecified", "yuv420p", true, false),
        (null, "yuv420p10le", false, false), // Dolby-Vision-only (profile 5) looks like this
        (null, null, false, false),
        ("smpte2084", "yuv420p10le", false, false),
        ("smpte2084", "yuv420p", false, false),
        ("bt2020-10", "yuv420p10le", false, false),
        ("linear", "yuv420p", false, false),
    ];

    [Fact]
    public void Csharp_rule_matches_the_expected_table()
    {
        foreach (var (transfer, pixels, admitted, hlg) in Cases)
        {
            Assert.Equal(admitted, VideoColourSignal.IsAdmitted(transfer, pixels));
            Assert.Equal(hlg, VideoColourSignal.IsHlg(transfer));
            Assert.Equal(admitted && !hlg, VideoColourSignal.IsSdr(transfer, pixels));
        }
    }

    [Fact]
    public async Task Sql_fragments_match_the_csharp_rule()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await using NpgsqlConnection db = await database.OpenConnectionAsync();
        for (int i = 0; i < Cases.Length; i++)
        {
            var (transfer, pixels, _, _) = Cases[i];
            await using NpgsqlCommand query = db.CreateCommand();
            query.CommandText = $"""
                SELECT {VideoColourSignal.AdmittedSql("v")},
                       {VideoColourSignal.HlgSql("v")}, {VideoColourSignal.SdrSql("v")}
                FROM (SELECT CAST(@t AS text) AS color_transfer,
                             CAST(@p AS text) AS pixel_format) v;
                """;
            query.Parameters.AddWithValue("t", (object?)transfer ?? DBNull.Value);
            query.Parameters.AddWithValue("p", (object?)pixels ?? DBNull.Value);
            await using NpgsqlDataReader reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((VideoColourSignal.IsAdmitted(transfer, pixels),
                    VideoColourSignal.IsHlg(transfer), VideoColourSignal.IsSdr(transfer, pixels)),
                (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2)));
        }
    }
}
