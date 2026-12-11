using CsCheck;
using CustodyLog.Core.Handovers;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;

namespace CustodyLog.Core.Tests;

/// <summary>Handover decisions. Pure code: properties run 10,000 times per seed, 3 seeds.</summary>
public sealed class HandoverRulesTests
{
    private static readonly Guid Item = Guid.Parse("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d");
    private static readonly Guid Handover = Guid.Parse("4f3e2d1c-0b9a-4877-8665-544332211000");
    private static readonly Timestamp Now = Timestamp.FromMicros(1_773_480_000_000_000);

    private static HandoverState Pending(string from, HandoverTarget to, Timestamp expiresAt) =>
        HandoverState.Pending(Handover, Item, from, to, Now, expiresAt);

    /// <summary>A pending request, its expiry, and N callers who are all eligible.</summary>
    private static readonly Gen<(
        HandoverState State,
        Caller[] Callers
    )> PendingWithEligibleCallers = Gen.Select(
            Gens.PersonId,
            Gens.Target,
            Gen.Long[1, 10_000_000],
            Gens.PersonId.Array[1, 8]
        )
        .Where(t => t.Item1 != t.Item2.Id && !t.Item4.Contains(t.Item1))
        .Select(t =>
        {
            var (from, to, expiresIn, people) = t;
            var state = Pending(from, to, Timestamp.FromMicros(Now.Micros + expiresIn));
            var callers =
                to.Kind == HandoverTargetKind.Person
                    ? people.Select(_ => Caller.Person(to.Id)).ToArray()
                    : people.Select(p => new Caller(p, [to.Id])).ToArray();
            return (state, callers);
        });

    [Fact]
    public void ExactlyOneOfNEligibleAttemptsWins() =>
        Prop.ForAll(
            Gen.Select(PendingWithEligibleCallers, Gen.Bool.Array[8], Gen.Long[0, 9_999_999]),
            t =>
            {
                var ((state, callers), declines, elapsed) = t;
                var dbNow = Timestamp.FromMicros(
                    Math.Min(Now.Micros + elapsed, state.ExpiresAt.Micros - 1)
                );
                var wins = 0;
                HandoverStatus? first = null;
                for (var i = 0; i < callers.Length; i++)
                {
                    // Applied one after another against the stored state, as the concurrency token serializes them.
                    var decision = declines[i]
                        ? HandoverRules.Decline(state, callers[i], dbNow)
                        : HandoverRules.Accept(state, callers[i], dbNow);
                    switch (decision)
                    {
                        case ResolveGranted granted:
                            wins++;
                            state = granted.Handover;
                            first = granted.Handover.Status;
                            Assert.Equal(
                                declines[i] ? HandoverStatus.Declined : HandoverStatus.Accepted,
                                first
                            );
                            Assert.Equal(callers[i].PersonId, granted.Entry.Actor);
                            break;
                        case ResolveAlreadyResolved resolved:
                            Assert.Equal(first, resolved.Resolution);
                            break;
                        default:
                            Assert.Fail($"unexpected {decision}");
                            break;
                    }
                }

                Assert.Equal(1, wins);
            }
        );

    [Fact]
    public void OverdueIsNeverAcceptedOrDeclined() =>
        Prop.ForAll(Gen.Select(PendingWithEligibleCallers, Gen.Long[0, 1_000_000_000]), t =>
        {
            var ((state, callers), late) = t;
            var dbNow = Timestamp.FromMicros(state.ExpiresAt.Micros + late);
            foreach (var caller in callers)
            {
                Assert.Equal(
                    new ResolveOverdue(state.ExpiresAt),
                    HandoverRules.Accept(state, caller, dbNow)
                );
                Assert.Equal(
                    new ResolveOverdue(state.ExpiresAt),
                    HandoverRules.Decline(state, caller, dbNow)
                );
            }
        });

    [Fact]
    public void ExpireIsIdempotentAndNeverWinsTogetherWithAnAccept() =>
        Prop.ForAll(
            Gen.Select(
                PendingWithEligibleCallers,
                Gen.Long[-5_000_000, 5_000_000],
                Gen.Long[-5_000_000, 5_000_000],
                Gen.Bool
            ),
            t =>
            {
                var ((state, callers), expireOffset, acceptOffset, acceptFirst) = t;
                var expireAt = Timestamp.FromMicros(state.ExpiresAt.Micros + expireOffset);
                var acceptAt = Timestamp.FromMicros(state.ExpiresAt.Micros + acceptOffset);
                var granted = 0;

                void TryExpire()
                {
                    var decision = HandoverRules.Expire(state, expireAt);
                    if (decision is ExpireGranted g)
                    {
                        Assert.True(expireAt >= state.ExpiresAt);
                        Assert.Equal(Payloads.ExpiryActor, g.Entry.Actor);
                        Assert.Equal(EntryKind.HandoverExpired, g.Entry.Kind);
                        state = g.Handover;
                        granted++;

                        // Repeated or redelivered messages are no-ops, whatever the clock says.
                        Assert.Equal(
                            new ExpireAlreadyResolved(HandoverStatus.Expired),
                            HandoverRules.Expire(state, expireAt)
                        );
                        Assert.Equal(
                            new ExpireAlreadyResolved(HandoverStatus.Expired),
                            HandoverRules.Expire(state, Timestamp.MaxValue)
                        );
                    }
                    else
                    {
                        Assert.True(
                            decision is ExpireNotDue || state.Status != HandoverStatus.Pending
                        );
                    }
                }

                void TryAccept()
                {
                    if (HandoverRules.Accept(state, callers[0], acceptAt) is ResolveGranted g)
                    {
                        state = g.Handover;
                        granted++;
                    }
                }

                if (acceptFirst)
                {
                    TryAccept();
                    TryExpire();
                }
                else
                {
                    TryExpire();
                    TryAccept();
                }

                Assert.True(granted <= 1);
                Assert.Equal(granted == 1, state.Status != HandoverStatus.Pending);
            }
        );

