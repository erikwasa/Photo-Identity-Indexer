using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class ShutdownEndpointTests
{
    [Fact]
    public async Task Shutdown_is_refused_without_direct_loopback_sockets_and_leaves_the_app_running()
    {
        // TestServer requests carry no socket addresses, so they are not direct
        // loopback. The loopback/LAN address matrix itself is covered by
        // Retention_preview_and_apply_can_only_use_direct_loopback_sockets.
        await using PhotoIdentityApiTestFactory factory = new("shutdown-endpoint");
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsync("/api/shutdown", content: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        IHostApplicationLifetime lifetime = factory.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        using HttpResponseMessage health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }
}
