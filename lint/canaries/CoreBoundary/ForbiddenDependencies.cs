namespace CustodyLog.Canary.CoreBoundary;

/// <summary>Depends on Microsoft.EntityFrameworkCore.</summary>
public static class UsesOrm
{
    public static string Describe(Microsoft.EntityFrameworkCore.DbContext dependency) =>
        Name(dependency);

    internal static string Name(object dependency) => dependency?.GetType().Name ?? "none";
}

/// <summary>Depends on Azure.*.</summary>
public static class UsesCloudMessaging
{
    public static string Describe(Azure.Messaging.ServiceBus.ServiceBusClient dependency) =>
        UsesOrm.Name(dependency);
}

/// <summary>Depends on Microsoft.AspNetCore.*.</summary>
public static class UsesWebFramework
{
    public static string Describe(Microsoft.AspNetCore.Http.HttpContext dependency) =>
        UsesOrm.Name(dependency);
}

/// <summary>Depends on Microsoft.Extensions.Hosting.</summary>
public static class UsesHosting
{
    public static string Describe(Microsoft.Extensions.Hosting.IHost dependency) =>
        UsesOrm.Name(dependency);
}

/// <summary>Depends on System.Net.Http.</summary>
public static class UsesHttpClient
{
    public static string Describe(System.Net.Http.HttpClient dependency) =>
        UsesOrm.Name(dependency);
}

/// <summary>Depends on Microsoft.Data.SqlClient.</summary>
public static class UsesDatabaseClient
{
    public static string Describe(Microsoft.Data.SqlClient.SqlConnection dependency) =>
        UsesOrm.Name(dependency);
}

/// <summary>Depends on a library outside the allowlist that the deny list does not name.</summary>
public static class UsesLogging
{
    public static string Describe(Microsoft.Extensions.Logging.ILogger dependency) =>
        dependency?.ToString() ?? "none";
}

/// <summary>Depends only on the BCL; no rule may report it.</summary>
public static class UsesOnlyBcl
{
    public static string Describe(System.Text.StringBuilder dependency) =>
        dependency?.ToString() ?? "none";
}
