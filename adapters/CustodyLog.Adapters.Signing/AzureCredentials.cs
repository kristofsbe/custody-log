using Azure.Core;
using Azure.Identity;

namespace CustodyLog.Adapters.Signing;

/// <summary>
/// The credential the processes sign in with to the key store, the broker and blob storage when no key or
/// connection secret is configured.
/// </summary>
public static class AzureCredentials
{
    /// <summary>
    /// With <paramref name="managedIdentityClientId"/>: that user-assigned managed identity only. Without it:
    /// the default credential chain (in a container app the identity named by <c>AZURE_CLIENT_ID</c>, which
    /// Aspire sets; locally a developer sign-in).
    /// </summary>
    public static TokenCredential Create(string? managedIdentityClientId) =>
        string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new DefaultAzureCredential()
            : new ManagedIdentityCredential(
                ManagedIdentityId.FromUserAssignedClientId(managedIdentityClientId)
            );
}
