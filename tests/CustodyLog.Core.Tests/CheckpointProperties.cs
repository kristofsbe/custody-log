using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CsCheck;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;
using CustodyLog.Core.Verification;

namespace CustodyLog.Core.Tests;

/// <summary>
/// Checkpoint documents with real ES256 signatures (P-256, base class library). ECDSA makes these slower than
/// the other pure properties: 1,000 runs per seed, 3 seeds.
/// </summary>
public sealed class CheckpointProperties : IDisposable
{
    private const int SignatureRuns = 1_000;
    private const string KeyId = "local-dev-1";

    private static readonly string[] Members =
    [
        "formatVersion",
        "seq",
        "headHash",
        "keyId",
        "signedAt",
        "alg",
        "signature",
    ];

    private readonly TestSigner _signer = new(KeyId);
    private readonly TestSigner _untrusted = new(KeyId);
    private readonly Es256SignatureVerifier _verifier;

    public CheckpointProperties() => _verifier = _signer.TrustingVerifier();

    private enum Tamper
    {
        DocumentSeq,
        BlobSeq,
        BothSeqs,
        HeadHash,
        UnknownKeyId,
        SignedAt,
        Algorithm,
        FormatVersion,
        SignatureByte,
        SignatureFromOtherCheckpoint,
        MissingMember,
        UntrustedKeySameId,
    }

    private static readonly Gen<CheckpointFields> Fields = Gen.Select(
        Gen.ULong[1, 1_000_000],
        Gens.Hash,
        Gens.Time,
        (seq, head, at) => new CheckpointFields(seq, head, KeyId, at)
    );

    [Fact]
    public void SignedCheckpointIsValidAndRoundTrips() =>
        Prop.ForAll(
            Fields,
            fields =>
            {
                var document = _signer.Document(fields);
                Assert.True(
                    CheckpointDocument.TryParse(document, out var parsed, out var reason),
                    reason
                );
                Assert.Equal(fields, parsed.Fields);
                Assert.Equal(document, CheckpointDocument.Serialize(parsed));

                var status = CheckpointValidator.Validate(fields.Seq, document, _verifier);
                Assert.Equal(fields, Assert.IsType<ValidCheckpoint>(status).Fields);
            },
            SignatureRuns
        );

    [Fact]
    public void AnyTamperedCheckpointIsBadSignatureAndAnchorsNothing() =>
        Prop.ForAll(
            Gen.Select(Fields, Gen.Enum<Tamper>(), Gen.Int),
            t =>
            {
                var (fields, tamper, seed) = t;
                var random = new Random(seed);
                var (blobSeq, document) = Apply(fields, tamper, random);

                var status = CheckpointValidator.Validate(blobSeq, document, _verifier);

                var invalid = Assert.IsType<InvalidCheckpoint>(status);
                Assert.Equal(blobSeq, invalid.Seq);

                // In a report it is a bad-signature line and anchors nothing.
                var chain = Gens.Rows(ChainAppender.AppendAll(ChainHead.Empty, [Draft()]).Value);
                var report = ChainVerifier.CaptureCheckpoints([status]).Verify(chain);
                Assert.Equal(
                    [$"bad-signature checkpoint seq {blobSeq}", "unanchored: seq 1..1"],
                    report.Lines
                );
                Assert.Equal(1, report.ExitCode);
            },
            SignatureRuns,
            print: t => $"{t.Item2} on {t.Item1}"
        );

