using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CustodyLog.Core.Checkpoints;

namespace CustodyLog.Adapters.Blob;

/// <summary>One stored checkpoint document and the seq from its blob name.</summary>
public sealed record StoredCheckpoint(ulong Seq, string Document);

/// <summary>Where checkpoints are written once and listed by the verifier.</summary>
public interface ICheckpointStore
{
    /// <summary>
    /// Writes <paramref name="document"/> under <paramref name="blobName"/> only if no blob of that name exists.
    /// Returns false, and changes nothing, when one does.
    /// </summary>
    Task<bool> TryCreateAsync(
        string blobName,
        string document,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Every checkpoint (blob names of the exact form <c>checkpoints/{20 digits}.json</c>) with its document
    /// text, in ascending seq. Other names under the prefix are ignored.
    /// </summary>
    Task<IReadOnlyList<StoredCheckpoint>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Checkpoints in a blob container, independent of the database: the verifier lists them itself and never
/// takes checkpoint locations from the ledger. A checkpoint is written with <c>If-None-Match: *</c>, so an
/// existing checkpoint is never overwritten.
/// </summary>
/// <remarks>
/// Production adds a locked, time-based immutability policy on the container, so even the storage account
/// owner cannot change or delete a checkpoint during the retention period. The demo leaves the policy
/// unlocked so teardown can delete the container (docs/decisions.md).
/// </remarks>
public sealed class BlobCheckpointStore : ICheckpointStore
{
    private const string Prefix = "checkpoints/";
    private readonly BlobContainerClient _container;

    public BlobCheckpointStore(BlobContainerClient container)
    {
        ArgumentNullException.ThrowIfNull(container);
        _container = container;
    }

    /// <summary>Creates the container when it does not exist (development; production provisions it with its policy).</summary>
    public async Task CreateContainerIfNotExistsAsync(CancellationToken cancellationToken) =>
        await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryCreateAsync(
        string blobName,
        string document,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(blobName);
        ArgumentNullException.ThrowIfNull(document);
        try
        {
            await _container
                .GetBlobClient(blobName)
                .UploadAsync(
                    BinaryData.FromString(document),
                    new BlobUploadOptions
                    {
                        Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                        HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                    },
                    cancellationToken
                );
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            return false;
        }
    }

    /// <inheritdoc />
    /// <exception cref="RequestFailedException">The container does not exist or storage refused the request.</exception>
    public async Task<IReadOnlyList<StoredCheckpoint>> ListAsync(
        CancellationToken cancellationToken
    )
    {
        var names = new List<(ulong Seq, string Name)>();
        await foreach (
            var item in _container.GetBlobsAsync(
                new GetBlobsOptions { Prefix = Prefix },
                cancellationToken
            )
        )
        {
            if (CheckpointDocument.TryParseBlobName(item.Name, out var seq))
            {
                names.Add((seq, item.Name));
            }
        }

        var checkpoints = new List<StoredCheckpoint>(names.Count);
        foreach (var (seq, name) in names.OrderBy(n => n.Seq))
        {
            var content = await _container
                .GetBlobClient(name)
                .DownloadContentAsync(cancellationToken);
            checkpoints.Add(new StoredCheckpoint(seq, content.Value.Content.ToString()));
        }

        return checkpoints;
    }
}
