using System.Security.Claims;
using CustodyLog.Adapters.Sql.Commands;
using CustodyLog.Adapters.Sql.Queries;
using CustodyLog.Core.Handovers;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CustodyLog.Api.Endpoints;

/// <summary><c>/items</c>: register, read, history, and handover requests.</summary>
internal static class ItemEndpoints
{
    public static void MapItemEndpoints(this IEndpointRouteBuilder app)
    {
        var items = app.MapGroup("/items").WithTags("items");

        items
            .MapPost("/", RegisterItemAsync)
            .WithName("registerItem")
            .Accepts<RegisterItemRequest>("application/json")
            .Produces(StatusCodes.Status401Unauthorized);

        items
            .MapGet("/{itemId:guid}", GetItemAsync)
            .WithName("getItem")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        items
            .MapGet("/{itemId:guid}/history", GetItemHistoryAsync)
            .WithName("getItemHistory")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        items
            .MapPost("/{itemId:guid}/handovers", RequestHandoverAsync)
            .WithName("requestHandover")
            .WithTags("handovers")
            .Accepts<RequestHandoverRequest>("application/json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Results<Created<ItemDto>, ValidationProblem>> RegisterItemAsync(
        HttpRequest request,
        ClaimsPrincipal user,
        CustodyCommands commands,
        CustodyQueries queries,
        CancellationToken cancellationToken
    )
    {
        var (body, error) = await RequestBodies.ReadRegisterItemAsync(request, cancellationToken);
        if (body is null)
        {
            return Problems.Validation(error!.Field, error.Message);
        }

        var caller = user.GetCaller();
        var result = await commands.RegisterItemAsync(
            caller.PersonId,
            body.CaseRef,
            body.Description,
            cancellationToken
        );
        var view = await queries.GetItemAsync(result.Item.Id, cancellationToken);
        return TypedResults.Created($"/items/{result.Item.Id:D}", Wire.Item(view!));
    }

    private static async Task<Results<Ok<ItemDto>, ProblemHttpResult>> GetItemAsync(
        Guid itemId,
        CustodyQueries queries,
        CancellationToken cancellationToken
    ) =>
        await queries.GetItemAsync(itemId, cancellationToken) is { } view
            ? TypedResults.Ok(Wire.Item(view))
            : Problems.NotFound();

    private static async Task<Results<Ok<ItemHistoryDto>, ProblemHttpResult>> GetItemHistoryAsync(
        Guid itemId,
        CustodyQueries queries,
        CancellationToken cancellationToken
    ) =>
        await queries.GetItemHistoryAsync(itemId, cancellationToken) is { } view
            ? TypedResults.Ok(Wire.History(view))
            : Problems.NotFound();

    private static async Task<
        Results<Created<HandoverDto>, ValidationProblem, ProblemHttpResult>
    > RequestHandoverAsync(
        Guid itemId,
        HttpRequest request,
        ClaimsPrincipal user,
        CustodyCommands commands,
        CancellationToken cancellationToken
    )
    {
        var (body, error) = await RequestBodies.ReadRequestHandoverAsync(
            request,
            cancellationToken
        );
        if (body is null)
        {
            return Problems.Validation(error!.Field, error.Message);
        }

        _ = HandoverTargetKinds.TryParse(body.To.Kind, out var kind);
        var result = await commands.RequestHandoverAsync(
            user.GetCaller().PersonId,
            itemId,
            new HandoverTarget(kind, body.To.Id),
            body.ExpiresInSeconds,
            cancellationToken
        );
        return result.Decision switch
        {
            null => Problems.NotFound(),
            RequestGranted => TypedResults.Created(
                $"/handovers/{result.Handover!.Id:D}",
                Wire.Handover(result.Handover)
            ),
            RequestInvalid invalid => Problems.Validation(invalid.Field, invalid.Message),
            RequestNotHolder => Problems.NotHolder(),
            RequestActiveExists active => Problems.ActiveRequestExists(active.ActiveHandoverId),
            _ => throw new InvalidOperationException("Unknown request decision."),
        };
    }
}
