using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using CustodyLog.Proof.Scenarios.Support;

namespace CustodyLog.Proof.Scenarios;

/// <summary>
/// Scenario 5: one accept request produces one OpenTelemetry trace with the API server span, the
/// <c>handover.accept</c> span and the database client spans under it. The API runs with the service defaults
/// (the same tracing setup the Aspire dashboard receives over OTLP); the proof adds an in-memory exporter and
/// writes the request's trace to <c>trace.json</c> in the run folder. The request is sent inside a caller span
/// whose trace id comes from the seed (HttpClient sends it as W3C <c>traceparent</c>), so the trace is found by id.
/// </summary>
internal sealed class Trace : IScenario
{
    public const string Accepted = "the accept request returns 200";
    public const string ServerSpan =
        "trace has the API server span POST /handovers/{handoverId:guid}/accept in the caller's trace";
    public const string AcceptSpan = "trace has handover.accept under the server span";
    public const string SqlSpans = "trace has database client spans under handover.accept";
    public const string Written = "trace.json holds every span of the trace";

    private const string Route = "/handovers/{handoverId:guid}/accept";
    private const string SqlSource = "OpenTelemetry.Instrumentation.SqlClient";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Name => "trace";

    public async Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Terminal.Title("trace: one accept request, one trace across the API and the database");
        var stack = await CustodyStack.StartAsync(
            context,
            new StackOptions(CheckpointIntervalSeconds: 0, CaptureSpans: true),
            cancellationToken
        );
        using var ana = new CustodyApi(stack.Api, "officer-ana");
        using var ben = new CustodyApi(stack.Api, "clerk-ben", "evidence-room");

        Terminal.Step("officer-ana hands a laptop to the evidence room");
        var laptop = await ana.RegisterAsync("CASE-2026-0042", "Laptop, grey, serial SYN-0001");
        var request = await ana.RequestAsync(laptop.Id, "unit", "evidence-room");

        var traceId = Hex(context, 16);
        var callerSpanId = Hex(context, 8);
        Terminal.Step("clerk-ben accepts inside a caller span (trace id from the seed)");
        Terminal.Note(
            $"caller: trace {traceId}, span {callerSpanId}; HttpClient sends it as traceparent"
        );
        stack.Api.Spans.Clear();
        ApiResponse accept;
        using (var caller = new Activity("proof.caller"))
        {
            caller
                .SetParentId(
                    ActivityTraceId.CreateFromString(traceId),
                    ActivitySpanId.CreateFromString(callerSpanId),
                    ActivityTraceFlags.Recorded
                )
                .Start();
            accept = await ben.AcceptAsync(request.Id);
            caller.Stop();
        }

        context.Check(Accepted, accept.Status == HttpStatusCode.OK, accept.StatusLine);

        // The server span ends after the response is written; wait for it to be exported.
        IReadOnlyList<Activity> spans = [];
        await Oracle.WaitUntilAsync(
            () =>
            {
                spans =
                [
                    .. stack.Api.Spans.Snapshot().Where(s => s.TraceId.ToHexString() == traceId),
                ];
                return Task.FromResult(spans.Any(s => s.Kind == ActivityKind.Server));
            },
            TimeSpan.FromSeconds(10),
            $"the server span (captured {stack.Api.Spans.Count} spans in traces {string.Join(", ", stack.Api.Spans.Snapshot().Select(s => s.TraceId.ToHexString()).Distinct())})",
            cancellationToken
        );

        Terminal.Step($"The trace {traceId}");
        var byParent = spans.ToLookup(s => s.ParentSpanId.ToHexString());
        var ids = spans.Select(s => s.SpanId.ToHexString()).ToHashSet(StringComparer.Ordinal);
        foreach (var root in spans.Where(s => !ids.Contains(s.ParentSpanId.ToHexString())))
        {
            Terminal.Note($"parent {root.ParentSpanId.ToHexString()} (outside the API process)");
            Print(byParent, root.ParentSpanId.ToHexString(), 0);
        }

