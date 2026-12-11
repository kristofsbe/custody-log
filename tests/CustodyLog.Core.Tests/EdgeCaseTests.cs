using System.Buffers.Binary;
using System.Text;
using CsCheck;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Handovers;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;
using CustodyLog.Core.Verification;

namespace CustodyLog.Core.Tests;

/// <summary>Boundaries and error paths that the vectors and properties do not reach on their own.</summary>
public sealed class EdgeCaseTests
{
    private static readonly Guid Item = Guid.Parse("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d");
    private static readonly Timestamp At = Timestamp.FromMicros(1_773_480_000_000_000);

    [Fact]
    public void TimestampParseAcceptsOnlyCanonicalText() =>
        Prop.ForAll(Gen.Select(Gens.Time, Gen.Int[0, 26], Gen.Char[' ', '~']), t =>
        {
            var (time, index, replacement) = t;
            var text = time.ToString().ToCharArray();
            text[index] = replacement;
            var corrupted = new string(text);
            if (Timestamp.TryParse(corrupted, out var parsed))
            {
                Assert.Equal(corrupted, parsed.ToString());
            }
        });

    [Theory]
    [InlineData("2026-03-14T09:20:00.000000Z", true)]
    [InlineData("0001-01-01T00:00:00.000000Z", true)]
    [InlineData("9999-12-31T23:59:59.999999Z", true)]
    [InlineData("2024-02-29T00:00:00.000000Z", true)]
    [InlineData("2026-02-29T00:00:00.000000Z", false)]
    [InlineData("0000-01-01T00:00:00.000000Z", false)]
    [InlineData("2026-00-14T09:20:00.000000Z", false)]
    [InlineData("2026-13-14T09:20:00.000000Z", false)]
    [InlineData("2026-03-00T09:20:00.000000Z", false)]
    [InlineData("2026-03-32T09:20:00.000000Z", false)]
    [InlineData("2026-03-14T24:00:00.000000Z", false)]
    [InlineData("2026-03-14T09:60:00.000000Z", false)]
    [InlineData("2026-03-14T23:59:60.000000Z", false)]
    [InlineData("2026-03-14t09:20:00.000000Z", false)]
    [InlineData("2026-03-14T09:20:00.000000z", false)]
    [InlineData("2026-03-14 09:20:00.000000Z", false)]
    [InlineData("2026/03-14T09:20:00.000000Z", false)]
    [InlineData("2026-03/14T09:20:00.000000Z", false)]
    [InlineData("2026-03-14T09-20:00.000000Z", false)]
    [InlineData("2026-03-14T09:20-00.000000Z", false)]
    [InlineData("2026-03-14T09:20:00,000000Z", false)]
    [InlineData("2026-03-14T09:20:00.00000aZ", false)]
    [InlineData("2026-03-14T09:20:00.0000000Z", false)]
    [InlineData("2026-03-14T09:20:00.000000+", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TimestampTextExamples(string? text, bool valid) =>
        Assert.Equal(valid, Timestamp.TryParse(text, out _));

    [Fact]
    public void TimestampRangeAndArithmetic()
    {
        Assert.False(Timestamp.TryFromMicros(Timestamp.MinMicros - 1, out var below));
        Assert.Equal(default, below);
        Assert.False(Timestamp.TryFromMicros(Timestamp.MaxMicros + 1, out _));
        Assert.True(Timestamp.TryFromMicros(Timestamp.MinMicros, out var min));
        Assert.Equal(Timestamp.MinValue, min);
        Assert.Throws<ArgumentOutOfRangeException>(() => Timestamp.FromMicros(long.MaxValue));
        Assert.Equal("1969-12-31T23:59:59.999999Z", Timestamp.FromMicros(-1).ToString());

        Assert.True(At.TryAddSeconds(30, out var later));
        Assert.Equal(At.Micros + 30_000_000, later.Micros);
        Assert.True(At.TryAddSeconds(-30, out var earlier));
        Assert.Equal(At.Micros - 30_000_000, earlier.Micros);
        Assert.False(Timestamp.MaxValue.TryAddSeconds(1, out _));
        Assert.False(Timestamp.MinValue.TryAddSeconds(-1, out _));
        Assert.False(At.TryAddSeconds(long.MaxValue, out _));
        Assert.False(At.TryAddSeconds(long.MinValue, out _));
        Assert.True(Timestamp.MinValue.TryAddSeconds(315_537_897_599, out var top));
        Assert.Equal(Timestamp.MaxMicros - 999_999, top.Micros);
        Assert.False(Timestamp.MinValue.TryAddSeconds(315_537_897_600, out _));

        var same = Timestamp.FromMicros(At.Micros);
        Assert.True(earlier < At && At <= same && At > earlier && At >= same && earlier != At);
        Assert.False(At < earlier || earlier > At || At <= earlier || earlier >= At);
        Assert.False(At > same || At < same);
        Assert.Equal(-1, earlier.CompareTo(At));
        Assert.Equal(At.GetHashCode(), Timestamp.FromMicros(At.Micros).GetHashCode());
        Assert.True(At.Equals((object)Timestamp.FromMicros(At.Micros)));
        Assert.False(At.Equals((object)At.Micros));
        Assert.Equal(DateTimeKind.Utc, At.ToUtcDateTime().Kind);
        Assert.Equal(TimeSpan.Zero, At.ToDateTimeOffset().Offset);
        Assert.Equal(
            Timestamp.FromMicros(-1),
            Timestamp.FromUtcDateTime(new DateTime(621_355_967_999_999_999, DateTimeKind.Utc))
        );
        Assert.Equal(
            Timestamp.FromMicros(-1),
            Timestamp.FromUtcDateTime(new DateTime(621_355_967_999_999_990, DateTimeKind.Utc))
        );
        Assert.Equal(
            Timestamp.FromMicros(-2),
            Timestamp.FromUtcDateTime(new DateTime(621_355_967_999_999_989, DateTimeKind.Utc))
        );
        Assert.Equal(
            Timestamp.FromMicros(0),
            Timestamp.FromUtcDateTime(
                new DateTime(621_355_968_000_000_009, DateTimeKind.Unspecified)
            )
        );
    }

    [Fact]
    public void HashBasics()
    {
        var bytes = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var hash = Hash32.FromBytes(bytes);
        Assert.Equal(bytes, hash.ToArray());
        Assert.Equal(Hex.Encode(bytes), hash.ToString());
        Assert.False(Hash32.TryFromBytes(bytes.AsSpan(0, 31), out _));
        Assert.False(Hash32.TryFromBytes([.. bytes, 0], out _));
        Assert.Throws<ArgumentException>(() => Hash32.FromBytes(bytes.AsSpan(0, 31)));
        Assert.Throws<ArgumentException>(() => hash.CopyTo(new byte[31]));
        var wide = new byte[33];
        hash.CopyTo(wide);
        Assert.Equal(bytes, wide[..32]);
        Assert.False(Hash32.TryParse(null, out _));
        Assert.False(Hash32.TryParse(hash.ToString()[..62], out _));
        Assert.False(Hash32.TryParse(hash + "00", out _));
        Assert.True(
            hash == Hash32.FromBytes(bytes) && hash != default && !hash.Equals((object)bytes)
        );
        Assert.Equal(hash.GetHashCode(), Hash32.FromBytes(bytes).GetHashCode());

        // Each of the four 8-byte words takes part in equality.
        for (var i = 0; i < 32; i += 8)
        {
            var other = (byte[])bytes.Clone();
            other[i] ^= 1;
            Assert.NotEqual(hash, Hash32.FromBytes(other));
        }
    }

    [Fact]
    public void Utf8OrderEdgeCases()
    {
        var order = Utf8Ordinal.Comparer;
        Assert.Equal(0, order.Compare(null, null));
        Assert.True(order.Compare(null, "") < 0);
        Assert.True(order.Compare("", null) > 0);
        Assert.Equal(0, order.Compare("ab", "ab"));
        Assert.True(order.Compare("a", "ab") < 0);
        Assert.True(order.Compare("ab", "a") > 0);

        // U+FFFF sorts before U+1F512 by UTF-8 bytes, after it by UTF-16 code units.
        Assert.True(order.Compare("\uffff", "\U0001F512") < 0);
        Assert.True(string.CompareOrdinal("\uffff", "\U0001F512") > 0);

        // A shared astral prefix is skipped as one code point.
        Assert.True(order.Compare("\U0001F512a", "\U0001F512b") < 0);
        Assert.True(order.Compare("\U0001F512\U0001F513", "\U0001F512\U0001F512") > 0);
        Assert.Equal(0, order.Compare("x\U0001F512", "x\U0001F512"));

        // Lone surrogates sort where their code unit would.
        Assert.True(order.Compare("\ud7ff", "\ud800") < 0);
        Assert.True(order.Compare("\ud800", "\ue000") < 0);
        Assert.True(order.Compare("\udbff", "\U00010000") < 0);
        Assert.True(order.Compare("\ud800x", "\ud800y") < 0);

        Assert.False(Utf8Ordinal.TryGetBytes("a\ud800", out _));
        Assert.True(Utf8Ordinal.TryGetBytes("\U0001F512", out var four));
        Assert.Equal(4, four.Length);
        Assert.False(Utf8Ordinal.TryGetString([0xC0, 0xAF], out _));
        Assert.True(Utf8Ordinal.TryGetString([0xF0, 0x9F, 0x94, 0x92], out var text));
        Assert.Equal("\U0001F512", text);
    }

    [Fact]
    public void FieldLimitsAreExactOnBothSides()
    {
        // At the limit: accepted by the length check, so the next check decides.
        Assert.Equal("unknown-kind", EncodeError(Fields(kind: new string('K', 64))));
        Assert.Equal("too-long", EncodeError(Fields(kind: new string('K', 65))));
        Assert.Equal("unknown-kind", DecodeError(Raw(kind: new string('K', 64))));
        Assert.Equal("too-long", DecodeError(Raw(kind: new string('K', 65))));

        var keyAtLimit = Payload.Of((new string('k', 64), ""));
        Assert.Equal("payload-schema", EncodeError(Fields(payload: keyAtLimit)));
        Assert.Equal(
            "too-long",
            EncodeError(Fields(payload: Payload.Of((new string('k', 65), ""))))
        );
        Assert.Equal("payload-schema", DecodeError(Raw(pairs: [(new string('k', 64), "")])));

        Assert.Equal("empty-field", DecodeError(Raw(itemId: "")));
        Assert.Equal("payload-schema", EncodeError(Fields(payload: Pairs(64))));
        Assert.Equal("too-many-pairs", EncodeError(Fields(payload: Pairs(65))));
        Assert.Equal(
            "payload-schema",
            DecodeError(Raw(pairs: [.. Pairs(64).Pairs.Select(p => (p.Key, p.Value))]))
        );

        Assert.Equal("empty-field", EncodeError(Fields(kind: "")));
        Assert.Equal("invalid-utf8", EncodeError(Fields(kind: "Item\ud800")));
        Assert.Equal("empty-field", EncodeError(Fields(itemId: "")));
        Assert.Equal("too-long", EncodeError(Fields(itemId: "{" + Item + "}")));
        Assert.Equal("bad-item-id", EncodeError(Fields(itemId: Item.ToString().Replace('-', '_'))));
        Assert.Equal("empty-field", EncodeError(Fields(payload: Payload.Of(("", "x")))));
        Assert.Equal(
            "invalid-utf8",
            EncodeError(Fields(payload: Payload.Of(("handoverId", "\udc00"))))
        );
        Assert.Equal(
            "bad-timestamp",
            EncodeError(Fields() with { OccurredAtMicros = Timestamp.MinMicros - 1 })
        );
        Assert.Equal("unknown-version", EncodeError(Fields() with { FormatVersion = 2 }));
        Assert.Equal("bad-seq", EncodeError(Fields() with { Seq = 0 }));
        Assert.Null(EncodeError(Fields() with { Seq = ulong.MaxValue }));
        Assert.Null(EncodeError(Fields() with { OccurredAtMicros = Timestamp.MinMicros }));
    }

    [Fact]
    public void EveryProperPrefixOfAnEncodingIsTruncated()
    {
        foreach (var kind in EntryKinds.All)
        {
            var payload = Payload.Create(
                kind.PayloadKeys().Select(k => new KeyValuePair<string, string>(k, "v"))
            );
            var bytes = EntryCodec.Encode(
                LedgerEntry.Create(7, kind, Item, "clerk-ben", At, payload, Hash32.Genesis).Value
            );
            for (var length = 0; length < bytes.Length; length++)
            {
                Assert.Equal("truncated", DecodeError(bytes[..length]));
            }

            Assert.Null(DecodeError(bytes));
            Assert.Equal("trailing-bytes", DecodeError([.. bytes, 0]));
        }
    }

    [Fact]
    public void PayloadBuildersMatchTheV1KeySets()
    {
        var handover = Guid.Parse("4f3e2d1c-0b9a-4877-8665-544332211000");
        var built = new (EntryKind Kind, Payload Payload)[]
        {
            (EntryKind.ItemRegistered, Payloads.ItemRegistered("CASE-1", "Laptop")),
            (
                EntryKind.HandoverRequested,
                Payloads.HandoverRequested(handover, HandoverTarget.Unit("evidence-room"), At)
            ),
            (EntryKind.HandoverAccepted, Payloads.HandoverAccepted(handover, "")),
            (EntryKind.HandoverDeclined, Payloads.HandoverDeclined(handover)),
            (EntryKind.HandoverExpired, Payloads.HandoverExpired(handover)),
        };
        foreach (var (kind, payload) in built)
        {
            Assert.Equal(kind.PayloadKeys(), payload.Pairs.Select(p => p.Key));
            Assert.IsType<CodecOk<LedgerEntry>>(
                LedgerEntry.Create(1, kind, Item, "clerk-ben", At, payload, Hash32.Genesis)
            );
        }

        Assert.Equal(
            "{\"caseRef\":\"CASE-1\",\"description\":\"Laptop\"}",
            CanonicalPayloadJson.Write(built[0].Payload)
        );
        Assert.Equal(
            "{\"expiresAt\":\"2026-03-14T09:20:00.000000Z\",\"handoverId\":\"4f3e2d1c-0b9a-4877-8665-544332211000\",\"toId\":\"evidence-room\",\"toKind\":\"unit\"}",
            CanonicalPayloadJson.Write(built[1].Payload)
        );
        Assert.Equal(
            "{\"handoverId\":\"4f3e2d1c-0b9a-4877-8665-544332211000\",\"unit\":\"\"}",
            CanonicalPayloadJson.Write(built[2].Payload)
        );
        Assert.Equal(["caseRef", "description"], EntryKind.ItemRegistered.PayloadKeys());
        Assert.Equal(
            ["expiresAt", "handoverId", "toId", "toKind"],
            EntryKind.HandoverRequested.PayloadKeys()
        );
        Assert.Equal(["handoverId", "unit"], EntryKind.HandoverAccepted.PayloadKeys());
        Assert.Equal(["handoverId"], EntryKind.HandoverDeclined.PayloadKeys());
        Assert.Equal(["handoverId"], EntryKind.HandoverExpired.PayloadKeys());
        Assert.Equal(5, EntryKinds.All.Distinct().Count());
    }

    [Theory]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d", true)]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6", false)]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6dd", false)]
    [InlineData("0b5c7e2a03f41-4c8e-9a6d-1e2f3a4b5c6d", false)]
    [InlineData("0b5c7e2a-3f4104c8e-9a6d-1e2f3a4b5c6d", false)]
    [InlineData("0b5c7e2a-3f41-4c8e09a6d-1e2f3a4b5c6d", false)]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d01e2f3a4b5c6d", false)]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6g", false)]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6D", false)]
    [InlineData("-b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d", false)]
    [InlineData("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c-d", false)]
    [InlineData("/b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d", false)]
    [InlineData(":b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d", false)]
    [InlineData("`b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d", false)]
    public void LowercaseUuidPattern(string text, bool valid) =>
        Assert.Equal(valid, EntryCodec.IsLowercaseUuid(text));

    [Fact]
    public void EntryAndAppenderErrorPaths()
    {
        var failed = LedgerEntry.Create(
            1,
            EntryKind.HandoverDeclined,
            Item,
            "",
            At,
            Payloads.HandoverDeclined(Item),
            Hash32.Genesis
        );
        Assert.Equal(
            CodecErrorCode.EmptyField,
            Assert.IsType<CodecFailed<LedgerEntry>>(failed).Error.Code
        );
        Assert.Throws<InvalidOperationException>(() => failed.Value);

        var draft = new EntryDraft(
            EntryKind.HandoverDeclined,
            Item,
            "clerk-ben",
            At,
            Payloads.HandoverDeclined(Item)
        );
        var last = ChainAppender.Append(new ChainHead(ulong.MaxValue, Hash32.Genesis), draft);
        Assert.Equal(
            CodecErrorCode.BadSeq,
            Assert.IsType<CodecFailed<LedgerEntry>>(last).Error.Code
        );
        var nearLast = ChainAppender
            .Append(new ChainHead(ulong.MaxValue - 1, Hash32.Genesis), draft)
            .Value;
        Assert.Equal(ulong.MaxValue, nearLast.Seq);

        var stopped = ChainAppender.AppendAll(
            ChainHead.Empty,
            [draft, draft with { Actor = "" }, draft]
        );
        Assert.Equal(
            CodecErrorCode.EmptyField,
            Assert.IsType<CodecFailed<IReadOnlyList<LedgerEntry>>>(stopped).Error.Code
        );

        Assert.Throws<ArgumentException>(() => StoredLedgerRow.From(nearLast));
        Assert.Equal(new ChainHead(0, Hash32.Genesis), ChainHead.Empty);
        Assert.Equal(1, nearLast.FormatVersion);
        Assert.Equal("ItemRegistered", EntryKind.ItemRegistered.WireName());
        Assert.False(EntryKinds.TryParse("itemregistered", out _));
        Assert.False(EntryKinds.TryParse(null, out _));
    }

    [Fact]
    public void CodecErrorText()
    {
        var error = new CodecError(CodecErrorCode.TooLong, "65 > 64");
        Assert.Equal("too-long: 65 > 64", error.ToString());
        Assert.All(Enum.GetValues<CodecErrorCode>(), code =>
            Assert.Matches("^[a-z0-9-]+$", new CodecError(code, "").SpecCode)
        );
        Assert.Equal(
            Enum.GetValues<CodecErrorCode>().Length,
            Enum.GetValues<CodecErrorCode>()
                .Select(c => new CodecError(c, "").SpecCode)
                .Distinct()
                .Count()
        );
    }

    [Fact]
    public void PayloadBasics()
    {
        var a = Payload.Of(("b", "2"), ("a", "1"));
        var b = Payload.Create([new("a", "1"), new("b", "2")]);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a.GetHashCode(), Payload.Of(("b", "2"), ("a", "x")).GetHashCode());
        Assert.NotEqual(a.GetHashCode(), Payload.Of(("b", "2"), ("x", "1")).GetHashCode());
        Assert.NotEqual(a.GetHashCode(), Payload.Of(("a", "1"), ("c", "2")).GetHashCode());
        Assert.True(a.Equals((object)b));
        Assert.NotEqual(a, Payload.Of(("a", "1"), ("b", "3")));
        Assert.NotEqual(a, Payload.Of(("a", "1"), ("c", "2")));
        Assert.NotEqual(a, Payload.Of(("a", "1")));
        Assert.False(a.Equals(null));
        Assert.Equal(["a", "b"], a.Pairs.Select(p => p.Key));
        Assert.Equal(2, a.Count);
        Assert.Equal(0, Payload.Empty.Count);
        Assert.True(a.TryGetValue("b", out var value) && value == "2");
        Assert.False(a.TryGetValue("B", out _));
        Assert.Equal("{a=1, b=2}", a.ToString());
        Assert.False(Payload.TryCreate([new("a", "1"), new("a", "2")], out _));
        Assert.Throws<ArgumentException>(() => Payload.Of(("a", "1"), ("a", "1")));
        Assert.Throws<ArgumentNullException>(() => Payload.Of(("a", null!)));
        Assert.Throws<ArgumentNullException>(() => Payload.Of((null!, "a")));
        Assert.Equal("{}", CanonicalPayloadJson.Write(Payload.Empty));
    }

    [Theory]
    [InlineData("{\"a\":\"x")]
    [InlineData("{\"a\":\"\\")]
    [InlineData("{\"a\":\"\\u12\"}")]
    [InlineData("{\"a\":\"\\u12")]
    [InlineData("{\"a\":\"\\x\"}")]
    [InlineData("{\"a\":\"\\u+123\"}")]
    [InlineData("{\"a\"\"x\"}")]
    [InlineData("{\"a\":\"x\"")]
    [InlineData("{\"a\":\"x\" \"b\":\"y\"}")]
    [InlineData("{a:\"x\"}")]
    [InlineData("\"a\"")]
    [InlineData(" ")]
    [InlineData("{\"a\":}")]
    [InlineData("{:\"x\"}")]
    [InlineData("{\"a\":\"\\u}")]
    [InlineData("{\"a\":\"\\x}")]
    [InlineData("{\"a\":\"\u0001}")]
    [InlineData("{\"a\":\"\u001f\"}")]
    public void MalformedJsonIsRejected(string text)
    {
        Assert.False(CanonicalPayloadJson.TryParse(text, out _));
        Assert.False(CanonicalPayloadJson.TryParseCanonical(text, out _));
    }

    [Theory]
    [InlineData("{\"a\":\"\\b\\f\\n\\r\\t\\/\\\\\\\"\"}", "\b\f\n\r\t/\\\"")]
    [InlineData("{\"a\":\"\\u0041\\u00E9\\ud83d\\udd12\"}", "A\u00e9\U0001F512")]
    [InlineData(" {\t\"a\"\r\n:\n\"x\" } ", "x")]
    public void StrictParserReadsAnyValidSpelling(string text, string expected)
    {
        Assert.True(CanonicalPayloadJson.TryParse(" { } ", out var empty));
        Assert.Equal(Payload.Empty, empty);
        ReadsA(text, expected);
    }

    private static void ReadsA(string text, string expected)
    {
        Assert.True(CanonicalPayloadJson.TryParse(text, out var payload));
        Assert.True(payload.TryGetValue("a", out var value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void CheckpointSignedBytesErrors()
    {
        var fields = new CheckpointFields(3, Hash32.Genesis, "k", At);
        Assert.Equal(CodecErrorCode.BadSeq, Error(fields with { Seq = 0 }));
        Assert.Equal(CodecErrorCode.EmptyField, Error(fields with { KeyId = "" }));
        Assert.Equal(CodecErrorCode.TooLong, Error(fields with { KeyId = new string('k', 257) }));
        Assert.Equal(CodecErrorCode.InvalidUtf8, Error(fields with { KeyId = "k\ud800" }));
        var atLimit = (fields with { KeyId = new string('k', 256) }).SignedBytes().Value;
        Assert.Equal(4 + 1 + 8 + 32 + 4 + 256 + 8, atLimit.Length);
        Assert.Equal(256u, BinaryPrimitives.ReadUInt32BigEndian(atLimit.AsSpan(45)));

        static CodecErrorCode Error(CheckpointFields f) =>
            Assert.IsType<CodecFailed<byte[]>>(f.SignedBytes()).Error.Code;
    }

    [Fact]
    public void CheckpointDocumentRejectsMalformedSignatures()
    {
        using var signer = new TestSigner("k");
        using var verifier = signer.TrustingVerifier();
        var fields = new CheckpointFields(3, Hash32.Genesis, "k", At);
        var document = signer.Document(fields);
        var signature = System.Text.Json.Nodes.JsonNode.Parse(document)![
            "signature"
        ]!.GetValue<string>();
        Assert.Equal(86, signature.Length);

        string With(string replacement) =>
            document.Replace(signature, replacement, StringComparison.Ordinal);

        // Padded, standard base64 alphabet, too short, too long, and a last character with non-zero spare bits.
        var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(signature);
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var lastBits =
            signature[..^1]
            + alphabet[alphabet.IndexOf(signature[^1], StringComparison.Ordinal) | 1];
        foreach (
            var bad in new[]
            {
                signature + "==",
                // Standard alphabet: '+' and '/' instead of '-' and '_' (the random signature may have neither).
                "+" + signature[1..],
                "/" + signature[1..],
                signature[..^2],
                signature + "AA",
                lastBits,
                signature[..^1] + "=",
                signature[..^1] + "!",
            }
        )
        {
            Assert.False(CheckpointDocument.TryParse(With(bad), out _, out _), bad);
            Assert.IsType<InvalidCheckpoint>(CheckpointValidator.Validate(3, With(bad), verifier));
        }

        Assert.True(CheckpointDocument.TryParse(document, out _, out var reason), reason);
        Assert.False(CheckpointDocument.TryParse("[]", out _, out _));
        Assert.False(CheckpointDocument.TryParse("{", out _, out _));
        Assert.False(
            CheckpointDocument.TryParse(
                document.Replace("{", "{\"seq\":3,", StringComparison.Ordinal),
                out _,
                out _
            )
        );
        Assert.False(
            CheckpointDocument.TryParse(
                document.Replace("\"seq\":3", "\"seq\":-3", StringComparison.Ordinal),
                out _,
                out _
            )
        );
        Assert.False(
            CheckpointDocument.TryParse(
                document.Replace("\"seq\":3", "\"seq\":\"3\"", StringComparison.Ordinal),
                out _,
                out _
            )
        );
        Assert.False(
            CheckpointDocument.TryParse(
                document.Replace("\"keyId\":\"k\"", "\"keyId\":7", StringComparison.Ordinal),
                out _,
                out _
            )
        );
        Assert.False(
            CheckpointDocument.TryParse(
                document.Replace("\"keyId\":\"k\"", "\"keyId\":\"\"", StringComparison.Ordinal),
                out _,
                out _
            )
        );
        Assert.True(
            CheckpointDocument.TryParse(
                document.Replace("{", "{\"note\":\"ignored\",", StringComparison.Ordinal),
                out _,
                out _
            )
        );
        Assert.IsType<InvalidCheckpoint>(CheckpointValidator.Validate(0, document, verifier));
        Assert.Equal("checkpoints/00000000000000000000.json", CheckpointDocument.BlobName(0));
        Assert.Throws<ArgumentException>(() =>
            CheckpointDocument.Serialize(new SignedCheckpoint(fields, new byte[63]))
        );
        Assert.Throws<ArgumentException>(() =>
            CheckpointDocument.Serialize(
                new SignedCheckpoint(fields with { KeyId = "\ud800" }, new byte[64])
            )
        );

        var escaped = signer.Document(fields with { KeyId = "k\"\\\u0001" });
        Assert.Contains("\"keyId\":\"k\\\"\\\\\\u0001\"", escaped, StringComparison.Ordinal);
        Assert.True(CheckpointDocument.TryParse(escaped, out var parsed, out _));
        Assert.Equal("k\"\\\u0001", parsed.Fields.KeyId);
    }

    [Fact]
    public async Task IssuerRejectsBadSignersAndKeyIds()
    {
        var head = new ChainHead(3, Hash32.Genesis);
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CheckpointIssuer.IssueAsync(new FixedSigner("k", new byte[63]), head, At, ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CheckpointIssuer.IssueAsync(new FixedSigner("", new byte[64]), head, At, ct)
        );
        var issued = await CheckpointIssuer.IssueAsync(
            new FixedSigner("k", new byte[64]),
            head,
            At,
            ct
        );
        Assert.Equal(head.Hash, issued.Checkpoint.Fields.HeadHash);
        Assert.Equal(At, issued.Checkpoint.Fields.SignedAt);
        Assert.Equal("k", issued.Checkpoint.Fields.KeyId);
    }

    [Fact]
    public void VerifierKeyEdgeCases()
    {
        using var signer = new TestSigner("k");
        var spki = signer.PublicKey.ToArray();
        Assert.Throws<ArgumentException>(() =>
            Es256SignatureVerifier.FromSubjectPublicKeyInfo([new("k", (byte[])[.. spki, 0])])
        );
        Assert.Throws<ArgumentException>(() =>
            Es256SignatureVerifier.FromSubjectPublicKeyInfo([new("", spki)])
        );

        var verifier = signer.TrustingVerifier();
        var bytes = Encoding.ASCII.GetBytes("signed");
        var signature = signer.Sign(bytes);
        Assert.True(verifier.Verify("k", bytes, signature));
        Assert.False(verifier.Verify("K", bytes, signature));
        Assert.False(verifier.Verify("k", bytes, signature.AsSpan(0, 63)));
        Assert.False(verifier.Verify("k", bytes, [.. signature, 0]));
        Assert.False(verifier.Verify("k", Encoding.ASCII.GetBytes("Signed"), signature));
        verifier.Dispose();
        Assert.Equal(0, verifier.TrustedKeyCount);
        Assert.False(verifier.Verify("k", bytes, signature));
    }

    [Fact]
    public void VerifierHandlesDegenerateRows()
    {
        var chain = ChainAppender.AppendAll(ChainHead.Empty, [Draft(), Draft()]).Value;
        var rows = Gens.Rows(chain).ToList();
        StoredLedgerRow[] Edited(StoredLedgerRow row) => [rows[0], row];

        Assert.Equal(
            "non-canonical payload at seq 2",
            Line(Edited(rows[1] with { PayloadJson = null! }))
        );
        Assert.Equal("content-changed at seq 2", Line(Edited(rows[1] with { Kind = null! })));
        Assert.Equal("content-changed at seq 2", Line(Edited(rows[1] with { Actor = null! })));
        Assert.Equal(
            "content-changed at seq 2",
            Line(Edited(rows[1] with { PrevHash = rows[1].PrevHash[..31] }))
        );
        Assert.Equal(
            "content-changed at seq 2",
            Line(Edited(rows[1] with { EntryHash = rows[1].EntryHash[..31] }))
        );
        Assert.Equal("link-broken at seq 0", Line([rows[0] with { Seq = 0 }, rows[1]]));

        // Check 3 (cannot be encoded) runs before check 4 (link).
        var flipped = rows[1].PrevHash.ToArray();
        flipped[0] ^= 1;
        Assert.Equal(
            "content-changed at seq 2",
            Line(Edited(rows[1] with { Kind = "ItemDeleted", PrevHash = flipped }))
        );
        Assert.Equal("link-broken at seq 2", Line(Edited(rows[1] with { PrevHash = flipped })));

        var top = ChainAppender
            .Append(new ChainHead(long.MaxValue - 1, Hash32.Genesis), Draft())
            .Value;
        Assert.Equal(long.MaxValue, StoredLedgerRow.From(top).Seq);

        // A checkpoint for seq 0 can never match a row.
        var zero = new ValidCheckpoint(new CheckpointFields(0, Hash32.Genesis, "k", At));
        Assert.Equal(
            ["checkpoint-mismatch at seq 0", "unanchored: seq 1..2"],
            ChainVerifier.CaptureCheckpoints([zero]).Verify(rows).Lines
        );

        // Rows whose seqs are all below 1: nothing is unanchored.
        var negative = ChainVerifier.CaptureCheckpoints([]).Verify([rows[0] with { Seq = -5 }]);
        Assert.Equal(["link-broken at seq -5"], negative.Lines);

        Assert.Equal(VerificationReport.ExitCouldNotRun, 2);
        var captured = ChainVerifier.CaptureCheckpoints([new InvalidCheckpoint(8, "x"), zero]);
        Assert.Equal([0UL, 8UL], captured.Checkpoints.Select(c => c.Seq));

        static string Line(IEnumerable<StoredLedgerRow> rows) =>
            ChainVerifier.CaptureCheckpoints([]).Verify(rows).Lines[0];
    }

    [Fact]
    public void HandoverTargetsAndIds()
    {
        Assert.True(HandoverTargetKinds.IsValidId("a"));
        Assert.True(HandoverTargetKinds.IsValidId("A" + new string('b', 127)));
        Assert.False(HandoverTargetKinds.IsValidId("A" + new string('b', 128)));
        Assert.False(HandoverTargetKinds.IsValidId("-a"));
        Assert.False(HandoverTargetKinds.IsValidId("a b"));
        Assert.False(HandoverTargetKinds.IsValidId("system:expiry"));
        Assert.False(HandoverTargetKinds.IsValidId("a\n"));
        Assert.False(HandoverTargetKinds.IsValidId(""));
        Assert.False(HandoverTargetKinds.IsValidId(null));
        Assert.True(HandoverTargetKinds.IsValidId("clerk.ben_2@lab-1"));

        Assert.True(
            HandoverTargetKinds.TryParse("person", out var person)
                && person == HandoverTargetKind.Person
        );
        Assert.True(
            HandoverTargetKinds.TryParse("unit", out var unit) && unit == HandoverTargetKind.Unit
        );
        Assert.False(HandoverTargetKinds.TryParse("Unit", out _));
        Assert.False(HandoverTargetKinds.TryParse(null, out _));
        Assert.Equal("person", HandoverTargetKind.Person.WireName());
        Assert.Equal("unit", HandoverTargetKind.Unit.WireName());

        Assert.Throws<ArgumentException>(() =>
            HandoverState.Resolved(
                Item,
                Item,
                "a",
                HandoverTarget.Person("b"),
                At,
                At,
                HandoverStatus.Pending,
                At,
                "b"
            )
        );
        var resolved = HandoverState.Resolved(
            Item,
            Item,
            "a",
            HandoverTarget.Person("b"),
            At,
            At,
            HandoverStatus.Declined,
            At,
            "b"
        );
        Assert.Equal(HandoverStatus.Declined, resolved.Status);
        Assert.Equal("b", resolved.ResolvedBy);
        Assert.Equal(At, resolved.ResolvedAt);
    }

    private static EntryDraft Draft() =>
        new(EntryKind.HandoverDeclined, Item, "clerk-ben", At, Payloads.HandoverDeclined(Item));

    private static Payload Pairs(int count) =>
        Payload.Create(
            Enumerable.Range(0, count).Select(i => new KeyValuePair<string, string>($"k{i:D2}", ""))
        );

    private static EntryFields Fields(
        string kind = "HandoverDeclined",
        string? itemId = null,
        Payload? payload = null
    ) =>
        new(
            1,
            1,
            kind,
            itemId ?? Item.ToString(),
            "clerk-ben",
            At.Micros,
            payload ?? Payloads.HandoverDeclined(Item),
            Hash32.Genesis
        );

    private static string? EncodeError(EntryFields fields) =>
        EntryCodec.Encode(fields) is CodecFailed<byte[]> failed ? failed.Error.SpecCode : null;

    private static string? DecodeError(byte[] bytes) =>
        EntryCodec.Decode(bytes) is CodecFailed<LedgerEntry> failed ? failed.Error.SpecCode : null;

    /// <summary>Unchecked encoding with an arbitrary kind and pairs (for limits the encoder would reject earlier).</summary>
    private static byte[] Raw(
        string kind = "HandoverDeclined",
        (string Key, string Value)[]? pairs = null,
        string? itemId = null
    )
    {
        pairs ??= [("handoverId", Item.ToString())];
        var output = new List<byte>();
        output.AddRange("CLE1"u8.ToArray());
        output.Add(1);
        output.AddRange(BigEndian((ulong)1));
        output.AddRange(Hash32.Genesis.ToArray());
        Str(kind);
        Str(itemId ?? Item.ToString());
        Str("clerk-ben");
        output.AddRange(BigEndian((ulong)At.Micros));
        output.AddRange(BigEndian((uint)pairs.Length));
        foreach (var (key, value) in pairs)
        {
            Str(key);
            Str(value);
        }

        return [.. output];

        void Str(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            output.AddRange(BigEndian((uint)bytes.Length));
            output.AddRange(bytes);
        }
    }

    private static byte[] BigEndian(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private sealed class FixedSigner(string keyId, byte[] signature) : IChainSigner
    {
        public string KeyId => keyId;

        public Task<byte[]> SignAsync(
            ReadOnlyMemory<byte> signedBytes,
            CancellationToken cancellationToken
        ) => Task.FromResult(signature);
    }
}
