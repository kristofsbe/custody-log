using System.Text.Json;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;
using CustodyLog.Core.Verification;

namespace CustodyLog.Core.Tests;

/// <summary>
/// The independent oracle: every case in contracts/ledger-vectors.json, produced by the Python reference
/// implementation, must be reproduced byte for byte or with the same error code and findings.
/// </summary>
public sealed class VectorTests
{
    public static TheoryData<string> SingleVectorNames => Names("vectors");

    public static TheoryData<string> InvalidDecodeNames => Names("invalidDecode");

    public static TheoryData<string> InvalidEncodeNames => Names("invalidEncode");

    public static TheoryData<string> NonCanonicalNames => Names("nonCanonicalPayloadJson");

    public static TheoryData<string> VerifierCaseNames => Names("verifier", "cases");

    [Fact]
    public void GenesisMatches()
    {
        var genesis = Vectors.Root.GetProperty("genesis");
        Assert.Equal(genesis.Str("hash"), Hash32.Genesis.ToString());
        Assert.Equal(
            genesis.Str("hash"),
            Hash32.Sha256(System.Text.Encoding.ASCII.GetBytes(genesis.Str("input"))).ToString()
        );
        Assert.Equal(1, Vectors.Root.GetProperty("formatVersion").GetInt32());
    }

    [Fact]
    public void EveryVectorListIsCovered()
    {
        Assert.Equal(15, SingleVectorNames.Count);
        Assert.Equal(10, Vectors.Array("chain", "entries").Count());
        Assert.Equal(27, InvalidDecodeNames.Count);
        Assert.Equal(9, InvalidEncodeNames.Count);
        Assert.Equal(11, NonCanonicalNames.Count);
        Assert.Equal(15, VerifierCaseNames.Count);
    }

    [Theory]
    [MemberData(nameof(SingleVectorNames))]
    public void SingleVectorEncodesDecodesAndHashes(string name) =>
        AssertEntryVector(Find("vectors", name), checkMicros: true);

    [Fact]
    public void GoldenChainLinksAndReproducesEveryEntry()
    {
        var entries = Vectors.Array("chain", "entries").ToList();
        var head = ChainHead.Empty;
        foreach (var vector in entries)
        {
            var decoded = AssertEntryVector(vector, checkMicros: false);
            Assert.Equal(head.Seq + 1, decoded.Seq);
            Assert.Equal(head.Hash, decoded.PrevHash);

            var draft = new EntryDraft(
                decoded.Kind,
                decoded.ItemId,
                decoded.Actor,
                decoded.OccurredAt,
                decoded.Payload
            );
            var appended = ChainAppender.Append(head, draft).Value;
            Assert.Equal(decoded, appended);
            head = appended.Head;
        }

        var chain = Vectors.Root.GetProperty("chain");
        Assert.Equal(chain.GetProperty("headSeq").GetUInt64(), head.Seq);
        Assert.Equal(chain.Str("headHash"), head.Hash.ToString());
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("crossoverCheckpoint")]
    public void CheckpointSignedBytesMatch(string name)
    {
        var vector = Vectors.Root.GetProperty(name);
        var fields = vector.GetProperty("fields");
        Assert.Equal(
            CheckpointFields.FormatVersion,
            fields.GetProperty("formatVersion").GetInt32()
        );
        Assert.True(Hash32.TryParse(fields.Str("headHash"), out var head));
        Assert.True(Timestamp.TryParse(fields.Str("signedAt"), out var signedAt));
        Assert.Equal(vector.GetProperty("signedAtMicros").GetInt64(), signedAt.Micros);

        var checkpoint = new CheckpointFields(
            fields.GetProperty("seq").GetUInt64(),
            head,
            fields.Str("keyId"),
            signedAt
        );
        var signed = checkpoint.SignedBytes().Value;
        Assert.Equal(vector.Str("signedBytesHex"), Hex.Encode(signed));
        Assert.Equal(vector.Str("signedBytesSha256"), Hash32.Sha256(signed).ToString());
        Assert.Equal(vector.Str("blobName"), CheckpointDocument.BlobName(checkpoint.Seq));
        Assert.True(CheckpointDocument.TryParseBlobName(vector.Str("blobName"), out var blobSeq));
        Assert.Equal(checkpoint.Seq, blobSeq);

        var entries = Vectors.Array("chain", "entries").ToList();
        Assert.Equal(
            entries[(int)checkpoint.Seq - 1].Str("entryHash"),
            checkpoint.HeadHash.ToString()
        );
    }

    [Theory]
    [MemberData(nameof(InvalidDecodeNames))]
    public void InvalidDecodeGivesTheSameErrorCode(string name)
    {
        var vector = Find("invalidDecode", name);
        var result = EntryCodec.Decode(Vectors.HexBytes(vector.Str("hex")));
        var failed = Assert.IsType<CodecFailed<LedgerEntry>>(result);
        Assert.Equal(vector.Str("error"), failed.Error.SpecCode);
    }