    [Fact]
    public void SenderIsNeverEligible() =>
        Prop.ForAll(Gen.Select(Gens.PersonId, Gens.Target, Gens.PersonId.Array[0, 4]), t =>
        {
            var (from, to, units) = t;
            var state = Pending(from, to, Timestamp.MaxValue);
            var sender = new Caller(from, [.. units, to.Id]);
            Assert.False(HandoverRules.IsEligible(state, sender));
            Assert.Equal(new ResolveNotEligible(), HandoverRules.Accept(state, sender, Now));
            Assert.Equal(new ResolveNotEligible(), HandoverRules.Decline(state, sender, Now));
        });

    [Fact]
    public void IdentitiesAreOrdinalAndCaseSensitive() =>
        Prop.ForAll(
            Gen.Select(Gens.PersonId, Gens.Target).Where(t => t.Item2.Id.Any(char.IsLetter)),
            t =>
            {
                var (from, to) = t;
                var state = Pending(from + "-sender", to, Timestamp.MaxValue);
                var flipped = new string(
                    to.Id.Select(c =>
                            char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)
                        )
                        .ToArray()
                );
                Assert.NotEqual(to.Id, flipped);
                var lookalike =
                    to.Kind == HandoverTargetKind.Person
                        ? Caller.Person(flipped)
                        : new Caller("someone", [flipped]);
                Assert.Equal(new ResolveNotEligible(), HandoverRules.Accept(state, lookalike, Now));

                // Even a case-insensitive set from the caller does not make the comparison case-insensitive.
                var ignoreCase = new HashSet<string>([flipped], StringComparer.OrdinalIgnoreCase);
                Assert.False(HandoverRules.IsEligible(state, new Caller("someone", ignoreCase)));
            }
        );

    [Fact]
    public void OfficerAnaIsNotOfficerAna()
    {
        var state = Pending("clerk-ben", HandoverTarget.Person("officer-ana"), Timestamp.MaxValue);
        Assert.Equal(
            new ResolveNotEligible(),
            HandoverRules.Accept(state, Caller.Person("Officer-Ana"), Now)
        );
        Assert.IsType<ResolveGranted>(
            HandoverRules.Accept(state, Caller.Person("officer-ana"), Now)
        );

        var unit = Pending("clerk-ben", HandoverTarget.Unit("evidence-room"), Timestamp.MaxValue);
        Assert.Equal(
            new ResolveNotEligible(),
            HandoverRules.Accept(unit, new Caller("officer-ana", ["Evidence-Room"]), Now)
        );

        var holder = new ItemCustody(Item, "officer-ana", null);
        Assert.IsType<RequestNotHolder>(
            HandoverRules.Request(
                "Officer-Ana",
                holder,
                HandoverTarget.Person("clerk-ben"),
                null,
                Now,
                Handover
            )
        );
        Assert.IsType<RequestGranted>(
            HandoverRules.Request(
                "officer-ana",
                holder,
                HandoverTarget.Person("Officer-Ana"),
                null,
                Now,
                Handover
            )
        );
    }

    [Fact]
    public void RequestChecksRunInOrder()
    {
        var item = new ItemCustody(Item, "officer-ana", null);
        var busy = item with { ActiveHandoverId = Handover };
        var clerk = HandoverTarget.Person("clerk-ben");

        Assert.Equal(
            new RequestInvalid("to.id", "Must match ^[A-Za-z0-9][A-Za-z0-9._@-]{0,127}$."),
            HandoverRules.Request(
                "officer-ana",
                item,
                HandoverTarget.Person("system:expiry"),
                null,
                Now,
                Handover
            )
        );
        Assert.Equal(
            "to",
            Assert
                .IsType<RequestInvalid>(
                    HandoverRules.Request(
                        "officer-ana",
                        item,
                        HandoverTarget.Person("officer-ana"),
                        null,
                        Now,
                        Handover
                    )
                )
                .Field
        );
        Assert.IsType<RequestInvalid>(
            HandoverRules.Request(
                "officer-ana",
                item,
                HandoverTarget.Person("officer-ana"),
                null,
                Now,
                Handover
            )
        );
        Assert.Equal(
            "expiresInSeconds",
            Assert
                .IsType<RequestInvalid>(
                    HandoverRules.Request("officer-ana", item, clerk, 29, Now, Handover)
                )
                .Field
        );
        Assert.IsType<RequestInvalid>(
            HandoverRules.Request("officer-ana", item, clerk, 604_801, Now, Handover)
        );
        Assert.IsType<RequestInvalid>(
            HandoverRules.Request("officer-ana", item, clerk, 30, Timestamp.MaxValue, Handover)
        );

        // Validation before not-holder before active-request-exists.
        Assert.IsType<RequestInvalid>(
            HandoverRules.Request("clerk-cas", busy, clerk, 1, Now, Handover)
        );
        Assert.IsType<RequestNotHolder>(
            HandoverRules.Request("clerk-cas", busy, clerk, null, Now, Handover)
        );
        Assert.Equal(
            new RequestActiveExists(Handover),
            HandoverRules.Request("officer-ana", busy, clerk, null, Now, Handover)
        );

        // A request to a unit the requester belongs to is allowed; only a request to oneself is not.
        Assert.IsType<RequestGranted>(
            HandoverRules.Request(
                "officer-ana",
                item,
                HandoverTarget.Unit("officer-ana"),
                null,
                Now,
                Handover
            )
        );
    }

    [Theory]
    [InlineData(null, 86_400)]
    [InlineData(30, 30)]
    [InlineData(604_800, 604_800)]
    public void RequestSetsExpiryFromTheDatabaseClock(int? expiresIn, int expectedSeconds)
    {
        var item = new ItemCustody(Item, "officer-ana", null);
        var to = HandoverTarget.Unit("evidence-room");
        var granted = Assert.IsType<RequestGranted>(
            HandoverRules.Request("officer-ana", item, to, expiresIn, Now, Handover)
        );

        Assert.Equal(
            Now.Micros + (expectedSeconds * 1_000_000L),
            granted.Handover.ExpiresAt.Micros
        );
        Assert.Equal(HandoverStatus.Pending, granted.Handover.Status);
        Assert.Equal(EntryKind.HandoverRequested, granted.Entry.Kind);
        Assert.Equal(
            Payloads.HandoverRequested(Handover, to, granted.Handover.ExpiresAt),
            granted.Entry.Payload
        );
        Assert.IsType<CodecOk<LedgerEntry>>(ChainAppender.Append(ChainHead.Empty, granted.Entry));
    }

    [Fact]
    public void ResolveChecksRunInOrderAndBuildTheEntry()
    {
        var unit = HandoverTarget.Unit("evidence-room");
        var expiresAt = Timestamp.FromMicros(Now.Micros + 30_000_000);
        var pending = Pending("officer-ana", unit, expiresAt);
        var clerk = new Caller("clerk-ben", ["forensic-lab", "evidence-room"]);
        var outsider = new Caller("clerk-cas", ["forensic-lab"]);

        Assert.Equal(
            new ResolveNotEligible(),
            HandoverRules.Accept(pending, outsider, Timestamp.MaxValue)
        );
        Assert.Equal(
            new ResolveOverdue(expiresAt),
            HandoverRules.Accept(pending, clerk, expiresAt)
        );

        var accepted = Assert.IsType<ResolveGranted>(
            HandoverRules.Accept(pending, clerk, Timestamp.FromMicros(expiresAt.Micros - 1))
        );
        Assert.Equal(Payloads.HandoverAccepted(Handover, "evidence-room"), accepted.Entry.Payload);
        Assert.Equal(HandoverStatus.Accepted, accepted.Handover.Status);
        Assert.Equal("clerk-ben", accepted.Handover.ResolvedBy);

        // Not eligible comes before already resolved; already resolved before overdue.
        Assert.Equal(
            new ResolveNotEligible(),
            HandoverRules.Decline(accepted.Handover, outsider, Now)
        );
        Assert.Equal(
            new ResolveAlreadyResolved(HandoverStatus.Accepted),
            HandoverRules.Decline(accepted.Handover, clerk, Timestamp.MaxValue)
        );

        var person = Pending("officer-ana", HandoverTarget.Person("clerk-ben"), expiresAt);
        var toPerson = Assert.IsType<ResolveGranted>(
            HandoverRules.Accept(person, Caller.Person("clerk-ben"), Now)
        );
        Assert.Equal(Payloads.HandoverAccepted(Handover, ""), toPerson.Entry.Payload);

        var declined = Assert.IsType<ResolveGranted>(
            HandoverRules.Decline(person, Caller.Person("clerk-ben"), Now)
        );
        Assert.Equal(EntryKind.HandoverDeclined, declined.Entry.Kind);
        Assert.Equal(
            new ExpireAlreadyResolved(HandoverStatus.Declined),
            HandoverRules.Expire(declined.Handover, Timestamp.MaxValue)
        );
        Assert.Equal(
            new ExpireNotDue(expiresAt),
            HandoverRules.Expire(person, Timestamp.FromMicros(expiresAt.Micros - 1))
        );
        Assert.IsType<ExpireGranted>(HandoverRules.Expire(person, expiresAt));
    }
}
