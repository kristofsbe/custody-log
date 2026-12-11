using System.Diagnostics;
using CustodyLog.Core;
using CustodyLog.Core.Handovers;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace CustodyLog.Api;

/// <summary>Problem type URNs (contracts/openapi.yaml). Clients branch on these, never on the title.</summary>
internal static class ProblemTypes
{
    private const string Prefix = "urn:custody-log:problem:";

    public const string Validation = Prefix + "validation";
    public const string NotFound = Prefix + "not-found";
    public const string Forbidden = Prefix + "forbidden";
    public const string NotHolder = Prefix + "not-holder";
    public const string NotEligible = Prefix + "not-eligible";
    public const string ActiveRequestExists = Prefix + "active-request-exists";
    public const string AlreadyResolved = Prefix + "already-resolved";
    public const string RequestOverdue = Prefix + "request-overdue";

    /// <summary>Every type the API can return.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Validation,
        NotFound,
        Forbidden,
        NotHolder,
        NotEligible,
        ActiveRequestExists,
        AlreadyResolved,
        RequestOverdue,
    ];
}

/// <summary>RFC 9457 problem results with the contract's types and extension members.</summary>
internal static class Problems
{
    public static ValidationProblem Validation(string field, string message) =>
        TypedResults.ValidationProblem(
            new Dictionary<string, string[]>(StringComparer.Ordinal) { [field] = [message] },
            title: "One or more validation errors occurred.",
            type: ProblemTypes.Validation
        );

    public static ProblemHttpResult NotFound() =>
        Problem(ProblemTypes.NotFound, "Not found", StatusCodes.Status404NotFound);

    public static ProblemHttpResult Forbidden() =>
        Problem(
            ProblemTypes.Forbidden,
            "Forbidden",
            StatusCodes.Status403Forbidden,
            detail: "Requires role auditor."
        );

    public static ProblemHttpResult NotHolder() =>
        Problem(
            ProblemTypes.NotHolder,
            "Caller is not the current holder",
            StatusCodes.Status403Forbidden
        );

    public static ProblemHttpResult NotEligible() =>
        Problem(
            ProblemTypes.NotEligible,
            "Caller may not resolve this handover",
            StatusCodes.Status403Forbidden
        );

    public static ProblemHttpResult ActiveRequestExists(Guid activeHandoverId) =>
        Problem(
            ProblemTypes.ActiveRequestExists,
            "Item already has a pending handover request",
            StatusCodes.Status409Conflict,
            extension: ("activeHandoverId", activeHandoverId)
        );

    public static ProblemHttpResult AlreadyResolved(HandoverStatus resolution) =>
        Problem(
            ProblemTypes.AlreadyResolved,
            "Handover already resolved",
            StatusCodes.Status409Conflict,
            extension: ("resolution", Wire.Status(resolution))
        );

    public static ProblemHttpResult RequestOverdue(Timestamp expiresAt) =>
        Problem(
            ProblemTypes.RequestOverdue,
            "Handover request is overdue",
            StatusCodes.Status409Conflict,
            extension: ("expiresAt", expiresAt.ToString())
        );

    /// <summary>Adds <c>traceId</c> (W3C trace id of the request) to every problem.</summary>
    public static void AddTraceId(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var traceId =
            Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
        context.ProblemDetails.Extensions["traceId"] = traceId;
    }

    private static ProblemHttpResult Problem(
        string type,
        string title,
        int status,
        string? detail = null,
        (string Name, object Value)? extension = null
    )
    {
        var problem = new ProblemDetails
        {
            Type = type,
            Title = title,
            Status = status,
            Detail = detail,
        };
        if (extension is { } member)
        {
            problem.Extensions[member.Name] = member.Value;
        }

        return TypedResults.Problem(problem);
    }
}
