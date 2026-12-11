using ArchUnitNET.xUnitV3;
using CustodyLog.Canary.CoreBoundary;
using CustodyLog.Core;

namespace CustodyLog.Architecture.Tests;

public sealed class CoreBoundaryTests
{
    private static readonly ArchUnitNET.Domain.Architecture Core = CoreBoundary.Load(
        typeof(Hex).Assembly
    );

    private static readonly ArchUnitNET.Domain.Architecture Canary = CoreBoundary.Load(
        typeof(UsesCloudMessaging).Assembly
    );

    /// <summary>Forbidden namespace and the canary type that depends on it.</summary>
    public static TheoryData<string, Type> Canaries =>
        new()
        {
            { "Microsoft.EntityFrameworkCore", typeof(UsesOrm) },
            { "Azure", typeof(UsesCloudMessaging) },
            { "Microsoft.AspNetCore", typeof(UsesWebFramework) },
            { "Microsoft.Extensions.Hosting", typeof(UsesHosting) },
            { "System.Net.Http", typeof(UsesHttpClient) },
            { "Microsoft.Data.SqlClient", typeof(UsesDatabaseClient) },
        };

    /// <summary>Canary types that depend on something outside System* and CustodyLog.Core*.</summary>
    public static TheoryData<Type> AllowlistCanaries =>
        [
            typeof(UsesLogging),
            typeof(UsesOrm),
            typeof(UsesCloudMessaging),
            typeof(UsesWebFramework),
            typeof(UsesHosting),
            typeof(UsesDatabaseClient),
        ];

    /// <summary>Banned file-system type and the canary type that uses it.</summary>
    public static TheoryData<Type, Type> FileSystemCanaries =>
        new()
        {
            { typeof(File), typeof(UsesFile) },
            { typeof(FileInfo), typeof(UsesFileInfo) },
            { typeof(Directory), typeof(UsesDirectory) },
            { typeof(DirectoryInfo), typeof(UsesDirectoryInfo) },
            { typeof(FileStream), typeof(UsesFileStreamType) },
            { typeof(Path), typeof(UsesPath) },
        };

    /// <summary>Canary types that open a file through a StreamReader/StreamWriter path constructor.</summary>
    public static TheoryData<Type> PathConstructorCanaries =>
        [typeof(UsesStreamReaderOnPath), typeof(UsesStreamWriterOnPath)];

    [Fact]
    public void CoreAssemblyIsActuallyLoaded() =>
        Assert.Contains(Core.Types, t => t.FullName == typeof(Hex).FullName);

    // Deny list: names the forbidden namespace in the failure message.

    [Fact]
    public void CoreHasNoForbiddenDependencies() => CoreBoundary.RuleForAllTypes().Check(Core);

    [Theory]
    [MemberData(nameof(Canaries))]
    public void RuleReportsCanary(string forbiddenNamespace, Type canary)
    {
        ArgumentNullException.ThrowIfNull(canary);
        var rule = CoreBoundary.RuleFor(canary);

        Assert.False(
            rule.HasNoViolations(Canary),
            $"{canary.Name} depends on {forbiddenNamespace} but the rule did not report it"
        );
    }

    [Fact]
    public void RuleDoesNotReportBclOnlyCanary() =>
        CoreBoundary.RuleFor(typeof(UsesOnlyBcl)).Check(Canary);

    [Fact]
    public void EveryForbiddenNamespaceHasACanary() =>
        Assert.Equal(
            CoreBoundary.ForbiddenNamespaces.Order(StringComparer.Ordinal),
            Canaries.Select(row => row.Data.Item1).Order(StringComparer.Ordinal)
        );

    // Allowlist: core types may depend only on System* and CustodyLog.Core*.

    [Fact]
    public void CoreDependsOnlyOnAllowedNamespaces() =>
        CoreBoundary.AllowlistForAllTypes().Check(Core);

    [Theory]
    [MemberData(nameof(AllowlistCanaries))]
    public void AllowlistReportsCanary(Type canary)
    {
        ArgumentNullException.ThrowIfNull(canary);
        Assert.False(
            CoreBoundary.AllowlistFor(canary).HasNoViolations(Canary),
            $"{canary.Name} depends on a namespace outside the allowlist but the rule did not report it"
        );
    }

    [Fact]
    public void AllowlistDoesNotReportBclOnlyCanary() =>
        CoreBoundary.AllowlistFor(typeof(UsesOnlyBcl)).Check(Canary);

    // File system: no file or directory access, no path-based stream constructors.

    [Fact]
    public void CoreHasNoFileSystemAccess()
    {
        CoreBoundary.FileSystemRuleForAllTypes().Check(Core);
        Assert.Empty(CoreBoundary.PathConstructorCalls(Core));
    }

    [Theory]
    [MemberData(nameof(FileSystemCanaries))]
    public void FileSystemRuleReportsCanary(Type banned, Type canary)
    {
        ArgumentNullException.ThrowIfNull(banned);
        ArgumentNullException.ThrowIfNull(canary);
        Assert.False(
            CoreBoundary.FileSystemRuleFor(canary).HasNoViolations(Canary),
            $"{canary.Name} uses {banned.FullName} but the rule did not report it"
        );
    }

    [Theory]
    [MemberData(nameof(PathConstructorCanaries))]
    public void PathConstructorCheckReportsCanary(Type canary) =>
        Assert.NotEmpty(CoreBoundary.PathConstructorCalls(Canary, canary));

    [Fact]
    public void FileSystemRulesDoNotReportInMemoryStreams()
    {
        CoreBoundary.FileSystemRuleFor(typeof(UsesInMemoryStreams)).Check(Canary);
        Assert.Empty(CoreBoundary.PathConstructorCalls(Canary, typeof(UsesInMemoryStreams)));
    }
}
