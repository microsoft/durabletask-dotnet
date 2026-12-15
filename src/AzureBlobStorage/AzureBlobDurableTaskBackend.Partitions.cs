// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    readonly ConcurrentDictionary<int, OwnedPartitionState> ownedPartitions = new();
    readonly SemaphoreSlim inboxWakeSignal = new(0, 1);

    string workerPresenceBlobName = string.Empty;
    string? workerPresenceLeaseId;
    ITimer? workerPresenceTimer;
    int renewingPresence;
    Task? partitionRebalanceLoopTask;
    Task? inboxPollLoopTask;
    Task? idleEvictionLoopTask;

    /// <summary>
    /// Gets the partition IDs currently owned by this worker (internal for diagnostics and testing).
    /// </summary>
    internal IReadOnlyCollection<int> OwnedPartitionIds => [.. this.ownedPartitions.Keys];

    /// <summary>
    /// Ensures the container, immutable <c>hub.json</c> partition configuration, and partition marker blobs exist.
    /// Throws <see cref="InvalidOperationException"/> if the existing hub has a different <c>PartitionCount</c>.
    /// </summary>
    async Task InitializeHubStorageAsync(CancellationToken cancellationToken)
    {
        await this.store.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        HubConfigPayload hubConfig = await this.EnsureImmutableHubConfigAsync(cancellationToken).ConfigureAwait(false);
        if (hubConfig.SchemaVersion != 2)
        {
            throw new InvalidOperationException(
                $"Container '{this.options.ContainerName}' has unsupported hub schemaVersion '{hubConfig.SchemaVersion}'. Expected schemaVersion 2.");
        }

        if (hubConfig.PartitionCount != this.options.PartitionCount)
        {
            throw new InvalidOperationException(
                $"Container '{this.options.ContainerName}' is initialized with {hubConfig.PartitionCount} partition(s), " +
                $"which does not match configured PartitionCount ({this.options.PartitionCount}). " +
                "PartitionCount is immutable after a task hub is created.");
        }

        // Ensure all P partition lease blobs exist (parallel conditional create; existing blobs are untouched).
        Task[] createPartitionTasks = new Task[this.options.PartitionCount];
        for (int p = 0; p < this.options.PartitionCount; p++)
        {
            int partitionId = p;
            createPartitionTasks[p] = this.EnsurePartitionBlobExistsAsync(partitionId, cancellationToken);
        }

        await Task.WhenAll(createPartitionTasks).ConfigureAwait(false);
    }

    async Task<HubConfigPayload> EnsureImmutableHubConfigAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            BlobDownloadData? existing = await this.store
                .DownloadAsync(BlobNaming.HubConfigBlobName, maxBytes: 64 * 1024, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                return NdjsonHistoryLogSerializer.DeserializeHubConfig(existing.Content);
            }

            // Guard against silently abandoning a legacy unpartitioned container (active/{id} without pNNN/).
            BlobListPageData legacyActiveCheck = await this.store
                .ListBlobsPageAsync(BlobNaming.ActivePrefix, includeMetadata: false, continuationToken: null, pageSizeHint: 1, cancellationToken)
                .ConfigureAwait(false);
            if (legacyActiveCheck.Items.Count > 0
                && !BlobNaming.TryParsePartitionedPath(legacyActiveCheck.Items[0].Name, BlobNaming.ActivePrefix, out _, out _))
            {
                throw new InvalidOperationException(
                    $"Container '{this.options.ContainerName}' contains legacy unpartitioned active markers ('{legacyActiveCheck.Items[0].Name}') without '{BlobNaming.HubConfigBlobName}'. " +
                    "Use a clean container or migrate legacy markers before starting the partitioned backend.");
            }

            HubConfigPayload desired = new(
                SchemaVersion: 2,
                PartitionCount: this.options.PartitionCount,
                CreatedAtUtc: this.UtcNow());

            try
            {
                await this.store.UploadBlockBlobAsync(
                    BlobNaming.HubConfigBlobName,
                    NdjsonHistoryLogSerializer.SerializeHubConfig(desired),
                    metadata: null,
                    ifNoneMatch: true,
                    cancellationToken).ConfigureAwait(false);
                return desired;
            }
            catch (BlobAlreadyExistsException)
            {
                // Another worker created hub.json concurrently; loop to download and verify it durably.
            }
        }
    }

    async Task EnsurePartitionBlobExistsAsync(int partitionId, CancellationToken cancellationToken)
    {
        string blobName = BlobNaming.PartitionBlobName(partitionId);
        Dictionary<string, string> initialMeta = new(StringComparer.OrdinalIgnoreCase)
        {
            ["epoch"] = "0",
        };

        try
        {
            await this.store.UploadBlockBlobAsync(
                blobName,
                ReadOnlyMemory<byte>.Empty,
                initialMeta,
                ifNoneMatch: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (BlobAlreadyExistsException)
        {
            // Partition blob already exists.
        }
    }

    async Task StartWorkerPresenceAsync(CancellationToken cancellationToken)
    {
        this.workerPresenceBlobName = $"{BlobNaming.PartitionsPrefix}w-{this.workerId}";
        await this.store.UploadBlockBlobAsync(
            this.workerPresenceBlobName,
            ReadOnlyMemory<byte>.Empty,
            metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["worker"] = Uri.EscapeDataString(this.workerId) },
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);

        this.workerPresenceLeaseId = await this.store
            .TryAcquireLeaseAsync(this.workerPresenceBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken)
            .ConfigureAwait(false);

        TimeSpan renewInterval = this.GetLeaseRenewalInterval();
        this.workerPresenceTimer = this.options.TimeProvider.CreateTimer(
            static obj =>
            {
                AzureBlobDurableTaskBackend self = (AzureBlobDurableTaskBackend)obj!;
                if (Interlocked.Exchange(ref self.renewingPresence, 1) != 0)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await self.RenewWorkerPresenceOnceAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        Volatile.Write(ref self.renewingPresence, 0);
                    }
                });
            },
            this,
            renewInterval,
            renewInterval);
    }

    async Task RenewWorkerPresenceOnceAsync()
    {
        string? leaseId = Volatile.Read(ref this.workerPresenceLeaseId);
        CancellationToken token = this.workerCts?.Token ?? this.disposeCts.Token;
        if (token.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (string.IsNullOrEmpty(leaseId)
                || !await this.store.RenewLeaseAsync(this.workerPresenceBlobName, leaseId, token).ConfigureAwait(false))
            {
                string? reacquired = await this.store
                    .TryAcquireLeaseAsync(this.workerPresenceBlobName, this.options.LeaseDuration, proposedLeaseId: null, token)
                    .ConfigureAwait(false);
                Volatile.Write(ref this.workerPresenceLeaseId, reacquired);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Transient error renewing worker presence lease for '{WorkerId}'.", this.workerId);
        }
    }

    async Task StopWorkerPresenceAsync()
    {
        ITimer? timer = Interlocked.Exchange(ref this.workerPresenceTimer, null);
        timer?.Dispose();

        string? leaseId = Interlocked.Exchange(ref this.workerPresenceLeaseId, null);
        if (!string.IsNullOrEmpty(this.workerPresenceBlobName))
        {
            try
            {
                if (!string.IsNullOrEmpty(leaseId))
                {
                    await this.store.DeleteBlobIfExistsAsync(
                        this.workerPresenceBlobName,
                        leaseId,
                        expectedETag: null,
                        CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await this.store.DeleteBlobIfExistsAsync(
                        this.workerPresenceBlobName,
                        leaseId: null,
                        expectedETag: null,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                if (!string.IsNullOrEmpty(leaseId))
                {
                    await this.store.ReleaseLeaseAsync(this.workerPresenceBlobName, leaseId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    async Task RunPartitionRebalanceLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(this.options.PartitionRebalanceInterval, this.options.TimeProvider, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await this.RebalancePartitionsOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Error during partition rebalance for worker '{WorkerId}'.", this.workerId);
            }
        }
    }

    /// <summary>
    /// Scans <c>partitions/</c> in a single <c>ListBlobs</c> call, acquires unowned or expired partition leases
    /// up to fair share, and gracefully releases excess partitions when new workers join.
    /// </summary>
    internal async Task RebalancePartitionsOnceAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref this.workerContext) is null)
        {
            return;
        }

        List<BlobListItemData> partitionBlobs = [];
        HashSet<string> activeWorkers = new(StringComparer.Ordinal) { this.workerId };

        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(BlobNaming.PartitionsPrefix, includeMetadata: true, cancellationToken)
            .ConfigureAwait(false))
        {
            if (item.Name.StartsWith($"{BlobNaming.PartitionsPrefix}w-", StringComparison.Ordinal))
            {
                if (item.IsLeased)
                {
                    string peerId = item.Name[$"{BlobNaming.PartitionsPrefix}w-".Length..];
                    activeWorkers.Add(peerId);
                }
                else if (!string.Equals(item.Name, this.workerPresenceBlobName, StringComparison.Ordinal))
                {
                    // Clean up expired presence marker from a crashed worker.
                    _ = this.store.DeleteBlobIfExistsAsync(item.Name, leaseId: null, expectedETag: null, CancellationToken.None);
                }

                continue;
            }

            if (BlobNaming.TryParsePartitionBlobName(item.Name, out int partId)
                && partId >= 0
                && partId < this.options.PartitionCount)
            {
                partitionBlobs.Add(item);
                if (item.IsLeased && item.Metadata.TryGetValue("owner", out string? owner) && !string.IsNullOrEmpty(owner))
                {
                    activeWorkers.Add(owner);
                }
            }
        }

        // Compute exact deterministic per-worker quota so e.g. 3 workers on 4 partitions converge to 2/1/1 instead of 2/2/0.
        List<string> sortedWorkers = [.. activeWorkers];
        sortedWorkers.Sort(StringComparer.Ordinal);
        int workerCount = Math.Max(1, sortedWorkers.Count);
        int myRank = sortedWorkers.IndexOf(this.workerId);
        int baseQuota = this.options.PartitionCount / workerCount;
        int remainder = this.options.PartitionCount % workerCount;
        int myTargetQuota = myRank >= 0 && myRank < remainder ? baseQuota + 1 : baseQuota;

        // Zero-th: release any locally expired partition leases (e.g., after a process pause or clock jump)
        // so they can be cleanly re-acquired at a fresh epoch below.
        DateTimeOffset rebalanceNow = this.UtcNow();
        foreach (KeyValuePair<int, OwnedPartitionState> ownedPair in this.ownedPartitions.ToArray())
        {
            if (ownedPair.Value.IsFenced || rebalanceNow >= ownedPair.Value.LeaseExpiresAtUtc)
            {
                await this.ReleaseOwnedPartitionAsync(ownedPair.Key, releaseLeaseInStorage: false).ConfigureAwait(false);
            }
        }

        // First: release excess partitions if another active worker needs work.
        if (workerCount > 1 && this.ownedPartitions.Count > myTargetQuota)
        {
            int toRelease = this.ownedPartitions.Count - myTargetQuota;
            int[] ownedIds = [.. this.ownedPartitions.Keys.OrderDescending()];
            for (int i = 0; i < toRelease && i < ownedIds.Length; i++)
            {
                await this.ReleaseOwnedPartitionAsync(ownedIds[i], releaseLeaseInStorage: true).ConfigureAwait(false);
            }
        }

        // Second: acquire unleased/expired partitions up to myTargetQuota (or any unleased partition if we are below ceiling).
        int maxAcquire = Math.Max(myTargetQuota, 1);
        List<(int PartitionId, long PreviousEpoch)> candidates = [];
        foreach (BlobListItemData item in partitionBlobs)
        {
            if (BlobNaming.TryParsePartitionBlobName(item.Name, out int partId)
                && !item.IsLeased
                && !this.ownedPartitions.ContainsKey(partId))
            {
                long prevEpoch = item.Metadata.TryGetValue("epoch", out string? rawEpoch)
                    && long.TryParse(rawEpoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedEpoch)
                        ? parsedEpoch
                        : 0;
                candidates.Add((partId, prevEpoch));
            }
        }

        foreach ((int partId, long prevEpoch) in candidates)
        {
            if (this.ownedPartitions.Count >= maxAcquire)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await this.TryAcquireAndRecoverPartitionAsync(partId, prevEpoch, cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<bool> TryAcquireAndRecoverPartitionAsync(
        int partitionId,
        long observedEpoch,
        CancellationToken cancellationToken)
    {
        string partitionBlobName = BlobNaming.PartitionBlobName(partitionId);
        DateTimeOffset acquireStartUtc = this.UtcNow();
        string? leaseId = await this.store
            .TryAcquireLeaseAsync(partitionBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken)
            .ConfigureAwait(false);
        if (leaseId is null)
        {
            return false;
        }

        DateTimeOffset leaseExpiresAt = acquireStartUtc + this.options.LeaseDuration;
        OwnedPartitionState? partitionState = null;
        bool registered = false;
        try
        {
            // Read latest epoch from blob properties before bumping to guarantee strict monotonicity.
            BlobPropertiesData? props = await this.store.GetPropertiesAsync(partitionBlobName, cancellationToken)
                .ConfigureAwait(false);
            long baseEpoch = observedEpoch;
            if (props is not null
                && props.Metadata.TryGetValue("epoch", out string? rawEpoch)
                && long.TryParse(rawEpoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedEpoch))
            {
                baseEpoch = Math.Max(baseEpoch, parsedEpoch);
            }

            long newEpoch = baseEpoch + 1;
            Dictionary<string, string> partitionMeta = new(StringComparer.OrdinalIgnoreCase)
            {
                ["owner"] = Uri.EscapeDataString(this.workerId),
                ["epoch"] = newEpoch.ToString(CultureInfo.InvariantCulture),
            };

            await this.store.SetMetadataAsync(
                partitionBlobName,
                partitionMeta,
                leaseId,
                expectedETag: null,
                cancellationToken).ConfigureAwait(false);

            partitionState = new OwnedPartitionState(partitionId, partitionBlobName, leaseId, newEpoch, leaseExpiresAt);
            if (!this.ownedPartitions.TryAdd(partitionId, partitionState))
            {
                return false;
            }

            registered = true;
            this.StartPartitionLeaseRenewal(partitionState);

            await this.RecoverPartitionInstancesAsync(partitionState, cancellationToken).ConfigureAwait(false);
            if (partitionState.IsFenced)
            {
                return false;
            }

            partitionState.MarkReady();
            this.WakeInboxPoller();
            this.WakeEntityTimerPoller();
            if (partitionId == 0)
            {
                this.NotifyPartition0Acquired();
            }

            return true;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(
                ex,
                "Failed acquiring/recovering partition {PartitionId}; releasing partition lease.",
                partitionId);
            if (registered)
            {
                await this.ReleaseOwnedPartitionAsync(partitionId, releaseLeaseInStorage: true).ConfigureAwait(false);
            }
            else
            {
                await this.store.ReleaseLeaseAsync(partitionBlobName, leaseId, CancellationToken.None).ConfigureAwait(false);
            }

            return false;
        }
    }

    void StartPartitionLeaseRenewal(OwnedPartitionState partition)
    {
        TimeSpan renewalInterval = this.GetLeaseRenewalInterval();
        partition.StartLeaseRenewal(this.options.TimeProvider, renewalInterval, () => this.RenewPartitionLeaseOnceAsync(partition));
    }

    async Task RenewPartitionLeaseOnceAsync(OwnedPartitionState partition)
    {
        if (partition.IsFenced)
        {
            return;
        }

        try
        {
            CancellationToken token = this.workerCts?.Token ?? this.disposeCts.Token;
            DateTimeOffset renewStart = this.UtcNow();
            bool renewed = await this.store
                .RenewLeaseAsync(partition.BlobName, partition.LeaseId, token)
                .ConfigureAwait(false);
            if (renewed)
            {
                partition.UpdateLeaseExpiry(renewStart + this.options.LeaseDuration);
                return;
            }

            this.logger.LogWarning(
                "Lost partition {PartitionId} lease (epoch {Epoch}). Fencing local partition instances.",
                partition.PartitionId,
                partition.Epoch);
            await this.ReleaseOwnedPartitionAsync(partition.PartitionId, releaseLeaseInStorage: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (this.UtcNow() >= partition.LeaseExpiresAtUtc)
            {
                this.logger.LogWarning(
                    ex,
                    "Partition {PartitionId} lease expired locally during transient renewal errors. Fencing local partition instances.",
                    partition.PartitionId);
                await this.ReleaseOwnedPartitionAsync(partition.PartitionId, releaseLeaseInStorage: false).ConfigureAwait(false);
            }
            else
            {
                this.logger.LogWarning(
                    ex,
                    "Transient error renewing lease for partition {PartitionId}.",
                    partition.PartitionId);
            }
        }
    }

    async Task ReleaseAllOwnedPartitionsAsync(bool releaseLeasesInStorage)
    {
        int[] ids = [.. this.ownedPartitions.Keys];
        List<Task> tasks = new(ids.Length);
        foreach (int partitionId in ids)
        {
            tasks.Add(this.ReleaseOwnedPartitionAsync(partitionId, releaseLeasesInStorage));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    async Task ReleaseOwnedPartitionAsync(int partitionId, bool releaseLeaseInStorage)
    {
        if (!this.ownedPartitions.TryRemove(partitionId, out OwnedPartitionState? partition))
        {
            return;
        }

        partition.MarkFenced();

        List<Task> fenceTasks = [];
        foreach (KeyValuePair<string, ActiveInstanceState> pair in this.activeInstances.ToArray())
        {
            if (pair.Value.PartitionId == partitionId
                && this.activeInstances.TryRemove(pair.Key, out ActiveInstanceState? state))
            {
                this.instancesWithPendingOutboxRetry.TryRemove(pair.Key, out _);
                fenceTasks.Add(StopLocalInstanceAsync(state));
            }
        }

        foreach (KeyValuePair<EntityInstanceId, ActiveEntityState> pair in this.activeEntities.ToArray())
        {
            if (pair.Value.PartitionId == partitionId
                && this.activeEntities.TryRemove(pair.Key, out ActiveEntityState? entityState))
            {
                this.entitiesWithPendingOutboxRetry.TryRemove(pair.Key, out _);
                fenceTasks.Add(StopLocalEntityAsync(entityState));
            }
        }

        foreach (KeyValuePair<string, string> tracked in this.localUploadedInboxBlobTargets.ToArray())
        {
            if (BlobNaming.GetPartitionId(tracked.Value, this.options.PartitionCount) == partitionId)
            {
                this.UntrackLocalUploadedInboxBlob(tracked.Key);
            }
        }

        if (fenceTasks.Count > 0)
        {
            await Task.WhenAll(fenceTasks).ConfigureAwait(false);
        }

        if (releaseLeaseInStorage)
        {
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
                await this.store.ReleaseLeaseAsync(partition.BlobName, partition.LeaseId, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Error releasing partition {PartitionId} lease.", partitionId);
            }
        }
    }

    static async Task StopLocalInstanceAsync(ActiveInstanceState state)
    {
        bool gateAcquired = false;
        bool flushGateAcquired = false;
        try
        {
            gateAcquired = await state.TurnGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            flushGateAcquired = await state.FlushGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            state.MarkFenced();
        }
        finally
        {
            await state.DisposeSessionAndTimersAsync().ConfigureAwait(false);
            if (flushGateAcquired)
            {
                try
                {
                    state.FlushGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (gateAcquired)
            {
                try
                {
                    state.TurnGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    bool TryGetOwnedReadyPartition(int partitionId, out OwnedPartitionState partition)
    {
        if (this.ownedPartitions.TryGetValue(partitionId, out OwnedPartitionState? state)
            && state.IsReady
            && !state.IsFenced
            && this.UtcNow() < state.LeaseExpiresAtUtc)
        {
            partition = state;
            return true;
        }

        partition = null!;
        return false;
    }

    /// <summary>
    /// Generates a new instance ID that hashes to one of this worker's currently owned ready partitions,
    /// keeping auto-ID orchestrations on the zero-inbox local fast path even in multi-worker deployments.
    /// </summary>
    internal string GenerateLocalInstanceId()
    {
        if (this.ownedPartitions.IsEmpty || this.options.PartitionCount <= 1)
        {
            return Guid.NewGuid().ToString("N");
        }

        for (int attempt = 0; attempt < 64; attempt++)
        {
            string candidate = Guid.NewGuid().ToString("N");
            int partId = BlobNaming.GetPartitionId(candidate, this.options.PartitionCount);
            if (this.TryGetOwnedReadyPartition(partId, out _))
            {
                return candidate;
            }
        }

        return Guid.NewGuid().ToString("N");
    }

    void WakeInboxPoller()
    {
        if (this.inboxWakeSignal.CurrentCount == 0)
        {
            try
            {
                this.inboxWakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    async Task RunInboxPollLoopAsync(CancellationToken stoppingToken)
    {
        TimeSpan currentDelay = this.options.InboxPollingInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            bool processedAny = false;
            try
            {
                if (!this.ownedPartitions.IsEmpty)
                {
                    processedAny = await this.DrainInboxOnceAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Error polling partition inbox for worker '{WorkerId}'.", this.workerId);
            }

            if (processedAny)
            {
                currentDelay = this.options.InboxPollingInterval;
                continue;
            }

            try
            {
                bool woken = await this.inboxWakeSignal.WaitAsync(currentDelay, stoppingToken).ConfigureAwait(false);
                if (woken)
                {
                    currentDelay = this.options.InboxPollingInterval;
                }
                else
                {
                    TimeSpan doubled = TimeSpan.FromTicks(currentDelay.Ticks * 2);
                    currentDelay = doubled < this.options.MaxInboxPollingInterval
                        ? doubled
                        : this.options.MaxInboxPollingInterval;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    const int MaxInboxBlobsPerPoll = 256;
    const long MaxInboxBatchBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Issues one bounded worker-level <c>ListBlobsPage("inbox/")</c> call and processes inbox messages targeting
    /// partitions currently owned and ready on this worker up to a memory-safe batch byte cap (U13), dispatching
    /// distinct target instances concurrently while preserving strict chronological order per target instance (U11).
    /// </summary>
    internal async Task<bool> DrainInboxOnceAsync(CancellationToken cancellationToken)
    {
        BlobListPageData page = await this.store
            .ListBlobsPageAsync(
                BlobNaming.InboxPrefix,
                includeMetadata: false,
                continuationToken: null,
                pageSizeHint: MaxInboxBlobsPerPoll,
                cancellationToken)
            .ConfigureAwait(false);

        List<(string BlobName, int PartitionId)> matchingBlobs = [];
        int[] ownedSnapshot = [.. this.ownedPartitions.Keys.Order()];
        int perPartitionSlice = !string.IsNullOrEmpty(page.ContinuationToken) && ownedSnapshot.Length > 1
            ? Math.Max(1, MaxInboxBlobsPerPoll / ownedSnapshot.Length)
            : MaxInboxBlobsPerPoll;
        Dictionary<int, int> countPerPartition = [];

        foreach (BlobListItemData item in page.Items)
        {
            if (BlobNaming.TryParsePartitionedPath(item.Name, BlobNaming.InboxPrefix, out int partId, out _)
                && this.TryGetOwnedReadyPartition(partId, out _))
            {
                countPerPartition.TryGetValue(partId, out int cur);
                if (cur < perPartitionSlice)
                {
                    matchingBlobs.Add((item.Name, partId));
                    countPerPartition[partId] = cur + 1;
                }
            }
        }

        // V03 & W04: Hybrid anti-starvation — normal/idle polls use 1 single ListBlobs("inbox/") call. When the
        // 256-blob global page truncates (ContinuationToken != null), give every owned partition its fair slice via
        // PartitionInboxPrefix(p) so neither unowned nor blocked owned partitions can starve any other owned partition!
        if (!string.IsNullOrEmpty(page.ContinuationToken))
        {
            HashSet<string> seen = new(matchingBlobs.Select(m => m.BlobName), StringComparer.Ordinal);
            foreach (int ownedPartId in ownedSnapshot)
            {
                countPerPartition.TryGetValue(ownedPartId, out int alreadyHave);
                int need = perPartitionSlice - alreadyHave;
                if (need <= 0 || !this.TryGetOwnedReadyPartition(ownedPartId, out _))
                {
                    continue;
                }

                BlobListPageData partPage = await this.store
                    .ListBlobsPageAsync(
                        BlobNaming.PartitionInboxPrefix(ownedPartId),
                        includeMetadata: false,
                        continuationToken: null,
                        pageSizeHint: need,
                        cancellationToken)
                    .ConfigureAwait(false);

                foreach (BlobListItemData item in partPage.Items)
                {
                    if (seen.Add(item.Name))
                    {
                        matchingBlobs.Add((item.Name, ownedPartId));
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(page.ContinuationToken))
        {
            // Global inbox page was not truncated: any locally-tracked inbox blobs absent from this listing are consumed!
            HashSet<string> listedSet = new(page.Items.Select(static i => i.Name), StringComparer.Ordinal);
            this.ClearMissingLocalUploadedInboxBlobs(listedSet);
        }

        if (matchingBlobs.Count == 0)
        {
            return false;
        }

        // Download messages in chronological blob-name order within an aggregate byte budget (U13) and group by
        // TargetInstanceId so distinct instances run concurrently while preserving strict per-instance order (U11).
        int processedCount = 0;
        long totalDownloadedBytes = 0;
        HashSet<int> blockedPartitions = [];
        Dictionary<string, List<(string BlobName, string BlobETag, int PartitionId, InboxMessagePayload Message)>> byInstance = new(StringComparer.Ordinal);
        foreach ((string blobName, int partId) in matchingBlobs)
        {
            if (cancellationToken.IsCancellationRequested
                || !this.TryGetOwnedReadyPartition(partId, out _)
                || blockedPartitions.Contains(partId)
                || this.inFlightInboxBlobs.ContainsKey(blobName))
            {
                continue;
            }

            if (byInstance.Count > 0 && totalDownloadedBytes >= MaxInboxBatchBytes)
            {
                break;
            }

            string? downloadedETag = null;
            try
            {
                BlobDownloadData? download = await this.store
                    .DownloadAsync(blobName, this.options.MaxHistoryBlobSizeBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (download is null)
                {
                    this.UntrackLocalUploadedInboxBlob(blobName);
                    continue;
                }

                downloadedETag = download.ETag;
                totalDownloadedBytes += download.ContentLength;
                InboxMessagePayload? message = NdjsonHistoryLogSerializer.DeserializeInboxMessage(download.Content);
                if (message is null)
                {
                    if (this.TryGetOwnedReadyPartition(partId, out _))
                    {
                        await this.store
                            .DeleteBlobIfExistsAsync(blobName, leaseId: null, expectedETag: download.ETag, cancellationToken)
                            .ConfigureAwait(false);
                        this.UntrackLocalUploadedInboxBlob(blobName);
                        Interlocked.Increment(ref processedCount);
                    }

                    continue;
                }

                if (!byInstance.TryGetValue(message.TargetInstanceId, out var list))
                {
                    list = [];
                    byInstance[message.TargetInstanceId] = list;
                }

                list.Add((blobName, download.ETag, partId, message));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Volatile.Read(ref processedCount) > 0;
            }
            catch (UnknownInboxMessageKindException ex)
            {
                // R7: Never delete unknown inbox message kinds during rolling upgrades; retain and back off!
                blockedPartitions.Add(partId);
                this.logger.LogWarning(
                    ex,
                    "Retaining inbox message '{BlobName}' with unrecognized kind (possible rolling upgrade).",
                    blobName);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
            {
                // U10 & U15: If download itself failed (downloadedETag is null — e.g. blob exceeds this worker's local
                // MaxHistoryBlobSizeBytes limit), retain the blob for a higher-limit worker or operator inspection and
                // back off. If the blob downloaded cleanly (downloadedETag != null) but failed JSON/schema parsing,
                // delete ONLY with its ETag guard.
                if (downloadedETag is null)
                {
                    // V09: Block later messages in this partition so a retained oversized command is never overtaken.
                    blockedPartitions.Add(partId);
                    this.logger.LogWarning(
                        ex,
                        "Skipping inbox message '{BlobName}' because download failed size/format validation against local limit ({Limit} bytes).",
                        blobName,
                        this.options.MaxHistoryBlobSizeBytes);
                }
                else
                {
                    this.logger.LogError(ex, "Deleting malformed inbox message '{BlobName}'.", blobName);
                    if (this.TryGetOwnedReadyPartition(partId, out _))
                    {
                        try
                        {
                            await this.store
                                .DeleteBlobIfExistsAsync(blobName, leaseId: null, expectedETag: downloadedETag, cancellationToken)
                                .ConfigureAwait(false);
                            this.UntrackLocalUploadedInboxBlob(blobName);
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // U11: Do not skip ahead past a transiently unreadable blob on this partition (could reorder commands).
                blockedPartitions.Add(partId);
                this.logger.LogWarning(ex, "Error downloading inbox message '{BlobName}'; pausing partition {PartitionId} inbox batch for retry.", blobName, partId);
            }
        }

        if (byInstance.Count == 0)
        {
            // Return true ONLY if actual work completed; returning false lets RunInboxPollLoopAsync back off on errors.
            return Volatile.Read(ref processedCount) > 0;
        }

        // H1: Separate entity targets (batched 1 PUT per entity, dispatched asynchronously off the poll loop so slow
        // entity I/O never stalls unrelated partitions!) from orchestration targets.
        List<List<(string BlobName, string BlobETag, int PartitionId, InboxMessagePayload Message)>> orchestrationGroups = [];
        foreach (KeyValuePair<string, List<(string BlobName, string BlobETag, int PartitionId, InboxMessagePayload Message)>> pair in byInstance)
        {
            if (EntityInstanceId.IsEntityInstance(pair.Key))
            {
                List<(string BlobName, string BlobETag, int PartitionId, InboxMessagePayload Message)> entityItems = pair.Value;
                List<(string BlobName, string BlobETag, int PartitionId, InboxMessagePayload Message)> claimed = [];
                foreach (var item in entityItems)
                {
                    if (this.inFlightInboxBlobs.TryAdd(item.BlobName, 0))
                    {
                        claimed.Add(item);
                    }
                }

                if (claimed.Count > 0)
                {
                    // Do not increment synchronous processedCount here — the async batch has not deleted its inbox blobs
                    // yet, so returning false lets RunInboxPollLoopAsync wait InboxPollingInterval instead of immediately
                    // spinning on another ListBlobs call while these blobs are still inFlight!
                    _ = Task.Run(() => this.ProcessEntityInboxBatchAsync(pair.Key, claimed, cancellationToken), CancellationToken.None);
                }
            }
            else
            {
                orchestrationGroups.Add(pair.Value);
            }
        }

        if (orchestrationGroups.Count > 0)
        {
            await Parallel.ForEachAsync(
                orchestrationGroups,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, this.options.MaxConcurrentOrchestrations),
                    CancellationToken = cancellationToken,
                },
                async (instanceMessages, ct) =>
                {
                    foreach ((string blobName, string blobETag, int partId, InboxMessagePayload message) in instanceMessages)
                    {
                        if (ct.IsCancellationRequested || !this.TryGetOwnedReadyPartition(partId, out OwnedPartitionState partition))
                        {
                            break;
                        }

                        try
                        {
                            bool shouldDelete = await this.ProcessInboxMessageAsync(partition, message, ct).ConfigureAwait(false);
                            // T05: Revalidate partition ownership before deleting any inbox blob so an expired owner never drops work.
                            if (shouldDelete && this.TryGetOwnedReadyPartition(partId, out _))
                            {
                                // Delete the inbox blob fenced by its ETag ONLY AFTER the target turn has durably committed.
                                await this.store
                                    .DeleteBlobIfExistsAsync(blobName, leaseId: null, expectedETag: blobETag, ct)
                                    .ConfigureAwait(false);
                                this.UntrackLocalUploadedInboxBlob(blobName);
                                Interlocked.Increment(ref processedCount);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (BlobLeaseFencedException)
                        {
                            // U11: Stop processing further messages for this instance to preserve strict FIFO command ordering.
                            break;
                        }
                        catch (Exception ex)
                        {
                            // U11: Stop processing later messages for this instance (e.g., never run Resume ahead of failed Suspend).
                            this.logger.LogWarning(ex, "Error processing inbox message '{BlobName}'; stopping instance batch for ordered retry.", blobName);
                            break;
                        }
                    }
                }).ConfigureAwait(false);
        }

        return Volatile.Read(ref processedCount) > 0;
    }

    async Task ProcessEntityInboxBatchAsync(
        string rawTargetEntityId,
        List<(string BlobName, string BlobETag, int PartitionId, InboxMessagePayload Message)> items,
        CancellationToken cancellationToken)
    {
        try
        {
            EntityInstanceId entityId;
            try
            {
                entityId = EntityInstanceId.FromString(rawTargetEntityId);
                BlobNaming.ValidateEntityId(entityId);
            }
            catch (ArgumentException ex)
            {
                this.logger.LogWarning(ex, "Dropping inbox batch with invalid entity target ID '{TargetId}'.", rawTargetEntityId);
                await Task.WhenAll(items.Select(x =>
                    this.store.DeleteBlobIfExistsAsync(x.BlobName, leaseId: null, expectedETag: x.BlobETag, cancellationToken)))
                    .ConfigureAwait(false);
                foreach (var x in items)
                {
                    this.UntrackLocalUploadedInboxBlob(x.BlobName);
                }

                return;
            }

            int expectedPartition = BlobNaming.GetPartitionId(entityId.ToString(), this.options.PartitionCount);
            if (!this.TryGetOwnedReadyPartition(expectedPartition, out OwnedPartitionState partition))
            {
                return;
            }

            List<InboxMessagePayload> payloads = new(items.Count);
            foreach (var item in items)
            {
                if (item.PartitionId == expectedPartition)
                {
                    payloads.Add(item.Message);
                }
            }

            if (payloads.Count > 0)
            {
                await this.DeliverEntityBatchToOwnedPartitionAsync(partition, entityId, payloads, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (this.TryGetOwnedReadyPartition(expectedPartition, out _))
            {
                await Parallel.ForEachAsync(
                    items,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(16, items.Count),
                        CancellationToken = cancellationToken,
                    },
                    async (item, ct) =>
                    {
                        try
                        {
                            await this.store
                                .DeleteBlobIfExistsAsync(item.BlobName, leaseId: null, expectedETag: item.BlobETag, ct)
                                .ConfigureAwait(false);
                            this.UntrackLocalUploadedInboxBlob(item.BlobName);
                        }
                        catch (BlobLeaseFencedException)
                        {
                        }
                    }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (BlobLeaseFencedException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Error processing batched inbox messages for entity '{EntityId}'; will retry.", rawTargetEntityId);
        }
        finally
        {
            foreach (var item in items)
            {
                this.inFlightInboxBlobs.TryRemove(item.BlobName, out _);
            }
        }
    }

    async Task<bool> ProcessInboxMessageAsync(
        OwnedPartitionState partition,
        InboxMessagePayload message,
        CancellationToken cancellationToken)
    {
        // W08: Validate target instance ID cleanly; if a StartOrchestration has an invalid child ID, fail parent durably!
        try
        {
            BlobNaming.ValidateInstanceId(message.TargetInstanceId);
        }
        catch (ArgumentException ex)
        {
            if (string.Equals(message.Kind, MessageKinds.StartOrchestration, StringComparison.Ordinal)
                && message.StartEvent?.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
            {
                OutboxMessageRecord failMsg = CreateSubOrchestrationCompletionOutbox(
                    sourceInstanceId: message.TargetInstanceId,
                    sourceExecutionId: message.StartEvent.OrchestrationInstance?.ExecutionId ?? message.MessageId,
                    parentInstanceId: parentInst.InstanceId,
                    parentExecutionId: parentInst.ExecutionId,
                    taskScheduledId: parent.TaskScheduledId,
                    status: OrchestrationRuntimeStatus.Failed,
                    output: null,
                    failure: TaskFailureDetails.FromException(ex));
                await this.DeliverOutboxMessageAsync(failMsg, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                this.logger.LogWarning(
                    ex,
                    "Dropping inbox message '{MessageId}' with invalid TargetInstanceId.",
                    message.MessageId);
            }

            return true;
        }
        int expectedPartition = BlobNaming.GetPartitionId(message.TargetInstanceId, this.options.PartitionCount);
        if (expectedPartition != partition.PartitionId)
        {
            this.logger.LogWarning(
                "Dropping misrouted inbox message '{MessageId}' in partition {ActualPartition} targeting instance '{InstanceId}' (expected partition {ExpectedPartition}).",
                message.MessageId,
                partition.PartitionId,
                message.TargetInstanceId,
                expectedPartition);
            return true;
        }

        switch (message.Kind)
        {
            case MessageKinds.StartOrchestration:
                if (message.StartEvent is { } startEv)
                {
                    try
                    {
                        await this.CreateOrchestrationLocalOwnedAsync(
                            partition,
                            startEv.Name,
                            startEv.Version,
                            message.TargetInstanceId,
                            startEv.Input,
                            startEv.Tags,
                            startEv.ScheduledStartTimestamp,
                            message.DedupeStatuses,
                            startEv.ParentInstance,
                            startEv.ParentTraceContext,
                            message.MessageId,
                            cancellationToken,
                            preassignedExecutionId: startEv.OrchestrationInstance?.ExecutionId,
                            isInboxRedelivery: true,
                            originalTimestamp: startEv.Timestamp).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OrchestrationAlreadyExistsException or ArgumentException)
                    {
                        // V08: If a sub-orchestration collided OR had invalid ID/metadata, notify the parent durably
                        // instead of retrying a permanent failure forever!
                        if (startEv.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
                        {
                            OutboxMessageRecord failMsg = CreateSubOrchestrationCompletionOutbox(
                                sourceInstanceId: message.TargetInstanceId,
                                sourceExecutionId: startEv.OrchestrationInstance?.ExecutionId ?? message.MessageId,
                                parentInstanceId: parentInst.InstanceId,
                                parentExecutionId: parentInst.ExecutionId,
                                taskScheduledId: parent.TaskScheduledId,
                                status: OrchestrationRuntimeStatus.Failed,
                                output: null,
                                failure: TaskFailureDetails.FromException(ex));
                            await this.DeliverOutboxMessageAsync(failMsg, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                return true;

            case MessageKinds.RaiseEvent:
            case MessageKinds.Terminate:
            case MessageKinds.Suspend:
            case MessageKinds.Resume:
            case MessageKinds.SubOrchestrationCompletion:
            case MessageKinds.EntityCallResponse:
            case MessageKinds.EntityLockGranted:
                if (message.Event is { } ev)
                {
                    bool requireMetadataSync = message.Kind is MessageKinds.Terminate or MessageKinds.Suspend or MessageKinds.Resume;
                    return await this.DeliverMessageToOwnedPartitionInstanceAsync(
                        partition,
                        message.TargetInstanceId,
                        message.TargetExecutionId,
                        ev,
                        message.MessageId,
                        requireMetadataSync,
                        message.Recursive,
                        cancellationToken,
                        lockSetForStrayGrantBounce: message.LockSet).ConfigureAwait(false);
                }

                return true;

            default:
                return true;
        }
    }

    async Task RunIdleEvictionLoopAsync(CancellationToken stoppingToken)
    {
        TimeSpan sweepInterval = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromSeconds(1).Ticks,
            this.options.IdleInstanceEvictionTimeout.Ticks / 2));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(sweepInterval, this.options.TimeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await this.EvictIdleInstancesOnceAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Evicts in-memory history and extended sessions for idle non-terminal orchestrations while keeping
    /// their lightweight in-memory timers active.
    /// </summary>
    internal async Task<int> EvictIdleInstancesOnceAsync()
    {
        DateTimeOffset cutoff = this.UtcNow() - this.options.IdleInstanceEvictionTimeout;
        int evicted = 0;

        foreach (KeyValuePair<string, ActiveInstanceState> pair in this.activeInstances.ToArray())
        {
            ActiveInstanceState state = pair.Value;
            if (state.IsFenced
                || state.IsEvicted
                || IsTerminal(state.Status)
                || state.IsAwaitingScheduledStart
                || state.InFlightActivities > 0
                || state.HasUnflushedWork
                || state.LastUpdatedAt > cutoff)
            {
                continue;
            }

            if (!state.TurnGate.Wait(0))
            {
                continue;
            }

            try
            {
                bool shouldEvict;
                lock (state.SyncRoot)
                {
                    shouldEvict = !state.IsFenced
                        && !state.IsEvicted
                        && !IsTerminal(state.Status)
                        && !state.IsAwaitingScheduledStart
                        && state.InFlightActivities == 0
                        && state.Inbox.Count == 0
                        && !state.HasUnflushedWork
                        && state.LastUpdatedAt <= cutoff;
                }

                if (shouldEvict)
                {
                    await state.EvictHistoryAndSessionAsync().ConfigureAwait(false);
                    evicted++;
                }
            }
            finally
            {
                state.TurnGate.Release();
            }
        }

        // Also evict idle cached entities (with no pending outbox, no active marker, and no in-flight batch).
        foreach (KeyValuePair<EntityInstanceId, ActiveEntityState> pair in this.activeEntities.ToArray())
        {
            ActiveEntityState entityState = pair.Value;
            if (entityState.IsFenced
                || !entityState.IsLoaded
                || !entityState.UndeliveredOutbox.IsEmpty
                || entityState.CommittedOutboxCountOnDisk > 0
                || entityState.ActiveBlobETag is not null
                || entityState.LastActivityUtc > cutoff)
            {
                continue;
            }

            if (!entityState.EntityGate.Wait(0))
            {
                continue;
            }

            try
            {
                bool shouldEvictEntity;
                lock (entityState.SyncRoot)
                {
                    shouldEvictEntity = !entityState.IsFenced
                        && entityState.IsLoaded
                        && entityState.ControlInbox.Count == 0
                        && entityState.DataInbox.Count == 0
                        && entityState.InFlightMessageWaiters.Count == 0
                        && entityState.UndeliveredOutbox.IsEmpty
                        && entityState.CommittedOutboxCountOnDisk == 0
                        && entityState.ActiveBlobETag is null
                        && entityState.LastActivityUtc <= cutoff;
                }

                if (shouldEvictEntity
                    && this.activeEntities.TryRemove(new KeyValuePair<EntityInstanceId, ActiveEntityState>(pair.Key, entityState)))
                {
                    evicted++;
                }
            }
            finally
            {
                entityState.EntityGate.Release();
            }
        }

        return evicted;
    }

    TimeSpan GetLeaseRenewalInterval()
    {
        TimeSpan interval = TimeSpan.FromTicks(this.options.LeaseDuration.Ticks / 3);
        return interval < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : interval;
    }

    internal sealed class OwnedPartitionState
    {
        ITimer? renewalTimer;
        int renewing;
        int fenced;
        int ready;
        long leaseExpiresAtUtcTicks;

        public OwnedPartitionState(int partitionId, string blobName, string leaseId, long epoch, DateTimeOffset leaseExpiresAtUtc)
        {
            this.PartitionId = partitionId;
            this.BlobName = blobName;
            this.LeaseId = leaseId;
            this.Epoch = epoch;
            this.leaseExpiresAtUtcTicks = leaseExpiresAtUtc.UtcTicks;
        }

        public int PartitionId { get; }

        public string BlobName { get; }

        public string LeaseId { get; }

        public long Epoch { get; }

        public DateTimeOffset LeaseExpiresAtUtc => new(Volatile.Read(ref this.leaseExpiresAtUtcTicks), TimeSpan.Zero);

        public void UpdateLeaseExpiry(DateTimeOffset expiresAtUtc)
            => Volatile.Write(ref this.leaseExpiresAtUtcTicks, expiresAtUtc.UtcTicks);

        public bool IsFenced => Volatile.Read(ref this.fenced) != 0;

        public bool IsReady => Volatile.Read(ref this.ready) != 0;

        public void MarkReady() => Volatile.Write(ref this.ready, 1);

        public void MarkFenced()
        {
            Volatile.Write(ref this.fenced, 1);
            ITimer? timer = Interlocked.Exchange(ref this.renewalTimer, null);
            timer?.Dispose();
        }

        public void StartLeaseRenewal(TimeProvider timeProvider, TimeSpan interval, Func<Task> renewAsync)
        {
            if (this.IsFenced)
            {
                return;
            }

            ITimer timer = timeProvider.CreateTimer(
                static obj =>
                {
                    (OwnedPartitionState part, Func<Task> renew) = ((OwnedPartitionState, Func<Task>))obj!;
                    if (part.IsFenced || Interlocked.Exchange(ref part.renewing, 1) != 0)
                    {
                        return;
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await renew().ConfigureAwait(false);
                        }
                        finally
                        {
                            Volatile.Write(ref part.renewing, 0);
                        }
                    });
                },
                (this, renewAsync),
                interval,
                interval);

            ITimer? previous = Interlocked.Exchange(ref this.renewalTimer, timer);
            previous?.Dispose();
            if (this.IsFenced)
            {
                timer.Dispose();
            }
        }
    }
}
