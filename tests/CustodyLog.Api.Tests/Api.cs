using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CustodyLog.Adapters.Sql.Queries;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Verification;

namespace CustodyLog.Api.Tests;

/// <summary>An HTTP response: status, body (or default when there is none) and headers.</summary>
internal sealed record ApiResponse(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)
{
    public string? ProblemType =>
        Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var type)
            ? type.GetString()
            : null;

    public string Text(string property) => Body.GetProperty(property).GetString()!;
}

/// <summary>Calls of the contract's operations, plus ledger checks over the verifier login.</summary>
internal static class Api
{
    public const string Unit = "evidence-room";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task<ApiResponse> RegisterAsync(
        HttpClient client,
        string caseRef = "CASE-2026-0042",
        string description = "Laptop, grey, serial SYN-0001"
    ) => PostAsync(client, "/items", new { description, caseRef });

    public static Task<ApiResponse> RequestAsync(
        HttpClient client,
        Guid itemId,
        string kind,
        string id,
        int? expiresInSeconds = null
    ) =>
        PostAsync(
            client,
            $"/items/{itemId}/handovers",
            expiresInSeconds is null
                ? new { to = new { kind, id } }
                : new { to = new { kind, id }, expiresInSeconds }
        );

    public static Task<ApiResponse> AcceptAsync(HttpClient client, Guid handoverId) =>
        PostAsync(client, $"/handovers/{handoverId}/accept", null);

    public static Task<ApiResponse> DeclineAsync(HttpClient client, Guid handoverId) =>
        PostAsync(client, $"/handovers/{handoverId}/decline", null);

    public static async Task<ApiResponse> GetAsync(HttpClient client, string path) =>
        await ReadAsync(await client.GetAsync(new Uri(path, UriKind.Relative), Ct));

    public static async Task<ApiResponse> PostAsync(HttpClient client, string path, object? body)
    {
        using HttpContent content = body is null
            ? new StringContent("", Encoding.UTF8, "application/json")
            : JsonContent.Create(body);
        return await ReadAsync(
            await client.PostAsync(new Uri(path, UriKind.Relative), content, Ct)
        );
    }

    public static async Task<ApiResponse> PostRawAsync(HttpClient client, string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await ReadAsync(
            await client.PostAsync(new Uri(path, UriKind.Relative), content, Ct)
        );
    }

    public static async Task<ApiResponse> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        var body =
            text.Length == 0 || response.Content.Headers.ContentType?.MediaType == "text/plain"
                ? default
                : JsonDocument.Parse(text).RootElement.Clone();
        return new ApiResponse(response.StatusCode, body, response);
    }

    public static Guid Id(this ApiResponse response) => Guid.Parse(response.Text("id"));

    /// <summary>A registered item held by <paramref name="client"/>'s subject.</summary>
    public static async Task<Guid> NewItemAsync(HttpClient client)
    {
        var item = await RegisterAsync(client);
        Assert.Equal(HttpStatusCode.Created, item.Status);
        return item.Id();
    }

    /// <summary>A pending request from <paramref name="holder"/> for a new item.</summary>
    public static async Task<(Guid ItemId, Guid HandoverId)> NewRequestAsync(
        HttpClient holder,
        string kind = "unit",
        string id = Unit,
        int? expiresInSeconds = null
    )
    {
        var itemId = await NewItemAsync(holder);
        var request = await RequestAsync(holder, itemId, kind, id, expiresInSeconds);
        Assert.Equal(HttpStatusCode.Created, request.Status);
        return (itemId, request.Id());
    }

    /// <summary>The whole ledger, read as the verifier login.</summary>
    public static async Task<IReadOnlyList<LedgerRow>> LedgerAsync(ApiHost host)
    {
        await using var verifier = host.Database!.CreateVerifierContext();
        return await new CustodyQueries(verifier).GetLedgerAsync(Ct);
    }

    /// <summary>Core's verifier over the stored rows (no checkpoints: the tail is only unanchored).</summary>
    public static VerificationReport Verify(IEnumerable<LedgerRow> rows) =>
        ChainVerifier
            .CaptureCheckpoints(Array.Empty<CheckpointStatus>())
            .Verify(
                rows.Select(row => new StoredLedgerRow(
                    row.Seq,
                    row.FormatVersion,
                    row.Kind,
                    row.ItemId,
                    row.Actor,
                    row.OccurredAt,
                    row.PayloadJson,
                    row.PrevHash.AsMemory(),
                    row.EntryHash.AsMemory()
                ))
            );
}
