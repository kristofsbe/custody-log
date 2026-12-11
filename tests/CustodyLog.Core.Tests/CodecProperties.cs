using CsCheck;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;

namespace CustodyLog.Core.Tests;

/// <summary>Properties of the entry codec and its primitives. Pure code: 10,000 runs per seed, 3 seeds.</summary>
public sealed class CodecProperties
{
    [Fact]
    public void DecodeOfEncodeIsTheSameEntry() => Prop.ForAll(Gens.Entry, entry =>
        {
            var bytes = EntryCodec.Encode(entry);
            var decoded = EntryCodec.Decode(bytes).Value;
            Assert.Equal(entry, decoded);
            Assert.Equal(entry.EntryHash, Hash32.Sha256(bytes));
        });

    [Fact]
    public void AnyMutatedEncodingEitherFailsOrIsItselfCanonical() =>
        Prop.ForAll(Gen.Select(Gens.Entry, Gen.Int, Gen.Byte, Gen.Int[0, 3]), t =>
        {
            var (entry, position, value, operation) = t;
            var bytes = EntryCodec.Encode(entry).ToList();
            var index = (int)((uint)position % (uint)bytes.Count);
            switch (operation)
            {
                case 0:
                    bytes[index] = value;
                    break;
                case 1:
                    bytes.RemoveRange(index, bytes.Count - index);
                    break;
                case 2:
                    bytes.Insert(index, value);
                    break;
                default:
                    bytes.RemoveAt(index);
                    break;
            }

            var mutated = bytes.ToArray();
            if (EntryCodec.Decode(mutated) is CodecOk<LedgerEntry> ok)
            {
                // Only one byte string encodes an entry: whatever decodes re-encodes to the same bytes.
                Assert.Equal(mutated, EntryCodec.Encode(ok.Value));
                Assert.Equal(Hash32.Sha256(mutated), ok.Value.EntryHash);
            }
        });

    [Fact]
    public void TimestampTextRoundTripsOverTheWholeRange() => Prop.ForAll(Gens.Time, time =>
        {
            var text = time.ToString();
            Assert.Equal(27, text.Length);
            Assert.True(Timestamp.TryParse(text, out var parsed));
            Assert.Equal(time, parsed);
            Assert.Equal(time, Timestamp.FromDateTimeOffset(time.ToDateTimeOffset()));
            Assert.Equal(time, Timestamp.FromUtcDateTime(time.ToUtcDateTime()));
        });

    [Fact]
    public void SubMicrosecondTicksTruncateTowardNegativeInfinity() =>
        Prop.ForAll(Gen.Select(Gens.Time, Gen.Int[0, 9]), t =>
        {
            var (time, extraTicks) = t;
            var withTicks = time.ToUtcDateTime()
                .AddTicks(time == Timestamp.MaxValue ? 0 : extraTicks);
            Assert.Equal(time, Timestamp.FromUtcDateTime(withTicks));
            Assert.Equal(time, Timestamp.FromDateTimeOffset(new DateTimeOffset(withTicks)));
        });

    [Fact]
    public void HashTextRoundTrips() => Prop.ForAll(Gens.Hash, hash =>
        {
            var text = hash.ToString();
            Assert.True(Hash32.TryParse(text, out var parsed));
            Assert.Equal(hash, parsed);
            Assert.Equal(hash, Hash32.FromBytes(hash.ToArray()));
            if (text.Any(c => c is >= 'a' and <= 'f'))
            {
                Assert.False(Hash32.TryParse(text.ToUpperInvariant(), out _));
            }
        });

    [Fact]
    public void Utf8OrderIsUtf8ByteOrder() =>
        Prop.ForAll(Gen.Select(Gens.Text(0, 6), Gens.Text(0, 6)), t =>
        {
            var (a, b) = t;
            Assert.True(Utf8Ordinal.TryGetBytes(a, out var ab));
            Assert.True(Utf8Ordinal.TryGetBytes(b, out var bb));
            Assert.Equal(
                Math.Sign(ab.AsSpan().SequenceCompareTo(bb)),
                Math.Sign(Utf8Ordinal.Comparer.Compare(a, b))
            );
        });
}
