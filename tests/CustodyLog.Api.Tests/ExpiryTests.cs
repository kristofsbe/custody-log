using System.Net;
using CustodyLog.Adapters.Sql;
using CustodyLog.Core;
using CustodyLog.Core.Handovers;
using CustodyLog.Testing;
using Microsoft.EntityFrameworkCore;

namespace CustodyLog.Api.Tests;

/// <summary>
/// Overdue accepts and the expiry transaction, decided by the database clock. The request uses the
/// contract minimum of 30 s and the test waits until the database clock reaches <c>expiresAt</c>; nothing
/// lowers the bound for tests.
/// </summary>
public sealed class ExpiryTests(DatabaseFixture server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AfterExpiresAtAcceptIsOverdueAndExpiryRunsOnce()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor("officer-ana");
        using var ben = host.ClientFor("clerk-ben", [Api.Unit]);
        var (itemId, handoverId) = await Api.NewRequestAsync(
            ana,
            expiresInSeconds: HandoverRules.MinExpiresInSeconds
        );
        var handover = await Api.GetAsync(ana, $"/handovers/{handoverId}");
        Assert.True(Timestamp.TryParse(handover.Text("expiresAt"), out var expiresAt));
        Assert.True(Timestamp.TryParse(handover.Text("requestedAt"), out var requestedAt));
        Assert.Equal(30_000_000, expiresAt.Micros - requestedAt.Micros);

        await using (var context = host.Database!.CreateAppContext())
        {
            var outbox = await context.ExpiryOutbox.SingleAsync(
                o => o.HandoverId == handoverId,
                Ct
            );
            Assert.Equal(expiresAt, Timestamp.FromUtcDateTime(outbox.DueAt));
            Assert.Null(outbox.DispatchedAt);

            // The expiry handler before expiresAt changes nothing.
            var early = await new Adapters.Sql.Commands.CustodyCommands(
                context
            ).ExpireHandoverAsync(handoverId, Ct);
            Assert.IsType<ExpireNotDue>(early.Decision);

            while (await DbClock.NowAsync(context, Ct) < expiresAt)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            }
        }

        var accept = await Api.AcceptAsync(ben, handoverId);
        var decline = await Api.DeclineAsync(ben, handoverId);
        Assert.Equal(
            (HttpStatusCode.Conflict, ProblemTypes.RequestOverdue),
            (accept.Status, accept.ProblemType)
        );
        Assert.Equal(expiresAt.ToString(), accept.Text("expiresAt"));
        Assert.Equal(
            (HttpStatusCode.Conflict, ProblemTypes.RequestOverdue),
            (decline.Status, decline.ProblemType)
        );
        var blocked = await Api.RequestAsync(ana, itemId, "person", "clerk-ben");
        Assert.Equal(ProblemTypes.ActiveRequestExists, blocked.ProblemType);

        var commands = host.Commands(out var appContext);
        await using (appContext)
        {
            var expired = await commands.ExpireHandoverAsync(handoverId, Ct);
            var duplicate = await commands.ExpireHandoverAsync(handoverId, Ct);
            Assert.IsType<ExpireGranted>(expired.Decision);
            Assert.Equal(new ExpireAlreadyResolved(HandoverStatus.Expired), duplicate.Decision);
        }

        var ledger = await Api.LedgerAsync(host);
        var expiry = Assert.Single(ledger, e => e.Kind == "HandoverExpired");
        Assert.Equal("system:expiry", expiry.Actor);
        Assert.Equal(expiry.Seq, ledger[^1].Seq);
        Assert.True(Api.Verify(ledger).IsOk);
        var item = await Api.GetAsync(ana, $"/items/{itemId}");
        Assert.Equal(
            "officer-ana",
            item.Body.GetProperty("holder").GetProperty("personId").GetString()
        );
        var late = await Api.AcceptAsync(ben, handoverId);
        Assert.Equal(
            (HttpStatusCode.Conflict, ProblemTypes.AlreadyResolved, "expired"),
            (late.Status, late.ProblemType, late.Text("resolution"))
        );
        handover = await Api.GetAsync(ana, $"/handovers/{handoverId}");
        Assert.Equal(
            ("expired", "system:expiry", expiry.Seq),
            (
                handover.Text("status"),
                handover.Text("resolvedBy"),
                handover.Body.GetProperty("resolutionSeq").GetInt64()
            )
        );
    }

    [Fact]
    public async Task ExpiryOfAnAcceptedRequestIsANoOp()
    {
        await using var host = new ApiHost(await server.CreateDatabaseAsync(Ct));
        using var ana = host.ClientFor("officer-ana");
        using var ben = host.ClientFor("clerk-ben", [Api.Unit]);
        var (_, handoverId) = await Api.NewRequestAsync(ana);
        Assert.Equal(HttpStatusCode.OK, (await Api.AcceptAsync(ben, handoverId)).Status);
        var before = (await Api.LedgerAsync(host)).Count;

        var commands = host.Commands(out var context);
        await using (context)
        {
            var result = await commands.ExpireHandoverAsync(handoverId, Ct);
            Assert.Equal(new ExpireAlreadyResolved(HandoverStatus.Accepted), result.Decision);
            Assert.Null((await commands.ExpireHandoverAsync(Guid.NewGuid(), Ct)).Decision);
        }

        Assert.Equal(before, (await Api.LedgerAsync(host)).Count);
    }
}
