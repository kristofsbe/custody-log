using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Domain.Dependencies;
using ArchUnitNET.Fluent;
using ArchUnitNET.Fluent.Syntax.Elements.Types;
using ArchUnitNET.Loader;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace CustodyLog.Architecture.Tests;

/// <summary>
/// The rules for CustodyLog.Core: an allowlist (only System* and CustodyLog.Core*), a deny list of
/// framework, database, cloud and HTTP namespaces (reported by name), and no file-system access.
/// </summary>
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

    /// <summary>File-system types core must not touch. In-memory streams stay allowed.</summary>
    public static readonly IReadOnlyList<System.Type> FileSystemTypes =
    [
        typeof(File),
        typeof(FileInfo),
        typeof(Directory),
        typeof(DirectoryInfo),
        typeof(FileSystemInfo),
        typeof(FileStream),
        typeof(FileStreamOptions),
        typeof(FileSystemWatcher),
        typeof(DriveInfo),
        typeof(Path),
        typeof(RandomAccess),
    ];

    /// <summary>Types whose constructors open a file when given a path (a string first parameter).</summary>
    public static readonly IReadOnlyList<System.Type> PathConstructorTypes =
    [
        typeof(StreamReader),
        typeof(StreamWriter),
    ];

    /// <summary>Namespaces core may depend on: System, System.*, CustodyLog.Core, CustodyLog.Core.*.</summary>
    public const string AllowedNamespacePattern = @"^(System|CustodyLog\.Core)(\..+)?$";

    private static readonly string ForbiddenPattern =
        "^(" + string.Join("|", ForbiddenNamespaces.Select(Regex.Escape)) + @")(\..+)?$";

    private static readonly string FileSystemPattern =
        "^(" + string.Join("|", FileSystemTypes.Select(t => Regex.Escape(t.FullName!))) + ")$";

    public static ArchUnitNET.Domain.Architecture Load(System.Reflection.Assembly assembly) =>
        new ArchLoader().LoadAssemblies(assembly).Build();

    /// <summary>Deny list over every type of the loaded architecture.</summary>
    public static IArchRule RuleForAllTypes() => Deny(Types().Should());

    /// <summary>Deny list restricted to one type (used for canaries).</summary>
    public static IArchRule RuleFor(System.Type type) => Deny(Types().That().Are(type).Should());

    /// <summary>Allowlist over every type the C# compiler did not generate.</summary>
    public static IArchRule AllowlistForAllTypes() => Allow(Types().Should());

    /// <summary>Allowlist restricted to one type (used for canaries).</summary>
    public static IArchRule AllowlistFor(System.Type type) =>
        Allow(Types().That().Are(type).Should());

    /// <summary>File-system ban over every type of the loaded architecture.</summary>
    public static IArchRule FileSystemRuleForAllTypes() => NoFileSystem(Types().Should());

    /// <summary>File-system ban restricted to one type (used for canaries).</summary>
    public static IArchRule FileSystemRuleFor(System.Type type) =>
        NoFileSystem(Types().That().Are(type).Should());

    /// <summary>
    /// Calls to a StreamReader/StreamWriter constructor that takes a path. ArchUnitNET rules work on
    /// types, so this reads the call dependencies directly.
    /// </summary>
    public static IReadOnlyList<string> PathConstructorCalls(
        ArchUnitNET.Domain.Architecture architecture,
        System.Type? only = null
    ) =>
        [
            .. architecture
                .Types.Where(t => only is null || t.FullName == only.FullName)
                .SelectMany(t => t.Dependencies.OfType<MethodCallDependency>())
                .Where(d =>
                    d.TargetMember is MethodMember ctor
                    && ctor.MethodForm == MethodForm.Constructor
                    && PathConstructorTypes.Any(p => p.FullName == ctor.DeclaringType.FullName)
                    && ctor.Parameters.FirstOrDefault()?.FullName == "System.String"
                )
                .Select(d => $"{d.Origin.FullName} calls {d.TargetMember.FullName}")
                .Distinct(StringComparer.Ordinal),
        ];

    private static TypesShouldConjunctionWithDescription Deny(TypesShould should) =>
        should
            .NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching(ForbiddenPattern)
            .Because("core is pure domain code; I/O belongs in adapters/ and app/");

    private static TypesShouldConjunctionWithDescription Allow(TypesShould should) =>
        should
            // Not OnlyDependOnTypesThat(): it ignores types outside the loaded assemblies.
            .NotDependOnAnyTypesThat()
            .DoNotResideInNamespaceMatching(AllowedNamespacePattern)
            .Because("core may only use the base class library and its own types");

    private static TypesShouldConjunctionWithDescription NoFileSystem(TypesShould should) =>
        should
            .NotDependOnAnyTypesThat()
            .HaveFullNameMatching(FileSystemPattern)
            .Because("core never touches the file system; adapters read and write files");
}
