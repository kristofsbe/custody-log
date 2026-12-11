using CustodyLog.Core.Ledger;

namespace CustodyLog.Core.Checkpoints;

/// <summary>A checkpoint as the verifier sees it: valid (it can anchor the chain) or not.</summary>
public abstract record CheckpointStatus
{
    private protected CheckpointStatus(ulong seq) => Seq = seq;

    /// <summary>The seq from the blob name.</summary>
    public ulong Seq { get; }
}

/// <summary>Every rule of docs/ledger-encoding.md section 8 holds and the signature verifies under a trusted key.</summary>
public sealed record ValidCheckpoint : CheckpointStatus
{
    public ValidCheckpoint(CheckpointFields fields)
        : base((fields ?? throw new ArgumentNullException(nameof(fields))).Seq) => Fields = fields;

    /// <summary>The signed fields; <see cref="CheckpointFields.Seq"/> equals the blob name's seq.</summary>
    public CheckpointFields Fields { get; }
}

/// <summary>Not valid; reported as <c>bad-signature checkpoint seq M</c> and anchors nothing.</summary>
public sealed record InvalidCheckpoint : CheckpointStatus
{
    public InvalidCheckpoint(ulong seq, string reason)
        : base(seq) => Reason = reason;

    /// <summary>Why it is not valid (for logs; the report line is fixed).</summary>
    public string Reason { get; }
}

/// <summary>Decides whether one stored checkpoint is valid.</summary>
public static class CheckpointValidator
{
    /// <summary>
    /// Valid when the document parses (<see cref="CheckpointDocument.TryParse"/>), its seq equals
    /// <paramref name="blobSeq"/>, and <paramref name="verifier"/> accepts the signature over the signed bytes
    /// rebuilt from the document.
    /// </summary>
    public static CheckpointStatus Validate(
        ulong blobSeq,
        string documentText,
        ICheckpointSignatureVerifier verifier
    )
    {
        ArgumentNullException.ThrowIfNull(documentText);
        ArgumentNullException.ThrowIfNull(verifier);
        if (blobSeq == 0)
        {
            return new InvalidCheckpoint(blobSeq, "checkpoints are only written for seq >= 1");
        }

        if (!CheckpointDocument.TryParse(documentText, out var checkpoint, out var reason))
        {
            return new InvalidCheckpoint(blobSeq, reason);
        }

        if (checkpoint.Fields.Seq != blobSeq)
        {
            return new InvalidCheckpoint(blobSeq, "document seq differs from the blob name");
        }

        var signedBytes = checkpoint.Fields.SignedBytes().Value;
        return verifier.Verify(checkpoint.Fields.KeyId, signedBytes, checkpoint.Signature.Span)
            ? new ValidCheckpoint(checkpoint.Fields)
            : new InvalidCheckpoint(blobSeq, "signature does not verify under a trusted key");
    }
}

/// <summary>A checkpoint ready to store: blob name, document text and its content.</summary>
public sealed record IssuedCheckpoint(
    string BlobName,
    string Document,
    SignedCheckpoint Checkpoint
);

/// <summary>Signs the head of the chain.</summary>
public static class CheckpointIssuer
{
    /// <summary>
    /// Signs <paramref name="committedHead"/>, which must be a head that is already committed to the ledger
    /// (never an in-flight append), so a checkpoint can never be ahead of what a later reader sees.
    /// </summary>
    /// <exception cref="ArgumentException">The head is the empty ledger, the key id breaks its limits, or the signer returned something other than 64 bytes.</exception>
    public static async Task<IssuedCheckpoint> IssueAsync(
        IChainSigner signer,
        ChainHead committedHead,
        Timestamp signedAt,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(signer);
        if (committedHead.Seq == 0)
        {
            throw new ArgumentException(
                "Checkpoints are only written for seq >= 1.",
                nameof(committedHead)
            );
        }

        var fields = new CheckpointFields(
            committedHead.Seq,
            committedHead.Hash,
            signer.KeyId,
            signedAt
        );
        var signedBytes = fields.SignedBytes() switch
        {
            CodecOk<byte[]> ok => ok.Value,
            CodecFailed<byte[]> failed => throw new ArgumentException(
                "Key id cannot be signed: " + failed.Error,
                nameof(signer)
            ),
            _ => throw new InvalidOperationException("Unknown codec result."),
        };

        var signature = await signer.SignAsync(signedBytes, cancellationToken);
        if (signature is not { Length: CheckpointDocument.SignatureLength })
        {
            throw new ArgumentException(
                "The signer must return a 64-byte IEEE P1363 signature.",
                nameof(signer)
            );
        }

        var checkpoint = new SignedCheckpoint(fields, signature);
        return new IssuedCheckpoint(
            CheckpointDocument.BlobName(fields.Seq),
            CheckpointDocument.Serialize(checkpoint),
            checkpoint
        );
    }
}
