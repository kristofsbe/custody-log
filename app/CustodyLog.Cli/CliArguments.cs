namespace CustodyLog.Cli;

/// <summary>A command line that cannot be run; printed with the usage text, exit code 2.</summary>
internal sealed class UsageException : Exception
{
    public UsageException() { }

    public UsageException(string message)
        : base(message) { }

    public UsageException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>
/// Plain option parsing: <c>--name value</c> or <c>--name=value</c>, flags without a value, repeatable options.
/// Option names are compared ordinally; unknown options are an error.
/// </summary>
internal sealed class CliArguments
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    private CliArguments() { }

    /// <summary>Parses <paramref name="args"/> against the allowed value options and flags.</summary>
    /// <exception cref="UsageException">An unknown option, a missing value or a positional argument.</exception>
    public static CliArguments Parse(
        IReadOnlyList<string> args,
        IReadOnlyCollection<string> valueOptions,
        IReadOnlyCollection<string> flags
    )
    {
        var parsed = new CliArguments();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length == 2)
            {
                throw new UsageException($"unexpected argument '{arg}'");
            }

            var name = arg[2..];
            string? inline = null;
            var equals = name.IndexOf('=', StringComparison.Ordinal);
            if (equals >= 0)
            {
                inline = name[(equals + 1)..];
                name = name[..equals];
            }

            if (flags.Contains(name))
            {
                if (inline is not null)
                {
                    throw new UsageException($"--{name} takes no value");
                }

                parsed._flags.Add(name);
            }
            else if (valueOptions.Contains(name))
            {
                var value = inline;
                if (value is null)
                {
                    if (i + 1 >= args.Count)
                    {
                        throw new UsageException($"--{name} needs a value");
                    }

                    value = args[++i];
                }

                if (!parsed._values.TryGetValue(name, out var list))
                {
                    list = [];
                    parsed._values.Add(name, list);
                }

                list.Add(value);
            }
            else
            {
                throw new UsageException($"unknown option '--{name}'");
            }
        }

        return parsed;
    }

    public bool Has(string flag) => _flags.Contains(flag);

    /// <summary>All values of a repeatable option, in order.</summary>
    public IReadOnlyList<string> All(string name) =>
        _values.TryGetValue(name, out var list) ? list : [];

    /// <summary>The single value of an option, or null.</summary>
    /// <exception cref="UsageException">The option was given more than once.</exception>
    public string? Single(string name)
    {
        var values = All(name);
        return values.Count switch
        {
            0 => null,
            1 => values[0],
            _ => throw new UsageException($"--{name} may be given only once"),
        };
    }
}
