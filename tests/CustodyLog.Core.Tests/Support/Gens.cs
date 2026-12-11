using System.Text;
using CsCheck;
using CustodyLog.Core.Handovers;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Verification;

namespace CustodyLog.Core.Tests.Support;

/// <summary>Generators for ledger values. Strings mix ASCII, JSON-special characters, BMP and astral code points.</summary>
internal static class Gens
{
    /// <summary>One Unicode scalar value as a string (1 or 2 UTF-16 code units), biased toward edge cases.</summary>
    public static readonly Gen<string> Scalar = Gen.Frequency(
        (6, Gen.Char['a', 'z'].Select(c => c.ToString())),
        (2, Gen.Char[' ', '~'].Select(c => c.ToString())),
        (2, Gen.OneOf("\"", "\\", "/", "\u007f", "\u2028", "\u2029", "\u00e9", "\ufeff")),
        (2, Gen.Char['\u0000', '\u001f'].Select(c => c.ToString())),
        (
            2,
            Gen.Int[0x80, 0xFFFF]
                .Where(cp => cp is < 0xD800 or > 0xDFFF)
                .Select(char.ConvertFromUtf32)
        ),
        (1, Gen.Int[0x10000, 0x10FFFF].Select(char.ConvertFromUtf32))
    );

    /// <summary>A well-formed string of 0..<paramref name="maxScalars"/> scalars.</summary>
    public static Gen<string> Text(int minScalars, int maxScalars) =>
        Scalar.Array[minScalars, maxScalars].Select(parts => string.Concat(parts));

    /// <summary>A well-formed string of at most <paramref name="maxBytes"/> UTF-8 bytes, sometimes exactly at the limit.</summary>
    public static Gen<string> TextUpTo(int maxBytes, bool allowEmpty) =>
        Gen.Frequency(
            (8, Text(allowEmpty ? 0 : 1, Math.Min(maxBytes / 4, 24))),
            (1, Gen.Int[allowEmpty ? 0 : 1, maxBytes].Select(n => new string('x', n))),
            (1, Gen.OneOf(new string('x', maxBytes), new string('é', maxBytes / 2)))
        );

    public static readonly Gen<Hash32> Hash = Gen
        .Byte.Array[Hash32.Length]
        .Select(b => Hash32.FromBytes(b));

    public static readonly Gen<Timestamp> Time = Gen.Frequency(
        (8, Gen.Long[Timestamp.MinMicros, Timestamp.MaxMicros].Select(Timestamp.FromMicros)),
        (2, Gen.Long[1_700_000_000_000_000, 1_900_000_000_000_000].Select(Timestamp.FromMicros)),
        (
            1,
            Gen.OneOf(
                Timestamp.MinValue,
                Timestamp.MaxValue,
                Timestamp.FromMicros(-1),
                Timestamp.FromMicros(0)
            )
        )
    );

    public static readonly Gen<ulong> Seq = Gen.Frequency(
        (8, Gen.ULong[1, 1_000_000]),
        (2, Gen.ULong[1, ulong.MaxValue])
    );

    public static readonly Gen<string> Actor = TextUpTo(
        EntryCodec.MaxActorBytes,
        allowEmpty: false
    );

    /// <summary>Payload with exactly the key set of <paramref name="kind"/>.</summary>
    public static Gen<Payload> PayloadFor(EntryKind kind) =>
        TextUpTo(EntryCodec.MaxValueBytes, allowEmpty: true)
            .Array[kind.PayloadKeys().Count]
            .Select(values =>
                Payload.Create(
                    kind.PayloadKeys().Zip(values, (k, v) => new KeyValuePair<string, string>(k, v))
                )
            );

    /// <summary>Any payload: 0..8 pairs with arbitrary unique keys (for the canonical JSON properties).</summary>
    public static readonly Gen<Payload> AnyPayload = Gen.Select(Text(1, 6), Text(0, 12))
        .Array[0, 8]
        .Select(pairs =>
        {
            var unique = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in pairs)
            {
                unique.TryAdd(key, value);
            }

            return Payload.Create(unique);
        });

    public static readonly Gen<EntryKind> Kind = Gen.OneOf([.. EntryKinds.All]);

    public static readonly Gen<EntryDraft> Draft = Kind.SelectMany(kind =>
        Gen.Select(Gen.Guid, Actor, Time, PayloadFor(kind), (item, actor, at, payload) =>
            new EntryDraft(kind, item, actor, at, payload)
        )
    );

    /// <summary>A valid entry anywhere in the u64 seq range.</summary>
    public static readonly Gen<LedgerEntry> Entry = Gen.Select(
        Seq,
        Draft,
        Hash,
        (seq, draft, prev) =>
            LedgerEntry
                .Create(
                    seq,
                    draft.Kind,
                    draft.ItemId,
                    draft.Actor,
                    draft.OccurredAt,
                    draft.Payload,
                    prev
                )
                .Value
    );

    /// <summary>A valid chain of 1..<paramref name="maxLength"/> entries from genesis.</summary>
    public static Gen<IReadOnlyList<LedgerEntry>> Chain(int maxLength) =>
        Draft
            .Array[1, maxLength]
            .Select(drafts => ChainAppender.AppendAll(ChainHead.Empty, drafts).Value);

    /// <summary>Stored rows of a chain, as an honest writer stores them.</summary>
    public static IReadOnlyList<StoredLedgerRow> Rows(IReadOnlyList<LedgerEntry> chain) =>
        [.. chain.Select(StoredLedgerRow.From)];

    /// <summary>A person or unit id matching the API pattern, with mixed case.</summary>
    public static readonly Gen<string> PersonId = Gen.Select(
        Gen.Char.AlphaNumeric,
        Gen.String[Gen.OneOf(Gen.Char.AlphaNumeric, Gen.OneOf('.', '_', '@', '-')), 0, 20],
        (first, rest) => first + rest
    );

    public static readonly Gen<HandoverTarget> Target = Gen.Select(Gen.Bool, PersonId, (unit, id) =>
        unit ? HandoverTarget.Unit(id) : HandoverTarget.Person(id)
    );

    /// <summary>Prints rows compactly for property failures.</summary>
    public static string Print(IEnumerable<StoredLedgerRow> rows)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            text.Append("\n  ")
                .Append(row.Seq)
                .Append(' ')
                .Append(row.Kind)
                .Append(' ')
                .Append(row.Actor)
                .Append(' ')
                .Append(row.PayloadJson)
                .Append(" prev=")
                .Append(Hex.Encode(row.PrevHash.Span)[..8])
                .Append(" hash=")
                .Append(Hex.Encode(row.EntryHash.Span)[..8]);
        }

        return text.ToString();
    }
}
