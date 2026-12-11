using CustodyLog.Adapters.Sql;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CustodyLog.Api.Endpoints;

/// <summary><c>/health</c>: liveness, no token needed. 503 when the database is unreachable.</summary>
internal static class HealthEndpoint
{
    public static void MapHealthEndpoint(this IEndpointRouteBuilder app) =>
        app.MapGet("/health", CheckAsync)
            .WithName("getHealth")
            .WithTags("health")
            .AllowAnonymous()
            .Produces<string>(StatusCodes.Status200OK, "text/plain")
            .Produces<string>(StatusCodes.Status503ServiceUnavailable, "text/plain");

    private static async Task<IResult> CheckAsync(
        HealthCheckService health,
        CancellationToken cancellationToken
    )
    {
        var report = await health.CheckHealthAsync(cancellationToken);
        var healthy = report.Status == HealthStatus.Healthy;
        return TypedResults.Text(
            healthy ? "Healthy" : "Unhealthy",
            "text/plain",
            statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable
        );
    }
}

/// <summary>The database answers a connection attempt with the app login.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Performance",
    "CA1812",
    Justification = "Created by the health check service."
)]
internal sealed class DatabaseHealthCheck(CustodyDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    ) =>
        await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy();
}
