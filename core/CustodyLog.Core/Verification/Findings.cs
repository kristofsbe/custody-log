using System.Globalization;

namespace CustodyLog.Core.Verification;

/// <summary>One line of the verification report (docs/ledger-encoding.md section 9).</summary>
public abstract record VerificationFinding
{
    private protected VerificationFinding() { }

    /// <summary>The exact report line.</summary>
    public abstract string Line { get; }

    /// <summary>True when the finding means tampering (exit code 1); false for a warning.</summary>
    public virtual bool IsTampering => true;

    public sealed override string ToString() => Line;

    private protected static string Format(FormattableString text) =>
        text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The first failure of the chain walk. At most one per report.</summary>
public abstract record ChainFinding : VerificationFinding
{
    private protected ChainFinding(long seq) => Seq = seq;

    /// <summary>The seq the finding names: the first damaged row, gap or broken link.</summary>
    public long Seq { get; }
}

/// <summary><c>content-changed at seq N</c>: the columns cannot be encoded, or they hash to something other than the stored entry hash.</summary>
public sealed record ContentChanged : ChainFinding
{
    public ContentChanged(long seq)
        : base(seq) { }

    public override string Line => Format($"content-changed at seq {Seq}");
}

/// <summary><c>link-broken at seq N</c>: prev hash differs from the previous entry hash, or a seq repeats.</summary>
public sealed record LinkBroken : ChainFinding
{
    public LinkBroken(long seq)
        : base(seq) { }

    public override string Line => Format($"link-broken at seq {Seq}");
}

/// <summary><c>missing seq N</c>: a gap; N is the first missing seq.</summary>
public sealed record MissingSeq : ChainFinding
{
    public MissingSeq(long seq)
        : base(seq) { }

    public override string Line => Format($"missing seq {Seq}");
}

/// <summary><c>non-canonical payload at seq N</c>: the stored payload text is not the canonical JSON form.</summary>
public sealed record NonCanonicalPayload : ChainFinding
{
    public NonCanonicalPayload(long seq)
        : base(seq) { }

    public override string Line => Format($"non-canonical payload at seq {Seq}");
}

/// <summary><c>bad-signature checkpoint seq M</c>: the checkpoint is not valid and anchors nothing.</summary>
public sealed record BadSignature(ulong CheckpointSeq) : VerificationFinding
{
    public override string Line => Format($"bad-signature checkpoint seq {CheckpointSeq}");
}

/// <summary>
/// <c>checkpoint-mismatch at seq M</c>: a valid checkpoint with no damage at or before M whose seq is missing
/// from the ledger (truncation) or whose head hash differs from the recomputed head at M (a rewrite).
/// </summary>
public sealed record CheckpointMismatch(ulong CheckpointSeq) : VerificationFinding
{
    public override string Line => Format($"checkpoint-mismatch at seq {CheckpointSeq}");
}

/// <summary>
/// <c>unverifiable: checkpoint seq M (first damage at seq D)</c>: a valid checkpoint at or after the first
/// damage, so there is no verified head at M to compare with. Counts as tampering.
/// </summary>
public sealed record CheckpointUnverifiable(ulong CheckpointSeq, long FirstDamageSeq)
    : VerificationFinding
{
    public override string Line =>
        Format(
            $"unverifiable: checkpoint seq {CheckpointSeq} (first damage at seq {FirstDamageSeq})"
        );
}

/// <summary><c>unanchored: seq A..H</c>: entries after the last valid, matching checkpoint. A warning.</summary>
public sealed record Unanchored(long From, long To) : VerificationFinding
{
    public override string Line => Format($"unanchored: seq {From}..{To}");

    public override bool IsTampering => false;
}
