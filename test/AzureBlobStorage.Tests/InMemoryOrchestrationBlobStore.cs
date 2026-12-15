// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.DurableTask.AzureBlobStorage.Storage;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

/// <summary>
/// Faithful in-memory simulator of Azure Blob Storage (append blobs, block blobs, metadata,
/// exclusive leases with expiration, append-position guards, per-block size limits, and fault injection).
/// </summary>
internal sealed class InMemoryOrchestrationBlobStore : IOrchestrationBlobStore
{
    readonly object syncRoot = new();
    readonly Dictionary<string, SimulatedBlob> blobs = new(StringComparer.Ordinal);
    readonly TimeProvider timeProvider;

    int appendBlockCallCount;
    int createAppendBlobCallCount;
    int setMetadataCallCount;
    int downloadCallCount;
    int getPropertiesCallCount;
    int listBlobsCallCount;
    long etagCounter;

    public InMemoryOrchestrationBlobStore(TimeProvider? timeProvider = null, int enforcedMaxBlockSizeBytes = AzureBlobStorageOptions.DefaultMaxAppendBlockSizeBytes)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.EnforcedMaxBlockSizeBytes = enforcedMaxBlockSizeBytes;
    }

    public int EnforcedMaxBlockSizeBytes { get; }

    public int AppendBlockCallCount => Volatile.Read(ref this.appendBlockCallCount);

    public int CreateAppendBlobCallCount => Volatile.Read(ref this.createAppendBlobCallCount);

    public int SetMetadataCallCount => Volatile.Read(ref this.setMetadataCallCount);

    public int DownloadCallCount => Volatile.Read(ref this.downloadCallCount);

    public int GetPropertiesCallCount => Volatile.Read(ref this.getPropertiesCallCount);

    public int ListBlobsCallCount => Volatile.Read(ref this.listBlobsCallCount);

    /// <summary>
    /// Optional fault-injection hook invoked before each individual append block chunk write.
    /// Parameters: (blobName, chunkIndex, chunkLength, currentOffset). Throw an exception to simulate a crash mid-write.
    /// </summary>
    public Action<string, int, int, long>? OnBeforeAppendChunk { get; set; }

    /// <summary>
    /// Optional fault-injection hook invoked before <see cref="CreateAppendBlobAsync"/>.
    /// </summary>
    public Action<string>? OnBeforeCreateAppendBlob { get; set; }

    /// <summary>
    /// Optional generic mutation hook invoked right before any write/delete mutation.
    /// Parameters: (operation, blobName).
    /// </summary>
    public Action<string, string>? OnBeforeMutation { get; set; }

    /// <summary>
    /// Optional generic mutation hook invoked right after any write/delete mutation has committed in storage.
    /// Parameters: (operation, blobName).
    /// </summary>
    public Action<string, string>? OnAfterMutation { get; set; }

    string NextETag() => $"\"0x{Interlocked.Increment(ref this.etagCounter):X16}\"";

    public IReadOnlyList<string> ListBlobNames(string prefix = "")
    {
        lock (this.syncRoot)
        {
            return this.blobs.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
        }
    }

    public void ForceETagBump(string blobName)
    {
        lock (this.syncRoot)
        {
            if (this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                blob.ETag = this.NextETag();
            }
        }
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref this.appendBlockCallCount, 0);
        Interlocked.Exchange(ref this.createAppendBlobCallCount, 0);
        Interlocked.Exchange(ref this.setMetadataCallCount, 0);
        Interlocked.Exchange(ref this.downloadCallCount, 0);
        Interlocked.Exchange(ref this.getPropertiesCallCount, 0);
        Interlocked.Exchange(ref this.listBlobsCallCount, 0);
    }

    public int GetCommittedBlockCount(string blobName)
    {
        lock (this.syncRoot)
        {
            return this.blobs.TryGetValue(blobName, out SimulatedBlob? blob) ? blob.CommittedBlockCount : -1;
        }
    }

    public bool BlobExists(string blobName)
    {
        lock (this.syncRoot)
        {
            return this.blobs.ContainsKey(blobName);
        }
    }

    public byte[]? ReadRawBytes(string blobName)
    {
        lock (this.syncRoot)
        {
            return this.blobs.TryGetValue(blobName, out SimulatedBlob? blob) ? blob.Content.ToArray() : null;
        }
    }

    public string? GetContentType(string blobName)
    {
        lock (this.syncRoot)
        {
            return this.blobs.TryGetValue(blobName, out SimulatedBlob? blob) ? blob.ContentType : null;
        }
    }

    /// <summary>
    /// Simulates a lease break or takeover by another replica so the previous holder's next write is fenced.
    /// </summary>
    public void ForceLeaseTakeover(string blobName, string newLeaseId, TimeSpan duration)
    {
        lock (this.syncRoot)
        {
            if (this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                blob.LeaseId = newLeaseId;
                blob.LeaseExpiresAt = this.timeProvider.GetUtcNow().Add(duration);
            }
        }
    }

    /// <summary>
    /// Forces all active leases to expire immediately (simulating lease expiry after a hard process crash).
    /// </summary>
    public void ExpireAllLeases()
    {
        lock (this.syncRoot)
        {
            DateTimeOffset expired = this.timeProvider.GetUtcNow().AddSeconds(-1);
            foreach (SimulatedBlob blob in this.blobs.Values)
            {
                blob.LeaseId = null;
                blob.LeaseExpiresAt = expired;
            }
        }
    }

    public Task EnsureContainerExistsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<BlobWriteResult> CreateAppendBlobAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? expectedETag,
        bool ifNoneMatch,
        CancellationToken cancellationToken,
        string? contentType = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.OnBeforeCreateAppendBlob?.Invoke(blobName);
        this.OnBeforeMutation?.Invoke("CreateAppendBlob", blobName);
        Interlocked.Increment(ref this.createAppendBlobCallCount);

        BlobWriteResult result;
        lock (this.syncRoot)
        {
            if (this.blobs.TryGetValue(blobName, out SimulatedBlob? existing))
            {
                if (ifNoneMatch)
                {
                    throw new BlobAlreadyExistsException($"Blob '{blobName}' already exists.");
                }

                this.ValidateETagLocked(existing, expectedETag);
                existing.Content.Clear();
                existing.CommittedBlockCount = 0;
                existing.Metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
                existing.ContentType = contentType;
                existing.ETag = this.NextETag();
                result = new BlobWriteResult(existing.ETag, 0, 0);
            }
            else
            {
                if (!string.IsNullOrEmpty(expectedETag))
                {
                    throw new BlobLeaseFencedException($"Blob '{blobName}' does not exist for expected ETag '{expectedETag}'.");
                }

                SimulatedBlob created = new(isAppendBlob: true, this.NextETag())
                {
                    Metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase),
                    ContentType = contentType,
                };
                this.blobs[blobName] = created;
                result = new BlobWriteResult(created.ETag, 0, 0);
            }
        }

        this.OnAfterMutation?.Invoke("CreateAppendBlob", blobName);
        return Task.FromResult(result);
    }

    public Task<BlobWriteResult> AppendBytesAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        string expectedETag,
        long expectedAppendOffset,
        int maxBlockSizeBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.IsEmpty)
        {
            return Task.FromResult(new BlobWriteResult(expectedETag, expectedAppendOffset, 0));
        }

        string currentETag = expectedETag;
        long currentOffset = expectedAppendOffset;
        int committedBlocks = 0;
        int written = 0;
        int chunkIndex = 0;

        while (written < content.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int chunkLength = Math.Min(maxBlockSizeBytes, content.Length - written);
            if (chunkLength > this.EnforcedMaxBlockSizeBytes)
            {
                throw new InvalidOperationException(
                    $"Append block size {chunkLength} exceeds storage limit {this.EnforcedMaxBlockSizeBytes}.");
            }

            this.OnBeforeAppendChunk?.Invoke(blobName, chunkIndex, chunkLength, currentOffset);
            this.OnBeforeMutation?.Invoke("AppendBlock", blobName);
            Interlocked.Increment(ref this.appendBlockCallCount);

            ReadOnlySpan<byte> chunk = content.Span.Slice(written, chunkLength);
            lock (this.syncRoot)
            {
                if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob) || !blob.IsAppendBlob)
                {
                    throw new BlobLeaseFencedException($"Append blob '{blobName}' not found.");
                }

                this.ValidateETagLocked(blob, currentETag);

                if (blob.Content.Count != currentOffset)
                {
                    throw new BlobLeaseFencedException(
                        $"AppendPositionConditionNotMet on '{blobName}': expected {currentOffset}, actual {blob.Content.Count}.");
                }

                if (blob.CommittedBlockCount >= 50_000)
                {
                    throw new InvalidOperationException($"Append blob '{blobName}' exceeded 50,000 committed blocks.");
                }

                blob.Content.AddRange(chunk);
                blob.CommittedBlockCount++;
                blob.ETag = this.NextETag();
                currentETag = blob.ETag;
                committedBlocks = blob.CommittedBlockCount;
            }

            this.OnAfterMutation?.Invoke("AppendBlock", blobName);
            currentOffset += chunkLength;
            written += chunkLength;
            chunkIndex++;
        }

        return Task.FromResult(new BlobWriteResult(currentETag, currentOffset, committedBlocks));
    }

    public Task<string> SetMetadataAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.OnBeforeMutation?.Invoke("SetMetadata", blobName);
        Interlocked.Increment(ref this.setMetadataCallCount);

        string newETag;
        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                throw new BlobLeaseFencedException($"Blob '{blobName}' not found.");
            }

            this.ValidateLeaseLocked(blob, leaseId, requireLease: false);
            this.ValidateETagLocked(blob, expectedETag);
            blob.Metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
            blob.ETag = this.NextETag();
            newETag = blob.ETag;
        }

        this.OnAfterMutation?.Invoke("SetMetadata", blobName);
        return Task.FromResult(newETag);
    }

    public Task<BlobDownloadData?> DownloadAsync(string blobName, long? maxBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.downloadCallCount);

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult<BlobDownloadData?>(null);
            }

            if (maxBytes is { } limit && blob.Content.Count > limit)
            {
                throw new InvalidDataException($"Blob '{blobName}' size ({blob.Content.Count}) exceeds limit ({limit}).");
            }

            byte[] bytes = blob.Content.ToArray();
            Dictionary<string, string> metaCopy = new(blob.Metadata, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<BlobDownloadData?>(
                new BlobDownloadData(bytes, metaCopy, bytes.Length, blob.ETag, blob.CommittedBlockCount));
        }
    }

    public Task<BlobDownloadData?> DownloadRangeAsync(
        string blobName,
        long offset,
        long? maxBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.downloadCallCount);

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult<BlobDownloadData?>(null);
            }

            Dictionary<string, string> metaCopy = new(blob.Metadata, StringComparer.OrdinalIgnoreCase);
            if (offset >= blob.Content.Count)
            {
                return Task.FromResult<BlobDownloadData?>(
                    new BlobDownloadData(ReadOnlyMemory<byte>.Empty, metaCopy, blob.Content.Count, blob.ETag, blob.CommittedBlockCount));
            }

            int start = (int)Math.Max(0, offset);
            int available = blob.Content.Count - start;
            int length = maxBytes is { } limit ? (int)Math.Min(available, limit) : available;
            byte[] slice = new byte[length];
            blob.Content.CopyTo(start, slice, 0, length);
            return Task.FromResult<BlobDownloadData?>(
                new BlobDownloadData(slice, metaCopy, blob.Content.Count, blob.ETag, blob.CommittedBlockCount));
        }
    }

    public Task<BlobPropertiesData?> GetPropertiesAsync(string blobName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.getPropertiesCallCount);

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult<BlobPropertiesData?>(null);
            }

            Dictionary<string, string> metaCopy = new(blob.Metadata, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<BlobPropertiesData?>(
                new BlobPropertiesData(metaCopy, blob.Content.Count, blob.ETag, blob.CommittedBlockCount));
        }
    }

    public Task<string> UploadBlockBlobAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        IDictionary<string, string>? metadata,
        bool ifNoneMatch,
        CancellationToken cancellationToken,
        string? expectedETag = null,
        string? contentType = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.OnBeforeMutation?.Invoke("UploadBlockBlob", blobName);

        string newETag;
        lock (this.syncRoot)
        {
            bool exists = this.blobs.TryGetValue(blobName, out SimulatedBlob? existing);
            if (ifNoneMatch && exists)
            {
                throw new BlobAlreadyExistsException($"Blob '{blobName}' already exists.");
            }

            if (!string.IsNullOrEmpty(expectedETag))
            {
                if (!exists || existing is null)
                {
                    throw new BlobLeaseFencedException($"Blob '{blobName}' does not exist for expected ETag '{expectedETag}'.");
                }

                this.ValidateETagLocked(existing, expectedETag);
            }

            SimulatedBlob blob = new(isAppendBlob: false, this.NextETag())
            {
                Metadata = metadata is not null
                    ? new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                ContentType = contentType,
            };
            blob.Content.AddRange(content.Span);
            this.blobs[blobName] = blob;
            newETag = blob.ETag;
        }

        this.OnAfterMutation?.Invoke("UploadBlockBlob", blobName);
        return Task.FromResult(newETag);
    }

    public Task<bool> DeleteBlobIfExistsAsync(
        string blobName,
        string? leaseId,
        string? expectedETag,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.OnBeforeMutation?.Invoke("DeleteBlob", blobName);

        bool deleted;
        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult(false);
            }

            this.ValidateLeaseLocked(blob, leaseId, requireLease: false);
            this.ValidateETagLocked(blob, expectedETag);
            this.blobs.Remove(blobName);
            deleted = true;
        }

        this.OnAfterMutation?.Invoke("DeleteBlob", blobName);
        return Task.FromResult(deleted);
    }

    public async IAsyncEnumerable<BlobListItemData> ListBlobsAsync(
        string prefix,
        bool includeMetadata,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.listBlobsCallCount);

        List<BlobListItemData> snapshot;
        DateTimeOffset now = this.timeProvider.GetUtcNow();
        lock (this.syncRoot)
        {
            snapshot = this.blobs
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new BlobListItemData(
                    pair.Key,
                    includeMetadata
                        ? new Dictionary<string, string>(pair.Value.Metadata, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    IsLeased: pair.Value.LeaseId is not null && pair.Value.LeaseExpiresAt > now,
                    ETag: pair.Value.ETag))
                .ToList();
        }

        foreach (BlobListItemData item in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }

        await Task.CompletedTask;
    }

    public Task<BlobListPageData> ListBlobsPageAsync(
        string prefix,
        bool includeMetadata,
        string? continuationToken,
        int? pageSizeHint,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.listBlobsCallCount);

        int offset = 0;
        if (!string.IsNullOrEmpty(continuationToken)
            && int.TryParse(continuationToken, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            && parsed > 0)
        {
            offset = parsed;
        }

        int pageSize = pageSizeHint is > 0 ? pageSizeHint.Value : 100;

        List<BlobListItemData> all;
        DateTimeOffset now = this.timeProvider.GetUtcNow();
        lock (this.syncRoot)
        {
            all = this.blobs
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new BlobListItemData(
                    pair.Key,
                    includeMetadata
                        ? new Dictionary<string, string>(pair.Value.Metadata, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    IsLeased: pair.Value.LeaseId is not null && pair.Value.LeaseExpiresAt > now,
                    ETag: pair.Value.ETag))
                .ToList();
        }

        if (offset >= all.Count)
        {
            return Task.FromResult(new BlobListPageData([], ContinuationToken: null));
        }

        int take = Math.Min(pageSize, all.Count - offset);
        List<BlobListItemData> slice = all.GetRange(offset, take);
        int nextOffset = offset + take;
        string? nextToken = nextOffset < all.Count
            ? nextOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
        return Task.FromResult(new BlobListPageData(slice, nextToken));
    }

    public Task<string?> TryAcquireLeaseAsync(
        string blobName,
        TimeSpan duration,
        string? proposedLeaseId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult<string?>(null);
            }

            DateTimeOffset now = this.timeProvider.GetUtcNow();
            if (blob.LeaseId is not null && blob.LeaseExpiresAt > now)
            {
                return Task.FromResult<string?>(null);
            }

            string acquired = proposedLeaseId ?? Guid.NewGuid().ToString("D");
            blob.LeaseId = acquired;
            blob.LeaseExpiresAt = now.Add(duration);
            return Task.FromResult<string?>(acquired);
        }
    }

    public Task<bool> RenewLeaseAsync(string blobName, string leaseId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult(false);
            }

            DateTimeOffset now = this.timeProvider.GetUtcNow();
            if (!string.Equals(blob.LeaseId, leaseId, StringComparison.Ordinal) || blob.LeaseExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            blob.LeaseExpiresAt = now.Add(TimeSpan.FromSeconds(15));
            return Task.FromResult(true);
        }
    }

    public Task ReleaseLeaseAsync(string blobName, string leaseId, CancellationToken cancellationToken)
    {
        lock (this.syncRoot)
        {
            if (this.blobs.TryGetValue(blobName, out SimulatedBlob? blob)
                && string.Equals(blob.LeaseId, leaseId, StringComparison.Ordinal))
            {
                blob.LeaseId = null;
                blob.LeaseExpiresAt = DateTimeOffset.MinValue;
            }
        }

        return Task.CompletedTask;
    }

    void ValidateLeaseLocked(SimulatedBlob blob, string? leaseId, bool requireLease)
    {
        DateTimeOffset now = this.timeProvider.GetUtcNow();
        bool hasActiveLease = blob.LeaseId is not null && blob.LeaseExpiresAt > now;

        if (!hasActiveLease)
        {
            blob.LeaseId = null;
            if (requireLease || leaseId is not null)
            {
                throw new BlobLeaseFencedException("LeaseNotPresentWithBlobOperation");
            }

            return;
        }

        if (!string.Equals(blob.LeaseId, leaseId, StringComparison.Ordinal))
        {
            throw new BlobLeaseFencedException("LeaseIdMismatchWithBlobOperation");
        }
    }

    void ValidateETagLocked(SimulatedBlob blob, string? expectedETag)
    {
        if (!string.IsNullOrEmpty(expectedETag)
            && !string.Equals(blob.ETag, expectedETag, StringComparison.Ordinal))
        {
            throw new BlobLeaseFencedException($"ConditionNotMet: expected ETag '{expectedETag}', actual '{blob.ETag}'.");
        }
    }

    sealed class SimulatedBlob(bool isAppendBlob, string etag)
    {
        public bool IsAppendBlob { get; } = isAppendBlob;

        public string ETag { get; set; } = etag;

        public List<byte> Content { get; } = [];

        public int CommittedBlockCount { get; set; }

        public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public string? ContentType { get; set; }

        public string? LeaseId { get; set; }

        public DateTimeOffset LeaseExpiresAt { get; set; }
    }
}
