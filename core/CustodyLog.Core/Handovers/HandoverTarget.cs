using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace CustodyLog.Core.Handovers;

/// <summary>Who a handover is addressed to.</summary>
public enum HandoverTargetKind
{
    /// <summary>A person, matched against the caller's <c>sub</c>.</summary>
    Person = 0,

    /// <summary>A unit, matched against the caller's <c>unit</c> claims.</summary>
    Unit = 1,
}

/// <summary>The receiver of a handover request.</summary>
public sealed record HandoverTarget(HandoverTargetKind Kind, string Id)
{
    /// <summary>A request to a person.</summary>
    public static HandoverTarget Person(string personId) =>
        new(HandoverTargetKind.Person, personId);

    /// <summary>A request to a unit.</summary>
    public static HandoverTarget Unit(string unitId) => new(HandoverTargetKind.Unit, unitId);
}

/// <summary>Wire names of <see cref="HandoverTargetKind"/> and the id pattern for persons and units.</summary>
public static partial class HandoverTargetKinds
{
    /// <summary><c>person</c> or <c>unit</c>, as in the <c>toKind</c> payload value and the API.</summary>
    public static string WireName(this HandoverTargetKind kind) =>
        kind switch
        {
            HandoverTargetKind.Person => "person",
            HandoverTargetKind.Unit => "unit",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a target kind."),
        };

    /// <summary>Parses <c>person</c> or <c>unit</c> (case-sensitive).</summary>
    public static bool TryParse([NotNullWhen(true)] string? name, out HandoverTargetKind kind)
    {
        switch (name)
        {
            case "person":
                kind = HandoverTargetKind.Person;
                return true;
            case "unit":
                kind = HandoverTargetKind.Unit;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>
    /// Person and unit ids: <c>^[A-Za-z0-9][A-Za-z0-9._@-]{0,127}$</c>. No <c>:</c>, which is reserved for
    /// system actors such as <c>system:expiry</c>.
    /// </summary>
    public static bool IsValidId([NotNullWhen(true)] string? id) =>
        id is not null && IdPattern().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._@-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
