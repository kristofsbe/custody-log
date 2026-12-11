using Azure.Core;
using Azure.Storage.Blobs;

namespace CustodyLog.Adapters.Blob;

/// <summary>
/// How to reach the checkpoint container: an account connection string with a key (local emulator), or the
/// blob service endpoint that the client signs in to with a <see cref="TokenCredential"/> (managed identity).
/// Exactly one of <see cref="ConnectionString"/> and <see cref="ServiceUri"/> is set.
/// </summary>
public sealed record CheckpointContainerTarget(
    string? ConnectionString,
    Uri? ServiceUri,
    string Container
)
{
    /// <summary>True when the client signs in with a token credential instead of an account key.</summary>
    public bool UsesTokenCredential => ConnectionString is null;

    // The connection string can hold an account key: never print it.
    public override string ToString() =>
        UsesTokenCredential
            ? $"CheckpointContainerTarget {{ ServiceUri = {ServiceUri}, Container = {Container} }}"
            : $"CheckpointContainerTarget {{ ConnectionString = ***, Container = {Container} }}";
}

/// <summary>Builds the checkpoint <see cref="BlobContainerClient"/> from one configuration value.</summary>
public static class CheckpointContainers
{
    private const string ContainerKey = "ContainerName=";
    private static readonly string[] KeyedParts =
    [
        "AccountKey=",
        "SharedAccessSignature=",
        "UseDevelopmentStorage=",
    ];
    private static readonly string[] EndpointKeys = ["BlobEndpoint=", "Endpoint="];

    /// <summary>
    /// Reads the configuration value. A <c>ContainerName=</c> part (as an Aspire blob container resource adds
    /// it) names the container, else <paramref name="defaultContainer"/>. A value with an account key, a
    /// shared access signature or <c>UseDevelopmentStorage</c> is a connection string. Otherwise the service
    /// endpoint comes from <c>BlobEndpoint=</c> or <c>Endpoint=</c> (Aspire publishes
    /// <c>Endpoint=https://{account}.blob.core.windows.net/;ContainerName=...</c>) or from an absolute URI,
    /// whose first path segment is the container when there is no <c>ContainerName=</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The value is empty or none of these forms (the value is not echoed).</exception>
    public static CheckpointContainerTarget Parse(string connection, string defaultContainer)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultContainer);
        // Split by hand: account keys end in '=' and a rebuilt connection string could quote them.
        var parts = connection.Split(
            ';',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        if (parts.Length == 0)
        {
            throw new ArgumentException(
                "The checkpoint storage connection is empty.",
                nameof(connection)
            );
        }

        var named = parts
            .Where(p => p.StartsWith(ContainerKey, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[ContainerKey.Length..])
            .LastOrDefault(c => c.Length > 0);
        var account = parts
            .Where(p => !p.StartsWith(ContainerKey, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (
            account.Any(p =>
                KeyedParts.Any(k => p.StartsWith(k, StringComparison.OrdinalIgnoreCase))
            )
        )
        {
            return new CheckpointContainerTarget(
                string.Join(';', account),
                null,
                named ?? defaultContainer
            );
        }

        var endpoint = EndpointKeys
            .Select(key =>
                account
                    .Where(p => p.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p[key.Length..])
                    .LastOrDefault()
            )
            .FirstOrDefault(e => e is not null);
        var candidate = endpoint ?? (account.Length == 1 ? account[0] : null);
        if (
            candidate is not null
            && Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        )
        {
            var service = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
            var fromPath = uri
                .Segments.Skip(1)
                .Select(s => s.Trim('/'))
                .FirstOrDefault(s => s.Length > 0);
            return new CheckpointContainerTarget(
                null,
                service,
                named ?? fromPath ?? defaultContainer
            );
        }

        throw new ArgumentException(
            "The checkpoint storage connection is not a connection string with a key, a blob endpoint or a URI.",
            nameof(connection)
        );
    }

    /// <summary>
    /// A container client for <paramref name="connection"/> (see <see cref="Parse"/>).
    /// <paramref name="credential"/> is called only for an endpoint target.
    /// </summary>
    public static BlobContainerClient Create(
        string connection,
        string defaultContainer,
        Func<TokenCredential> credential
    )
    {
        ArgumentNullException.ThrowIfNull(credential);
        var target = Parse(connection, defaultContainer);
        return target.UsesTokenCredential
            ? new BlobContainerClient(new Uri(target.ServiceUri!, target.Container), credential())
            : new BlobContainerClient(target.ConnectionString, target.Container);
    }
}
