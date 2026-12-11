namespace CustodyLog.Core.Ledger;

/// <summary>Error codes of the codec (docs/ledger-encoding.md section 5).</summary>
public enum CodecErrorCode
{
    /// <summary><c>truncated</c>: a read past the end of the input.</summary>
    Truncated = 0,

    /// <summary><c>bad-magic</c>.</summary>
    BadMagic,

    /// <summary><c>unknown-version</c>: format version is not 1.</summary>
    UnknownVersion,

    /// <summary><c>bad-seq</c>: seq is 0.</summary>
    BadSeq,

    /// <summary><c>too-long</c>: a field is over its byte limit.</summary>
    TooLong,

    /// <summary><c>empty-field</c>: a field that must not be empty is empty.</summary>
    EmptyField,

    /// <summary><c>invalid-utf8</c>: not well-formed UTF-8 (or a string with a lone surrogate).</summary>
    InvalidUtf8,

    /// <summary><c>unknown-kind</c>: not a v1 kind.</summary>
    UnknownKind,

    /// <summary><c>bad-item-id</c>: not a lowercase canonical UUID.</summary>
    BadItemId,

    /// <summary><c>bad-timestamp</c>: outside the valid range, or text not in canonical form.</summary>
    BadTimestamp,

    /// <summary><c>too-many-pairs</c>: more than 64 payload pairs.</summary>
    TooManyPairs,

    /// <summary><c>duplicate-key</c>.</summary>
    DuplicateKey,

    /// <summary><c>unsorted-keys</c>.</summary>
    UnsortedKeys,

    /// <summary><c>payload-schema</c>: the key set differs from the kind's key set.</summary>
    PayloadSchema,

    /// <summary><c>trailing-bytes</c>: bytes left after the payload.</summary>
    TrailingBytes,
}

/// <summary>A codec failure: the spec error code plus a human-readable detail.</summary>
public sealed record CodecError(CodecErrorCode Code, string Detail)
{
    /// <summary>The error code as written in the spec and the test vectors, for example <c>too-long</c>.</summary>
    public string SpecCode =>
        Code switch
        {
            CodecErrorCode.Truncated => "truncated",
            CodecErrorCode.BadMagic => "bad-magic",
            CodecErrorCode.UnknownVersion => "unknown-version",
            CodecErrorCode.BadSeq => "bad-seq",
            CodecErrorCode.TooLong => "too-long",
            CodecErrorCode.EmptyField => "empty-field",
            CodecErrorCode.InvalidUtf8 => "invalid-utf8",
            CodecErrorCode.UnknownKind => "unknown-kind",
            CodecErrorCode.BadItemId => "bad-item-id",
            CodecErrorCode.BadTimestamp => "bad-timestamp",
            CodecErrorCode.TooManyPairs => "too-many-pairs",
            CodecErrorCode.DuplicateKey => "duplicate-key",
            CodecErrorCode.UnsortedKeys => "unsorted-keys",
            CodecErrorCode.PayloadSchema => "payload-schema",
            CodecErrorCode.TrailingBytes => "trailing-bytes",
            _ => throw new InvalidOperationException($"Unmapped codec error {Code}."),
        };

    public override string ToString() => $"{SpecCode}: {Detail}";
}

/// <summary>Result of a codec operation: <see cref="CodecOk{T}"/> or <see cref="CodecFailed{T}"/>.</summary>
public abstract record CodecResult<T>
{
    private protected CodecResult() { }

    /// <summary>The value; throws with the codec error when this is a failure.</summary>
    /// <exception cref="InvalidOperationException">This result is a <see cref="CodecFailed{T}"/>.</exception>
    public abstract T Value { get; }
}

/// <summary>Success.</summary>
public sealed record CodecOk<T> : CodecResult<T>
{
    private readonly T _value;

    public CodecOk(T value) => _value = value;

    public override T Value => _value;
}

/// <summary>Failure with the first failing check's error.</summary>
public sealed record CodecFailed<T>(CodecError Error) : CodecResult<T>
{
    public override T Value => throw new InvalidOperationException(Error.ToString());
}
