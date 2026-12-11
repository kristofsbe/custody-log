using System.Security.Claims;
using CustodyLog.Adapters.Sql.Commands;
using CustodyLog.Adapters.Sql.Queries;
using CustodyLog.Core.Handovers;
using CustodyLog.ServiceDefaults;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CustodyLog.Api.Endpoints;

/// <summary><c>/handovers</c>: read, accept, decline.</summary>
internal static class HandoverEndpoints
{
    public static void MapHandoverEndpoints(this IEndpointRouteBuilder app)
    {
        var handovers = app.MapGroup("/handovers").WithTags("handovers");

        handovers
            .MapGet("/{handoverId:guid}", GetHandoverAsync)
            .WithName("getHandover")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        handovers
            .MapPost("/{handoverId:guid}/accept", AcceptAsync)
            .WithName("acceptHandover")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        handovers
            .MapPost("/{handoverId:guid}/decline", DeclineAsync)
            .WithName("declineHandover")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Results<Ok<HandoverDto>, ProblemHttpResult>> GetHandoverAsync(
        Guid handoverId,
        CustodyQueries queries,
        CancellationToken cancellationToken
    ) =>
        await queries.GetHandoverAsync(handoverId, cancellationToken) is { } row
            ? TypedResults.Ok(Wire.Handover(row))
            : Problems.NotFound();

    private static async Task<Results<Ok<HandoverDto>, ProblemHttpResult>> AcceptAsync(
        Guid handoverId,
        ClaimsPrincipal user,
        CustodyCommands commands,
        CancellationToken cancellationToken
    )
    {
        using var activity = CustodyTelemetry.Source.StartActivity("handover.accept");
        activity?.SetTag("custody.handover_id", handoverId);
        var result = await commands.AcceptHandoverAsync(
            user.GetCaller(),
            handoverId,
            cancellationToken
        );
        activity?.SetTag("custody.outcome", result.Decision?.GetType().Name ?? "NotFound");
        return ToResult(result);
    }

    private static async Task<Results<Ok<HandoverDto>, ProblemHttpResult>> DeclineAsync(
        Guid handoverId,
        ClaimsPrincipal user,
        CustodyCommands commands,
        CancellationToken cancellationToken
    ) =>
        ToResult(
            await commands.DeclineHandoverAsync(user.GetCaller(), handoverId, cancellationToken)
        );

    private static Results<Ok<HandoverDto>, ProblemHttpResult> ToResult(ResolveResult result) =>
        result.Decision switch
        {
            null => Problems.NotFound(),
            ResolveGranted => TypedResults.Ok(Wire.Handover(result.Handover!)),
            ResolveNotEligible => Problems.NotEligible(),
            ResolveAlreadyResolved resolved => Problems.AlreadyResolved(resolved.Resolution),
            ResolveOverdue overdue => Problems.RequestOverdue(overdue.ExpiresAt),
            _ => throw new InvalidOperationException("Unknown resolve decision."),
        };
}
