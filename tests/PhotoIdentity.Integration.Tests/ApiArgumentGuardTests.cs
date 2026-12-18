using System.Reflection;
using PhotoIdentity.Api;
using PhotoIdentity.Core.Sources;
using Xunit;

namespace PhotoIdentity.Integration.Tests;

// Pins the argument guards rewritten for CA1512 (#943): same exception type
// and parameter name, and the boundary values still pass.
public sealed class ApiArgumentGuardTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Lease_registry_rejects_non_positive_lease_duration(int seconds)
    {
        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new SlideshowOriginalLeaseRegistry(TimeProvider.System, TimeSpan.FromSeconds(seconds)));

        Assert.Equal("leaseDuration", exception.ParamName);
    }

    [Fact]
    public void Lease_registry_accepts_smallest_positive_lease_duration()
    {
        _ = new SlideshowOriginalLeaseRegistry(TimeProvider.System, TimeSpan.FromTicks(1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Source_copy_purge_rejects_non_positive_maximum_attempts(int maximumAttempts)
    {
        SourceCopyPurgeService service = new(
            UnusedProxy.Create<ISourceCopyExclusionRepository>(),
            UnusedProxy.Create<ISourceCopyPurgeRepository>(),
            new SourceCopyPurgeRoots("analysis", null, "detector"),
            UnusedProxy.Create<ISourceCopyPurgeFileSystem>(),
            TimeProvider.System);

        ArgumentOutOfRangeException exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => service.RunEligibleAsync(maximumAttempts));

        Assert.Equal("maximumAttempts", exception.ParamName);
    }

    public class UnusedProxy : DispatchProxy
    {
        public static T Create<T>() where T : class => Create<T, UnusedProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"{targetMethod?.Name} must not be called before the argument guard.");
    }
}
