using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using PhotoIdentity.Collections;
using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

public sealed class PostgresSmartCollectionRepositoryTests
{
    [Fact]
    public async Task Repository_RoundTripsDefinitionsAndEnforcesUniqueNames_WhenLivePostgresIsConfigured()
    {
        string? adminConnectionString = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(adminConnectionString))
        {
            return;
        }

        string databaseName = $"photoidentity_smart_collections_{Guid.NewGuid():N}";
        string quotedDatabaseName = QuoteIdentifier(databaseName);
        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(adminBuilder.ConnectionString);
        await adminConnection.OpenAsync();
        await using (NpgsqlCommand createDatabase = adminConnection.CreateCommand())
        {
            createDatabase.CommandText = $"CREATE DATABASE {quotedDatabaseName};";
            await createDatabase.ExecuteNonQueryAsync();
        }

        try
        {
            NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
            {
                Database = databaseName,
                Pooling = false,
            };

            await using PostgresCatalogueDatabase database = new(testBuilder.ConnectionString);
            PostgresInitializationResult initialization = await database.TryInitializeAsync();
            Assert.Null(initialization.Error);
            Assert.Equal(PostgresCatalogueDatabase.CurrentSchemaVersion, initialization.Health.SchemaVersion);

            PostgresSmartCollectionRepository repository = new(database, TimeProvider.System);
            PersonId firstPerson = PersonId.New();
            PersonId secondPerson = PersonId.New();

            SmartCollectionDefinition created = await repository.CreateAsync(
                "  Summer\t 2025  ",
                new SmartCollectionFilter(
                    people: [secondPerson, firstPerson],
                    peopleMatch: SmartCollectionMatchModes.Any,
                    tags: [" Trips / Italy ", " Family "],
                    tagMatch: SmartCollectionMatchModes.All,
                    location: new SmartCollectionGeoBounds(40, 10, 44, 15),
                    taken: SmartCollectionDateRange.Parse("2025/05/01-2025/05/10"),
                    locationPlaces: ["Sweden/Stockholm", "Norway/Oslo"]));

            Assert.Equal("Summer 2025", created.Name);
            Assert.Equal(SmartCollectionMatchModes.Any, created.Filter.PeopleMatch);
            Assert.Equal(SmartCollectionMatchModes.All, created.Filter.TagMatch);
            Assert.Equal(["family", "trips/italy"], created.Filter.Tags);
            Assert.Equal(
                ["places/norway/oslo", "places/sweden/stockholm"],
                created.Filter.LocationPlaces);
            Assert.Null(created.Filter.LocationPlace);
            Assert.Equal(new DateOnly(2025, 5, 1), created.Filter.Taken?.From);
            Assert.Equal(new DateOnly(2025, 5, 10), created.Filter.Taken?.To);

            SmartCollectionDefinition listed = Assert.Single(await repository.ListAsync());
            Assert.Equal(created.Id, listed.Id);
            SmartCollectionDefinition? reopened = await repository.GetAsync(created.Id);
            Assert.NotNull(reopened);
            Assert.Equal(created.Filter.Tags, reopened.Filter.Tags);
            Assert.Equal(
                created.Filter.People.Select(person => person.ToString()),
                reopened.Filter.People.Select(person => person.ToString()));
            Assert.Equal(created.Filter.LocationPlaces, reopened.Filter.LocationPlaces);

            await using (NpgsqlConnection persistedConnection = new(testBuilder.ConnectionString))
            {
                await persistedConnection.OpenAsync();
                await using NpgsqlCommand persistedFilter = persistedConnection.CreateCommand();
                persistedFilter.CommandText = """
                    SELECT filter_schema_version, filter_json
                    FROM smart_collections
                    WHERE id = @id;
                    """;
                persistedFilter.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, created.Id.Value);
                await using NpgsqlDataReader reader = await persistedFilter.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(3, reader.GetInt32(0));
                using JsonDocument filterDocument = JsonDocument.Parse(reader.GetString(1));
                JsonElement taken = filterDocument.RootElement.GetProperty("taken");
                Assert.Equal("2025-05-01", taken.GetProperty("from").GetString());
                Assert.Equal("2025-05-10", taken.GetProperty("to").GetString());

                string[] persistedPlaces = filterDocument.RootElement
                    .GetProperty("location")
                    .GetProperty("places")
                    .EnumerateArray()
                    .Select(value => value.GetString() ?? string.Empty)
                    .ToArray();
                Assert.Equal(
                    ["places/norway/oslo", "places/sweden/stockholm"],
                    persistedPlaces);
            }

