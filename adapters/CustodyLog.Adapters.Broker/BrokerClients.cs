using Azure.Core;
using Azure.Messaging.ServiceBus;

namespace CustodyLog.Adapters.Broker;

/// <summary>
/// How to reach the broker: a connection string with a shared access key (local emulator), or a namespace
/// host name that the client signs in to with a <see cref="TokenCredential"/> (managed identity).
/// Exactly one of the two is set.
/// </summary>
public sealed record BrokerTarget(string? ConnectionString, string? FullyQualifiedNamespace)
{
    /// <summary>True when the client signs in with a token credential instead of a shared key.</summary>
    public bool UsesTokenCredential => ConnectionString is null;

    // The connection string can hold a key: never print it.
    public override string ToString() =>
        UsesTokenCredential
            ? $"BrokerTarget {{ FullyQualifiedNamespace = {FullyQualifiedNamespace} }}"
            : "BrokerTarget { ConnectionString = *** }";
}

/// <summary>Builds the <see cref="ServiceBusClient"/> from one configuration value.</summary>
public static class BrokerClients
{
    /// <summary>
    /// Reads the configuration value. A value with <c>SharedAccessKey=</c> or <c>SharedAccessSignature=</c> is a
    /// connection string. Otherwise the namespace comes from <c>Endpoint=</c>, from an absolute URI (Aspire
    /// publishes the namespace endpoint as <c>https://{namespace}.servicebus.windows.net:443/</c>) or from a
    /// bare host name.
    /// </summary>
    /// <exception cref="ArgumentException">The value is empty or none of these forms (the value is not echoed).</exception>
    public static BrokerTarget Parse(string connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var value = connection.Trim();
        if (value.Length == 0)
        {
            throw new ArgumentException("The broker connection is empty.", nameof(connection));
        }

        var parts = value.Split(
            ';',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        if (
            parts.Any(p =>
                p.StartsWith("SharedAccessKey=", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("SharedAccessSignature=", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return new BrokerTarget(value, null);
        }

        const string endpointKey = "Endpoint=";
        var endpoint = parts
            .Where(p => p.StartsWith(endpointKey, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[endpointKey.Length..])
            .LastOrDefault();
        var candidate = endpoint ?? (parts.Length == 1 ? parts[0] : null);
        if (candidate is not null)
        {
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            {
                return new BrokerTarget(null, uri.Host);
            }

            if (
                Uri.CheckHostName(candidate) == UriHostNameType.Dns
                && candidate.Contains('.', StringComparison.Ordinal)
            )
            {
                return new BrokerTarget(null, candidate);
            }
        }

        throw new ArgumentException(
            "The broker connection is not a connection string with a shared access key, a namespace endpoint or a host name.",
            nameof(connection)
        );
    }

    /// <summary>
    /// A client for <paramref name="connection"/> (see <see cref="Parse"/>). <paramref name="credential"/> is
    /// called only for a namespace target.
    /// </summary>
    public static ServiceBusClient Create(string connection, Func<TokenCredential> credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var target = Parse(connection);
        return target.UsesTokenCredential
            ? new ServiceBusClient(target.FullyQualifiedNamespace, credential())
            : new ServiceBusClient(target.ConnectionString);
    }
}
