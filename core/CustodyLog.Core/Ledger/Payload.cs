using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace CustodyLog.Core.Ledger;

/// <summary>
/// The payload of an entry: string keys to string values, keys unique and kept in ascending order of their
/// UTF-8 bytes (the encoding order). Immutable, compared by value. Key-set and length rules are checked by
/// <see cref="EntryCodec"/>, not here.
/// </summary>
public sealed class Payload : IEquatable<Payload>
{
    private readonly KeyValuePair<string, string>[] _pairs;
    private readonly IReadOnlyList<KeyValuePair<string, string>> _view;

    private Payload(KeyValuePair<string, string>[] sortedUniquePairs)
    {
        _pairs = sortedUniquePairs;
        _view = Array.AsReadOnly(sortedUniquePairs);
    }

    /// <summary>The payload with no pairs.</summary>
    public static Payload Empty { get; } = new([]);

    /// <summary>The pairs in ascending UTF-8 byte order of their keys.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Pairs => _view;

    /// <summary>Number of pairs.</summary>
    public int Count => _pairs.Length;

    /// <summary>Builds a payload from pairs in any order. Returns false when a key occurs twice.</summary>
    public static bool TryCreate(
        IEnumerable<KeyValuePair<string, string>> pairs,
        [NotNullWhen(true)] out Payload? payload
    )
    {
        ArgumentNullException.ThrowIfNull(pairs);
        payload = null;
        var sorted = pairs.ToArray();
        foreach (var pair in sorted)
        {
            ArgumentNullException.ThrowIfNull(pair.Key, nameof(pairs));
            ArgumentNullException.ThrowIfNull(pair.Value, nameof(pairs));
        }

        Array.Sort(sorted, (x, y) => Utf8Ordinal.Comparer.Compare(x.Key, y.Key));
        for (var i = 1; i < sorted.Length; i++)
        {
            if (string.Equals(sorted[i - 1].Key, sorted[i].Key, StringComparison.Ordinal))
            {
                return false;
            }
        }

        payload = new Payload(sorted);
        return true;
    }

    /// <summary>Builds a payload from pairs in any order.</summary>
    /// <exception cref="ArgumentException">A key occurs twice.</exception>
    public static Payload Create(IEnumerable<KeyValuePair<string, string>> pairs) =>
        TryCreate(pairs, out var payload)
            ? payload
            : throw new ArgumentException("Payload keys must be unique.", nameof(pairs));

    /// <summary>Builds a payload from (key, value) tuples in any order.</summary>
    /// <exception cref="ArgumentException">A key occurs twice.</exception>
    public static Payload Of(params ReadOnlySpan<(string Key, string Value)> pairs)
    {
        var list = new List<KeyValuePair<string, string>>(pairs.Length);
        foreach (var (key, value) in pairs)
        {
            list.Add(new KeyValuePair<string, string>(key, value));
        }

        return Create(list);
    }

    /// <summary>Wraps pairs that are already sorted and unique (decoder and parser use only).</summary>
    internal static Payload FromSortedUnique(KeyValuePair<string, string>[] pairs) => new(pairs);

    /// <summary>Looks up a value by key (ordinal).</summary>
    public bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        foreach (var pair in _pairs)
        {
            if (string.Equals(pair.Key, key, StringComparison.Ordinal))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    public bool Equals(Payload? other)
    {
        if (other is null || other._pairs.Length != _pairs.Length)
        {
            return false;
        }

        for (var i = 0; i < _pairs.Length; i++)
        {
            if (
                !string.Equals(_pairs[i].Key, other._pairs[i].Key, StringComparison.Ordinal)
                || !string.Equals(_pairs[i].Value, other._pairs[i].Value, StringComparison.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as Payload);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var pair in _pairs)
        {
            hash.Add(pair.Key, StringComparer.Ordinal);
            hash.Add(pair.Value, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    /// <summary>Debug form: <c>{key=value, ...}</c>. Not the stored form; see <see cref="CanonicalPayloadJson"/>.</summary>
    public override string ToString()
    {
        var text = new StringBuilder("{");
        for (var i = 0; i < _pairs.Length; i++)
        {
            text.Append(i == 0 ? "" : ", ")
                .Append(_pairs[i].Key)
                .Append('=')
                .Append(_pairs[i].Value);
        }

        return text.Append('}').ToString();
    }
}
