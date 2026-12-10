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
        typeof(UsesAzure).Assembly
    );

    /// <summary>Forbidden namespace and the canary type that depends on it.</summary>
    public static TheoryData<string, Type> Canaries =>
        new()
        {
            { "Microsoft.EntityFrameworkCore", typeof(UsesEntityFrameworkCore) },
            { "Azure", typeof(UsesAzure) },
            { "Microsoft.AspNetCore", typeof(UsesAspNetCore) },
            { "Microsoft.Extensions.Hosting", typeof(UsesHosting) },
            { "System.Net.Http", typeof(UsesHttpClient) },
            { "Microsoft.Data.SqlClient", typeof(UsesSqlClient) },
        };

    [Fact]
    public void CoreHasNoForbiddenDependencies() => CoreBoundary.RuleForAllTypes().Check(Core);

    [Fact]
    public void CoreAssemblyIsActuallyLoaded() =>
        Assert.Contains(Core.Types, t => t.FullName == typeof(Hex).FullName);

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
}
