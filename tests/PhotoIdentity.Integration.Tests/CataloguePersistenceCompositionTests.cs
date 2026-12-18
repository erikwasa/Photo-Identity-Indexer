using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PhotoIdentity.Api;
using PhotoIdentity.Captioning;
using PhotoIdentity.Catalog;
using PhotoIdentity.Collections;
using PhotoIdentity.Core;
using PhotoIdentity.Faces;
using PhotoIdentity.Persistence.Postgres;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class CataloguePersistenceCompositionTests
{
    [Fact]
    public void Runtime_pooling_preserves_configured_capacity_and_other_connection_settings()
    {
        Npgsql.NpgsqlConnectionStringBuilder result = new(CataloguePersistenceComposition.RuntimeConnectionString(
            "Host=example.test;Database=catalogue;Username=operator;Pooling=false;Maximum Pool Size=12;Timeout=7;Command Timeout=31"));
        Assert.True(result.Pooling);
        Assert.Equal(12, result.MaxPoolSize);
        Assert.Equal(7, result.Timeout);
        Assert.Equal(31, result.CommandTimeout);
        Assert.Equal("example.test", result.Host);
        Assert.Equal("catalogue", result.Database);
        Assert.Equal("operator", result.Username);
    }

    [Fact]
    public async Task PostgreSQL_composition_binds_authoritative_domains_without_SQLite_catalogue()
    {
        ServiceCollection services = new();
        services.AddSingleton(TimeProvider.System);
        PostgresCatalogueDatabase database = CataloguePersistenceComposition.AddPostgres(
            services,
            "Host=localhost;Database=photo_identity_composition_test");

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(PostgresTestCatalogueDatabase));

        Assembly[] domainAssemblies =
        [
            typeof(Sha256Digest).Assembly,
            typeof(ICatalogueStoreInitializer).Assembly,
            typeof(IReviewFaceRepository).Assembly,
            typeof(ISmartCollectionRepository).Assembly,
            typeof(IPhotoCaptionRepository).Assembly,
        ];
        Type[] registeredContracts = services
            .Select(descriptor => descriptor.ServiceType)
            .Where(serviceType => serviceType.IsInterface)
            .Distinct()
            .ToArray();
        Assert.All(registeredContracts, contract => Assert.Contains(contract.Assembly, domainAssemblies));
        Type[] authoritativeContracts = registeredContracts
            .Where(contract => domainAssemblies.Contains(contract.Assembly))
            .ToArray();
        Assert.True(authoritativeContracts.Length >= 60, $"Expected at least 60 domain contracts, found {authoritativeContracts.Length}.");

        Assembly[] testAssemblies =
        [
            typeof(PostgresTestCatalogueDatabase).Assembly,
            typeof(CataloguePersistenceCompositionTests).Assembly,
        ];
        await using ServiceProvider provider = services.BuildServiceProvider();
        foreach (Type contract in authoritativeContracts)
        {
            object resolved = provider.GetRequiredService(contract);
            Assert.DoesNotContain(resolved.GetType().Assembly, testAssemblies);
        }

        Assert.Same(database, provider.GetRequiredService<PostgresCatalogueDatabase>());
        Assert.Same(database, provider.GetRequiredService<ICatalogueStoreInitializer>());

        Assert.IsType<PostgresReviewQueryRepository>(provider.GetRequiredService<PostgresReviewQueryRepository>());
        Assert.IsType<ExclusionAwareReviewFaceRepository>(provider.GetRequiredService<IReviewFaceRepository>());
        Assert.IsType<PostgresReviewActionRepository>(provider.GetRequiredService<PostgresReviewActionRepository>());
        Assert.IsType<ExclusionAwareReviewActionRepository>(provider.GetRequiredService<IReviewActionRepository>());
        Assert.IsType<PostgresSourceCopyExclusionRepository>(provider.GetRequiredService<ISourceCopyExclusionRepository>());
        Assert.IsType<PostgresIdentityMatchModelRepository>(provider.GetRequiredService<IIdentityMatchModelRepository>());
        Assert.IsType<PostgresIdentityMatchRegenerationRepository>(provider.GetRequiredService<IIdentityMatchRegenerationRepository>());
        Assert.IsType<PostgresIdentityMatchRegenerationScorer>(provider.GetRequiredService<IIdentityMatchRegenerationScorer>());
        Assert.IsType<PostgresPersonPresentationRepository>(provider.GetRequiredService<IPersonFeaturedFaceRepository>());
        Assert.IsType<ExclusionAwareCollectionQueryRepository>(provider.GetRequiredService<ICollectionQueryRepository>());
        Assert.IsType<ExclusionAwareSmartCollectionQueryRepository>(provider.GetRequiredService<ISmartCollectionQueryRepository>());
        Assert.IsType<PostgresPhotoMetadataInspectionRepository>(provider.GetRequiredService<IPhotoMetadataInspectionRepository>());
        Assert.IsType<PostgresPhotoCaptureDateRepository>(provider.GetRequiredService<IPhotoCaptureDateRepository>());
        Assert.IsType<PostgresPhotoPlaceRepository>(provider.GetRequiredService<IPhotoPlaceRepository>());
        Assert.IsType<PostgresDetectorEvaluationCatalogueRepository>(provider.GetRequiredService<IDetectorEvaluationCatalogueRepository>());
        Assert.IsType<PostgresAssetRevisionLookupRepository>(provider.GetRequiredService<IAssetRevisionLookupRepository>());
        Assert.IsType<PostgresProcessingRepository>(provider.GetRequiredService<PostgresProcessingRepository>());
        Assert.IsType<ExclusionAwareProcessingExecutionRepository>(provider.GetRequiredService<IProcessingExecutionRepository>());
        Assert.IsType<PostgresFaceInspectionRepository>(provider.GetRequiredService<IFaceInspectionRepository>());
        Assert.IsType<PostgresArchiveCoverageRepository>(provider.GetRequiredService<IArchiveCoverageRepository>());
        Assert.IsType<PostgresFaceReviewDerivativeRepository>(provider.GetRequiredService<IFaceReviewDerivativeRepository>());
        Assert.IsType<PostgresArchiveAdvancementControlRepository>(provider.GetRequiredService<IArchiveAdvancementControlRepository>());
    }

    [Fact]
    public void Runtime_configuration_requires_PostgreSQL_connection_string()
    {
        ConfigurationManager configuration = new();
        InvalidOperationException missing = Assert.Throws<InvalidOperationException>(
            () => CataloguePersistenceComposition.GetRequiredPostgresConnectionString(configuration));
        Assert.Contains("PostgreSQL is the only supported runtime catalogue", missing.Message);

        configuration["PhotoIdentity:Postgres:ConnectionString"] = " Host=localhost;Database=photo_identity ";
        Assert.Equal(
            " Host=localhost;Database=photo_identity ",
            CataloguePersistenceComposition.GetRequiredPostgresConnectionString(configuration));
    }
}
