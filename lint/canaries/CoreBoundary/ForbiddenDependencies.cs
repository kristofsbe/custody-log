namespace CustodyLog.Canary.CoreBoundary;

/// <summary>Depends on Microsoft.EntityFrameworkCore.</summary>
public static class UsesEntityFrameworkCore
{
    public static string Describe(Microsoft.EntityFrameworkCore.DbContext dependency) =>
        Name(dependency);

    internal static string Name(object dependency) => dependency?.GetType().Name ?? "none";
}

/// <summary>Depends on Azure.*.</summary>
public static class UsesAzure
{
    public static string Describe(Azure.Messaging.ServiceBus.ServiceBusClient dependency) =>
        UsesEntityFrameworkCore.Name(dependency);
}

/// <summary>Depends on Microsoft.AspNetCore.*.</summary>
public static class UsesAspNetCore
{
    public static string Describe(Microsoft.AspNetCore.Http.HttpContext dependency) =>
        UsesEntityFrameworkCore.Name(dependency);
}

/// <summary>Depends on Microsoft.Extensions.Hosting.</summary>
public static class UsesHosting
{
    public static string Describe(Microsoft.Extensions.Hosting.IHost dependency) =>
        UsesEntityFrameworkCore.Name(dependency);
}

/// <summary>Depends on System.Net.Http.</summary>
public static class UsesHttpClient
{
    public static string Describe(System.Net.Http.HttpClient dependency) =>
        UsesEntityFrameworkCore.Name(dependency);
}

/// <summary>Depends on Microsoft.Data.SqlClient.</summary>
public static class UsesSqlClient
{
    public static string Describe(Microsoft.Data.SqlClient.SqlConnection dependency) =>
        UsesEntityFrameworkCore.Name(dependency);
}

/// <summary>Depends only on the BCL; the rule must not report it.</summary>
public static class UsesOnlyBcl
{
    public static string Describe(System.Text.StringBuilder dependency) =>
        UsesEntityFrameworkCore.Name(dependency);
}
