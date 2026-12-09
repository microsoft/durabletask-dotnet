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

    public Task CreateAppendBlobAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        bool ifNoneMatch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.OnBeforeCreateAppendBlob?.Invoke(blobName);
        Interlocked.Increment(ref this.createAppendBlobCallCount);

        lock (this.syncRoot)
        {
            if (this.blobs.TryGetValue(blobName, out SimulatedBlob? existing))
            {
                if (ifNoneMatch)
                {
                    throw new BlobAlreadyExistsException($"Blob '{blobName}' already exists.");
                }

                this.ValidateLeaseLocked(existing, leaseId, requireLease: false);
                existing.Content.Clear();
                existing.CommittedBlockCount = 0;
                existing.Metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
                return Task.CompletedTask;
            }

            if (leaseId is not null)
            {
                throw new BlobLeaseFencedException($"Blob '{blobName}' does not exist for lease '{leaseId}'.");
            }

            this.blobs[blobName] = new SimulatedBlob(isAppendBlob: true)
            {
                Metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase),
            };
        }

        return Task.CompletedTask;
    }

    public Task<long> AppendBytesAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        string leaseId,
        long expectedAppendOffset,
        int maxBlockSizeBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.IsEmpty)
        {
            return Task.FromResult(expectedAppendOffset);
        }

        long currentOffset = expectedAppendOffset;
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
            Interlocked.Increment(ref this.appendBlockCallCount);

            ReadOnlySpan<byte> chunk = content.Span.Slice(written, chunkLength);
            lock (this.syncRoot)
            {
                if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob) || !blob.IsAppendBlob)
                {
                    throw new BlobLeaseFencedException($"Append blob '{blobName}' not found.");
                }

                this.ValidateLeaseLocked(blob, leaseId, requireLease: true);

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
            }

            currentOffset += chunkLength;
            written += chunkLength;
            chunkIndex++;
        }

        return Task.FromResult(currentOffset);
    }

    public Task SetMetadataAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.setMetadataCallCount);

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                throw new BlobLeaseFencedException($"Blob '{blobName}' not found.");
            }

            this.ValidateLeaseLocked(blob, leaseId, requireLease: false);
            blob.Metadata = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
        }

        return Task.CompletedTask;
    }

    public Task<BlobDownloadData?> DownloadAsync(string blobName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.downloadCallCount);

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult<BlobDownloadData?>(null);
            }

            byte[] bytes = blob.Content.ToArray();
            Dictionary<string, string> metaCopy = new(blob.Metadata, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<BlobDownloadData?>(new BlobDownloadData(bytes, metaCopy, bytes.Length));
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
            return Task.FromResult<BlobPropertiesData?>(new BlobPropertiesData(metaCopy, blob.Content.Count));
        }
    }

    public Task UploadBlockBlobAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        IDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (this.syncRoot)
        {
            SimulatedBlob blob = new(isAppendBlob: false)
            {
                Metadata = metadata is not null
                    ? new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            };
            blob.Content.AddRange(content.Span);
            this.blobs[blobName] = blob;
        }

        return Task.CompletedTask;
    }

    public Task<bool> DeleteBlobIfExistsAsync(
        string blobName,
        string? leaseId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (this.syncRoot)
        {
            if (!this.blobs.TryGetValue(blobName, out SimulatedBlob? blob))
            {
                return Task.FromResult(false);
            }

            this.ValidateLeaseLocked(blob, leaseId, requireLease: false);
            this.blobs.Remove(blobName);
            return Task.FromResult(true);
        }
    }

    public async IAsyncEnumerable<BlobListItemData> ListBlobsAsync(
        string prefix,
        bool includeMetadata,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref this.listBlobsCallCount);

        List<BlobListItemData> snapshot;
        lock (this.syncRoot)
        {
            snapshot = this.blobs
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new BlobListItemData(
                    pair.Key,
                    includeMetadata
                        ? new Dictionary<string, string>(pair.Value.Metadata, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)))
                .ToList();
        }

        foreach (BlobListItemData item in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }

        await Task.CompletedTask;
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

    sealed class SimulatedBlob(bool isAppendBlob)
    {
        public bool IsAppendBlob { get; } = isAppendBlob;

        public List<byte> Content { get; } = [];

        public int CommittedBlockCount { get; set; }

        public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public string? LeaseId { get; set; }

        public DateTimeOffset LeaseExpiresAt { get; set; }
    }
}