    [Fact]
    public async Task IssuedCheckpointAnchorsTheChainItWasSignedOver()
    {
        var chain = ChainAppender.AppendAll(ChainHead.Empty, [Draft(), Draft(), Draft()]).Value;
        var issued = await CheckpointIssuer.IssueAsync(
            _signer,
            chain[1].Head,
            Timestamp.FromMicros(1_773_483_720_000_000),
            TestContext.Current.CancellationToken
        );

        Assert.Equal("checkpoints/00000000000000000002.json", issued.BlobName);
        Assert.True(CheckpointDocument.TryParseBlobName(issued.BlobName, out var blobSeq));
        var status = CheckpointValidator.Validate(blobSeq, issued.Document, _verifier);
        Assert.IsType<ValidCheckpoint>(status);

        var report = ChainVerifier.CaptureCheckpoints([status]).Verify(Gens.Rows(chain));
        Assert.Equal(["ok", "unanchored: seq 3..3"], report.Lines);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            CheckpointIssuer.IssueAsync(
                _signer,
                ChainHead.Empty,
                default,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    public void VerifierRejectsKeysThatAreNotP256()
    {
        using var p384 = new TestSigner("p384", ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => p384.TrustingVerifier());
        Assert.Throws<ArgumentException>(() =>
            Es256SignatureVerifier.FromSubjectPublicKeyInfo([
                new("a", _signer.PublicKey),
                new("a", _signer.PublicKey),
            ])
        );
        Assert.Equal(1, _verifier.TrustedKeyCount);
    }

    [Theory]
    [InlineData("checkpoints/00000000000000000003.json", true, 3UL)]
    [InlineData("checkpoints/18446744073709551615.json", true, ulong.MaxValue)]
    [InlineData("checkpoints/18446744073709551616.json", false, 0UL)]
    [InlineData("checkpoints/3.json", false, 0UL)]
    [InlineData("checkpoints/0000000000000000000a.json", false, 0UL)]
    [InlineData("other/00000000000000000003.json", false, 0UL)]
    [InlineData("checkpoints/00000000000000000003.JSON", false, 0UL)]
    public void BlobNames(string name, bool ok, ulong seq)
    {
        Assert.Equal(ok, CheckpointDocument.TryParseBlobName(name, out var parsed));
        Assert.Equal(seq, parsed);
    }

    public void Dispose()
    {
        _verifier.Dispose();
        _signer.Dispose();
        _untrusted.Dispose();
    }

    private static EntryDraft Draft() =>
        new(
            EntryKind.HandoverDeclined,
            Guid.Empty,
            "clerk-ben",
            Timestamp.FromMicros(0),
            Payloads.HandoverDeclined(Guid.Empty)
        );

    private (ulong BlobSeq, string Document) Apply(
        CheckpointFields fields,
        Tamper tamper,
        Random random
    )
    {
        var document = _signer.Document(fields);
        var json = JsonNode.Parse(document)!.AsObject();
        var other = fields.Seq + (ulong)random.Next(1, 1000);
        switch (tamper)
        {
            case Tamper.DocumentSeq:
                json["seq"] = other;
                return (fields.Seq, json.ToJsonString());
            case Tamper.BlobSeq:
                return (other, document);
            case Tamper.BothSeqs:
                json["seq"] = other;
                return (other, json.ToJsonString());
            case Tamper.HeadHash:
                var head = fields.HeadHash.ToArray();
                head[random.Next(head.Length)] ^= (byte)random.Next(1, 256);
                json["headHash"] = Hex.Encode(head);
                return (fields.Seq, json.ToJsonString());
            case Tamper.UnknownKeyId:
                json["keyId"] = new[] { "local-dev-2", "Local-dev-1", "local-dev-1 ", "" }[
                    random.Next(4)
                ];
                return (fields.Seq, json.ToJsonString());
            case Tamper.SignedAt:
                var micros =
                    fields.SignedAt.Micros + (fields.SignedAt == Timestamp.MaxValue ? -1 : 1);
                json["signedAt"] =
                    random.Next(2) == 0
                        ? Timestamp.FromMicros(micros).ToString()
                        : fields.SignedAt.ToString()[..^1];
                return (fields.Seq, json.ToJsonString());
            case Tamper.Algorithm:
                json["alg"] = new[] { "ES384", "es256", "none", "" }[random.Next(4)];
                return (fields.Seq, json.ToJsonString());
            case Tamper.FormatVersion:
                json["formatVersion"] = random.Next(3) switch
                {
                    0 => JsonValue.Create(2),
                    1 => JsonValue.Create("1"),
                    _ => JsonValue.Create(1.5),
                };
                return (fields.Seq, json.ToJsonString());
            case Tamper.SignatureByte:
                var signature = System.Buffers.Text.Base64Url.DecodeFromChars(
                    json["signature"]!.GetValue<string>()
                );
                signature[random.Next(signature.Length)] ^= (byte)random.Next(1, 256);
                json["signature"] = System.Buffers.Text.Base64Url.EncodeToString(signature);
                return (fields.Seq, json.ToJsonString());
            case Tamper.SignatureFromOtherCheckpoint:
                var otherDocument = _signer.Document(fields with { Seq = other });
                json["signature"] = JsonNode.Parse(otherDocument)!["signature"]!.GetValue<string>();
                return (fields.Seq, json.ToJsonString());
            case Tamper.MissingMember:
                json.Remove(Members[random.Next(Members.Length)]);
                return (fields.Seq, json.ToJsonString());
            default:
                return (fields.Seq, _untrusted.Document(fields));
        }
    }
}
