using System.Globalization;
using System.Security.Claims;
using CustodyLog.Adapters.Sql.Queries;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CustodyLog.Api.Endpoints;

/// <summary><c>/ledger</c>: read access to the global ledger, auditors only.</summary>
internal static class LedgerEndpoints
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public static void MapLedgerEndpoints(this IEndpointRouteBuilder app)
    {
        var ledger = app.MapGroup("/ledger").WithTags("ledger");

        ledger
            .MapGet("/", ListAsync)
            .WithName("listLedgerEntries")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        ledger
            .MapGet("/head", GetHeadAsync)
            .WithName("getLedgerHead")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static async Task<
        Results<Ok<LedgerPageDto>, ValidationProblem, ProblemHttpResult>
    > ListAsync(
        string? afterSeq,
        string? limit,
        ClaimsPrincipal user,
        CustodyQueries queries,
        CancellationToken cancellationToken
    )
    {
        if (!user.IsAuditor())
        {
            return Problems.Forbidden();
        }

        long after = 0;
        if (
            afterSeq is not null
            && (
                !long.TryParse(afterSeq, NumberStyles.None, CultureInfo.InvariantCulture, out after)
            )
        )
        {
            return Problems.Validation("afterSeq", "Must be an integer of at least 0.");
        }

        var take = DefaultLimit;
        if (
            limit is not null
            && (
                !int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out take)
                || take is < 1 or > MaxLimit
            )
        )
        {
            return Problems.Validation("limit", "Must be an integer from 1 to 1000.");
        }

        var page = await queries.GetLedgerPageAsync(after, take, cancellationToken);
        return TypedResults.Ok(
            new LedgerPageDto(
                [.. page.Entries.Select(Wire.Entry)],
                page.HasMore ? page.Entries[^1].Seq : null
            )
        );
    }

    private static async Task<Results<Ok<LedgerHeadDto>, ProblemHttpResult>> GetHeadAsync(
        ClaimsPrincipal user,
        CustodyQueries queries,
        CancellationToken cancellationToken
    )
    {
        if (!user.IsAuditor())
        {
            return Problems.Forbidden();
        }

        var head = await queries.GetHeadAsync(cancellationToken);
        return TypedResults.Ok(
            new LedgerHeadDto(head.Seq, Convert.ToHexStringLower(head.EntryHash.AsSpan()))
        );
    }
}