            SmartCollectionId legacyV2Id = SmartCollectionId.New();
            await using (NpgsqlConnection legacyConnection = new(testBuilder.ConnectionString))
            {
                await legacyConnection.OpenAsync();
                await using NpgsqlCommand insertLegacy = legacyConnection.CreateCommand();
                insertLegacy.CommandText = """
                    INSERT INTO smart_collections (
                        id,
                        normalized_name,
                        display_name,
                        filter_schema_version,
                        filter_json,
                        created_at_utc,
                        updated_at_utc)
                    VALUES (
                        @id,
                        'legacy stockholm',
                        'Legacy Stockholm',
                        2,
                        '{"people":[],"peopleMatch":"all","tags":[],"tagMatch":"all","location":{"place":"places/sweden/stockholm","south":null,"west":null,"north":null,"east":null},"taken":null}'::jsonb,
                        @now,
                        @now);
                    """;
                insertLegacy.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, legacyV2Id.Value);
                insertLegacy.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
                await insertLegacy.ExecuteNonQueryAsync();
            }

            SmartCollectionDefinition legacyV2 =
                await repository.GetAsync(legacyV2Id)
                ?? throw new InvalidOperationException("Legacy v2 Smart Collection could not be reopened.");
            Assert.Equal(["places/sweden/stockholm"], legacyV2.Filter.LocationPlaces);
            Assert.Equal("places/sweden/stockholm", legacyV2.Filter.LocationPlace);

            await Assert.ThrowsAsync<SmartCollectionNameConflictException>(() => repository.CreateAsync(
                "summer 2025",
                new SmartCollectionFilter()));

            SmartCollectionDefinition? updated = await repository.UpdateAsync(
                created.Id,
                " Italy archive ",
                new SmartCollectionFilter(
                    tags: ["Trips/Italy"],
                    tagMatch: SmartCollectionMatchModes.Any,
                    taken: SmartCollectionDateRange.Parse("2020-2021")));
            Assert.NotNull(updated);
            Assert.Equal("Italy archive", updated.Name);
            Assert.Equal(["trips/italy"], updated.Filter.Tags);
            Assert.Equal(new DateOnly(2020, 1, 1), updated.Filter.Taken?.From);
            Assert.Equal(new DateOnly(2021, 12, 31), updated.Filter.Taken?.To);
            Assert.True((created.CreatedAtUtc - updated.CreatedAtUtc).Duration() < TimeSpan.FromMilliseconds(1));
            Assert.True(updated.UpdatedAtUtc >= created.UpdatedAtUtc);

            Assert.Null(await repository.UpdateAsync(
                SmartCollectionId.New(),
                "Missing",
                new SmartCollectionFilter()));
            Assert.True(await repository.DeleteAsync(created.Id));
            Assert.False(await repository.DeleteAsync(created.Id));
            Assert.Null(await repository.GetAsync(created.Id));
            Assert.True(await repository.DeleteAsync(legacyV2Id));

            await using NpgsqlConnection verificationConnection = new(testBuilder.ConnectionString);
            await verificationConnection.OpenAsync();
            await using NpgsqlCommand countDefinitions = verificationConnection.CreateCommand();
            countDefinitions.CommandText = "SELECT COUNT(*) FROM smart_collections;";
            Assert.Equal(0L, Convert.ToInt64(await countDefinitions.ExecuteScalarAsync()));
        }
        finally
        {
            await using NpgsqlCommand dropDatabase = adminConnection.CreateCommand();
            dropDatabase.CommandText =
                $"DROP DATABASE IF EXISTS {quotedDatabaseName} WITH (FORCE);";
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task CreativeRecipeRepository_RoundTripsAndCascades_WhenLivePostgresIsConfigured()
    {
        string? adminConnectionString = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(adminConnectionString))
        {
            return;
        }

        string databaseName = $"photoidentity_creative_recipes_{Guid.NewGuid():N}";
        string quotedDatabaseName = QuoteIdentifier(databaseName);
        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(adminBuilder.ConnectionString);
        await adminConnection.OpenAsync();
        await using (NpgsqlCommand createDatabase = adminConnection.CreateCommand())
        {
            createDatabase.CommandText = $"CREATE DATABASE {quotedDatabaseName};";
            await createDatabase.ExecuteNonQueryAsync();
        }

        try
        {
            NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
            {
                Database = databaseName,
                Pooling = false,
            };

            await using PostgresCatalogueDatabase database = new(testBuilder.ConnectionString);
            PostgresInitializationResult initialization = await database.TryInitializeAsync();
            Assert.Null(initialization.Error);
            Assert.Equal(PostgresCatalogueDatabase.CurrentSchemaVersion, initialization.Health.SchemaVersion);

            PostgresSmartCollectionRepository definitions = new(database, TimeProvider.System);
            PostgresCreativeCollectionRecipeRepository recipes = new(database, TimeProvider.System);
            SmartCollectionDefinition anchor = await definitions.CreateAsync(
                "Creative recipe anchor",
                new SmartCollectionFilter());

            CreativeCollectionRecipe created = await recipes.UpsertAsync(
                anchor.Id,
                CreativeCollectionRecipeSettings.Create(
                    40,
                    CreativeCollectionContextPolicy.FocusedV1.Version));
            Assert.Equal(anchor.Id, created.AnchorCollectionId);
            Assert.Equal(40, created.TargetCount);
            Assert.Equal(CreativeCollectionContextPolicy.FocusedV1.Version, created.ContextPolicyVersion);
            Assert.False(created.NoveltyEnabled);

            CreativeCollectionRecipe reopened =
                await recipes.GetAsync(anchor.Id) ?? throw new InvalidOperationException();
            Assert.Equal(created.TargetCount, reopened.TargetCount);
            Assert.Equal(created.MomentPolicyVersion, reopened.MomentPolicyVersion);
            Assert.Equal(created.SelectionPolicyVersion, reopened.SelectionPolicyVersion);
            Assert.Equal(created.OrderingPolicyVersion, reopened.OrderingPolicyVersion);

            CreativeCollectionRecipe updated = await recipes.UpsertAsync(
                anchor.Id,
                CreativeCollectionRecipeSettings.Create(
                    75,
                    CreativeCollectionContextPolicy.BroadV1.Version,
                    noveltyEnabled: true));
            Assert.Equal(created.CreatedAtUtc, updated.CreatedAtUtc);
            Assert.True(updated.UpdatedAtUtc >= created.UpdatedAtUtc);
            Assert.Equal(75, updated.TargetCount);
            Assert.Equal(CreativeCollectionContextPolicy.BroadV1.Version, updated.ContextPolicyVersion);
            Assert.True(updated.NoveltyEnabled);

            CreativeCollectionRecipe scopedSearch = await recipes.CreateSearchAsync(
                "Swimming search",
                CreativeCollectionSearchAnchor.Create(
                    "children swimming",
                    PhotoSearchModes.Combined,
                    anchor.Id,
                    limit: 25),
                CreativeCollectionRecipeSettings.Create(
                    50,
                    CreativeCollectionContextPolicy.BalancedV1.Version));
            Assert.Null(scopedSearch.AnchorCollectionId);
            Assert.Equal(CreativeCollectionAnchorKinds.Search, scopedSearch.AnchorKind);
            Assert.Equal("children swimming", scopedSearch.SearchAnchor?.Query);
            Assert.Equal(PhotoSearchModes.Combined, scopedSearch.SearchAnchor?.Mode);
            Assert.Equal(anchor.Id, scopedSearch.SearchAnchor?.ScopeCollectionId);
            Assert.Equal(25, scopedSearch.SearchAnchor?.Limit);

            CreativeCollectionRecipe unscopedSearch = await recipes.CreateSearchAsync(
                "Caption search",
                CreativeCollectionSearchAnchor.Create(
                    "birthday cake",
                    PhotoSearchModes.Caption,
                    limit: 10),
                CreativeCollectionRecipeSettings.Create(
                    30,
                    CreativeCollectionContextPolicy.FocusedV1.Version));
            CreativeCollectionRecipe reopenedSearch =
                await recipes.GetAsync(unscopedSearch.Id)
                ?? throw new InvalidOperationException();
            Assert.Null(reopenedSearch.SearchAnchor?.ScopeCollectionId);
            Assert.Equal(PhotoSearchModes.Caption, reopenedSearch.SearchAnchor?.Mode);
            Assert.Equal(10, reopenedSearch.SearchAnchor?.Limit);

            CreativeCollectionRecipe changedSearch = await recipes.UpdateSearchAsync(
                unscopedSearch.Id,
                "Caption search updated",
                CreativeCollectionSearchAnchor.Create(
                    "birthday candles",
                    PhotoSearchModes.Caption,
                    limit: 12),
                CreativeCollectionRecipeSettings.Create(
                    35,
                    CreativeCollectionContextPolicy.BalancedV1.Version));
            Assert.Equal("Caption search updated", changedSearch.Name);
            Assert.Equal("birthday candles", changedSearch.SearchAnchor?.Query);
            Assert.Equal(12, changedSearch.SearchAnchor?.Limit);
            Assert.Equal(35, changedSearch.TargetCount);
            Assert.Equal(3, (await recipes.ListAsync()).Count);

            Assert.True(await definitions.DeleteAsync(anchor.Id));
            Assert.Null(await recipes.GetAsync(anchor.Id));
            Assert.Null(await recipes.GetAsync(scopedSearch.Id));
            Assert.NotNull(await recipes.GetAsync(unscopedSearch.Id));
            Assert.True(await recipes.DeleteAsync(unscopedSearch.Id));
        }
        finally
        {
            await using NpgsqlCommand dropDatabase = adminConnection.CreateCommand();
            dropDatabase.CommandText =
                $"DROP DATABASE IF EXISTS {quotedDatabaseName} WITH (FORCE);";
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task PresentationPreferenceRepository_RoundTripsAuditHistory_WhenLivePostgresIsConfigured()
    {
        string? adminConnectionString = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(adminConnectionString))
        {
            return;
        }

        string databaseName = $"photoidentity_presentation_preferences_{Guid.NewGuid():N}";
        string quotedDatabaseName = QuoteIdentifier(databaseName);
        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(adminBuilder.ConnectionString);
        await adminConnection.OpenAsync();
        await using (NpgsqlCommand createDatabase = adminConnection.CreateCommand())
        {
            createDatabase.CommandText = $"CREATE DATABASE {quotedDatabaseName};";
            await createDatabase.ExecuteNonQueryAsync();
        }

        try
        {
            NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
            {
                Database = databaseName,
                Pooling = false,
            };

            await using PostgresCatalogueDatabase database = new(testBuilder.ConnectionString);
            PostgresInitializationResult initialization = await database.TryInitializeAsync();
            Assert.Null(initialization.Error);
            Assert.Equal(PostgresCatalogueDatabase.CurrentSchemaVersion, initialization.Health.SchemaVersion);

            AssetRevisionId revisionId = AssetRevisionId.New();
            await SeedQueryRevisionAsync(
                testBuilder.ConnectionString,
                revisionId,
                PersonId.New(),
                sourceKey: "presentation/preference.jpg",
                contentHash: new string('d', 64),
                tag: "presentation/test",
                place: "places/sweden/stockholm",
                latitude: 59.3,
                longitude: 18.0,
                takenAtLocal: new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Unspecified));

            PostgresPhotoPresentationPreferenceRepository repository =
                new(database, TimeProvider.System);

            PhotoPresentationPreferenceState preferred = await repository.SetAsync(
                revisionId,
                PhotoPresentationPreferenceKinds.Prefer,
                "test");
            Assert.Equal(PhotoPresentationPreferenceKinds.Prefer, preferred.Preference);
            Assert.Single(preferred.History);

            PhotoPresentationPreferenceState duplicate = await repository.SetAsync(
                revisionId,
                PhotoPresentationPreferenceKinds.Prefer,
                "test");
            Assert.Single(duplicate.History);

            PhotoPresentationPreferenceState avoided = await repository.SetAsync(
                revisionId,
                PhotoPresentationPreferenceKinds.Avoid,
                "test");
            Assert.Equal(PhotoPresentationPreferenceKinds.Avoid, avoided.Preference);
            Assert.Equal(2, avoided.History.Count);

            IReadOnlyDictionary<AssetRevisionId, string> effective =
                await repository.GetEffectiveAsync([revisionId]);
            Assert.Equal(PhotoPresentationPreferenceKinds.Avoid, effective[revisionId]);

            PhotoPresentationPreferenceState cleared = await repository.ClearAsync(
                revisionId,
                "test");
            Assert.Null(cleared.Preference);
            Assert.Equal(3, cleared.History.Count);
            Assert.Equal(PhotoPresentationPreferenceActionKinds.Clear, cleared.History[0].ActionKind);
            Assert.Empty(await repository.GetEffectiveAsync([revisionId]));
        }
        finally
        {
            await using NpgsqlCommand dropDatabase = adminConnection.CreateCommand();
            dropDatabase.CommandText =
                $"DROP DATABASE IF EXISTS {quotedDatabaseName} WITH (FORCE);";
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task SlideshowExposureRepository_IsIdempotentAndAggregatesAcrossSessions_WhenLivePostgresIsConfigured()
    {
        string? adminConnectionString = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(adminConnectionString))
        {
            return;
        }

        string databaseName = $"photoidentity_slideshow_exposure_{Guid.NewGuid():N}";
        string quotedDatabaseName = QuoteIdentifier(databaseName);
        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(adminBuilder.ConnectionString);
        await adminConnection.OpenAsync();
        await using (NpgsqlCommand createDatabase = adminConnection.CreateCommand())
        {
            createDatabase.CommandText = $"CREATE DATABASE {quotedDatabaseName};";
            await createDatabase.ExecuteNonQueryAsync();
        }

        try
        {
            NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
            {
                Database = databaseName,
                Pooling = false,
            };

            await using PostgresCatalogueDatabase database = new(testBuilder.ConnectionString);
            PostgresInitializationResult initialization = await database.TryInitializeAsync();
            Assert.Null(initialization.Error);
            Assert.Equal(PostgresCatalogueDatabase.CurrentSchemaVersion, initialization.Health.SchemaVersion);

            AssetRevisionId revisionId = AssetRevisionId.New();
            await SeedQueryRevisionAsync(
                testBuilder.ConnectionString,
                revisionId,
                PersonId.New(),
                sourceKey: "slideshow/exposure.jpg",
                contentHash: new string('e', 64),
                tag: "slideshow/exposure",
                place: "places/sweden/stockholm",
                latitude: 59.3,
                longitude: 18.0,
                takenAtLocal: new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Unspecified));

            PostgresSmartCollectionRepository definitions = new(database, TimeProvider.System);
            SmartCollectionDefinition collection = await definitions.CreateAsync(
                "Exposure collection",
                new SmartCollectionFilter());

            PostgresPhotoSlideshowExposureRepository repository =
                new(database, TimeProvider.System);
            Guid firstSession = Guid.NewGuid();

            Assert.True(await repository.RecordPresentedAsync(
                firstSession,
                collection.Id,
                creative: true,
                revisionId));
            Assert.False(await repository.RecordPresentedAsync(
                firstSession,
                collection.Id,
                creative: true,
                revisionId));
            Assert.True(await repository.RecordPresentedAsync(
                Guid.NewGuid(),
                collection.Id,
                creative: true,
                revisionId));
            Assert.True(await repository.RecordPresentedAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                creative: true,
                revisionId));

            IReadOnlyDictionary<AssetRevisionId, PhotoSlideshowExposureSummary> summaries =
                await repository.GetSummariesAsync([revisionId]);
            PhotoSlideshowExposureSummary summary = Assert.Single(summaries).Value;
            Assert.Equal(revisionId, summary.RevisionId);
            Assert.Equal(3, summary.ShowCount);
            Assert.NotNull(summary.LastShownAtUtc);
        }
        finally
        {
            await using NpgsqlCommand dropDatabase = adminConnection.CreateCommand();
            dropDatabase.CommandText =
                $"DROP DATABASE IF EXISTS {quotedDatabaseName} WITH (FORCE);";
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task QueryAndSnapshot_EvaluateCurrentCatalogue_WhenLivePostgresIsConfigured()
    {
        string? adminConnectionString = Environment.GetEnvironmentVariable(
            "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(adminConnectionString))
        {
            return;
        }

        string databaseName = $"photoidentity_smart_collection_query_{Guid.NewGuid():N}";
        string quotedDatabaseName = QuoteIdentifier(databaseName);
        NpgsqlConnectionStringBuilder adminBuilder = new(adminConnectionString)
        {
            Pooling = false,
        };

        await using NpgsqlConnection adminConnection = new(adminBuilder.ConnectionString);
        await adminConnection.OpenAsync();
        await using (NpgsqlCommand createDatabase = adminConnection.CreateCommand())
        {
            createDatabase.CommandText = $"CREATE DATABASE {quotedDatabaseName};";
            await createDatabase.ExecuteNonQueryAsync();
        }

        try
        {
            NpgsqlConnectionStringBuilder testBuilder = new(adminConnectionString)
            {
                Database = databaseName,
                Pooling = false,
            };

            await using PostgresCatalogueDatabase database = new(testBuilder.ConnectionString);
            PostgresInitializationResult initialization = await database.TryInitializeAsync();
            Assert.Null(initialization.Error);

            PersonId alice = PersonId.New();
            AssetRevisionId matching = AssetRevisionId.New();
            AssetRevisionId wrongLocation = AssetRevisionId.New();
            await SeedQueryRevisionAsync(
                testBuilder.ConnectionString,
                matching,
                alice,
                sourceKey: "smart-query/matching.jpg",
                contentHash: new string('a', 64),
                tag: "trips/italy",
                place: "places/sweden/stockholm",
                latitude: 41.9028,
                longitude: 12.4964,
                takenAtLocal: new DateTime(2025, 5, 5, 14, 30, 0, DateTimeKind.Unspecified));
            await SeedQueryRevisionAsync(
                testBuilder.ConnectionString,
                wrongLocation,
                alice,
                sourceKey: "smart-query/wrong-location.jpg",
                contentHash: new string('b', 64),
                tag: "trips/italy",
                place: "places/norway/oslo",
                latitude: 59.3293,
                longitude: 18.0686,
                takenAtLocal: new DateTime(2025, 5, 5, 14, 30, 0, DateTimeKind.Unspecified));

            PostgresSmartCollectionRepository definitions = new(database, TimeProvider.System);
            PostgresSmartCollectionQueryRepository query = new(database, definitions, TimeProvider.System);

            SmartCollectionPhotoPage anyNamedPlace = await query.QueryAsync(
                new SmartCollectionFilter(locationPlaces: ["Sweden", "Norway/Oslo"]));
            Assert.Equal(2, anyNamedPlace.Total);
            Assert.Contains(anyNamedPlace.Items, item => item.RevisionId == matching);
            Assert.Contains(anyNamedPlace.Items, item => item.RevisionId == wrongLocation);

            SmartCollectionFilter filter = new(
                people: [alice],
                peopleMatch: SmartCollectionMatchModes.All,
                tags: ["Trips/Italy"],
                tagMatch: SmartCollectionMatchModes.All,
                location: new SmartCollectionGeoBounds(40, 10, 44, 15),
                taken: SmartCollectionDateRange.Parse("2025/05/01-2025/05/10"),
                locationPlaces: ["Sweden", "Norway/Oslo"]);

            SmartCollectionPhotoPage result = await query.QueryAsync(filter);

            SmartCollectionPhoto item = Assert.Single(result.Items);
            Assert.Equal(matching, item.RevisionId);
            Assert.Equal(1, result.Total);
            Assert.Equal(new DateTime(2025, 5, 5, 14, 30, 0), item.TakenAtLocal);
            Assert.Equal(41.9028, item.Latitude);
            Assert.Equal(12.4964, item.Longitude);

            SmartCollectionDefinition saved = await definitions.CreateAsync("Sweden trip", filter);
            SmartCollectionSlideshowSnapshot snapshot =
                await query.CreateSlideshowSnapshotAsync(saved.Id)
                ?? throw new InvalidOperationException();
            Assert.Equal(saved.Id, snapshot.CollectionId);
            Assert.Equal("Sweden trip", snapshot.CollectionName);
            Assert.Equal(matching, Assert.Single(snapshot.RevisionIds));
        }
        finally
        {
            await using NpgsqlCommand dropDatabase = adminConnection.CreateCommand();
            dropDatabase.CommandText =
                $"DROP DATABASE IF EXISTS {quotedDatabaseName} WITH (FORCE);";
            await dropDatabase.ExecuteNonQueryAsync();
        }
    }

    private static async Task SeedQueryRevisionAsync(
        string connectionString,
        AssetRevisionId revisionId,
        PersonId personId,
        string sourceKey,
        string contentHash,
        string tag,
        string place,
        double latitude,
        double longitude,
        DateTime takenAtLocal)
    {
        Guid sourceId = Guid.NewGuid();
        Guid assetId = Guid.NewGuid();
        DateTimeOffset now = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText =
            """
            INSERT INTO sources (id, kind, root_locator, created_at_utc)
            VALUES (@source_id, 'test', @root_locator, @now);

            INSERT INTO assets (id, source_id, source_key, created_at_utc)
            VALUES (@asset_id, @source_id, @source_key, @now);

            INSERT INTO asset_revisions (
                id,
                asset_id,
                content_sha256,
                size_bytes,
                observed_at_utc,
                media_type,
                width,
                height)
            VALUES (
                @revision_id,
                @asset_id,
                @content_sha256,
                123,
                @now,
                'image/jpeg',
                1024,
                768);

            INSERT INTO people (id, display_name, created_at_utc)
            VALUES (@person_id, 'Alice', @now)
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO photo_person_actions (asset_revision_id, person_id, action_kind, actor, created_at_utc)
            VALUES (@revision_id, @person_id, 'add', 'test', @now);

            INSERT INTO photo_tags (normalized_name, display_name, created_by, created_at_utc)
            VALUES (@tag, @tag_display, 'test', @now)
            ON CONFLICT (normalized_name) DO UPDATE SET display_name = EXCLUDED.display_name
            RETURNING id;
            """;
        seed.Parameters.AddWithValue("source_id", NpgsqlDbType.Uuid, sourceId);
        seed.Parameters.AddWithValue("root_locator", NpgsqlDbType.Text, $"smart-query-root-{sourceId:N}");
        seed.Parameters.AddWithValue("asset_id", NpgsqlDbType.Uuid, assetId);
        seed.Parameters.AddWithValue("source_key", NpgsqlDbType.Text, sourceKey);
        seed.Parameters.AddWithValue("revision_id", NpgsqlDbType.Uuid, revisionId.Value);
        seed.Parameters.AddWithValue("content_sha256", NpgsqlDbType.Text, contentHash);
        seed.Parameters.AddWithValue("person_id", NpgsqlDbType.Uuid, personId.Value);
        seed.Parameters.AddWithValue("tag", NpgsqlDbType.Text, tag);
        seed.Parameters.AddWithValue("tag_display", NpgsqlDbType.Text, tag);
        seed.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        long tagId = Convert.ToInt64(await seed.ExecuteScalarAsync());

        await using NpgsqlCommand seedRemainder = connection.CreateCommand();
        seedRemainder.CommandText =
            """
            INSERT INTO photo_tag_actions (asset_revision_id, tag_id, action_kind, actor, created_at_utc)
            VALUES (@revision_id, @tag_id, 'add', 'test', @now);

            INSERT INTO photo_tags (normalized_name, display_name, created_by, created_at_utc)
            VALUES ('places', 'Places', 'test', @now)
            ON CONFLICT (normalized_name) DO NOTHING;

            INSERT INTO photo_tags (normalized_name, display_name, created_by, created_at_utc)
            VALUES (@place, @place_display, 'test', @now)
            ON CONFLICT (normalized_name) DO UPDATE SET display_name = EXCLUDED.display_name
            RETURNING id;
            """;
        seedRemainder.Parameters.AddWithValue("revision_id", NpgsqlDbType.Uuid, revisionId.Value);
        seedRemainder.Parameters.AddWithValue("tag_id", NpgsqlDbType.Bigint, tagId);
        seedRemainder.Parameters.AddWithValue("place", NpgsqlDbType.Text, place);
        seedRemainder.Parameters.AddWithValue("place_display", NpgsqlDbType.Text, place);
        seedRemainder.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        long placeTagId = Convert.ToInt64(await seedRemainder.ExecuteScalarAsync());

        await using NpgsqlCommand seedMetadata = connection.CreateCommand();
        seedMetadata.CommandText =
            """
            INSERT INTO photo_place_actions (
                asset_revision_id, tag_id, action_kind, source_kind, provider, actor, created_at_utc)
            VALUES (@revision_id, @place_tag_id, 'set', 'manual', NULL, 'test', @now);

            INSERT INTO photo_capture_metadata (
                asset_revision_id,
                taken_at_local,
                utc_offset_minutes,
                latitude,
                longitude,
                extracted_at_utc)
            VALUES (
                @revision_id,
                @taken_at_local,
                NULL,
                @latitude,
                @longitude,
                @now);
            """;
        seedMetadata.Parameters.AddWithValue("revision_id", NpgsqlDbType.Uuid, revisionId.Value);
        seedMetadata.Parameters.AddWithValue("place_tag_id", NpgsqlDbType.Bigint, placeTagId);
        seedMetadata.Parameters.AddWithValue("taken_at_local", NpgsqlDbType.Timestamp, takenAtLocal);
        seedMetadata.Parameters.AddWithValue("latitude", NpgsqlDbType.Double, latitude);
        seedMetadata.Parameters.AddWithValue("longitude", NpgsqlDbType.Double, longitude);
        seedMetadata.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        await seedMetadata.ExecuteNonQueryAsync();
    }

    private static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
