// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Microsoft.DurableTask.AzureBlobStorage.Storage;

/// <summary>
/// Production <see cref="IOrchestrationBlobStore"/> backed directly by Azure Blob Storage (<c>Azure.Storage.Blobs</c>).
/// </summary>
internal sealed class AzureOrchestrationBlobStore : IOrchestrationBlobStore
{
    readonly BlobContainerClient containerClient;

    public AzureOrchestrationBlobStore(AzureBlobStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        // Default to V2023_11_03 for broad compatibility across Azure Storage and Azurite while
        // still honoring any caller-supplied BlobClientOptions.
        BlobClientOptions clientOptions = options.BlobClientOptions
            ?? new BlobClientOptions(BlobClientOptions.ServiceVersion.V2023_11_03);

        BlobServiceClient serviceClient = !string.IsNullOrWhiteSpace(options.ConnectionString)
            ? new BlobServiceClient(options.ConnectionString, clientOptions)
            : new BlobServiceClient(options.AccountUri!, options.EffectiveCredential, clientOptions);

        this.containerClient = serviceClient.GetBlobContainerClient(options.ContainerName);
    }

    public AzureOrchestrationBlobStore(BlobContainerClient containerClient)
    {
        this.containerClient = containerClient ?? throw new ArgumentNullException(nameof(containerClient));
    }

