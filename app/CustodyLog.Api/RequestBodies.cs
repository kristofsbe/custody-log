using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CustodyLog.Core.Handovers;

namespace CustodyLog.Api;

/// <summary>A field error: the JSON path of the field and the message.</summary>
internal sealed record FieldError(string Field, string Message);

/// <summary>
/// Strict request body parsing (the contract's <c>additionalProperties: false</c>): unknown or duplicate
/// members, wrong JSON types and malformed JSON are validation errors, reported per field. Value rules
/// that belong to the domain (target id pattern, <c>expiresInSeconds</c> range, request to oneself) are
/// checked by core, not here.
/// </summary>
internal static partial class RequestBodies
{
    private const int MaxDescriptionCodePoints = 200;
    private const int MaxCaseRefLength = 50;
    private const string BodyField = "body";

    private static readonly JsonDocumentOptions Options = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 8,
    };

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );

    public static async Task<(RegisterItemRequest? Body, FieldError? Error)> ReadRegisterItemAsync(
        HttpRequest request,
        CancellationToken cancellationToken
    )
    {
        using var document = await ParseAsync(request, cancellationToken);
        if (document is null)
        {
            return (null, new FieldError(BodyField, "Must be a JSON object."));
        }

        var root = document.RootElement;
        if (CheckObject(root, "", ["description", "caseRef"]) is { } shapeError)
        {
            return (null, shapeError);
        }

        if (!TryString(root, "description", out var description, out var error))
        {
            return (null, error);
        }

        if (!IsValidUnicode(description))
        {
            return (null, new FieldError("description", "Must be valid Unicode."));
        }

        var codePoints = description.EnumerateRunes().Count();
        if (codePoints is < 1 or > MaxDescriptionCodePoints)
        {
            return (
                null,
                new FieldError("description", "Must be 1 to 200 Unicode code points long.")
            );
        }

        if (!TryString(root, "caseRef", out var caseRef, out error))
        {
            return (null, error);
        }

        if (caseRef.Length > MaxCaseRefLength || !CaseRefPattern().IsMatch(caseRef))
        {
            return (
                null,
                new FieldError("caseRef", "Must match ^[A-Z0-9-]+$ and be at most 50 characters.")
            );
        }

        return (new RegisterItemRequest(description, caseRef), null);
    }

    public static async Task<(
        RequestHandoverRequest? Body,
        FieldError? Error
    )> ReadRequestHandoverAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var document = await ParseAsync(request, cancellationToken);
        if (document is null)
        {
            return (null, new FieldError(BodyField, "Must be a JSON object."));
        }

        var root = document.RootElement;
        if (CheckObject(root, "", ["to", "expiresInSeconds"]) is { } shapeError)
        {
            return (null, shapeError);
        }

        if (!root.TryGetProperty("to", out var to))
        {
            return (null, new FieldError("to", "Required."));
        }

        if (CheckObject(to, "to.", ["kind", "id"]) is { } toError)
        {
            return (
                null,
                toError with
                {
                    Field = toError.Field.Length == 0 ? "to" : toError.Field,
                }
            );
        }

        if (!TryString(to, "kind", out var kind, out var error, "to."))
        {
            return (null, error);
        }

        if (!HandoverTargetKinds.TryParse(kind, out _))
        {
            return (null, new FieldError("to.kind", "Must be person or unit."));
        }

        if (!TryString(to, "id", out var id, out error, "to."))
        {
            return (null, error);
        }

        int? expiresInSeconds = null;
        if (root.TryGetProperty("expiresInSeconds", out var seconds))
        {
            if (seconds.ValueKind != JsonValueKind.Number || !seconds.TryGetInt32(out var value))
            {
                return (null, new FieldError("expiresInSeconds", "Must be an integer."));
            }

            expiresInSeconds = value;
        }

        return (
            new RequestHandoverRequest(new HandoverTargetDto(kind, id), expiresInSeconds),
            null
        );
    }

    private static async Task<JsonDocument?> ParseAsync(
        HttpRequest request,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await JsonDocument.ParseAsync(request.Body, Options, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The element is an object with only the allowed members (each at most once).</summary>
    private static FieldError? CheckObject(
        JsonElement element,
        string prefix,
        IReadOnlyCollection<string> allowed
    )
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new FieldError(
                prefix.Length == 0 ? BodyField : prefix.TrimEnd('.'),
                "Must be a JSON object."
            );
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                return new FieldError(prefix + property.Name, "Unknown member.");
            }
        }

        return null;
    }

    private static bool TryString(
        JsonElement element,
        string name,
        [NotNullWhen(true)] out string? value,
        [NotNullWhen(false)] out FieldError? error,
        string prefix = ""
    )
    {
        value = null;
        error = null;
        if (!element.TryGetProperty(name, out var property))
        {
            error = new FieldError(prefix + name, "Required.");
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            error = new FieldError(prefix + name, "Must be a string.");
            return false;
        }

        try
        {
            value = property.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            // A lone surrogate escape (for example "\ud800") cannot become a .NET string.
            error = new FieldError(prefix + name, "Must be valid Unicode.");
            return false;
        }
    }

    private static bool IsValidUnicode(string text)
    {
        try
        {
            _ = StrictUtf8.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\A[A-Z0-9-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex CaseRefPattern();
}
