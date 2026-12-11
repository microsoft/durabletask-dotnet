// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    static readonly TimeSpan InitialPurgeThrottleBackoff = TimeSpan.FromSeconds(1);
    static readonly TimeSpan MaxPurgeThrottleBackoff = TimeSpan.FromSeconds(30);

    readonly Lock purgeQueueLock = new();
    readonly PriorityQueue<PendingPurgeItem, DateTimeOffset> purgeQueue = new();
    readonly SemaphoreSlim purgeQueueWakeSignal = new(0, 1);
    readonly SemaphoreSlim purgeSweepWakeSignal = new(0, 1);

    Task? autoPurgeQueueLoopTask;
    Task? autoPurgeSweepLoopTask;
    int autoPurgeSweepCount;

    /// <summary>
    /// Gets the current number of terminal blobs queued in memory for auto-purge (internal for diagnostics and testing).
    /// </summary>
    internal int PendingAutoPurgeCount
    {
        get
        {
            lock (this.purgeQueueLock)
            {
                return this.purgeQueue.Count;
            }
        }
    }

    /// <summary>
    /// Gets the number of completed Partition 0 fallback sweeps (internal for diagnostics and testing).
    /// </summary>
    internal int AutoPurgeSweepCount => Volatile.Read(ref this.autoPurgeSweepCount);

    bool IsLogicallyExpired(InstanceMetadataSummary? summary)
        => summary is not null
            && IsTerminal(summary.Status)
            && summary.ExpiresAt is { } expiresAt
            && this.UtcNow() >= expiresAt;

    DateTimeOffset? ComputeExpiresAt(OrchestrationRuntimeStatus status, DateTimeOffset completedAtUtc)
    {
        TimeSpan? ttl = this.options.AutoPurge.GetEffectiveTimeToLive(status);
        if (ttl is not { } effectiveTtl)
        {
            return null;
        }

        // Guard against DateTimeOffset overflow for very large TimeSpans.
        TimeSpan remaining = DateTimeOffset.MaxValue - completedAtUtc;
        return effectiveTtl >= remaining ? DateTimeOffset.MaxValue : completedAtUtc + effectiveTtl;
    }

    void TryEnqueueForAutoPurge(string instanceBlobName, string etag, DateTimeOffset expireAtUtc)
    {
        if (!this.options.AutoPurge.IsEnabled)
        {
            return;
        }

        bool shouldWake = false;
        lock (this.purgeQueueLock)
        {
            if (this.purgeQueue.Count >= this.options.AutoPurge.MaxInMemoryQueueSize)
            {
                // Spill to the Partition 0 fallback sweep to keep worker memory strictly bounded.
                return;
            }

            bool hasExisting = this.purgeQueue.TryPeek(out _, out DateTimeOffset earliestBefore);
            this.purgeQueue.Enqueue(new PendingPurgeItem(instanceBlobName, etag, expireAtUtc), expireAtUtc);
            shouldWake = !hasExisting || expireAtUtc < earliestBefore;
        }

        if (shouldWake)
        {
            TrySignal(this.purgeQueueWakeSignal);
        }
    }

    void NotifyPartition0Acquired()
    {
        if (this.options.AutoPurge.IsEnabled)
        {
            TrySignal(this.purgeSweepWakeSignal);
        }
    }

    void ClearAutoPurgeQueue()
    {
        lock (this.purgeQueueLock)
        {
            this.purgeQueue.Clear();
        }
    }

    async Task RunAutoPurgeQueueLoopAsync(CancellationToken stoppingToken)
    {
        int batchLimit = Math.Max(1, this.options.AutoPurge.MaxConcurrentDeletes * 4);
        TimeSpan throttleBackoff = InitialPurgeThrottleBackoff;

        while (!stoppingToken.IsCancellationRequested)
        {
            List<PendingPurgeItem>? due = null;
            DateTimeOffset? nextExpireAt = null;
            DateTimeOffset now = this.UtcNow();

            lock (this.purgeQueueLock)
            {
                while (this.purgeQueue.TryPeek(out PendingPurgeItem peeked, out DateTimeOffset expireAt)
                    && expireAt <= now)
                {
                    due ??= new List<PendingPurgeItem>(Math.Min(this.purgeQueue.Count, batchLimit));
                    this.purgeQueue.Dequeue();
                    due.Add(peeked);
                    if (due.Count >= batchLimit)
                    {
                        break;
                    }
                }

                if (due is null && this.purgeQueue.TryPeek(out _, out DateTimeOffset upcoming))
                {
                    nextExpireAt = upcoming;
                }
            }

            if (due is null)
            {
                TimeSpan? delay = nextExpireAt is { } target
                    ? target - this.UtcNow()
                    : null;
                if (delay is { } d && d <= TimeSpan.Zero)
                {
                    continue;
                }

                try
                {
                    await this.WaitForSignalOrDelayAsync(this.purgeQueueWakeSignal, delay, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            try
            {
                List<PendingPurgeItem>? throttled = await this.DeleteExpiredBlobsBatchAsync(due, stoppingToken)
                    .ConfigureAwait(false);
                if (throttled is { Count: > 0 })
                {
                    // Yield to foreground traffic on HTTP 429/503 and re-enqueue throttled items for retry.
                    foreach (PendingPurgeItem retryItem in throttled)
                    {
                        this.TryEnqueueForAutoPurge(retryItem.InstanceBlobName, retryItem.ETag, retryItem.ExpireAtUtc);
                    }

                    TimeSpan backoff = throttleBackoff;
                    throttleBackoff = TimeSpan.FromTicks(Math.Min(throttleBackoff.Ticks * 2, MaxPurgeThrottleBackoff.Ticks));
                    await Task.Delay(backoff, this.options.TimeProvider, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    throttleBackoff = InitialPurgeThrottleBackoff;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Error in auto-purge fast-path loop; deferring missed items to fallback sweep.");
            }
        }
    }

    async Task RunAutoPurgeSweepLoopAsync(CancellationToken stoppingToken)
    {
        long lastObservedPartition0Epoch = -1;
        TimeSpan throttleBackoff = InitialPurgeThrottleBackoff;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!this.TryGetOwnedReadyPartition(0, out OwnedPartitionState p0))
            {
                lastObservedPartition0Epoch = -1;
                try
                {
                    await this.WaitForSignalOrDelayAsync(this.purgeSweepWakeSignal, delay: null, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            if (p0.Epoch != lastObservedPartition0Epoch)
            {
                lastObservedPartition0Epoch = p0.Epoch;
                TimeSpan initialDelay = this.options.AutoPurge.InitialSweepDelay;
                if (initialDelay > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(initialDelay, this.options.TimeProvider, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                }

                // Re-verify Partition 0 ownership at the same epoch after the initial startup/failover grace period.
                if (p0.IsFenced || this.UtcNow() >= p0.LeaseExpiresAtUtc)
                {
                    continue;
                }
            }

            bool wasThrottled = false;
            try
            {
                wasThrottled = await this.SweepExpiredInstancesOnceAsync(p0, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Error during Partition 0 auto-purge fallback sweep.");
            }

            TimeSpan nextWait;
            if (wasThrottled)
            {
                nextWait = throttleBackoff;
                throttleBackoff = TimeSpan.FromTicks(Math.Min(throttleBackoff.Ticks * 2, MaxPurgeThrottleBackoff.Ticks));
            }
            else
            {
                throttleBackoff = InitialPurgeThrottleBackoff;
                nextWait = this.options.AutoPurge.SweepInterval;
            }

            try
            {
                await this.WaitForSignalOrDelayAsync(this.purgeSweepWakeSignal, nextWait, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    async Task<bool> SweepExpiredInstancesOnceAsync(OwnedPartitionState p0, CancellationToken stoppingToken)
    {
        int batchLimit = Math.Max(1, this.options.AutoPurge.MaxConcurrentDeletes * 4);
        List<PendingPurgeItem> batch = new(batchLimit);
        bool throttled = false;

        try
        {
            await foreach (BlobListItemData item in this.store
                .ListBlobsAsync(BlobNaming.InstancesPrefix, includeMetadata: true, stoppingToken)
                .ConfigureAwait(false))
            {
                if (stoppingToken.IsCancellationRequested || p0.IsFenced || this.UtcNow() >= p0.LeaseExpiresAtUtc)
                {
                    return false;
                }

                if (!BlobNaming.TryReadMetadataSummary(item.Metadata, out InstanceMetadataSummary? summary)
                    || !this.IsLogicallyExpired(summary))
                {
                    continue;
                }

                string? etag = item.ETag;
                if (string.IsNullOrEmpty(etag))
                {
                    BlobPropertiesData? props = await this.store.GetPropertiesAsync(item.Name, stoppingToken)
                        .ConfigureAwait(false);
                    if (props is null
                        || !BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? freshSummary)
                        || !this.IsLogicallyExpired(freshSummary))
                    {
                        continue;
                    }

                    etag = props.ETag;
                }

                batch.Add(new PendingPurgeItem(item.Name, etag, summary.ExpiresAt!.Value));
                if (batch.Count >= batchLimit)
                {
                    List<PendingPurgeItem>? batchThrottled = await this.DeleteExpiredBlobsBatchAsync(batch, stoppingToken)
                        .ConfigureAwait(false);
                    batch.Clear();
                    if (batchThrottled is { Count: > 0 })
                    {
                        throttled = true;
                        break;
                    }
                }
            }

            if (!throttled && batch.Count > 0 && !p0.IsFenced && this.UtcNow() < p0.LeaseExpiresAtUtc)
            {
                List<PendingPurgeItem>? batchThrottled = await this.DeleteExpiredBlobsBatchAsync(batch, stoppingToken)
                    .ConfigureAwait(false);
                if (batchThrottled is { Count: > 0 })
                {
                    throttled = true;
                }
            }
        }
        catch (Exception ex) when (IsThrottlingException(ex))
        {
            throttled = true;
        }

        if (!throttled && !stoppingToken.IsCancellationRequested && !p0.IsFenced)
        {
            Interlocked.Increment(ref this.autoPurgeSweepCount);
        }

        return throttled;
    }

    async Task<List<PendingPurgeItem>?> DeleteExpiredBlobsBatchAsync(
        List<PendingPurgeItem> items,
        CancellationToken stoppingToken)
    {
        int maxConcurrency = Math.Min(items.Count, this.options.AutoPurge.MaxConcurrentDeletes);
        using SemaphoreSlim concurrency = new(maxConcurrency, maxConcurrency);
        Lock throttledLock = new();
        List<PendingPurgeItem>? throttledItems = null;
        int throttleObserved = 0;

        Task[] tasks = new Task[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            PendingPurgeItem item = items[i];
            tasks[i] = DeleteOneAsync(item);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return throttledItems;

        async Task DeleteOneAsync(PendingPurgeItem item)
        {
            if (Volatile.Read(ref throttleObserved) != 0)
            {
                lock (throttledLock)
                {
                    throttledItems ??= [];
                    throttledItems.Add(item);
                }

                return;
            }

            await concurrency.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref throttleObserved) != 0)
                {
                    lock (throttledLock)
                    {
                        throttledItems ??= [];
                        throttledItems.Add(item);
                    }

                    return;
                }

                await this.store
                    .DeleteBlobIfExistsAsync(item.InstanceBlobName, leaseId: null, expectedETag: item.ETag, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (BlobLeaseFencedException)
            {
                // HTTP 412: Instance blob was recreated or modified with a new ETag; do not delete it.
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsThrottlingException(ex))
            {
                Interlocked.Exchange(ref throttleObserved, 1);
                lock (throttledLock)
                {
                    throttledItems ??= [];
                    throttledItems.Add(item);
                }

                this.logger.LogWarning(
                    ex,
                    "Azure Storage throttled auto-purge deleting '{BlobName}'; yielding to foreground traffic.",
                    item.InstanceBlobName);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(
                    ex,
                    "Transient error auto-purging expired blob '{BlobName}'; fallback sweep will retry.",
                    item.InstanceBlobName);
            }
            finally
            {
                concurrency.Release();
            }
        }
    }

    async Task WaitForSignalOrDelayAsync(
        SemaphoreSlim signal,
        TimeSpan? delay,
        CancellationToken stoppingToken)
    {
        if (delay is null)
        {
            await signal.WaitAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task signalTask = signal.WaitAsync(waitCts.Token);
        Task delayTask = Task.Delay(delay.Value, this.options.TimeProvider, waitCts.Token);

        await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false);
        await waitCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await signalTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            await delayTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        stoppingToken.ThrowIfCancellationRequested();
    }

    static void TrySignal(SemaphoreSlim signal)
    {
        try
        {
            signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    static bool IsThrottlingException(Exception ex)
        => ex is BlobThrottledException
            || (ex is RequestFailedException rfe && rfe.Status is 429 or 503);

    readonly record struct PendingPurgeItem(string InstanceBlobName, string ETag, DateTimeOffset ExpireAtUtc);
}
