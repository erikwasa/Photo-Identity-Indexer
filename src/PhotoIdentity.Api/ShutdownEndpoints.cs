namespace PhotoIdentity.Api;

/// <summary>
/// Lets the launcher (<c>Start-PhotoIdentity.ps1 -Stop</c>) ask the windowless
/// server to shut down gracefully so hosted services stop and logs flush.
/// </summary>
public static class ShutdownEndpoints
{
    public static IEndpointRouteBuilder MapShutdownEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/shutdown", RequestShutdown);
        return endpoints;
    }

    private static IResult RequestShutdown(HttpContext context, IHostApplicationLifetime lifetime)
    {
        // Both sockets must be loopback, so a request that arrives through the
        // optional trusted-LAN HTTPS listener is refused regardless of headers.
        if (!VideoProcessingEndpoints.IsDirectLoopback(
                context.Connection.RemoteIpAddress,
                context.Connection.LocalIpAddress))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        lifetime.StopApplication();
        return Results.Accepted();
    }
}
