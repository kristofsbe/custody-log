using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace CustodyLog.ServiceDefaults;

/// <summary>The activity source for spans around the custody operations (accept, expire, dispatch, checkpoint).</summary>
public static class CustodyTelemetry
{
    /// <summary>Activity source name; registered for tracing by <see cref="ServiceDefaultsExtensions.AddServiceDefaults{TBuilder}"/>.</summary>
    public const string SourceName = "CustodyLog";

    /// <summary>The shared activity source.</summary>
    public static ActivitySource Source { get; } = new(SourceName);
}

/// <summary>Host setup shared by the API and the worker.</summary>
public static class ServiceDefaultsExtensions
{
    // The Azure SDK emits its own spans (for example Service Bus send and receive) only with this switch.
    private const string AzureActivitySourceSwitch = "Azure.Experimental.EnableActivitySource";

    /// <summary>
    /// OpenTelemetry logs, metrics and traces (ASP.NET Core, HttpClient, SqlClient, runtime, the Azure SDK and
    /// <see cref="CustodyTelemetry.SourceName"/>), exported over OTLP when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// is configured (the Aspire dashboard sets it); plus a liveness health check named <c>self</c>.
    /// </summary>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        AppContext.SetSwitch(AzureActivitySourceSwitch, isEnabled: true);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        var otel = builder
            .Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddMeter(CustodyTelemetry.SourceName)
            )
            .WithTracing(tracing =>
                tracing
                    .AddSource(CustodyTelemetry.SourceName)
                    .AddSource("Azure.*")
                    .AddAspNetCoreInstrumentation(options =>
                        // Health probes would drown the traces of real requests.
                        options.Filter = context =>
                            !context.Request.Path.StartsWithSegments(
                                "/health",
                                StringComparison.Ordinal
                            )
                    )
                    .AddHttpClientInstrumentation()
                    // Database spans (EF Core runs on Microsoft.Data.SqlClient); query text only, never parameters.
                    .AddSqlClientInstrumentation()
            );

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            otel.UseOtlpExporter();
        }

        builder
            .Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);
        return builder;
    }
}
