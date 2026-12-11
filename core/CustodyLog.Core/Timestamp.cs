using System.Globalization;

namespace CustodyLog.Core;

/// <summary>
/// A UTC instant with microsecond precision: microseconds since 1970-01-01T00:00:00Z, proleptic Gregorian,
/// no leap seconds, in the range 0001-01-01T00:00:00.000000Z to 9999-12-31T23:59:59.999999Z
/// (docs/ledger-encoding.md section 1). <c>default</c> is the Unix epoch, which is in range.
/// </summary>
public readonly struct Timestamp : IEquatable<Timestamp>, IComparable<Timestamp>
{
    /// <summary>0001-01-01T00:00:00.000000Z.</summary>
    public const long MinMicros = -62_135_596_800_000_000;

    /// <summary>9999-12-31T23:59:59.999999Z.</summary>
    public const long MaxMicros = 253_402_300_799_999_999;

    private const long TicksPerMicro = 10;
    private const long UnixEpochTicks = 621_355_968_000_000_000;
    private const int TextLength = 27;

    private Timestamp(long micros) => Micros = micros;

    /// <summary>Microseconds since the Unix epoch.</summary>
    public long Micros { get; }

    /// <summary>The earliest valid timestamp.</summary>
    public static Timestamp MinValue => new(MinMicros);

    /// <summary>The latest valid timestamp.</summary>
    public static Timestamp MaxValue => new(MaxMicros);

    /// <summary>True when <paramref name="micros"/> is in the valid range.</summary>
    public static bool IsInRange(long micros) => micros is >= MinMicros and <= MaxMicros;

    /// <summary>Wraps a microsecond count. Returns false outside the valid range.</summary>
    public static bool TryFromMicros(long micros, out Timestamp timestamp)
    {
        timestamp = IsInRange(micros) ? new Timestamp(micros) : default;
        return IsInRange(micros);
    }

    /// <summary>Wraps a microsecond count.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside the valid range.</exception>
    public static Timestamp FromMicros(long micros) =>
        TryFromMicros(micros, out var timestamp)
            ? timestamp
            : throw new ArgumentOutOfRangeException(nameof(micros), micros, "Outside 0001..9999.");

    /// <summary>The instant, truncated toward negative infinity to whole microseconds.</summary>
    public static Timestamp FromDateTimeOffset(DateTimeOffset value) =>
        new(FloorToMicros(value.UtcTicks - UnixEpochTicks));

    /// <summary>
    /// Reads <paramref name="value"/> as UTC whatever its <see cref="DateTime.Kind"/> (database columns come back
    /// as <see cref="DateTimeKind.Unspecified"/>), truncated toward negative infinity to whole microseconds.
    /// </summary>
    public static Timestamp FromUtcDateTime(DateTime value) =>
        new(FloorToMicros(value.Ticks - UnixEpochTicks));

    /// <summary>The same instant as a <see cref="DateTimeOffset"/> with offset zero.</summary>
    public DateTimeOffset ToDateTimeOffset() =>
        new(UnixEpochTicks + (Micros * TicksPerMicro), TimeSpan.Zero);

    /// <summary>The same instant as a <see cref="DateTime"/> of kind <see cref="DateTimeKind.Utc"/>.</summary>
    public DateTime ToUtcDateTime() =>
        new(UnixEpochTicks + (Micros * TicksPerMicro), DateTimeKind.Utc);

    /// <summary>Adds whole seconds. Returns false when the result leaves the valid range.</summary>
    public bool TryAddSeconds(long seconds, out Timestamp result)
    {
        result = default;
        const long microsPerSecond = 1_000_000;
        if (
            seconds > (MaxMicros - MinMicros) / microsPerSecond
            || seconds < (MinMicros - MaxMicros) / microsPerSecond
        )
        {
            return false;
        }

        return TryFromMicros(Micros + (seconds * microsPerSecond), out result);
    }

    /// <summary>Canonical text form <c>YYYY-MM-DDTHH:MM:SS.ffffffZ</c>.</summary>
    public override string ToString() =>
        ToUtcDateTime()
            .ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'ffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses exactly the canonical text form: four-digit year, six fractional digits, uppercase <c>T</c> and
    /// <c>Z</c>, no offset, ASCII digits only, a real calendar date, no leap second.
    /// </summary>
    public static bool TryParse(string? text, out Timestamp timestamp)
    {
        timestamp = default;
        if (text is null || text.Length != TextLength)
        {
            return false;
        }

        if (
            text[4] != '-'
            || text[7] != '-'
            || text[10] != 'T'
            || text[13] != ':'
            || text[16] != ':'
            || text[19] != '.'
            || text[26] != 'Z'
        )
        {
            return false;
        }

        if (
            !TryDigits(text, 0, 4, out var year)
            || !TryDigits(text, 5, 2, out var month)
            || !TryDigits(text, 8, 2, out var day)
            || !TryDigits(text, 11, 2, out var hour)
            || !TryDigits(text, 14, 2, out var minute)
            || !TryDigits(text, 17, 2, out var second)
            || !TryDigits(text, 20, 6, out var fraction)
        )
        {
            return false;
        }

        if (
            year < 1
            || month is < 1 or > 12
            || day < 1
            || day > DateTime.DaysInMonth(year, month)
            || hour > 23
            || minute > 59
            || second > 59
        )
        {
            return false;
        }

        var ticks =
            new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).Ticks
            + (fraction * TicksPerMicro);
        timestamp = new Timestamp((ticks - UnixEpochTicks) / TicksPerMicro);
        return true;
    }

    public bool Equals(Timestamp other) => Micros == other.Micros;

    public override bool Equals(object? obj) => obj is Timestamp other && Equals(other);

    public override int GetHashCode() => Micros.GetHashCode();

    public int CompareTo(Timestamp other) => Micros.CompareTo(other.Micros);

    public static bool operator ==(Timestamp left, Timestamp right) => left.Equals(right);

    public static bool operator !=(Timestamp left, Timestamp right) => !left.Equals(right);

    public static bool operator <(Timestamp left, Timestamp right) => left.Micros < right.Micros;

    public static bool operator <=(Timestamp left, Timestamp right) => left.Micros <= right.Micros;

    public static bool operator >(Timestamp left, Timestamp right) => left.Micros > right.Micros;

    public static bool operator >=(Timestamp left, Timestamp right) => left.Micros >= right.Micros;

    private static long FloorToMicros(long ticksSinceEpoch) =>
        ticksSinceEpoch >= 0
            ? ticksSinceEpoch / TicksPerMicro
            : ((ticksSinceEpoch + 1) / TicksPerMicro) - 1;

    private static bool TryDigits(string text, int start, int count, out int value)
    {
        value = 0;
        for (var i = start; i < start + count; i++)
        {
            var c = text[i];
            if (c is < '0' or > '9')
            {
                return false;
            }

            value = (value * 10) + (c - '0');
        }

        return true;
    }
}
