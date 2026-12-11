using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Commands;
using CustodyLog.Adapters.Sql.Queries;
using CustodyLog.Api;
using CustodyLog.Api.Endpoints;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString =
    builder.Configuration.GetConnectionString(ApiSettings.ConnectionStringName) ?? "";
builder.Services.AddDbContext<CustodyDbContext>(options =>
    options
        .UseSqlServer(connectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
);
builder.Services.AddScoped<CustodyCommands>();
builder.Services.AddScoped<CustodyQueries>();

builder.Services.AddCustodyAuthentication();
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = Problems.AddTraceId
);
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
builder.Services.AddOpenApi();

var app = builder.Build();

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();

app.MapOpenApi().AllowAnonymous();
app.MapItemEndpoints();
app.MapHandoverEndpoints();
app.MapLedgerEndpoints();
app.MapHealthEndpoint();

await app.RunAsync();

/// <summary>Entry point; public so integration tests can host the API.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Maintainability",
    "CA1515",
    Justification = "WebApplicationFactory needs a public entry point type."
)]
public partial class Program;
