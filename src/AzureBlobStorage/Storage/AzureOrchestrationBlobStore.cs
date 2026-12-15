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

    public async Task<BlobWriteResult> CreateAppendBlobAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? expectedETag,
        bool ifNoneMatch,
        CancellationToken cancellationToken,
        string? contentType = null)
    {
        AppendBlobClient appendBlob = this.containerClient.GetAppendBlobClient(blobName);
        AppendBlobCreateOptions createOptions = new()
        {
            Metadata = metadata,
            HttpHeaders = !string.IsNullOrWhiteSpace(contentType)
                ? new BlobHttpHeaders { ContentType = contentType }
                : null,
            Conditions = new AppendBlobRequestConditions
            {
                IfMatch = !string.IsNullOrEmpty(expectedETag) ? new ETag(expectedETag) : null,
                IfNoneMatch = ifNoneMatch ? ETag.All : null,
            },
        };

        try
        {
            Response<BlobContentInfo> response = await appendBlob.CreateAsync(createOptions, cancellationToken)
                .ConfigureAwait(false);
            return new BlobWriteResult(response.Value.ETag.ToString(), ContentLength: 0, CommittedBlockCount: 0);
        }
        catch (RequestFailedException ex) when (
            ex.ErrorCode == BlobErrorCode.BlobAlreadyExists
            || (ifNoneMatch && (ex.ErrorCode == BlobErrorCode.ConditionNotMet || ex.Status == 412)))
        {
            throw new BlobAlreadyExistsException($"Blob '{blobName}' already exists.", ex);
        }
        catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
        {
            throw new BlobLeaseFencedException($"Fencing check failed creating '{blobName}': {ex.ErrorCode}.", ex);
        }
    }

    public async Task<BlobWriteResult> AppendBytesAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        string expectedETag,
        long expectedAppendOffset,
        int maxBlockSizeBytes,
        CancellationToken cancellationToken)
    {
        if (content.IsEmpty)
        {
            return new BlobWriteResult(expectedETag, expectedAppendOffset, CommittedBlockCount: 0);
        }

        AppendBlobClient appendBlob = this.containerClient.GetAppendBlobClient(blobName);
        string currentETag = expectedETag;
        long currentOffset = expectedAppendOffset;
        int committedBlockCount = 0;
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
                    IfMatch = !string.IsNullOrEmpty(currentETag) ? new ETag(currentETag) : null,
                    IfAppendPositionEqual = currentOffset,
                },
            };

            try
            {
                Response<BlobAppendInfo> response = await appendBlob
                    .AppendBlockAsync(chunkStream, appendOptions, cancellationToken)
                    .ConfigureAwait(false);
                currentETag = response.Value.ETag.ToString();
                committedBlockCount = response.Value.BlobCommittedBlockCount;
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

        return new BlobWriteResult(currentETag, currentOffset, committedBlockCount);
    }

    public async Task<string> SetMetadataAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobRequestConditions? conditions = (!string.IsNullOrEmpty(leaseId) || !string.IsNullOrEmpty(expectedETag))
            ? new BlobRequestConditions
            {
                LeaseId = leaseId,
                IfMatch = !string.IsNullOrEmpty(expectedETag) ? new ETag(expectedETag) : null,
            }
            : null;

        try
        {
            Response<BlobInfo> response = await blob.SetMetadataAsync(metadata, conditions, cancellationToken)
                .ConfigureAwait(false);
            return response.Value.ETag.ToString();
        }
        catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
        {
            throw new BlobLeaseFencedException($"Fenced updating metadata on '{blobName}': {ex.ErrorCode}.", ex);
        }
    }

    public async Task<BlobDownloadData?> DownloadAsync(
        string blobName,
        long? maxBytes,
        CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        try
        {
            // Single GET via DownloadStreamingAsync avoids an extra HEAD round-trip and enforces maxBytes
            // atomically during stream copy with no HEAD/GET TOCTOU window.
            Response<BlobDownloadStreamingResult> response = await blob
                .DownloadStreamingAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            using BlobDownloadStreamingResult streaming = response.Value;
            BlobDownloadDetails details = streaming.Details;

            if (maxBytes is { } headerLimit && details.ContentLength > headerLimit)
            {
                throw new InvalidDataException(
                    $"Blob '{blobName}' size ({details.ContentLength} bytes) exceeds MaxHistoryBlobSizeBytes ({headerLimit} bytes).");
            }

            int initialCapacity = details.ContentLength is > 0 and <= int.MaxValue
                ? (int)Math.Min(details.ContentLength, maxBytes ?? details.ContentLength)
                : 4096;

            using MemoryStream buffer = new(initialCapacity);
            byte[] chunk = new byte[81920];
            long totalRead = 0;

            while (true)
            {
                int read = await streaming.Content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (maxBytes is { } streamLimit && totalRead > streamLimit)
                {
                    throw new InvalidDataException(
                        $"Blob '{blobName}' size exceeded MaxHistoryBlobSizeBytes ({streamLimit} bytes).");
                }

                buffer.Write(chunk, 0, read);
            }

            byte[] bytes = buffer.ToArray();
            return new BlobDownloadData(
                bytes,
                details.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
                bytes.Length,
                details.ETag.ToString(),
                details.BlobCommittedBlockCount);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    public async Task<BlobDownloadData?> DownloadRangeAsync(
        string blobName,
        long offset,
        long? maxBytes,
        CancellationToken cancellationToken)
    {
        if (offset <= 0)
        {
            return await this.DownloadAsync(blobName, maxBytes, cancellationToken).ConfigureAwait(false);
        }

        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobDownloadOptions downloadOptions = new()
        {
            Range = new HttpRange(offset, maxBytes),
        };

        try
        {
            Response<BlobDownloadStreamingResult> response = await blob
                .DownloadStreamingAsync(downloadOptions, cancellationToken)
                .ConfigureAwait(false);

            using BlobDownloadStreamingResult streaming = response.Value;
            BlobDownloadDetails details = streaming.Details;

            int initialCapacity = details.ContentLength is > 0 and <= int.MaxValue
                ? (int)Math.Min(details.ContentLength, maxBytes ?? details.ContentLength)
                : 4096;

            using MemoryStream buffer = new(initialCapacity);
            byte[] chunk = new byte[81920];
            long totalRead = 0;

            while (true)
            {
                int read = await streaming.Content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (maxBytes is { } streamLimit && totalRead > streamLimit)
                {
                    throw new InvalidDataException(
                        $"Blob '{blobName}' range read exceeded limit ({streamLimit} bytes).");
                }

                buffer.Write(chunk, 0, read);
            }

            byte[] bytes = buffer.ToArray();
            long fullLength = offset + bytes.Length;
            if (!string.IsNullOrEmpty(details.ContentRange))
            {
                int slash = details.ContentRange.LastIndexOf('/');
                if (slash >= 0 && long.TryParse(details.ContentRange[(slash + 1)..], out long parsedTotal))
                {
                    fullLength = parsedTotal;
                }
            }

            return new BlobDownloadData(
                bytes,
                details.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
                fullLength,
                details.ETag.ToString(),
                details.BlobCommittedBlockCount);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.InvalidRange || ex.Status == 416)
        {
            BlobPropertiesData? props = await this.GetPropertiesAsync(blobName, cancellationToken).ConfigureAwait(false);
            if (props is null)
            {
                return null;
            }

            return new BlobDownloadData(
                ReadOnlyMemory<byte>.Empty,
                props.Metadata,
                props.ContentLength,
                props.ETag,
                props.CommittedBlockCount);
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
                response.Value.ContentLength,
                response.Value.ETag.ToString(),
                response.Value.BlobCommittedBlockCount);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    public async Task<string> UploadBlockBlobAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        IDictionary<string, string>? metadata,
        bool ifNoneMatch,
        CancellationToken cancellationToken,
        string? expectedETag = null,
        string? contentType = null)
    {
        BlockBlobClient blockBlob = this.containerClient.GetBlockBlobClient(blobName);
        using Stream stream = CreateReadOnlyStream(content);
        BlobUploadOptions uploadOptions = new()
        {
            Metadata = metadata,
            HttpHeaders = !string.IsNullOrWhiteSpace(contentType)
                ? new BlobHttpHeaders { ContentType = contentType }
                : null,
            Conditions = ifNoneMatch || !string.IsNullOrEmpty(expectedETag)
                ? new BlobRequestConditions
                {
                    IfNoneMatch = ifNoneMatch ? ETag.All : null,
                    IfMatch = !string.IsNullOrEmpty(expectedETag) ? new ETag(expectedETag) : null,
                }
                : null,
        };

        try
        {
            Response<BlobContentInfo> response = await blockBlob.UploadAsync(stream, uploadOptions, cancellationToken)
                .ConfigureAwait(false);
            return response.Value.ETag.ToString();
        }
        catch (RequestFailedException ex) when (
            ex.ErrorCode == BlobErrorCode.BlobAlreadyExists
            || (ifNoneMatch && (ex.ErrorCode == BlobErrorCode.ConditionNotMet || ex.Status == 412)))
        {
            throw new BlobAlreadyExistsException($"Blob '{blobName}' already exists.", ex);
        }
        catch (RequestFailedException ex) when (IsLeaseOrConditionError(ex))
        {
            throw new BlobLeaseFencedException($"Fencing check failed uploading '{blobName}': {ex.ErrorCode}.", ex);
        }
    }

    public async Task<bool> DeleteBlobIfExistsAsync(
        string blobName,
        string? leaseId,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        BlobClient blob = this.containerClient.GetBlobClient(blobName);
        BlobRequestConditions? conditions = (!string.IsNullOrEmpty(leaseId) || !string.IsNullOrEmpty(expectedETag))
            ? new BlobRequestConditions
            {
                LeaseId = leaseId,
                IfMatch = !string.IsNullOrEmpty(expectedETag) ? new ETag(expectedETag) : null,
            }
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
            bool isLeased = item.Properties?.LeaseStatus == LeaseStatus.Locked;
            string? etag = item.Properties?.ETag?.ToString();
            yield return new BlobListItemData(item.Name, metadata, isLeased, etag);
        }
    }

    public async Task<BlobListPageData> ListBlobsPageAsync(
        string prefix,
        bool includeMetadata,
        string? continuationToken,
        int? pageSizeHint,
        CancellationToken cancellationToken)
    {
        BlobTraits traits = includeMetadata ? BlobTraits.Metadata : BlobTraits.None;
        IAsyncEnumerable<Azure.Page<BlobItem>> pages = this.containerClient
            .GetBlobsAsync(traits: traits, states: BlobStates.None, prefix: prefix, cancellationToken: cancellationToken)
            .AsPages(continuationToken, pageSizeHint);

        await foreach (Azure.Page<BlobItem> page in pages.ConfigureAwait(false))
        {
            List<BlobListItemData> items = new(page.Values.Count);
            foreach (BlobItem item in page.Values)
            {
                IReadOnlyDictionary<string, string> metadata = item.Metadata is { Count: > 0 }
                    ? item.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                bool isLeased = item.Properties?.LeaseStatus == LeaseStatus.Locked;
                string? etag = item.Properties?.ETag?.ToString();
                items.Add(new BlobListItemData(item.Name, metadata, isLeased, etag));
            }

            string? nextToken = string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken;
            return new BlobListPageData(items, nextToken);
        }

        return new BlobListPageData([], ContinuationToken: null);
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
            || ex.ErrorCode == BlobErrorCode.LeaseIsBrokenAndCannotBeRenewed
            || ex.ErrorCode == BlobErrorCode.LeaseIsBreakingAndCannotBeChanged
            || ex.ErrorCode == BlobErrorCode.AppendPositionConditionNotMet
            || ex.ErrorCode == BlobErrorCode.ConditionNotMet
            || ex.Status == 412;
    }
}
