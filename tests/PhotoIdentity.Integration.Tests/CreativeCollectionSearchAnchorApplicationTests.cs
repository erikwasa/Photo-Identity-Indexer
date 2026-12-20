using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using PhotoIdentity.Api;
using PhotoIdentity.Captioning;
using PhotoIdentity.Catalog;
using PhotoIdentity.Collections;
using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class CreativeCollectionSearchAnchorApplicationTests
{
    [Fact]
    public async Task Search_anchored_recipe_reopens_scopes_anchors_adds_context_and_follows_new_evidence_without_changing_recipe()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "PhotoIdentity.Integration.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string databasePath = Path.Combine(directory, "catalogue");
            PostgresTestCatalogueDatabase database = new(databasePath);
            await database.InitializeAsync();
            PostgresAssetCatalogueRepository catalogue = new(database);
            PostgresPhotoTagRepository tags = new(database, TimeProvider.System);
            PostgresPhotoCaptionRepository captions = new(database);
            PostgresSmartCollectionRepository definitions = new(database, TimeProvider.System);

            CatalogueAssetRevision inScope = await CreateRevisionAsync(catalogue, directory, "in-scope.jpg", 'a');
            CatalogueAssetRevision context = await CreateRevisionAsync(catalogue, directory, "context.jpg", 'b');
            CatalogueAssetRevision outOfScope = await CreateRevisionAsync(catalogue, directory, "out-of-scope.jpg", 'c');
            await tags.AddManualTagAsync(inScope.Id, "Creative/Scope", "test");
            await SetTakenAtAsync(database, inScope.Id, new DateTime(2026, 1, 2, 10, 0, 0));
            await SetTakenAtAsync(database, context.Id, new DateTime(2026, 1, 2, 10, 10, 0));
            await SetTakenAtAsync(database, outOfScope.Id, new DateTime(2026, 3, 4, 15, 0, 0));
            DateTimeOffset firstCaptionAt = new(2026, 9, 20, 18, 0, 0, TimeSpan.Zero);
            await SaveCaptionAsync(captions, inScope.Id, "Barn som badar på stranden.", firstCaptionAt);
            await SaveCaptionAsync(captions, outOfScope.Id, "Ett barn bygger sandslott på stranden.", firstCaptionAt);
            SmartCollectionDefinition scope = await definitions.CreateAsync(
                "Search scope",
                new SmartCollectionFilter(tags: ["Creative/Scope"]));

            await using SearchCreativeApiFactory factory = new(databasePath);
            using HttpClient client = factory.CreateClient();

            // Scoped recipe: persists and reopens unchanged.
            CreativeCollectionRecipeResponse scoped = await CreateAsync(
                client,
                new CreativeCollectionRecipeRequest(
                    TargetCount: 10,
                    Name: "Scoped beach",
                    SearchAnchor: new CreativeCollectionSearchAnchorRequest(
                        "stranden",
                        PhotoSearchModes.Caption,
                        scope.Id.ToString(),
                        AnchorLimit: 10)));
            CreativeCollectionRecipeResponse reopened =
                await client.GetFromJsonAsync<CreativeCollectionRecipeResponse>(
                    $"/api/creative-collections/{scoped.Id}")
                ?? throw new InvalidOperationException();
            Assert.Equal(CreativeCollectionAnchorKinds.Search, reopened.AnchorKind);
            Assert.Null(reopened.AnchorCollectionId);
            Assert.Equal(scoped.SearchAnchor, reopened.SearchAnchor);
            Assert.Equal("stranden", reopened.SearchAnchor?.Query);
            Assert.Equal(PhotoSearchModes.Caption, reopened.SearchAnchor?.Mode);
            Assert.Equal(scope.Id.ToString(), reopened.SearchAnchor?.SmartCollectionId);
            Assert.Equal(10, reopened.SearchAnchor?.AnchorLimit);
            Assert.Equal(scoped.TargetCount, reopened.TargetCount);

            // Scoped preview: only the in-scope hit is an anchor; the nearby photo is context.
            CreativeCollectionPreviewResponse scopedPreview = await PreviewAsync(client, scoped.Id);
            Assert.Equal(CreativeCollectionAnchorKinds.Search, scopedPreview.AnchorKind);
            Assert.Equal(scope.Id.ToString(), scopedPreview.SearchAnchor?.ScopeCollectionId);
            CreativeCollectionSearchAnchorHitResponse scopedHit =
                Assert.Single(scopedPreview.SearchAnchors ?? []);
            Assert.Equal(inScope.Id.ToString(), scopedHit.RevisionId);
            Assert.Equal(1, scopedPreview.DirectAnchorCount);
            Assert.Equal(1, scopedPreview.AddedContextCount);
            CreativeCollectionPreviewCandidateResponse added = Assert.Single(
                scopedPreview.Candidates,
                candidate => candidate.Kind == CreativeCollectionCandidateKinds.ContextualAddition);
            Assert.Equal(context.Id.ToString(), added.RevisionId);
            Assert.Equal(
                [inScope.Id.ToString()],
                Assert.Single(added.ContextReasons).AnchorRevisionIds);
            Assert.DoesNotContain(
                scopedPreview.Candidates,
                candidate => candidate.RevisionId == outOfScope.Id.ToString());

            // Unscoped recipe: both hits match, the limit admits only the top-ranked one, deterministically.
            CreativeCollectionRecipeResponse unscoped = await CreateAsync(
                client,
                new CreativeCollectionRecipeRequest(
                    TargetCount: 10,
                    Name: "Unscoped beach",
                    SearchAnchor: new CreativeCollectionSearchAnchorRequest(
                        "stranden",
                        PhotoSearchModes.Caption,
                        AnchorLimit: 1)));
            Assert.Null(unscoped.SearchAnchor?.SmartCollectionId);
            CreativeCollectionPreviewResponse unscopedFirst = await PreviewAsync(client, unscoped.Id);
            CreativeCollectionPreviewResponse unscopedSecond = await PreviewAsync(client, unscoped.Id);
            Assert.Null(unscopedFirst.SearchAnchor?.ScopeCollectionId);
            CreativeCollectionSearchAnchorHitResponse topHit =
                Assert.Single(unscopedFirst.SearchAnchors ?? []);
            Assert.Equal(1, topHit.Rank);
            Assert.Equal(1, unscopedFirst.DirectAnchorCount);
            Assert.Equal(
                topHit.RevisionId,
                Assert.Single(
                    unscopedFirst.Candidates,
                    candidate => candidate.Kind == CreativeCollectionCandidateKinds.DirectAnchor).RevisionId);
            Assert.Equal(
                unscopedFirst.SearchAnchors!.Select(hit => hit.RevisionId),
                unscopedSecond.SearchAnchors!.Select(hit => hit.RevisionId));

            // A snapshot is a one-time materialization (nothing is stored server-side). After the evidence changes,
            // the recipe is unchanged and only new materializations follow the new evidence.
            using HttpResponseMessage snapshotResponse = await client.PostAsync(
                $"/api/creative-collections/{scoped.Id}/slideshow-snapshot",
                content: null);
            snapshotResponse.EnsureSuccessStatusCode();
            SmartCollectionSlideshowSnapshotResponse snapshot =
                await snapshotResponse.Content.ReadFromJsonAsync<SmartCollectionSlideshowSnapshotResponse>()
                ?? throw new InvalidOperationException();
            string[] snapshotItems = snapshot.Items.Select(item => item.RevisionId).ToArray();
            Assert.Equal(
                scopedPreview.SelectedCandidates.Select(candidate => candidate.RevisionId),
                snapshotItems);
            Assert.Contains(inScope.Id.ToString(), snapshotItems);

            await SaveCaptionAsync(
                captions,
                inScope.Id,
                "Barn som leker i skogen.",
                firstCaptionAt.AddHours(1));
            CreativeCollectionPreviewResponse afterChange = await PreviewAsync(client, scoped.Id);
            Assert.True(afterChange.NoAnchors);
            Assert.Empty(afterChange.SearchAnchors ?? []);

            CreativeCollectionRecipeResponse reopenedAfterChange =
                await client.GetFromJsonAsync<CreativeCollectionRecipeResponse>(
                    $"/api/creative-collections/{scoped.Id}")
                ?? throw new InvalidOperationException();
            Assert.Equal(reopened.SearchAnchor, reopenedAfterChange.SearchAnchor);
            Assert.Equal(reopened.UpdatedAtUtc, reopenedAfterChange.UpdatedAtUtc);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static async Task<CreativeCollectionRecipeResponse> CreateAsync(
        HttpClient client,
        CreativeCollectionRecipeRequest request)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/creative-collections", request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CreativeCollectionRecipeResponse>()
            ?? throw new InvalidOperationException();
    }

    private static async Task<CreativeCollectionPreviewResponse> PreviewAsync(HttpClient client, string id) =>
        await client.GetFromJsonAsync<CreativeCollectionPreviewResponse>($"/api/creative-collections/{id}/preview")
        ?? throw new InvalidOperationException();

    private static Task SaveCaptionAsync(
        PostgresPhotoCaptionRepository captions,
        AssetRevisionId revisionId,
        string content,
        DateTimeOffset generatedAtUtc) =>
        captions.SaveAsync(new PhotoGeneratedCaption(
            revisionId,
            PhotoCaptionLanguages.Swedish,
            "wi-0128-photo-caption-v1",
            "test-model",
            new string('a', 64),
            "prompt-sv-v1",
            "thumbnail-480x320",
            1024,
            content,
            [],
            1,
            generatedAtUtc));

    private static async Task SetTakenAtAsync(
        PostgresTestCatalogueDatabase database,
        AssetRevisionId revisionId,
        DateTime takenAtLocal)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO photo_capture_metadata (
                asset_revision_id, taken_at_local, utc_offset_minutes, latitude, longitude, extracted_at_utc)
            VALUES (@revision_id, @taken_at_local, NULL, NULL, NULL, @extracted_at_utc);
            """;
        command.Parameters.AddWithValue("revision_id", revisionId.Value);
        command.Parameters.AddWithValue("taken_at_local", DateTime.SpecifyKind(takenAtLocal, DateTimeKind.Unspecified));
        command.Parameters.AddWithValue("extracted_at_utc", DateTimeOffset.UtcNow);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<CatalogueAssetRevision> CreateRevisionAsync(
        PostgresAssetCatalogueRepository catalogue,
        string root,
        string sourceKey,
        char hashCharacter)
    {
        string sourceRoot = Path.Combine(root, Path.GetFileNameWithoutExtension(sourceKey));
        Directory.CreateDirectory(sourceRoot);
        DateTimeOffset now = new(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);
        SourceId sourceId = SourceId.New();
        AssetId assetId = AssetId.New();
        return await catalogue.SaveRevisionAsync(
            new CatalogueSource(sourceId, "local-folder", sourceRoot, now),
            new CatalogueAsset(assetId, sourceId, sourceKey, now),
            new CatalogueAssetRevision(
                AssetRevisionId.New(),
                assetId,
                new Sha256Digest(new string(hashCharacter, 64)),
                100,
                now,
                "image/jpeg",
                100,
                100));
    }

    private sealed class SearchCreativeApiFactory(string databasePath)
        : WebApplicationFactory<PhotoIdentity.Api.Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseSetting(
                "PhotoIdentity:Postgres:ConnectionString",
                PostgresTestCatalogueDatabase.GetConnectionString(databasePath));
    }
}