        var server = spans.SingleOrDefault(s => s.Kind == ActivityKind.Server);
        context.Check(
            ServerSpan,
            server is not null && Equals(server.GetTagItem("http.route"), Route),
            server is null
                ? "no server span in the trace"
                : $"{server.DisplayName} (route {server.GetTagItem("http.route")}, status {server.GetTagItem("http.response.status_code")}, parent {server.ParentSpanId.ToHexString()})"
        );

        var acceptSpan = server is null
            ? null
            : byParent[server.SpanId.ToHexString()]
                .SingleOrDefault(s => s.OperationName == "handover.accept");
        context.Check(
            AcceptSpan,
            acceptSpan is not null,
            acceptSpan is null
                ? "no handover.accept child of the server span"
                : $"handover.accept (outcome {acceptSpan.GetTagItem("custody.outcome")})"
        );

        var sql = acceptSpan is null
            ? []
            : Descendants(byParent, acceptSpan)
                .Where(s => s.Source.Name == SqlSource && s.Kind == ActivityKind.Client)
                .ToList();
        context.Check(
            SqlSpans,
            sql.Count > 0,
            $"{sql.Count} database spans: {string.Join(", ", sql.Select(s => s.DisplayName).Distinct())}"
        );

        var file = Path.Combine(context.OutputDirectory, "trace.json");
        await File.WriteAllTextAsync(file, Json(traceId, spans), cancellationToken);
        using var written = JsonDocument.Parse(
            await File.ReadAllTextAsync(file, cancellationToken)
        );
        var writtenCount = written.RootElement.GetProperty("spans").GetArrayLength();
        Terminal.Line($"trace.json: {writtenCount} spans");
        context.Check(
            Written,
            writtenCount == spans.Count && spans.Count >= 3,
            $"{writtenCount} spans written of {spans.Count}"
        );
    }

    private static string Hex(ScenarioContext context, int bytes)
    {
        var buffer = new byte[bytes];
        context.Random.NextBytes(buffer);
        return Convert.ToHexStringLower(buffer);
    }

    private static IEnumerable<Activity> Descendants(
        ILookup<string, Activity> byParent,
        Activity root
    )
    {
        foreach (var child in byParent[root.SpanId.ToHexString()])
        {
            yield return child;
            foreach (var grandchild in Descendants(byParent, child))
            {
                yield return grandchild;
            }
        }
    }

    private static void Print(ILookup<string, Activity> byParent, string parent, int depth)
    {
        foreach (var span in byParent[parent].OrderBy(s => s.StartTimeUtc))
        {
            Terminal.Line(
                $"{new string(' ', depth * 2)}{span.DisplayName}  [{span.Kind}, {span.Source.Name}, {span.Duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)} ms]"
            );
            Print(byParent, span.SpanId.ToHexString(), depth + 1);
        }
    }

    /// <summary>The spans with their ids, parents, timing, status and attributes (no events or links).</summary>
    private static string Json(string traceId, IReadOnlyList<Activity> spans) =>
        JsonSerializer.Serialize(
            new
            {
                traceId,
                exporter = "OpenTelemetry in-memory exporter (proof runner)",
                spans = spans
                    .OrderBy(s => s.StartTimeUtc)
                    .Select(s => new
                    {
                        name = s.DisplayName,
                        operation = s.OperationName,
                        spanId = s.SpanId.ToHexString(),
                        parentSpanId = s.ParentSpanId.ToHexString(),
                        kind = s.Kind.ToString(),
                        source = s.Source.Name,
                        start = s.StartTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                        durationMs = Math.Round(s.Duration.TotalMilliseconds, 3),
                        status = s.Status.ToString(),
                        attributes = s
                            .TagObjects.GroupBy(t => t.Key, StringComparer.Ordinal)
                            .ToDictionary(
                                g => g.Key,
                                g => Convert.ToString(g.Last().Value, CultureInfo.InvariantCulture),
                                StringComparer.Ordinal
                            ),
                    }),
            },
            JsonOptions
        );
}
