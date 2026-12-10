using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Fluent.Syntax.Elements.Types;
using ArchUnitNET.Loader;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace CustodyLog.Architecture.Tests;

/// <summary>The rule: CustodyLog.Core must not depend on framework, database, cloud or HTTP code.</summary>
internal static class CoreBoundary
{
    /// <summary>Forbidden namespaces; each also covers its child namespaces.</summary>
    public static readonly IReadOnlyList<string> ForbiddenNamespaces =
    [
        "Microsoft.EntityFrameworkCore",
        "Azure",
        "Microsoft.AspNetCore",
        "Microsoft.Extensions.Hosting",
        "System.Net.Http",
        "Microsoft.Data.SqlClient",
    ];

    private static readonly string ForbiddenPattern =
        "^(" + string.Join("|", ForbiddenNamespaces.Select(Regex.Escape)) + @")(\..+)?$";

    public static ArchUnitNET.Domain.Architecture Load(System.Reflection.Assembly assembly) =>
        new ArchLoader().LoadAssemblies(assembly).Build();

    /// <summary>The rule over every type of the loaded architecture.</summary>
    public static IArchRule RuleForAllTypes() => Apply(Types().Should());

    /// <summary>The same rule restricted to one type (used for canaries).</summary>
    public static IArchRule RuleFor(System.Type type) => Apply(Types().That().Are(type).Should());

    private static TypesShouldConjunctionWithDescription Apply(TypesShould should) =>
        should
            .NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching(ForbiddenPattern)
            .Because("core is pure domain code; I/O belongs in adapters/ and app/");
}
