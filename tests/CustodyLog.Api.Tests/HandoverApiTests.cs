using System.Net;
using System.Text.Json;
using CustodyLog.Testing;

namespace CustodyLog.Api.Tests;

/// <summary>The contract's handover rules through HTTP, on a real database as the app login.</summary>
public sealed class HandoverApiTests(DatabaseFixture server)
{
    private const string Ana = "officer-ana";
    private const string Ben = "clerk-ben";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RegisterReturnsTheItemWithTheCallerAsHolder()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);

        var created = await Api.RegisterAsync(ana);

        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal($"/items/{created.Id()}", created.Raw.Headers.Location?.ToString());
        var holder = created.Body.GetProperty("holder");
        Assert.Equal(Ana, holder.GetProperty("personId").GetString());
        Assert.Equal(1, holder.GetProperty("sinceSeq").GetInt64());
        Assert.Equal(JsonValueKind.Null, created.Body.GetProperty("activeHandover").ValueKind);
        Assert.Matches(
            @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{6}Z$",
            created.Text("registeredAt")
        );
        var fetched = await Api.GetAsync(ana, $"/items/{created.Id()}");
        Assert.Equal(created.Body.GetRawText(), fetched.Body.GetRawText());
    }

    [Fact]
    public async Task AcceptByAUnitMemberMovesCustodyAndHistoryShowsBothPeriods()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        using var ben = host.ClientFor(Ben, [Api.Unit]);
        var (itemId, handoverId) = await Api.NewRequestAsync(ana);

        var item = await Api.GetAsync(ana, $"/items/{itemId}");
        Assert.Equal(
            handoverId,
            Guid.Parse(item.Body.GetProperty("activeHandover").GetProperty("id").GetString()!)
        );

        var accepted = await Api.AcceptAsync(ben, handoverId);

        Assert.Equal(HttpStatusCode.OK, accepted.Status);
        Assert.Equal(
            ("accepted", Ben, 3L),
            (
                accepted.Text("status"),
                accepted.Text("resolvedBy"),
                accepted.Body.GetProperty("resolutionSeq").GetInt64()
            )
        );
        item = await Api.GetAsync(ana, $"/items/{itemId}");
        Assert.Equal(Ben, item.Body.GetProperty("holder").GetProperty("personId").GetString());
        Assert.Equal(3, item.Body.GetProperty("holder").GetProperty("sinceSeq").GetInt64());
        Assert.Equal(JsonValueKind.Null, item.Body.GetProperty("activeHandover").ValueKind);

        var history = await Api.GetAsync(ana, $"/items/{itemId}/history");
        Assert.Equal(HttpStatusCode.OK, history.Status);
        var periods = history.Body.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(2, periods.Count);
        Assert.Equal(
            (Ana, 1L, 3L),
            (
                periods[0].GetProperty("holder").GetString(),
                periods[0].GetProperty("fromSeq").GetInt64(),
                periods[0].GetProperty("toSeq").GetInt64()
            )
        );
        Assert.Equal(
            (Ben, 3L, JsonValueKind.Null),
            (
                periods[1].GetProperty("holder").GetString(),
                periods[1].GetProperty("fromSeq").GetInt64(),
                periods[1].GetProperty("toSeq").ValueKind
            )
        );
        var kinds = history
            .Body.GetProperty("entries")
            .EnumerateArray()
            .Select(e => e.GetProperty("kind").GetString());
        Assert.Equal(["ItemRegistered", "HandoverRequested", "HandoverAccepted"], kinds);
        var acceptedEntry = history.Body.GetProperty("entries")[2];
        Assert.Equal(
            Api.Unit,
            acceptedEntry.GetProperty("payload").GetProperty("unit").GetString()
        );
    }

    [Fact]
    public async Task SecondRequestWhilePendingIsActiveRequestExists()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        var (itemId, handoverId) = await Api.NewRequestAsync(ana);

        var second = await Api.RequestAsync(ana, itemId, "person", Ben);

        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Equal(ProblemTypes.ActiveRequestExists, second.ProblemType);
        Assert.Equal(handoverId, Guid.Parse(second.Text("activeHandoverId")));
        Assert.Equal("application/problem+json", second.Raw.Content.Headers.ContentType?.MediaType);
        Assert.False(string.IsNullOrEmpty(second.Text("traceId")));
    }

    [Fact]
    public async Task OnlyTheHolderMayRequest()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        using var ben = host.ClientFor(Ben);
        var itemId = await Api.NewItemAsync(ana);

        var request = await Api.RequestAsync(ben, itemId, "unit", Api.Unit);

        Assert.Equal(
            (HttpStatusCode.Forbidden, ProblemTypes.NotHolder),
            (request.Status, request.ProblemType)
        );
    }

    [Fact]
    public async Task CallersOutsideTheTargetAreNotEligible()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        using var outsider = host.ClientFor("officer-cy", ["forensic-lab"]);
        var (_, toUnit) = await Api.NewRequestAsync(ana);
        var (_, toPerson) = await Api.NewRequestAsync(ana, "person", Ben);

        foreach (var handoverId in new[] { toUnit, toPerson })
        {
            var accept = await Api.AcceptAsync(outsider, handoverId);
            var decline = await Api.DeclineAsync(outsider, handoverId);
            Assert.Equal(
                (HttpStatusCode.Forbidden, ProblemTypes.NotEligible),
                (accept.Status, accept.ProblemType)
            );
            Assert.Equal(
                (HttpStatusCode.Forbidden, ProblemTypes.NotEligible),
                (decline.Status, decline.ProblemType)
            );
        }
    }

    [Fact]
    public async Task TheSenderCannotAcceptTheirOwnRequestEvenAsAUnitMember()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana, [Api.Unit]);
        var (itemId, handoverId) = await Api.NewRequestAsync(ana);

        var accept = await Api.AcceptAsync(ana, handoverId);

        Assert.Equal(
            (HttpStatusCode.Forbidden, ProblemTypes.NotEligible),
            (accept.Status, accept.ProblemType)
        );
        var item = await Api.GetAsync(ana, $"/items/{itemId}");
        Assert.Equal(Ana, item.Body.GetProperty("holder").GetProperty("personId").GetString());
    }

    [Fact]
    public async Task RequestToOneselfIsAValidationError()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        var itemId = await Api.NewItemAsync(ana);

        var request = await Api.RequestAsync(ana, itemId, "person", Ana);

        Assert.Equal(
            (HttpStatusCode.BadRequest, ProblemTypes.Validation),
            (request.Status, request.ProblemType)
        );
        Assert.True(request.Body.GetProperty("errors").TryGetProperty("to", out _));
    }

    [Fact]
    public async Task DeclineKeepsCustodyWithTheSenderAndAllowsANewRequest()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        using var ben = host.ClientFor(Ben);
        var (itemId, handoverId) = await Api.NewRequestAsync(ana, "person", Ben);

        var declined = await Api.DeclineAsync(ben, handoverId);

        Assert.Equal((HttpStatusCode.OK, "declined"), (declined.Status, declined.Text("status")));
        var item = await Api.GetAsync(ana, $"/items/{itemId}");
        Assert.Equal(Ana, item.Body.GetProperty("holder").GetProperty("personId").GetString());
        Assert.Equal(1, item.Body.GetProperty("holder").GetProperty("sinceSeq").GetInt64());
        var again = await Api.AcceptAsync(ben, handoverId);
        Assert.Equal(
            (HttpStatusCode.Conflict, ProblemTypes.AlreadyResolved, "declined"),
            (again.Status, again.ProblemType, again.Text("resolution"))
        );
        Assert.Equal(
            HttpStatusCode.Created,
            (await Api.RequestAsync(ana, itemId, "person", Ben)).Status
        );
    }

    [Fact]
    public async Task IdentitiesAreCaseSensitive()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        using var upperAna = host.ClientFor("Officer-Ana", ["Evidence-Room"], role: "Auditor");
        using var ben = host.ClientFor(Ben);
        var (itemId, toUnit) = await Api.NewRequestAsync(ana);

        // Officer-Ana is not officer-ana: not the holder, not in evidence-room, not an auditor.
        var accept = await Api.AcceptAsync(upperAna, toUnit);
        Assert.Equal(
            (HttpStatusCode.Forbidden, ProblemTypes.NotEligible),
            (accept.Status, accept.ProblemType)
        );
        var ledger = await Api.GetAsync(upperAna, "/ledger");
        Assert.Equal(
            (HttpStatusCode.Forbidden, ProblemTypes.Forbidden),
            (ledger.Status, ledger.ProblemType)
        );

        var (otherItem, toAna) = await Api.NewRequestAsync(ben, "person", Ana);
        var wrongCase = await Api.AcceptAsync(upperAna, toAna);
        Assert.Equal(
            (HttpStatusCode.Forbidden, ProblemTypes.NotEligible),
            (wrongCase.Status, wrongCase.ProblemType)
        );
        var notHolder = await Api.RequestAsync(upperAna, itemId, "person", Ben);
        Assert.Equal(HttpStatusCode.Forbidden, notHolder.Status);
        Assert.Equal(
            ProblemTypes.ActiveRequestExists,
            (await Api.RequestAsync(ana, itemId, "person", Ben)).ProblemType
        );

        var accepted = await Api.AcceptAsync(ana, toAna);
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
        var item = await Api.GetAsync(ben, $"/items/{otherItem}");
        Assert.Equal(Ana, item.Body.GetProperty("holder").GetProperty("personId").GetString());
    }

    [Fact]
    public async Task UnknownIdsAreNotFound()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        var missing = Guid.NewGuid();

        var responses = new[]
        {
            await Api.GetAsync(ana, $"/items/{missing}"),
            await Api.GetAsync(ana, $"/items/{missing}/history"),
            await Api.GetAsync(ana, $"/handovers/{missing}"),
            await Api.RequestAsync(ana, missing, "unit", Api.Unit),
            await Api.AcceptAsync(ana, missing),
            await Api.DeclineAsync(ana, missing),
        };

        Assert.All(responses, r =>
            Assert.Equal(
                (HttpStatusCode.NotFound, ProblemTypes.NotFound),
                (r.Status, r.ProblemType)
            )
        );
    }

    [Fact]
    public async Task ValidationErrorsNameTheField()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        var itemId = await Api.NewItemAsync(ana);

        var cases = new (string Path, string Json, string Field)[]
        {
            ("/items", """{"description":"x","caseRef":"case-1"}""", "caseRef"),
            ("/items", """{"description":"","caseRef":"CASE-1"}""", "description"),
            ("/items", """{"description":"x","caseRef":"CASE-1","extra":1}""", "extra"),
            ("/items", """{"description":"\ud800","caseRef":"CASE-1"}""", "description"),
            ("/items", """{"description":"x","caseRef":"CASE-1","caseRef":"CASE-2"}""", "body"),
            ("/items", "not json", "body"),
            ("/items", """{"description":"x"}""", "caseRef"),
            ($"/items/{itemId}/handovers", """{"to":{"kind":"team","id":"x"}}""", "to.kind"),
            ($"/items/{itemId}/handovers", """{"to":{"kind":"person","id":"bad:id"}}""", "to.id"),
            (
                $"/items/{itemId}/handovers",
                """{"to":{"kind":"unit","id":"evidence-room"},"expiresInSeconds":29}""",
                "expiresInSeconds"
            ),
            (
                $"/items/{itemId}/handovers",
                """{"to":{"kind":"unit","id":"evidence-room"},"expiresInSeconds":604801}""",
                "expiresInSeconds"
            ),
            (
                $"/items/{itemId}/handovers",
                """{"to":{"kind":"unit","id":"evidence-room"},"expiresInSeconds":1.5}""",
                "expiresInSeconds"
            ),
            ($"/items/{itemId}/handovers", """{}""", "to"),
        };

        foreach (var (path, json, field) in cases)
        {
            var response = await Api.PostRawAsync(ana, path, json);
            Assert.True(
                response.Status == HttpStatusCode.BadRequest
                    && response.ProblemType == ProblemTypes.Validation,
                $"{json}: {(int)response.Status} {response.Body}"
            );
            Assert.True(
                response.Body.GetProperty("errors").TryGetProperty(field, out _),
                $"{json}: {response.Body}"
            );
        }

        var description200 = string.Concat(Enumerable.Repeat("\U0001F512", 200));
        Assert.Equal(
            HttpStatusCode.Created,
            (await Api.RegisterAsync(ana, description: description200)).Status
        );
        var description201 = description200 + "a";
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await Api.RegisterAsync(ana, description: description201)).Status
        );
    }

    [Fact]
    public async Task TokensWithoutAValidSubjectAreUnauthorizedWithoutABody()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var anonymous = host.CreateClient();
        using var badSub = host.ClientFor("system:expiry");
        using var noSub = host.ClientFor(null, [Api.Unit]);

        foreach (var client in new[] { anonymous, badSub, noSub })
        {
            var response = await Api.RegisterAsync(client);
            Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
            Assert.Equal(JsonValueKind.Undefined, response.Body.ValueKind);
            Assert.Contains(response.Raw.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
        }

        var health = await Api.GetAsync(anonymous, "/health");
        Assert.Equal(HttpStatusCode.OK, health.Status);
        Assert.Equal("Healthy", await health.Raw.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task AuditorsPageThroughTheLedger()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor(Ana);
        using var auditor = host.ClientFor("auditor-dee", role: "auditor");
        var emptyHead = await Api.GetAsync(auditor, "/ledger/head");
        Assert.Equal(0, emptyHead.Body.GetProperty("seq").GetInt64());
        Assert.Equal(
            "1d5303fe4696d4ebbd04b477c3cc3a4bbfaab0acae246f470ef6e59a2104a8f1",
            emptyHead.Text("entryHash")
        );
        for (var i = 0; i < 3; i++)
        {
            await Api.NewItemAsync(ana);
        }

        var first = await Api.GetAsync(auditor, "/ledger?limit=2");
        var second = await Api.GetAsync(auditor, "/ledger?afterSeq=2&limit=2");
        var head = await Api.GetAsync(auditor, "/ledger/head");

        Assert.Equal(
            [1L, 2L],
            first
                .Body.GetProperty("entries")
                .EnumerateArray()
                .Select(e => e.GetProperty("seq").GetInt64())
        );
        Assert.Equal(2, first.Body.GetProperty("nextAfterSeq").GetInt64());
        Assert.Equal(
            [3L],
            second
                .Body.GetProperty("entries")
                .EnumerateArray()
                .Select(e => e.GetProperty("seq").GetInt64())
        );
        Assert.Equal(JsonValueKind.Null, second.Body.GetProperty("nextAfterSeq").ValueKind);
        Assert.Equal(3, head.Body.GetProperty("seq").GetInt64());
        Assert.Equal(
            second.Body.GetProperty("entries")[0].GetProperty("entryHash").GetString(),
            head.Text("entryHash")
        );
        Assert.Equal(
            first.Body.GetProperty("entries")[1].GetProperty("entryHash").GetString(),
            second.Body.GetProperty("entries")[0].GetProperty("prevHash").GetString()
        );

        var forbidden = await Api.GetAsync(ana, "/ledger/head");
        Assert.Equal(
            (HttpStatusCode.Forbidden, ProblemTypes.Forbidden),
            (forbidden.Status, forbidden.ProblemType)
        );
        foreach (var query in new[] { "limit=0", "limit=1001", "afterSeq=-1", "limit=abc" })
        {
            var invalid = await Api.GetAsync(auditor, $"/ledger?{query}");
            Assert.Equal(
                (HttpStatusCode.BadRequest, ProblemTypes.Validation),
                (invalid.Status, invalid.ProblemType)
            );
        }
    }
}
