using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>An HTTP response: status and JSON body (default when there is none).</summary>
internal sealed record ApiResponse(HttpStatusCode Status, JsonElement Body)
{
    public const string AlreadyResolved = "urn:custody-log:problem:already-resolved";

    public string? ProblemType =>
        Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var type)
            ? type.GetString()
            : null;

    public string Text(string property) => Body.GetProperty(property).GetString()!;

    public Guid Id => Guid.Parse(Text("id"), CultureInfo.InvariantCulture);

    /// <summary>"201 Created", "409 Conflict" and so on.</summary>
    public string StatusLine => $"{(int)Status} {Status}";
}

/// <summary>Calls of the contract's operations as one person, printed like a terminal HTTP client would.</summary>
internal sealed class CustodyApi(ApiHost host, string person, params string[] units) : IDisposable
{
    private readonly HttpClient _client = host.ClientFor(person, units);

    public string Person { get; } = person;

    public Task<ApiResponse> RegisterAsync(
        string caseRef,
        string description,
        bool print = true
    ) =>
        SendAsync(
            HttpMethod.Post,
            "/items",
            JsonSerializer.Serialize(new { description, caseRef }),
            print
        );

    public Task<ApiResponse> RequestAsync(
        Guid itemId,
        string kind,
        string id,
        int? expiresInSeconds = null,
        bool print = true
    ) =>
        SendAsync(
            HttpMethod.Post,
            $"/items/{itemId}/handovers",
            expiresInSeconds is null
                ? JsonSerializer.Serialize(new { to = new { kind, id } })
                : JsonSerializer.Serialize(new { to = new { kind, id }, expiresInSeconds }),
            print
        );

    public Task<ApiResponse> AcceptAsync(
        Guid handoverId,
        bool print = true,
        string? traceparent = null
    ) => SendAsync(HttpMethod.Post, $"/handovers/{handoverId}/accept", "", print, traceparent);

    public Task<ApiResponse> GetAsync(string path, bool print = true) =>
        SendAsync(HttpMethod.Get, path, null, print);

    public async Task<ApiResponse> SendAsync(
        HttpMethod method,
        string path,
        string? json,
        bool print,
        string? traceparent = null
    )
    {
        if (print)
        {
            Terminal.Command(
                $"http {method} {path}{(string.IsNullOrEmpty(json) ? "" : " " + json)}   # as {Person}"
            );
        }

        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (traceparent is not null)
        {
            request.Headers.Add("traceparent", traceparent);
        }

        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var body =
            text.Length == 0 || response.Content.Headers.ContentType?.MediaType == "text/plain"
                ? default
                : JsonDocument.Parse(text).RootElement.Clone();
        var result = new ApiResponse(response.StatusCode, body);
        if (print)
        {
            Print(result);
        }

        return result;
    }

    /// <summary>Prints the status and the interesting members of a response.</summary>
    public static void Print(ApiResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var summary = Summary(response.Body);
        var line = $"{response.StatusLine}{(summary.Length == 0 ? "" : "  " + summary)}";
        if ((int)response.Status < 300)
        {
            Terminal.Good(line);
        }
        else
        {
            Terminal.Bad(line);
        }
    }

    private static string Summary(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        string[] members =
        [
            "type",
            "id",
            "status",
            "resolution",
            "from",
            "resolvedBy",
            "requestSeq",
            "resolutionSeq",
            "expiresAt",
        ];
        var parts = new List<string>();
        foreach (var name in members)
        {
            if (body.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                parts.Add($"{name}={(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText())}");
            }
        }

        if (body.TryGetProperty("holder", out var holder) && holder.ValueKind == JsonValueKind.Object)
        {
            parts.Add($"holder={holder.GetProperty("personId").GetString()}");
        }

        return string.Join(" ", parts);
    }

    public void Dispose() => _client.Dispose();
}