    [Theory]
    [MemberData(nameof(InvalidEncodeNames))]
    public void InvalidEncodeGivesTheSameErrorCode(string name)
    {
        var vector = Find("invalidEncode", name);
        var (fields, error) = Vectors.EntryFieldsOf(vector.GetProperty("entry"));
        if (fields is not null)
        {
            var failed = Assert.IsType<CodecFailed<byte[]>>(EntryCodec.Encode(fields));
            error = failed.Error.SpecCode;
        }

        Assert.Equal(vector.Str("error"), error);
    }

    [Theory]
    [MemberData(nameof(NonCanonicalNames))]
    public void NonCanonicalPayloadTextIsRejected(string name)
    {
        var text = Find("nonCanonicalPayloadJson", name).Str("text");
        Assert.False(CanonicalPayloadJson.TryParseCanonical(text, out _));
    }

    [Theory]
    [MemberData(nameof(VerifierCaseNames))]
    public void VerifierCaseGivesTheSameFindingsAndExitCode(string name)
    {
        var vector = Find("verifier", "cases", name);
        var checkpoints = vector
            .GetProperty("checkpoints")
            .EnumerateArray()
            .Select(Vectors.CheckpointOf);
        var rows = vector.GetProperty("rows").EnumerateArray().Select(Vectors.RowOf);

        var report = ChainVerifier.CaptureCheckpoints(checkpoints).Verify(rows);

        Assert.Equal(
            vector.GetProperty("findings").EnumerateArray().Select(f => f.GetString()),
            report.Lines
        );
        Assert.Equal(vector.GetProperty("exitCode").GetInt32(), report.ExitCode);
    }

    [Fact]
    public void NfcAndNfdDescriptionsHashDifferently()
    {
        var nfc = Find("vectors", "description-nfc");
        var nfd = Find("vectors", "description-nfd");
        var nfcEntry = EntryCodec.Decode(Vectors.HexBytes(nfc.Str("encodingHex"))).Value;
        var nfdEntry = EntryCodec.Decode(Vectors.HexBytes(nfd.Str("encodingHex"))).Value;

        Assert.NotEqual(nfcEntry.EntryHash, nfdEntry.EntryHash);
        nfcEntry.Payload.TryGetValue("description", out var composed);
        nfdEntry.Payload.TryGetValue("description", out var decomposed);
        // Same visible text, different code points: no normalization anywhere.
        Assert.Equal("Caf\u00e9", composed);
        Assert.Equal("Cafe\u0301", decomposed);
    }

    private static LedgerEntry AssertEntryVector(JsonElement vector, bool checkMicros)
    {
        var entryJson = vector.GetProperty("entry");
        var (fields, error) = Vectors.EntryFieldsOf(entryJson);
        Assert.Null(error);

        var encoded = EntryCodec.Encode(fields!).Value;
        Assert.Equal(vector.Str("encodingHex"), Hex.Encode(encoded));
        Assert.Equal(vector.Str("entryHash"), Hash32.Sha256(encoded).ToString());
        Assert.Equal(vector.Str("entryHash"), entryJson.Str("entryHash"));

        var decoded = EntryCodec.Decode(encoded).Value;
        Assert.Equal(fields, decoded.ToFields());
        Assert.Equal(vector.Str("entryHash"), decoded.EntryHash.ToString());
        Assert.Equal(entryJson.Str("occurredAt"), decoded.OccurredAt.ToString());
        Assert.Equal(encoded, EntryCodec.Encode(decoded));

        var json = CanonicalPayloadJson.Write(decoded.Payload);
        Assert.Equal(vector.Str("canonicalPayloadJson"), json);
        Assert.True(CanonicalPayloadJson.TryParseCanonical(json, out var reparsed));
        Assert.Equal(decoded.Payload, reparsed);

        if (checkMicros)
        {
            Assert.Equal(
                vector.GetProperty("occurredAtMicros").GetInt64(),
                decoded.OccurredAt.Micros
            );
        }

        var created = LedgerEntry.Create(
            decoded.Seq,
            decoded.Kind,
            decoded.ItemId,
            decoded.Actor,
            decoded.OccurredAt,
            decoded.Payload,
            decoded.PrevHash
        );
        Assert.Equal(decoded, created.Value);
        return decoded;
    }

    private static JsonElement Find(params string[] pathAndName)
    {
        var path = pathAndName[..^1];
        var name = pathAndName[^1];
        return Vectors.Array(path).Single(v => v.Str("name") == name);
    }

    private static TheoryData<string> Names(params string[] path) =>
        [.. Vectors.Array(path).Select(v => v.Str("name"))];
}