    public async Task EnsureContainerExistsAsync(CancellationToken cancellationToken)
    {
        await this.containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateAppendBlobAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        bool ifNoneMatch,
        CancellationToken cancellationToken)
    {
        AppendBlobClient appendBlob = this.containerClient.GetAppendBlobClient(blobName);
        AppendBlobCreateOptions createOptions = new()
        {
            Metadata = metadata,
            Conditions = new AppendBlobRequestConditions
            {
                LeaseId = leaseId,
                IfNoneMatch = ifNoneMatch ? ETag.All : null,
            },
        };

        try
        {
            await appendBlob.CreateAsync(createOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobAlreadyExists)
        {
            throw new BlobAlreadyExistsException($"Blob '{blobName}' already exists.", ex);
        }
        catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
        {
            throw new BlobLeaseFencedException($"Lease or condition check failed creating '{blobName}': {ex.ErrorCode}.", ex);
        }
    }

    public async Task<long> AppendBytesAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        string leaseId,
        long expectedAppendOffset,
        int maxBlockSizeBytes,
        CancellationToken cancellationToken)
    {
        if (content.IsEmpty)
        {
            return expectedAppendOffset;
        }

        AppendBlobClient appendBlob = this.containerClient.GetAppendBlobClient(blobName);
        long currentOffset = expectedAppendOffset;
        int written = 0;

        while (written < content.Length)
        {
            int chunkLength = Math.Min(maxBlockSizeBytes, content.Length - written);
            ReadOnlyMemory<byte> chunk = content.Slice(written, chunkLength);

            using Stream chunkStream = CreateReadOnlyStream(chunk);

            AppendBlobAppendBlockOptions appendOptions = new()
            {
                Conditions = new AppendBlobRequestConditions
                {
                    LeaseId = leaseId,
                    IfAppendPositionEqual = currentOffset,
                },
            };

            try
            {
                await appendBlob.AppendBlockAsync(chunkStream, appendOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
            {
                throw new BlobLeaseFencedException(
                    $"Fenced appending to '{blobName}' at offset {currentOffset}: {ex.ErrorCode}.",
                    ex);
            }

            currentOffset += chunkLength;
            written += chunkLength;
        }

        return currentOffset;
    }

    public async Task SetMetadataAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobRequestConditions? conditions = leaseId is not null
            ? new BlobRequestConditions { LeaseId = leaseId }
            : null;

        try
        {
            await blob.SetMetadataAsync(metadata, conditions, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
        {
            throw new BlobLeaseFencedException($"Fenced updating metadata on '{blobName}': {ex.ErrorCode}.", ex);
        }
    }

    public async Task<BlobDownloadData?> DownloadAsync(string blobName, CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        try
        {
            Response<BlobDownloadResult> response = await blob.DownloadContentAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlyMemory<byte> content = response.Value.Content.ToMemory();
            return new BlobDownloadData(
                content,
                response.Value.Details.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
                content.Length);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    public async Task<BlobPropertiesData?> GetPropertiesAsync(string blobName, CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        try
        {
            Response<BlobProperties> response = await blob.GetPropertiesAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new BlobPropertiesData(
                response.Value.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
                response.Value.ContentLength);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    public async Task UploadBlockBlobAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        IDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        BlockBlobClient blockBlob = this.containerClient.GetBlockBlobClient(blobName);
        using Stream stream = CreateReadOnlyStream(content);
        BlobUploadOptions uploadOptions = new()
        {
            Metadata = metadata,
        };

        await blockBlob.UploadAsync(stream, uploadOptions, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteBlobIfExistsAsync(
        string blobName,
        string? leaseId,
        CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobRequestConditions? conditions = leaseId is not null
            ? new BlobRequestConditions { LeaseId = leaseId }
            : null;

        try
        {
            Response<bool> response = await blob.DeleteIfExistsAsync(
                DeleteSnapshotsOption.None,
                conditions,
                cancellationToken).ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return false;
        }
        catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
        {
            throw new BlobLeaseFencedException($"Fenced deleting '{blobName}': {ex.ErrorCode}.", ex);
        }
    }

    public async IAsyncEnumerable<BlobListItemData> ListBlobsAsync(
        string prefix,
        bool includeMetadata,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BlobTraits traits = includeMetadata ? BlobTraits.Metadata : BlobTraits.None;
        await foreach (BlobItem item in this.containerClient
            .GetBlobsAsync(traits: traits, states: BlobStates.None, prefix: prefix, cancellationToken: cancellationToken)
            .ConfigureAwait(false))
        {
            IReadOnlyDictionary<string, string> metadata = item.Metadata is { Count: > 0 }
                ? item.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            yield return new BlobListItemData(item.Name, metadata);
        }
    }

    public async Task<string?> TryAcquireLeaseAsync(
        string blobName,
        TimeSpan duration,
        string? proposedLeaseId,
        CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobLeaseClient leaseClient = blob.GetBlobLeaseClient(proposedLeaseId ?? Guid.NewGuid().ToString("D"));
        try
        {
            Response<BlobLease> lease = await leaseClient.AcquireAsync(duration, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return lease.Value.LeaseId;
        }
        catch (RequestFailedException ex) when (
            ex.ErrorCode == BlobErrorCode.LeaseAlreadyPresent
            || ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    public async Task<bool> RenewLeaseAsync(string blobName, string leaseId, CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobLeaseClient leaseClient = blob.GetBlobLeaseClient(leaseId);
        try
        {
            await leaseClient.RenewAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (
            IsLeaseOrConditionError(ex)
            || ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return false;
        }
    }

    public async Task ReleaseLeaseAsync(string blobName, string leaseId, CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobLeaseClient leaseClient = blob.GetBlobLeaseClient(leaseId);
        try
        {
            await leaseClient.ReleaseAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (
            IsLeaseOrConditionError(ex)
            || ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            // Lease already expired or blob was purged.
        }
    }

    static MemoryStream CreateReadOnlyStream(ReadOnlyMemory<byte> data)
    {
        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array is not null)
        {
            return new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false);
        }

        return new MemoryStream(data.ToArray(), writable: false);
    }

    static bool IsLeaseOrConditionError(RequestFailedException ex)
    {
        return ex.ErrorCode == BlobErrorCode.LeaseLost
            || ex.ErrorCode == BlobErrorCode.LeaseIdMismatchWithBlobOperation
            || ex.ErrorCode == BlobErrorCode.LeaseIdMismatchWithLeaseOperation
            || ex.ErrorCode == BlobErrorCode.LeaseNotPresentWithBlobOperation
            || ex.ErrorCode == BlobErrorCode.LeaseNotPresentWithLeaseOperation
            || ex.ErrorCode == BlobErrorCode.LeaseAlreadyPresent
            || ex.ErrorCode == BlobErrorCode.AppendPositionConditionNotMet
            || ex.ErrorCode == BlobErrorCode.ConditionNotMet
            || ex.Status == 412;
    }
}
